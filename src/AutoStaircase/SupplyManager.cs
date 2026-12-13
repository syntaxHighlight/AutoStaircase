using System;
using System.Collections.Generic;
using StardewValley;
using StardewValley.Locations;
using SObject = StardewValley.Object;

namespace AutoStaircase;

internal sealed class SupplyManager(ToolControls controls)
{
    internal const string NauseaRemedyTag = "ginger_item";
    private const string FoodBuffId = "food";
    private const string DrinkBuffId = "drink";
    private const int HealingRetryTicks = 20;
    private const int MaximumHealingFailures = 2;

    private readonly record struct HealingBuff(Buff Effect, bool ReplacedPrevious, bool ResumeBuff);
    private readonly record struct BuffCategories(bool HasFoodBuff, bool HasDrinkBuff);

    private (Buff? Food, Buff? Drink, SupplyPurpose Kind, bool ResumeFood, bool ResumeDrink)? pendingRecovery;
    private HealingBuff? healingFoodBuff;
    private HealingBuff? healingDrinkBuff;
    private int healingFailures;
    private int nextHealingTick;
    private int healthBeforeHealing;
    private bool riskHealingFailed;
    private object? cachedObjectData;
    private readonly Dictionary<string, BuffCategories> buffCategoryCache = new(StringComparer.Ordinal);

    // Match Game1.pressActionButton: the order is team-wide, its restriction is local.
    internal static bool FoodAllowedByOrder(Farmer player)
    {
        bool active = player.team.SpecialOrderRuleActive("SC_NO_FOOD");
        return DecisionRules.FoodAllowedByOrder(active,
            active && player.currentLocation is MineShaft mine ? mine.getMineArea() : null);
    }

    internal static bool CanEatNow(Farmer player, SObject food) =>
        FoodAllowedByOrder(player) && (!player.hasBuff(Buff.nauseous) || food.HasContextTag(NauseaRemedyTag));

    internal static bool NeedsHealing(Farmer player, int healthThreshold) =>
        player.health < Math.Min(healthThreshold, player.maxHealth);

    internal void ResetFloor() => riskHealingFailed = false;

    internal void ResetHealingFailures() => healingFailures = 0;

    internal void Reset()
    {
        pendingRecovery = null;
        healingFoodBuff = null;
        healingDrinkBuff = null;
        healingFailures = 0;
        nextHealingTick = 0;
        riskHealingFailed = false;
        buffCategoryCache.Clear();
        cachedObjectData = null;
    }

    internal void CancelPendingRecovery() => pendingRecovery = null;

    internal bool ObservePendingRecovery(Farmer player)
    {
        if (pendingRecovery is not { } previous)
            return false;

        healingFoodBuff = ObserveHealingBuff(previous.Food, AppliedBuff(player, FoodBuffId), healingFoodBuff, previous.ResumeFood);
        healingDrinkBuff = ObserveHealingBuff(previous.Drink, AppliedBuff(player, DrinkBuffId), healingDrinkBuff, previous.ResumeDrink);
        pendingRecovery = null;
        bool recoveredHealth = player.health > healthBeforeHealing;
        if (recoveredHealth)
            healingFailures = 0;
        else if (previous.Kind == SupplyPurpose.BeforeRisk)
            riskHealingFailed = true;
        else if (previous.Kind == SupplyPurpose.Healing)
            RecordHealingFailure();

        return recoveredHealth;
    }

