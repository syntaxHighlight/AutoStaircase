using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.Xna.Framework;
using StardewValley;
using StardewValley.Enchantments;
using StardewValley.Monsters;
using StardewValley.Tools;
using SObject = StardewValley.Object;

namespace AutoStaircase;

internal enum SurvivalStatus
{
    Ready,
    Busy,
    Evading,
    RouteBlocked,
    Halt
}

internal sealed class Survival(ToolControls controls)
{
    internal const string NauseaRemedyTag = "ginger_item";
    private const string FoodBuffId = "food";
    private const string DrinkBuffId = "drink";
    // Conservative bound for the native swipe rectangles below, before weapon-specific extra area.
    private const int BaseMeleeReach = 148;
    private const int MaximumIneffectiveSwings = 6;
    private const int ObstructionGraceTicks = 120;
    private const int ObstructionProgressPixels = 32;
    private const int RetryMovementPixels = 64;
    private const int HealingRetryTicks = 20;
    private const int MaximumHealingFailures = 2;
    private const int GuardLookaheadUpdates = 8;
    private const int ClubSlamRadius = 192;
    private const int ClubWindupMargin = 24;

    // Damage rectangles from Stardew 1.6.15 MeleeWeapon.getAreaOfEffect. Its tile-position outputs consume
    // Game1.random, so preview only the deterministic rectangles. The actual swing still uses the game.
    private static readonly Rectangle[][] SwipeFrames =
    [
        [new(-92, -76, 64, 64), new(-80, -120, 64, 96), new(-44, -132, 64, 112),
            new(8, -124, 64, 112), new(24, -96, 64, 96), new(44, -96, 64, 64)],
        [new(-44, -148, 64, 64), new(4, -108, 64, 64), new(12, -68, 64, 64),
            new(12, -27, 64, 64), new(-28, -4, 64, 64), new(-60, 8, 64, 64)],
        [new(40, -92, 64, 96), new(24, -32, 64, 96), new(8, -28, 64, 96),
            new(-44, -8, 64, 96), new(-112, -24, 96, 96), new(-100, -44, 64, 96)],
        [new(-8, -140, 64, 64), new(-72, -120, 64, 64), new(-80, -68, 64, 64),
            new(-64, -27, 64, 64), new(-40, -4, 64, 64), new(0, 0, 64, 64)]
    ];
    private static readonly Rectangle[] DaggerFrames =
        [new(-17, -106, 57, 106), new(-4, -56, 71, 74), new(-25, -8, 53, 84), new(-67, -56, 71, 74)];

    private enum ThreatKind { Contact, RouteObstruction, Approach }
    private enum RecoveryKind { Healing, BeforeRisk, Remedy }

    private readonly record struct Weapon(int Slot, MeleeWeapon Item);
    private readonly record struct Threat(Monster Target, ThreatKind Kind, int? Facing, int? HitFrame, bool Guard, Point Center)
    {
        public bool WithinHitbox => HitFrame.HasValue;
    }
    private readonly record struct SwingPosition(Point Farmer, Point Target, bool WithinHitbox);
    private readonly record struct MeleeSwing(MeleeWeapon Weapon, bool CanRepeat);
    private readonly record struct HealingBuff(Buff Effect, bool ReplacedPrevious, bool ResumeBuff);

    private struct FightProgress(Monster target)
    {
        public int Health = target.Health;
        public int Shell = ShellHealth(target);
        public SwingPosition LastSwing;
        public int Misses;
        public bool RetriedAfterHealing;
        public bool RetriedAfterHitboxChange;

        public readonly bool HasHistory => Misses > 0 || RetriedAfterHealing || RetriedAfterHitboxChange;
        public readonly bool TookDamage(Monster monster) => monster.Health < Health || ShellHealth(monster) < Shell;
        public readonly bool MovedAway(Point position) => ManhattanDistance(position, LastSwing.Farmer) >= RetryMovementPixels;
        public readonly bool CanRetryChangedHitbox(Threat threat) => !RetriedAfterHitboxChange && threat.WithinHitbox
            && (!LastSwing.WithinHitbox || ManhattanDistance(threat.Center, LastSwing.Target) >= RetryMovementPixels);
    }

    private ToolSwing? shellSwing;
    private readonly SlingshotCombat slingshot = new(controls);
    private (Buff? Food, Buff? Drink, RecoveryKind Kind, bool ResumeFood, bool ResumeDrink)? pendingRecovery;
    private HealingBuff? healingFoodBuff;
    private HealingBuff? healingDrinkBuff;
    private int healingFailures;
    private int nextHealingTick;
    private int healthBeforeHealing;
    private bool riskHealingFailed;
    private GameLocation? combatLocation;
    private Monster? combatTarget;
    private FightProgress fight;
    private readonly Dictionary<Monster, FightProgress> inactiveFights = [];
    private bool swingPending;
    private MeleeSwing? meleeSwing;
    private Point? projectileSidestep;
    private int obstructedTicks;
    private Point obstructionStart;

    public bool IsHandlingObstruction => obstructedTicks > 0;