    internal int HealthAfterAvailableRiskHealing(Farmer player, ModConfig config)
    {
        long projected = player.health;
        string[] healingIds = config.HealingItemIds;
        if (!config.HealBeforeRiskyActions || riskHealingFailed || healingIds.Length == 0
            || projected <= 0 || projected >= player.maxHealth || !FoodAllowedByOrder(player))
            return player.health;

        bool reducedHealing = player.team.calicoStatueEffects.ContainsKey(6)
            && Utility.GetDayOfPassiveFestival("DesertFestival") > 0;
        var items = player.Items;
        for (int i = 0; i < items.Count; i++)
        {
            if (items[i] is not SObject { Edibility: >= 0, Stack: > 0 } food
                || !MatchesAny(healingIds, food.QualifiedItemId))
                continue;

            int recovery = food.healthRecoveredOnConsumption();
            if (recovery <= 0 || HealingRestrictions(player, food) != (null, null))
                continue;

            if (food.QualifiedItemId == "(O)773") // Life Elixir fills health before the normal recovery calculation.
                return player.maxHealth;
            if (reducedHealing)
                recovery = Math.Max(1, recovery / 2);
            projected += (long)recovery * food.Stack;
            if (projected >= player.maxHealth)
                return player.maxHealth;
        }

        return (int)projected;
    }

    internal bool TryHealBeforeRisk(Farmer player, ModConfig config, int damage, int reserve)
    {
        if (DecisionRules.CanAcceptDamage(player.health, damage, reserve)
            || !DecisionRules.CanAcceptDamage(HealthAfterAvailableRiskHealing(player, config), damage, reserve))
            return false;

        var (food, _) = FindHealingItem(player, config.HealingItemIds);
        if (StartRecovery(player, food!, SupplyPurpose.BeforeRisk))
            return true;

        riskHealingFailed = true;
        return false;
    }

    internal (SurvivalStatus Status, string? ReasonKey) TryHeal(Farmer player, IReadOnlyList<string> healingItemIds, bool canEat)
    {
        if (!canEat)
            return (SurvivalStatus.Halt, "status.healing-forbidden");

        var (healingItem, temporarilyBlocked) = FindHealingItem(player, healingItemIds);
        if (healingItem is null && !temporarilyBlocked)
            return (SurvivalStatus.Halt, "status.healing-items-unavailable");

        if (healingItem is not null && (healingFailures == 0 || Game1.ticks >= nextHealingTick))
        {
            if (healingFailures >= MaximumHealingFailures)
                return (SurvivalStatus.Halt, "status.healing-failed");

            if (StartRecovery(player, healingItem, SupplyPurpose.Healing))
                return (SurvivalStatus.Busy, null);

            RecordHealingFailure();
        }

        return (SurvivalStatus.Ready, null);
    }

    internal bool TryDailyHeal(Farmer player, IReadOnlyList<string> ids)
    {
        // A declined confirmation must not permanently disable daily care or halt a later mining run.
        if (healingFailures > 0 && Game1.ticks >= nextHealingTick)
            ResetHealingFailures();
        return TryHeal(player, ids, canEat: true).Status == SurvivalStatus.Busy;
    }

    internal bool TryStartRemedy(Farmer player, SObject remedy) =>
        StartRecovery(player, remedy, SupplyPurpose.Remedy);

    internal bool TryMaintainSupplies(Farmer player, ModConfig config, bool needsHealing, bool nauseated)
    {
        bool foodBlocked = false;
        bool drinkBlocked = false;
        if (!needsHealing)
        {
            if (TryBuff(player, config, drink: false, nauseated, config.ClearNauseaForBuffs, out foodBlocked)
                || TryBuff(player, config, drink: true, nauseated, config.ClearNauseaForBuffs, out drinkBlocked))
                return true;
        }

        bool forBuffs = config.ClearNauseaForBuffs && (foodBlocked || drinkBlocked);
        return nauseated && (config.ClearCurableDebuffs || forBuffs)
            && FindDebuffRemedy(player, config.DebuffRemedyItemIds) is { } remedy
            && StartRecovery(player, remedy, SupplyPurpose.Remedy, resumeFood: forBuffs && foodBlocked, resumeDrink: forBuffs && drinkBlocked);
    }

    internal bool TryBuff(Farmer player, ModConfig config, bool drink, bool nauseated, bool clearNausea, out bool blocked)
    {
        var buff = FindBuff(player, drink ? config.DrinkBuffItemIds : config.FoodBuffItemIds, drink,
            drink ? healingDrinkBuff : healingFoodBuff, config.BuffRefreshSeconds * 1000d,
            config.RestoreBuffAfterHealing, nauseated, clearNausea);
        blocked = buff.BlockedByNausea;
        return buff.Item is { } item && (controls.TryEat(player, item, drink ? SupplyPurpose.DrinkBuff : SupplyPurpose.FoodBuff) || controls.ChangedSelectionThisTick);
    }

    internal static SObject? FindDebuffRemedy(Farmer player, IReadOnlyList<string> ids)
    {
        if (ids.Count == 0)
            return null;

        bool full = player.hasBuff(Buff.full);
        bool quenched = player.hasBuff(Buff.quenched);
        var items = player.Items;
        for (int idIndex = 0; idIndex < ids.Count; idIndex++)
        {
            string id = ids[idIndex];
            for (int slot = 0; slot < items.Count; slot++)
            {
                if (items[slot] is SObject { Edibility: >= 0, Stack: > 0 } food
                    && ModConfig.ItemMatches(id, food.QualifiedItemId)
                    && food.HasContextTag(NauseaRemedyTag)
                    && !(IsDrink(food) ? quenched : full))
                    return food;
            }
        }

        return null;
    }

    private void RecordHealingFailure()
    {
        healingFailures++;
        nextHealingTick = Game1.ticks + HealingRetryTicks;
    }

    internal static (SObject? Item, bool TemporarilyBlocked) FindHealingItem(Farmer player, IReadOnlyList<string> ids)
    {
        bool temporarilyBlocked = false;
        var items = player.Items;
        for (int idIndex = 0; idIndex < ids.Count; idIndex++)
        {
            string id = ids[idIndex];
            for (int slot = 0; slot < items.Count; slot++)
            {
                if (items[slot] is not SObject { Edibility: >= 0, Stack: > 0 } food
                    || !ModConfig.ItemMatches(id, food.QualifiedItemId) || food.healthRecoveredOnConsumption() <= 0)
                    continue;

                var (appetite, nausea) = HealingRestrictions(player, food);
                if (appetite is null && nausea is null)
                    return (food, false);

                if (appetite?.millisecondsDuration != Buff.ENDLESS && nausea?.millisecondsDuration != Buff.ENDLESS)
                    temporarilyBlocked = true;
            }
        }

        return (null, temporarilyBlocked);
    }

    private static (Buff? Appetite, Buff? Nausea) HealingRestrictions(Farmer player, SObject food) =>
        (AppliedBuff(player, IsDrink(food) ? Buff.quenched : Buff.full),
            food.HasContextTag(NauseaRemedyTag) ? null : AppliedBuff(player, Buff.nauseous));

    private bool StartRecovery(Farmer player, SObject food, SupplyPurpose kind, bool resumeFood = false, bool resumeDrink = false)
    {
        var previousBuffs = (AppliedBuff(player, FoodBuffId), AppliedBuff(player, DrinkBuffId), kind, resumeFood, resumeDrink);
        int before = player.health;
        if (!controls.TryEat(player, food, kind))
            return controls.ChangedSelectionThisTick;

        healthBeforeHealing = before;
        pendingRecovery = previousBuffs;
        return true;
    }