    internal int HealthAfterAvailableRiskHealing(Farmer player, ModConfig config)
    {
        long projected = player.health;
        if (!config.HealBeforeRiskyActions || riskHealingFailed || config.HealingItemIds.Length == 0
            || projected <= 0 || projected >= player.maxHealth || player.team.SpecialOrderRuleActive("SC_NO_FOOD"))
            return player.health;

        bool reducedHealing = player.team.calicoStatueEffects.ContainsKey(6)
            && Utility.GetDayOfPassiveFestival("DesertFestival") > 0;
        foreach (Item item in player.Items)
        {
            if (item is not SObject { Edibility: >= 0, Stack: > 0 } food
                || !config.HealingItemIds.Any(id => ModConfig.ItemMatches(id, food.QualifiedItemId)))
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
        if (StartRecovery(player, food!, RecoveryKind.BeforeRisk))
            return true;

        riskHealingFailed = true;
        return false;
    }

    public (SurvivalStatus Status, string? ReasonKey) Tick(
        GameLocation location,
        Farmer player,
        Point? nextRouteTile,
        Point? projectileRouteTile,
        ModConfig config,
        bool maintainBuffs,
        bool allowWeaponSpecials,
        ProjectileDefense? projectiles,
        Func<Point, bool> tryProjectileStep,
        Monster? focus)
    {
        ReleaseFinishedShellSwing();
        controls.ReleaseFinished(player);
        if (player.health <= 0)
            return (SurvivalStatus.Halt, "status.no-health");

        if (!player.CanMove || player.UsingTool || player.FarmerSprite.PauseForSingleAnimation || IsActionBlocked(player))
            return (SurvivalStatus.Busy, null);

        bool recoveredHealth = false;
        if (pendingRecovery is { } previous)
        {
            healingFoodBuff = ObserveHealingBuff(previous.Food, AppliedBuff(player, FoodBuffId), healingFoodBuff, previous.ResumeFood);
            healingDrinkBuff = ObserveHealingBuff(previous.Drink, AppliedBuff(player, DrinkBuffId), healingDrinkBuff, previous.ResumeDrink);
            pendingRecovery = null;
            recoveredHealth = player.health > healthBeforeHealing;
            if (recoveredHealth)
                healingFailures = 0;
            else if (previous.Kind == RecoveryKind.BeforeRisk)
                riskHealingFailed = true;
            else if (previous.Kind == RecoveryKind.Healing)
                RecordHealingFailure();
        }

        if (location != combatLocation)
        {
            ClearCombatProgress();
            combatLocation = location;
            riskHealingFailed = false;
        }

        ObserveCombatProgress(player.StandingPixel, recoveredHealth);

        bool canEat = !player.team.SpecialOrderRuleActive("SC_NO_FOOD");
        bool needsHealing = NeedsHealing(player, config.HealBelowHealth);
        bool nauseated = player.hasBuff(Buff.nauseous);
        if (needsHealing)
        {
            if (!canEat)
                return (SurvivalStatus.Halt, "status.healing-forbidden");

            var (healingItem, temporarilyBlocked) = FindHealingItem(player, config.HealingItemIds);
            if (healingItem is null && !temporarilyBlocked && !nauseated)
                return (SurvivalStatus.Halt, "status.healing-items-unavailable");

            if (healingItem is not null && (healingFailures == 0 || Game1.ticks >= nextHealingTick))
            {
                if (healingFailures >= MaximumHealingFailures)
                    return (SurvivalStatus.Halt, "status.healing-failed");

                if (StartRecovery(player, healingItem, RecoveryKind.Healing))
                    return (SurvivalStatus.Busy, null);

                RecordHealingFailure();
            }
        }
        else
        {
            healingFailures = 0;
        }

        if (projectiles is not null)
        {
            if (projectileSidestep is Point sidestep && !Navigation.IsCentered(player.StandingPixel, sidestep)
                && !projectiles.Hits(Navigation.TileCenter(sidestep) - player.StandingPixel)
                && tryProjectileStep(sidestep))
                return (SurvivalStatus.Evading, null);

            projectileSidestep = null;
            Point intended = projectileRouteTile is Point next ? Navigation.TileCenter(next) - player.StandingPixel : Point.Zero;
            bool standingHit = projectiles.Hits(Point.Zero);
            if (standingHit && projectiles.IncomingDirection(intended) is Vector2 incoming)
            {
                if (TryInterceptProjectile(location, player, config.WeaponIds, projectiles))
                    return (SurvivalStatus.Busy, null);

                foreach (Point step in Navigation.Directions.OrderBy(step => Math.Abs(Vector2.Dot(step.ToVector2(), incoming))))
                {
                    Point neighbor = player.TilePoint + step;
                    Point delta = Navigation.TileCenter(neighbor) - player.StandingPixel;
                    if (!projectiles.Hits(new Point(delta.X * Math.Abs(step.X), delta.Y * Math.Abs(step.Y)))
                        && tryProjectileStep(neighbor))
                    {
                        projectileSidestep = neighbor;
                        return (SurvivalStatus.Evading, null);
                    }
                }
            }
            else if (standingHit)
            {
                // The pending movement already clears the shot. Keep walking instead of starting an optional action.
                return (SurvivalStatus.Ready, null);
            }
        }
        else
        {
            projectileSidestep = null;
        }

        if (focus is { } target && FloorCombat.NeedsSeparation(player, target) && projectileRouteTile is Point retreat
            && retreat != player.TilePoint && (projectiles is null || !projectiles.Hits(Navigation.TileCenter(retreat) - player.StandingPixel))
            && tryProjectileStep(retreat))
            return (SurvivalStatus.Evading, null);

        var combat = TryDefend(location, player, nextRouteTile, config,
            allowWeaponSpecials && !player.onBridge.Value, focus);
        if (combat.Status != SurvivalStatus.Ready)
            return combat;

        if (maintainBuffs && canEat && TryMaintainSupplies(player, config, needsHealing, nauseated))
            return (SurvivalStatus.Busy, null);

        return (SurvivalStatus.Ready, null);
    }

    internal void TryCancelPickaxeRecovery() => shellSwing?.TryCancelRecovery();

    internal bool HasProjectileSidestep => projectileSidestep.HasValue;

    internal void CancelProjectileSidestep() => projectileSidestep = null;

    private bool TryInterceptProjectile(GameLocation location, Farmer player, IReadOnlyList<string> weaponIds, ProjectileDefense projectiles)
    {
        if (!Game1.IsMasterGame || player.onBridge.Value)
            return false;

        if (weaponIds.Count == 0)
            return FindWeapon(player, static weapon => !weapon.isScythe()) is { } available && TryInterceptWith(available);

        foreach (string id in weaponIds)
        {
            for (int slot = 0; slot < player.Items.Count; slot++)
            {
                if (player.Items[slot] is MeleeWeapon weapon && weapon.maxDamage.Value > 0 && !weapon.isScythe()
                    && ModConfig.ItemMatches(id, weapon.QualifiedItemId) && TryInterceptWith(new Weapon(slot, weapon)))
                    return true;
            }
        }

        return false;

        bool TryInterceptWith(Weapon weapon)
        {
            Rectangle playerBox = player.GetBoundingBox();
            for (int turn = 0; turn < Navigation.Directions.Length; turn++)
            {
                int facing = (player.FacingDirection + turn) % Navigation.Directions.Length;
                Rectangle swipe = weapon.Item.type.Value == MeleeWeapon.dagger ? DaggerFrames[facing] : SwipeFrames[facing][0];
                swipe.Offset(MeleeAnchor(playerBox, facing));
                swipe.Inflate(weapon.Item.addedAreaOfEffect.Value, weapon.Item.addedAreaOfEffect.Value);
                if (!projectiles.CanIntercept(location, swipe))
                    continue;

                if (controls.TryStartAttack(player, weapon.Slot, weapon.Item, facing, special: false))
                {
                    meleeSwing = new MeleeSwing(weapon.Item, CanRepeat: false);
                    return true;
                }
            }

            return false;
        }
    }

    public void TryRecoverOrRepeatMelee(GameLocation location, Farmer player, int healthThreshold, bool cancelRecovery, bool canRepeat = true)
    {
        if ((!cancelRecovery && !canRepeat) || meleeSwing is not { Weapon: var weapon } swing
            || combatTarget is not { } target || combatLocation != location || player.currentLocation != location
            || !player.UsingTool || player.CurrentTool != weapon || weapon.isOnSpecial || weapon.isScythe()
            || player.health <= 0 || IsActionBlocked(player) || Game1.farmEvent is not null
            || Game1.isWarping || Game1.locationRequest is not null || Game1.currentMinigame is not null
            || !Game1.shouldTimePass() || player.swimming.Value || player.bathingClothes.Value
            || player.onBridge.Value || player.IsSitting() || player.isRidingHorse())
            return;

        FarmerSprite sprite = player.FarmerSprite;
        int frame = sprite.currentAnimationIndex;
        if (!sprite.PauseForSingleAnimation || sprite.loopThisAnimation
            || GetMeleeEndFrame(sprite, weapon.type.Value) is not int endFrame
            || frame < 0 || frame > endFrame || sprite.CurrentAnimation is not { } frames
            || frames.Count != endFrame + 1 || frames[endFrame].frameEndBehavior != Farmer.canMoveNow)
            return;

        // The native swipe callback runs on frame entry. Once the target took damage, release the
        // remaining swing and let the next update handle healing, movement or a fresh attack.
        if (cancelRecovery && frame < endFrame && !player.CanMove
            && frames[frame].frameStartBehavior == player.showSwordSwipe && fight.TookDamage(target))
        {
            meleeSwing = null;
            player.completelyStopAnimatingOrDoingAction();
            Farmer.canMoveNow(player);
            return;
        }

        if (!canRepeat || !swing.CanRepeat || frame != endFrame || NeedsHealing(player, healthThreshold)
            || target is not { Health: > 0, IsMonster: true, IsInvisible: false }
            || target.isInvincible() || HasClosedShell(target) || target is Mummy { reviveTimer.Value: > 0 }
            || !location.characters.Contains(target) || !CanReachMonster(location, player.TilePoint, target))
            return;

        // The native repeat keeps the same facing. Let the next normal decision re-aim if needed.
        if (FindSwing(weapon, player.GetBoundingBox(), target, player.FacingDirection) is not { } aim
            || aim.Facing != player.FacingDirection)
            return;

        Point position = player.StandingPixel;
        Point center = target.GetBoundingBox().Center;
        ObserveCombatProgress(position, recoveredHealth: false);
        if (fight.Misses >= MaximumIneffectiveSwings)
            return;

        // FireTool broadcasts the input and calls leftClick synchronously. At this index leftClick
        // starts a new swing. The earlier sword/club window can leave a click queued after a stop.
        if (controls.TryRepeatAttack(player, weapon))
        {
            RecordSwing(position, center, withinHitbox: true);
            meleeSwing = new MeleeSwing(weapon, CanRepeat: false);
        }
    }

    private static int? GetMeleeEndFrame(FarmerSprite sprite, int weaponType) => weaponType switch
    {
        MeleeWeapon.dagger when sprite.currentSingleAnimation is
            FarmerSprite.punchUp or FarmerSprite.punchRight or FarmerSprite.punchDown or FarmerSprite.punchLeft => 2,
        MeleeWeapon.club or MeleeWeapon.defenseSword when sprite.currentSingleAnimation is
            FarmerSprite.swordswipeUp or FarmerSprite.swordswipeRight or FarmerSprite.swordswipeDown or FarmerSprite.swordswipeLeft => 6,
        _ => null
    };

    private static bool NeedsHealing(Farmer player, int healthThreshold) =>
        player.health < Math.Min(healthThreshold, player.maxHealth);

    private static bool IsActionBlocked(Farmer player) => player.isEating || player.canOnlyWalk
        || player.TemporaryItem is not null || Game1.activeClickableMenu is not null || Game1.fadeToBlack
        || Game1.dialogueUp || Game1.eventUp || Game1.freezeControls;

    public void Reset(Farmer player)
    {
        ReleaseFinishedShellSwing();
        controls.ReleaseFinished(player);
        slingshot.Reset();
        pendingRecovery = null;
        healingFoodBuff = null;
        healingDrinkBuff = null;
        healingFailures = 0;
        riskHealingFailed = false;
        combatLocation = null;
        ClearCombatProgress();
    }

    private void RecordHealingFailure()
    {
        healingFailures++;
        nextHealingTick = Game1.ticks + HealingRetryTicks;
    }

    private static (SObject? Item, bool TemporarilyBlocked) FindHealingItem(Farmer player, IReadOnlyList<string> ids)
    {
        bool temporarilyBlocked = false;
        foreach (string id in ids)
        {
            foreach (Item item in player.Items)
            {
                if (item is not SObject { Edibility: >= 0, Stack: > 0 } food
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

    private bool StartRecovery(Farmer player, SObject food, RecoveryKind kind, bool resumeFood = false, bool resumeDrink = false)
    {
        var previousBuffs = (AppliedBuff(player, FoodBuffId), AppliedBuff(player, DrinkBuffId), kind, resumeFood, resumeDrink);
        int before = player.health;
        if (!controls.TryEat(player, food))
            return false;

        healthBeforeHealing = before;
        pendingRecovery = previousBuffs;
        return true;
    }

    private bool TryMaintainSupplies(Farmer player, ModConfig config, bool needsHealing, bool nauseated)
    {
        bool foodBlocked = false;
        bool drinkBlocked = false;
        if (!needsHealing)
        {
            double refreshMilliseconds = config.BuffRefreshSeconds * 1000d;
            var food = FindBuff(player, config.FoodBuffItemIds, drink: false, healingFoodBuff, refreshMilliseconds,
                config.RestoreBuffAfterHealing, nauseated);
            if (food.Item is { } foodItem && controls.TryEat(player, foodItem))
                return true;

            var drink = FindBuff(player, config.DrinkBuffItemIds, drink: true, healingDrinkBuff, refreshMilliseconds,
                config.RestoreBuffAfterHealing, nauseated);
            if (drink.Item is { } drinkItem && controls.TryEat(player, drinkItem))
                return true;

            foodBlocked = food.BlockedByNausea;
            drinkBlocked = drink.BlockedByNausea;
        }

        bool forBuffs = config.ClearNauseaForBuffs && (foodBlocked || drinkBlocked);
        return nauseated && (config.ClearCurableDebuffs || needsHealing && config.ClearNauseaForHealing || forBuffs)
            && FindDebuffRemedy(player, config.DebuffRemedyItemIds) is { } remedy
            && StartRecovery(player, remedy, RecoveryKind.Remedy, resumeFood: forBuffs && foodBlocked, resumeDrink: forBuffs && drinkBlocked);
    }

    private static SObject? FindDebuffRemedy(Farmer player, IReadOnlyList<string> ids)
    {
        bool full = player.hasBuff(Buff.full);
        bool quenched = player.hasBuff(Buff.quenched);
        foreach (string id in ids)
        {
            foreach (Item item in player.Items)
            {
                if (item is SObject { Edibility: >= 0, Stack: > 0 } food && ModConfig.ItemMatches(id, food.QualifiedItemId)
                    && food.HasContextTag(NauseaRemedyTag) && !(IsDrink(food) ? quenched : full))
                    return food;
            }
        }
        return null;
    }

    private static (SObject? Item, bool BlockedByNausea) FindBuff(Farmer player, IReadOnlyList<string> configuredIds, bool drink,
        HealingBuff? healingBuff, double refreshMilliseconds, bool restoreAfterHealing, bool nauseated)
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
        foreach (string id in configuredIds)
        {
            foreach (Item item in player.Items)
            {
                if (item is not SObject { Edibility: >= 0, Stack: > 0 } food || !ModConfig.ItemMatches(id, food.QualifiedItemId)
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

                if (!food.GetFoodOrDrinkBuffs().Any(buff => buff.id == category && IsActive(buff)))
                    continue;

                if (!nauseated || food.HasContextTag(NauseaRemedyTag))
                    return (food, false);
                blocked = true;
            }
        }

        return (null, blocked);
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

    private static Buff? AppliedBuff(Farmer player, string id) => player.buffs.AppliedBuffs.TryGetValue(id, out Buff? buff) ? buff : null;

    private static bool IsActive(Buff? buff) => buff is { millisecondsDuration: > 0 or Buff.ENDLESS };

    private static bool IsDrink(SObject food) => Game1.objectData.TryGetValue(food.ItemId, out var data) && data.IsDrink;

    private void ObserveCombatProgress(Point position, bool recoveredHealth)
    {
        if (combatTarget is not { } target)
            return;

        if (fight.TookDamage(target))
        {
            fight.RetriedAfterHealing = false;
            fight.RetriedAfterHitboxChange = false;
            fight.Misses = 0;
            obstructedTicks = 0;
        }
        else if (fight.Misses > 0 && fight.MovedAway(position))
        {
            fight.Misses = 0;
            obstructedTicks = 0;
        }
        else if (swingPending)
        {
            fight.Misses++;
        }

        fight.Health = target.Health;
        fight.Shell = ShellHealth(target);
        swingPending = false;
        meleeSwing = null;

        // A successful heal buys one more attempt at a stalled fight. Re-arm it when the monster takes damage.
        if (recoveredHealth && !fight.RetriedAfterHealing && (fight.Misses > 0 || obstructedTicks > 0))
        {
            fight.RetriedAfterHealing = true;
            fight.Misses = 0;
            obstructedTicks = 0;
        }
    }

    private (SurvivalStatus Status, string? ReasonKey) TryDefend(GameLocation location, Farmer player, Point? nextRouteTile,
        ModConfig config, bool allowWeaponSpecials, Monster? focus)
    {
        var (foundThreat, weapon) = FindThreat(location, player, nextRouteTile, allowWeaponSpecials,
            config.PrioritizeSpecialSlimes, focus);
        if (foundThreat is { Target: RockCrab crab } blocked && HasClosedShell(crab) && !crab.isStickBug.Value
            && !crab.isInvincible() && player.Stamina > 2 && CanReachMonster(location, player.TilePoint, crab))
        {
            TrackTarget(crab, player.StandingPixel);
            if (fight.Misses < MaximumIneffectiveSwings && ToolSwing.Start(controls, location, player, crab) is { } swing)
            {
                shellSwing = swing;
                fight.LastSwing = new SwingPosition(player.StandingPixel, blocked.Center, WithinHitbox: true);
                swingPending = true;
                obstructedTicks = 0;
                return (SurvivalStatus.Busy, null);
            }
        }

        bool slingshotReady = slingshot.IsReady(location);
        if (config.WeaponIds.Length > 0 && TryPreferredWeapon(location, player, nextRouteTile, config,
            allowWeaponSpecials, slingshotReady, focus))
            return (SurvivalStatus.Busy, null);

        if (config.WeaponIds.Length == 0 && slingshotReady && player.CurrentTool is Slingshot held
            && SlingshotCombat.IsLoaded(held)
            && slingshot.TryShoot(location, player, held, player.CurrentToolIndex, config.PrioritizeSpecialSlimes, focus))
            return (SurvivalStatus.Busy, null);

        if (foundThreat is not { } threat)
        {
            obstructedTicks = 0;
            return (SurvivalStatus.Ready, null);
        }

        TrackTarget(threat.Target, player.StandingPixel);
        bool invincible = threat.Target.isInvincible();
        // A blocked fight gets one new window when a real hit becomes possible from the new position.
        if (!invincible)
            RetryChangedHitbox(threat);

        bool waitingForVulnerability = false;
        if (weapon is { } selected && threat.Facing is int facing && fight.Misses < MaximumIneffectiveSwings)
        {
            if (!invincible && ((allowWeaponSpecials && SpecialCooldown(selected.Item) is <= 0
                && TrySpecial(location, player, selected, threat))
                || ((threat.WithinHitbox || threat.Kind != ThreatKind.Approach)
                    && TrySwing(player, selected, facing, threat, special: false))))
                return (SurvivalStatus.Busy, null);

            waitingForVulnerability = threat.Target.invincibleCountdown > 0;
        }

        if (threat.Kind == ThreatKind.Approach)
        {
            obstructedTicks = 0;
            return (SurvivalStatus.Ready, null);
        }

        Point position = player.StandingPixel;
        if (obstructedTicks == 0 || ManhattanDistance(position, obstructionStart) >= ObstructionProgressPixels)
        {
            obstructionStart = position;
            obstructedTicks = 0;
        }

        if (++obstructedTicks >= ObstructionGraceTicks)
        {
            if (threat.Kind == ThreatKind.RouteObstruction)
            {
                obstructedTicks = 0;
                return (SurvivalStatus.RouteBlocked, "status.monster-blocked");
            }

            return (SurvivalStatus.Halt, "status.monster-blocked");
        }

        return (waitingForVulnerability ? SurvivalStatus.Busy : SurvivalStatus.Ready, null);
    }

    private bool TryPreferredWeapon(GameLocation location, Farmer player, Point? nextRouteTile, ModConfig config,
        bool allowWeaponSpecials, bool slingshotReady, Monster? focus)
    {
        string[] weaponIds = config.WeaponIds;
        for (int priority = 0; priority < weaponIds.Length; priority++)
        {
            string id = weaponIds[priority];
            if (slingshotReady && player.CurrentTool is Slingshot held
                && ModConfig.ItemMatches(id, held.QualifiedItemId) && SlingshotCombat.IsLoaded(held))
            {
                if (slingshot.TryShoot(location, player, held, player.CurrentToolIndex, config.PrioritizeSpecialSlimes, focus))
                    return true;

                slingshotReady = false;
            }

            for (int slot = 0; slot < player.Items.Count; slot++)
            {
                if (player.Items[slot] is not Tool tool || !ModConfig.ItemMatches(id, tool.QualifiedItemId))
                    continue;

                if (tool is Slingshot ranged && slingshotReady && SlingshotCombat.IsLoaded(ranged))
                {
                    if (slingshot.TryShoot(location, player, ranged, slot, config.PrioritizeSpecialSlimes, focus))
                        return true;

                    // Supported slingshots share the same shot geometry and flight limits.
                    slingshotReady = false;
                }

                if (tool is not MeleeWeapon melee || melee.maxDamage.Value <= 0)
                    continue;

                var weapon = new Weapon(slot, melee);
                var (target, _) = FindThreat(location, player, nextRouteTile, allowWeaponSpecials,
                    config.PrioritizeSpecialSlimes, focus, weapon);
                if (target is not { Facing: int facing } threat)
                    continue;

                TrackTarget(threat.Target, player.StandingPixel);
                RetryChangedHitbox(threat);
                if (allowWeaponSpecials && SpecialCooldown(melee) is int cooldown
                    && (cooldown <= 0 ? TrySpecial(location, player, weapon, threat)
                        : config.SwitchWeaponsForSpecials && TryBackupSpecial(location, player, weaponIds, priority + 1, weapon, threat)))
                    return true;

                if (threat.WithinHitbox && TrySwing(player, weapon, facing, threat, special: false))
                    return true;
            }
        }

        return false;
    }

    private bool TryBackupSpecial(GameLocation location, Farmer player, IReadOnlyList<string> ids, int firstBackup,
        Weapon primary, Threat threat)
    {
        bool needsBugKiller = RequiresBugKiller(threat.Target);
        bool needsCrusader = threat.Target is Mummy && primary.Item.hasEnchantmentOfType<CrusaderEnchantment>();
        Rectangle playerBox = player.GetBoundingBox();
        Rectangle targetBox = threat.Target.GetBoundingBox();
        bool canGuard = MeleeWeapon.defenseCooldown <= 0 && player.CanBeDamaged();

        for (int priority = firstBackup; priority < ids.Count; priority++)
        {
            for (int slot = 0; slot < player.Items.Count; slot++)
            {
                if (player.Items[slot] is not MeleeWeapon melee || melee.maxDamage.Value <= 0
                    || !ModConfig.ItemMatches(ids[priority], melee.QualifiedItemId) || SpecialCooldown(melee) is not <= 0
                    || (needsBugKiller && !melee.hasEnchantmentOfType<BugKillerEnchantment>())
                    || (needsCrusader && !melee.hasEnchantmentOfType<CrusaderEnchantment>())
                    || !WithinMeleeReach(melee, playerBox, threat.Target))
                    continue;

                Threat backup = AimMelee(player, playerBox, threat.Target, targetBox, threat.Kind, melee, canGuard);
                if (TrySpecial(location, player, new Weapon(slot, melee), backup))
                    return true;
            }
        }

        return false;
    }

    private bool TrySpecial(GameLocation location, Farmer player, Weapon weapon, Threat threat) =>
        threat.Facing is int facing && (threat.Guard || WantsOffensiveSpecial(location, player, weapon.Item, threat))
        && TrySwing(player, weapon, facing, threat, special: true);

    private bool TrySwing(Farmer player, Weapon weapon, int facing, Threat threat, bool special)
    {
        if (!controls.TryStartAttack(player, weapon.Slot, weapon.Item, facing, special))
            return false;

        RecordSwing(player.StandingPixel, threat.Center, threat.WithinHitbox);
        meleeSwing = special ? null : new MeleeSwing(weapon.Item, CanRepeat: true);
        return true;
    }

    private void RecordSwing(Point position, Point center, bool withinHitbox)
    {
        fight.LastSwing = new SwingPosition(position, center, withinHitbox);
        swingPending = true;
        obstructedTicks = 0;
    }

    private FightProgress PreviousFight(Monster target) =>
        target == combatTarget ? fight : inactiveFights.GetValueOrDefault(target);

    private bool CanTryAttack(Threat threat, Point position)
    {
        var previous = PreviousFight(threat.Target);
        return previous.Misses < MaximumIneffectiveSwings || previous.TookDamage(threat.Target)
            || previous.MovedAway(position) || previous.CanRetryChangedHitbox(threat);
    }

    private void RetryChangedHitbox(Threat threat)
    {
        if (fight.Misses < MaximumIneffectiveSwings || !fight.CanRetryChangedHitbox(threat))
            return;

        fight.RetriedAfterHitboxChange = true;
        fight.Misses = 0;
        obstructedTicks = 0;
    }

    private static int ManhattanDistance(Point first, Point second) => Math.Abs(first.X - second.X) + Math.Abs(first.Y - second.Y);

    private void TrackTarget(Monster target, Point position)
    {
        if (target == combatTarget)
            return;

        if (combatTarget is { Health: > 0 } previous && fight.HasHistory)
            inactiveFights[previous] = fight;

        combatTarget = target;
        obstructedTicks = 0;
        swingPending = false;
        meleeSwing = null;
        if (inactiveFights.Remove(target, out fight))
            ObserveCombatProgress(position, recoveredHealth: false);
        else
            fight = new FightProgress(target);
    }

    private void ClearCombatProgress()
    {
        combatTarget = null;
        fight = default;
        inactiveFights.Clear();
        swingPending = false;
        meleeSwing = null;
        projectileSidestep = null;
        obstructedTicks = 0;
    }

    internal static int ShellHealth(Monster? monster) => monster is RockCrab { shellGone.Value: false } crab
        ? crab.shellHealth.Value : 0;

    private void ReleaseFinishedShellSwing()
    {
        if (shellSwing is { } swing && swing.ReleaseIfComplete())
            shellSwing = null;
    }

    private (Threat? Target, Weapon? Weapon) FindThreat(GameLocation location, Farmer player, Point? nextRouteTile,
        bool allowWeaponSpecials, bool prioritizeSpecialSlimes, Monster? focus, Weapon? preferred = null)
    {
        Rectangle playerBox = player.GetBoundingBox();
        Point playerTile = player.TilePoint;
        bool canGuard = allowWeaponSpecials && MeleeWeapon.defenseCooldown <= 0 && player.CanBeDamaged();
        Rectangle? routeStep = null;
        if (!player.temporarilyInvincible && player.TemporaryPassableTiles.IsEmpty()
            && nextRouteTile is Point next && ManhattanDistance(next, playerTile) == 1)
        {
            Rectangle box = playerBox;
            box.Offset(Navigation.TileCenter(next) - player.StandingPixel);
            routeStep = Rectangle.Union(playerBox, box);
        }

        Weapon? standardWeapon = null;
        Weapon? bugKillerWeapon = null;
        Weapon? crusaderWeapon = null;
        bool checkedStandardWeapon = false;
        bool checkedBugKillerWeapon = false;
        bool checkedCrusaderWeapon = false;
        Threat? closest = null;
        Weapon? closestWeapon = null;
        float closestDistance = float.PositiveInfinity;
        int closestPriority = 0;
        int pursuitPriority = prioritizeSpecialSlimes && focus is not null ? FloorCombat.SpecialSlimePriority(focus) : 0;
        foreach (NPC npc in location.characters)
        {
            if (npc is not Monster { Health: > 0, IsMonster: true, IsInvisible: false } monster
                || (monster is Mummy mummy && mummy.reviveTimer.Value > 0) || !FloorCombat.CanDamageNow(monster))
                continue;

            Rectangle monsterBox = monster.GetBoundingBox();
            bool dangerous = monster.DamageToFarmer > 0;
            bool contact = dangerous && monster.OverlapsFarmerForDamage(player);
            bool blocksRoute = routeStep is Rectangle step && step.Intersects(monsterBox) && !playerBox.Intersects(monsterBox)
                && !monster.isGlider.Value && !monster.farmerPassesThrough;
            int priority = monster == focus ? int.MaxValue : prioritizeSpecialSlimes ? FloorCombat.SpecialSlimePriority(monster) : 0;
            if (!contact && !blocksRoute && (priority < pursuitPriority || !dangerous && priority == 0))
                continue;

            bool needsBugKiller = RequiresBugKiller(monster);
            if (monster is Mummy && !checkedCrusaderWeapon
                && (preferred is null || !preferred.Value.Item.hasEnchantmentOfType<CrusaderEnchantment>()))
            {
                crusaderWeapon = FindWeapon(player, static item => item.hasEnchantmentOfType<CrusaderEnchantment>());
                checkedCrusaderWeapon = true;
            }

            Weapon? weapon;
            if (preferred is { } configured)
            {
                if ((needsBugKiller && !configured.Item.hasEnchantmentOfType<BugKillerEnchantment>())
                    || (monster is Mummy && crusaderWeapon is not null
                        && !configured.Item.hasEnchantmentOfType<CrusaderEnchantment>()))
                    continue;

                weapon = configured;
            }
            else if (needsBugKiller)
            {
                if (!checkedBugKillerWeapon)
                {
                    bugKillerWeapon = FindWeapon(player, static item => item.hasEnchantmentOfType<BugKillerEnchantment>());
                    checkedBugKillerWeapon = true;
                }

                if (bugKillerWeapon is null)
                    continue;

                weapon = bugKillerWeapon;
            }
            else
            {
                weapon = monster is Mummy ? crusaderWeapon : null;
                if (weapon is null && !checkedStandardWeapon)
                {
                    standardWeapon = FindWeapon(player);
                    checkedStandardWeapon = true;
                }

                weapon ??= standardWeapon;
            }

            ThreatKind kind = contact ? ThreatKind.Contact : blocksRoute ? ThreatKind.RouteObstruction : ThreatKind.Approach;
            if ((preferred is not null || kind == ThreatKind.Approach) && (weapon is not { } armed || monster.isInvincible()
                || !WithinMeleeReach(armed.Item, playerBox, monster)))
                continue;

            Threat threat = !HasClosedShell(monster) && weapon is { } selected && CanReachMonster(location, playerTile, monster)
                ? AimMelee(player, playerBox, monster, monsterBox, kind, selected.Item, canGuard)
                : new Threat(monster, kind, null, null, false, monsterBox.Center);

            if (preferred is not null && ((!threat.WithinHitbox && !threat.Guard) || !CanTryAttack(threat, player.StandingPixel)))
                continue;

            if (kind == ThreatKind.Approach && threat.Facing is null)
                continue;

            float distance = Vector2.DistanceSquared(Utility.PointToVector2(playerBox.Center), Utility.PointToVector2(monsterBox.Center));
            if (monster == focus)
                distance = -1;
            // Keep a real obstruction in view, but let targets we can attack take priority.
            if (closest is not { } best || (threat.Facing.HasValue != best.Facing.HasValue
                ? threat.Facing.HasValue
                : kind < best.Kind || (kind == best.Kind && (priority > closestPriority
                    || priority == closestPriority && distance < closestDistance))))
            {
                closest = threat;
                closestWeapon = weapon;
                closestDistance = distance;
                closestPriority = priority;
            }
        }

        return (closest, closestWeapon);
    }

    private Threat AimMelee(Farmer player, Rectangle playerBox, Monster monster, Rectangle monsterBox,
        ThreatKind kind, MeleeWeapon weapon, bool canGuard)
    {
        int toward = player.getGeneralDirectionTowards(monsterBox.Center.ToVector2(), useTileCalculations: false);
        var swing = FindSwing(weapon, playerBox, monster, toward);
        // A guard without damage must give normal attacks or movement a chance to make progress.
        bool guard = canGuard && weapon.type.Value == MeleeWeapon.defenseSword && SpecialCooldown(weapon) is not null
            && monster.DamageToFarmer > 0 && !monster.isInvincible() && swing?.Frame != 0
            && (kind == ThreatKind.Contact || PredictsContact(playerBox, monster, monsterBox))
            && CanTryGuard(monster, player.StandingPixel);
        int? facing = guard ? toward : swing?.Facing ?? (kind != ThreatKind.Approach ? toward : null);
        return new Threat(monster, kind, facing, swing?.Frame, guard, monsterBox.Center);
    }

    private bool CanTryGuard(Monster target, Point position)
    {
        var previous = PreviousFight(target);
        return previous.Misses == 0 || previous.TookDamage(target) || previous.MovedAway(position);
    }

    private static bool WithinMeleeReach(MeleeWeapon weapon, Rectangle wielder, Monster monster)
    {
        int margin = BaseMeleeReach + Math.Max(0, weapon.addedAreaOfEffect.Value);
        wielder.Inflate(margin, margin);
        return monster.TakesDamageFromHitbox(wielder);
    }

    internal static bool CanSwingFrom(MeleeWeapon weapon, Rectangle wielder, Monster monster) =>
        WithinMeleeReach(weapon, wielder, monster) && FindSwing(weapon, wielder, monster, toward: 0).HasValue;

    private static (int Facing, int Frame)? FindSwing(MeleeWeapon weapon, Rectangle playerBox, Monster monster, int toward)
    {
        int addedArea = weapon.addedAreaOfEffect.Value;
        bool dagger = weapon.type.Value == 1;
        int? bestFacing = null;
        int firstHitFrame = SwipeFrames[0].Length;
        foreach (int turn in (ReadOnlySpan<int>)[0, 1, 3, 2])
        {
            int facing = (toward + turn) % 4;
            Point anchor = MeleeAnchor(playerBox, facing);
            if (dagger)
            {
                if (Intersects(monster, DaggerFrames[facing], anchor, addedArea))
                    return (facing, 0);
                continue;
            }

            Rectangle[] frames = SwipeFrames[facing];
            for (int frame = 0; frame < firstHitFrame; frame++)
            {
                if (!Intersects(monster, frames[frame], anchor, addedArea))
                    continue;

                if (frame == 0)
                    return (facing, 0);
                bestFacing = facing;
                firstHitFrame = frame;
                break;
            }
        }

        return bestFacing is int direction ? (direction, firstHitFrame) : null;
    }

    private static Point MeleeAnchor(Rectangle box, int facing) => facing switch
    {
        0 => new Point(box.Center.X, box.Top),
        1 => new Point(box.Right, box.Center.Y),
        2 => new Point(box.Center.X, box.Bottom),
        _ => new Point(box.Left, box.Center.Y)
    };

    private static bool Intersects(Monster monster, Rectangle frame, Point anchor, int addedArea)
    {
        frame.Offset(anchor);
        frame.Inflate(addedArea, addedArea);
        return monster.TakesDamageFromHitbox(frame);
    }

    private static bool PredictsContact(Rectangle playerBox, Monster monster, Rectangle monsterBox)
    {
        // Native monster velocity is in pixels per update, with positive Y pointing up.
        Vector2 velocity = new(monster.xVelocity, -monster.yVelocity);
        if (velocity == Vector2.Zero && !monster.isGlider.Value && monster.isMoving())
            velocity = Navigation.Directions[monster.FacingDirection].ToVector2() * (monster.speed + monster.addedSpeed);
        if (velocity == Vector2.Zero)
            return false;

        for (int update = 1; update <= GuardLookaheadUpdates; update++)
        {
            Rectangle projected = monsterBox;
            projected.Offset((int)(velocity.X * update), (int)(velocity.Y * update));
            if (projected.Intersects(playerBox))
                return true;
        }

        return false;
    }

    private static bool WantsOffensiveSpecial(GameLocation location, Farmer player, MeleeWeapon weapon, Threat threat)
    {
        if (!threat.WithinHitbox)
            return false;

        if (weapon.type.Value == MeleeWeapon.dagger)
        {
            int damage = (int)(weapon.maxDamage.Value * (1f + player.buffs.AttackMultiplier)) + player.Attack * 3;
            if (player.professions.Contains(Farmer.fighter))
                damage = (int)Math.Ceiling(damage * 1.1f);
            if (player.professions.Contains(Farmer.brute))
                damage = (int)Math.Ceiling(damage * 1.15f);
            return threat.Target.Health > damage;
        }

        if (weapon.type.Value != MeleeWeapon.club)
            return false;

        Rectangle area = new((int)player.Position.X - ClubSlamRadius, player.GetBoundingBox().Y - ClubSlamRadius,
            2 * ClubSlamRadius, 2 * ClubSlamRadius);
        area.Inflate(-ClubWindupMargin, -ClubWindupMargin);
        if (!threat.Target.TakesDamageFromHitbox(area))
            return false;

        bool bugKiller = weapon.hasEnchantmentOfType<BugKillerEnchantment>();
        return location.characters.Any(npc => npc is Monster { Health: > 0, IsMonster: true, IsInvisible: false, DamageToFarmer: > 0 } other
            && other != threat.Target && (other is not Mummy mummy || mummy.reviveTimer.Value <= 0)
            && !other.isInvincible() && !HasClosedShell(other) && (!RequiresBugKiller(other) || bugKiller)
            && other.TakesDamageFromHitbox(area) && CanReachMonster(location, player.TilePoint, other, allowDistantTarget: true));
    }

    internal static bool HasClosedShell(Monster monster) =>
        monster is RockCrab crab && !crab.shellGone.Value && crab.Sprite.currentFrame % 4 == 0;

    internal static bool CanReachMonster(GameLocation location, Point playerTile, Monster monster, bool allowDistantTarget = false)
    {
        if (monster.isGlider.Value || monster.ignoreDamageLOS.Value)
            return true;

        Point target = monster.TilePoint;
        int distance = ManhattanDistance(playerTile, target);
        if (distance <= 1)
            return true;

        return (allowDistantTarget || distance <= 2)
            && (HasMeleeLine(location, playerTile, target, horizontalFirst: true)
                || HasMeleeLine(location, playerTile, target, horizontalFirst: false));
    }

    private static bool HasMeleeLine(GameLocation location, Point tile, Point target, bool horizontalFirst)
    {
        // Vanilla tries both stair-step lines, changing which axis wins a tie.
        while (tile != target)
        {
            Point remaining = target - tile;
            int horizontal = Math.Abs(remaining.X);
            int vertical = Math.Abs(remaining.Y);
            if (horizontal > vertical || (horizontal == vertical && horizontalFirst))
                tile.X += Math.Sign(remaining.X);
            else
                tile.Y += Math.Sign(remaining.Y);
            if (BlocksMelee(location, tile))
                return false;
        }

        return true;
    }

    private static bool BlocksMelee(GameLocation location, Point tile) => location.BlocksDamageLOS(tile.X, tile.Y)
        || (location.Objects.TryGetValue(Utility.PointToVector2(tile), out SObject obj) && !obj.isPassable());

    private static bool RequiresBugKiller(Monster monster) => monster is Bug bug && bug.isArmoredBug.Value;

    internal static bool HasBugKiller(Farmer player) => player.Items.Any(item =>
        item is MeleeWeapon weapon && weapon.maxDamage.Value > 0 && weapon.hasEnchantmentOfType<BugKillerEnchantment>());

    private static int? SpecialCooldown(MeleeWeapon weapon) => weapon.type.Value switch
    {
        MeleeWeapon.defenseSword when !weapon.isScythe() && !weapon.Name.Contains("Scythe") => MeleeWeapon.defenseCooldown,
        MeleeWeapon.dagger => MeleeWeapon.daggerCooldown,
        MeleeWeapon.club => MeleeWeapon.clubCooldown,
        _ => null
    };

    private static Weapon? FindWeapon(Farmer player, Func<MeleeWeapon, bool>? eligible = null)
    {
        Weapon? held = null;
        Weapon? strongest = null;
        Weapon? scythe = null;
        for (int slot = 0; slot < player.Items.Count; slot++)
        {
            if (player.Items[slot] is not MeleeWeapon weapon || weapon.maxDamage.Value <= 0)
                continue;
            if (eligible is not null && !eligible(weapon))
                continue;

            var candidate = new Weapon(slot, weapon);
            if (weapon.isScythe())
            {
                if (scythe is not { } bestScythe || DamageScore(weapon) > DamageScore(bestScythe.Item))
                    scythe = candidate;
                continue;
            }

            if (slot == player.CurrentToolIndex)
                held = candidate;
            if (strongest is not { } best || DamageScore(weapon) > DamageScore(best.Item))
                strongest = candidate;
        }

        return held ?? strongest ?? scythe;
    }

    private static long DamageScore(MeleeWeapon weapon) => (long)weapon.minDamage.Value + weapon.maxDamage.Value;

}