    private (SObject? Item, bool BlockedByNausea) FindBuff(Farmer player, IReadOnlyList<string> configuredIds, bool drink,
        HealingBuff? healingBuff, double refreshMilliseconds, bool restoreAfterHealing, bool nauseated, bool clearNauseaForBuffs)
    {
        if (configuredIds.Count == 0 || player.hasBuff(drink ? Buff.quenched : Buff.full))
            return default;

        string category = drink ? DrinkBuffId : FoodBuffId;
        Buff? active = AppliedBuff(player, category);
        if (!IsActive(active))
            active = null;

        bool restore = false;
        bool resume = false;
        if (active is not null)
        {
            if (healingBuff is { } healing && ReferenceEquals(active, healing.Effect))
            {
                resume = healing.ResumeBuff;
                if (!resume && (!restoreAfterHealing || !healing.ReplacedPrevious))
                    return default;

                restore = true;
            }
            // A refresh lead longer than a short buff must not consume a stack back-to-back.
            else if (active.millisecondsDuration == Buff.ENDLESS
                || active.millisecondsDuration > Math.Min(refreshMilliseconds, active.totalMillisecondsDuration / 2d))
                return default;
        }

        bool blocked = false;
        var items = player.Items;
        for (int idIndex = 0; idIndex < configuredIds.Count; idIndex++)
        {
            string id = configuredIds[idIndex];
            for (int slot = 0; slot < items.Count; slot++)
            {
                if (items[slot] is not SObject { Edibility: >= 0, Stack: > 0 } food
                    || !ModConfig.ItemMatches(id, food.QualifiedItemId)
                    || IsDrink(food) != drink)
                    continue;

                if (active is not null)
                {
                    bool sameSource = active.source == food.Name;
                    if (resume && sameSource)
                        return default;
                    if (restore ? sameSource : !sameSource)
                        continue;
                }

                bool canEatWhileNauseated = !nauseated || food.HasContextTag(NauseaRemedyTag);
                if (!canEatWhileNauseated && !clearNauseaForBuffs)
                    continue;

                if (!HasBuffCategory(food, drink))
                    continue;

                if (canEatWhileNauseated)
                    return (food, false);
                blocked = true;
            }
        }

        return (null, blocked);
    }

    private bool HasBuffCategory(SObject food, bool drink)
    {
        if (!ReferenceEquals(cachedObjectData, Game1.objectData))
        {
            buffCategoryCache.Clear();
            cachedObjectData = Game1.objectData;
        }

        string key = food.QualifiedItemId;
        if (!buffCategoryCache.TryGetValue(key, out BuffCategories categories))
        {
            bool hasFood = false;
            bool hasDrink = false;
            foreach (Buff buff in food.GetFoodOrDrinkBuffs())
            {
                if (!IsActive(buff))
                    continue;
                if (buff.id == FoodBuffId)
                    hasFood = true;
                else if (buff.id == DrinkBuffId)
                    hasDrink = true;
            }

            categories = new BuffCategories(hasFood, hasDrink);
            buffCategoryCache[key] = categories;
        }

        return drink ? categories.HasDrinkBuff : categories.HasFoodBuff;
    }

    private static HealingBuff? ObserveHealingBuff(Buff? before, Buff? after, HealingBuff? earlierHealing, bool resumeBuff)
    {
        if (after is null || ReferenceEquals(before, after))
            return earlierHealing;

        bool replacedPrevious = IsActive(before) && before?.source != after.source;
        if (earlierHealing is { ReplacedPrevious: true } previous && ReferenceEquals(before, previous.Effect))
            replacedPrevious = true;

        return new HealingBuff(after, replacedPrevious, resumeBuff);
    }

    private static bool MatchesAny(string[] ids, string qualifiedId)
    {
        for (int i = 0; i < ids.Length; i++)
        {
            if (ModConfig.ItemMatches(ids[i], qualifiedId))
                return true;
        }

        return false;
    }

    private static Buff? AppliedBuff(Farmer player, string id) =>
        player.buffs.AppliedBuffs.TryGetValue(id, out Buff? buff) ? buff : null;

    private static bool IsActive(Buff? buff) =>
        buff is { millisecondsDuration: > 0 or Buff.ENDLESS };

    internal static bool IsDrink(SObject food) =>
        Game1.objectData.TryGetValue(food.ItemId, out var data) && data.IsDrink
        && food.preserve.Value != SObject.PreserveType.Pickle;
}
