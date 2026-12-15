using StardewModdingAPI;
using StardewValley;
using StardewObject = StardewValley.Object;

namespace AutoStaircase;

internal static partial class InventoryCleanup
{
    private const string StaircaseId = "(BC)71";
    private readonly record struct Replacement(int Slot, Item Item, double Cost);

    internal static double? ReplacementCost(in SnapshotInput input, string qualifiedItemId, double value)
    {
        if (input.Farmer.couldInventoryAcceptThisItem(qualifiedItemId, 1, 0))
            return 0;

        return Select(input.Farmer, input.Config, input.Policy, input.Valuation, input.Holdings,
            ItemRegistry.Create(qualifiedItemId), value, required: false, Array.Empty<string>(),
            input.ValuePerSecond, alreadyOpen: false, out _)?.Cost;
    }

    internal static double? BaseSlotReplacementCost(in SnapshotInput input, string qualifiedItemId)
    {
        if (input.Farmer.couldInventoryAcceptThisItem(qualifiedItemId, 1, 0))
            return 0;

        return Select(input.Farmer, input.Config, input.Policy, input.Valuation, input.Holdings,
            ItemRegistry.Create(qualifiedItemId), double.PositiveInfinity, required: false, Array.Empty<string>(),
            input.ValuePerSecond, alreadyOpen: false, out _)?.Cost;
    }

    internal static double? ReplacementCost(in SnapshotInput input, LootDrop drop,
        IReadOnlyCollection<string> protectedIds, out double menuCost)
    {
        menuCost = 0;
        if (drop.CanAccept)
            return 0;

        if (drop.Recovery)
        {
            menuCost = input.ValuePerSecond * MenuBatch.Cost(3, false, !Context.IsMultiplayer, input.Config.TimePreference);
            return CanRecover(input.Farmer, input.Config, input.Policy, drop.Debris, input.ValuePerSecond,
                out _, out _) ? menuCost : null;
        }
        return Select(input.Farmer, input.Config, input.Policy, input.Valuation, input.Holdings,
            drop.ItemInfo.Materialize(), drop.Value, drop.Required, protectedIds, input.ValuePerSecond,
            alreadyOpen: false, out menuCost)?.Cost;
    }

    internal static bool CanFreeSlotForChest(Farmer farmer, ModConfig config, MiningItemPolicy policy,
        MiningValue valuation, InventoryHoldings? holdings) =>
        SelectForChest(farmer, config, policy, valuation, holdings, alreadyOpen: false) is not null;

    internal static bool TryFreeSlotForChest(AtomicExecutionContext ctx, Func<bool> chestStillUnopened)
    {
        if (SelectForChest(ctx.Farmer, ctx.Config, ctx.Policy, ctx.Valuation, ctx.Holdings,
            ctx.AutomaticInventory.HasWork) is not { } chosen)
            return false;

        return RequestAnyFreeSlot(ctx, chosen, chestStillUnopened);
    }

    internal static bool TryFreeSlot(AtomicExecutionContext ctx, Item incoming, Func<bool> stillAvailable, bool required = true)
    {
        var replacement = Select(ctx.Farmer, ctx.Config, ctx.Policy, ctx.Valuation, ctx.Holdings, incoming,
            ctx.Valuation.Get(incoming) * incoming.Stack, required, Array.Empty<string>(), ctx.ValuePerSecond,
            ctx.AutomaticInventory.HasWork, out _);
        return replacement is { } chosen && Request(ctx, chosen, incoming, Array.Empty<string>(), received => received is null && stillAvailable());
    }

    internal static bool CanFreeSlot(AtomicExecutionContext ctx, Debris drop, DropItemInfo info,
        IReadOnlyCollection<string> protectedIds, bool required) =>
        SelectDrop(ctx, drop, info, protectedIds, required) is not null;

    private static Replacement? SelectDrop(AtomicExecutionContext ctx, Debris drop, DropItemInfo info,
        IReadOnlyCollection<string> protectedIds, bool required) =>
        Select(ctx.Farmer, ctx.Config, ctx.Policy, ctx.Valuation, ctx.Holdings, info.Materialize(),
            Loot.StackValue(ctx.Policy, ctx.Valuation, drop, info), required, protectedIds, ctx.ValuePerSecond,
            ctx.AutomaticInventory.HasWork, out _);

    internal static bool TryFreeSlot(AtomicExecutionContext ctx, Debris drop, DropItemInfo info,
        IReadOnlyCollection<string> protectedIds, bool required)
    {
        if (SelectDrop(ctx, drop, info, protectedIds, required) is not { } replacement)
            return false;

        int quantity = drop.item?.Stack ?? drop.Chunks.Count;
        int before = CountIncoming();
        return Request(ctx, replacement, info.Materialize(), protectedIds, received =>
        {
            bool present = ctx.Mine.debris.Contains(drop);
            if (received is null)
                return present && !PullTracker.IsPulledByOtherPlayer(ctx.Farmer, drop)
                    && ctx.Loot.TryGetDropInfo(drop, out var current) && current == info
                    && (drop.item?.Stack ?? drop.Chunks.Count) == quantity;

            // The native magnet can fill the temporary vacancy between take and trash.
            // A physical item retains its identity, even if part of the stack merged elsewhere.
            if (received.QualifiedItemId != info.QualifiedItemId || received.Quality != info.Quality)
                return false;
            if (info.PhysicalItem is not null)
                return !present && ReferenceEquals(received, info.PhysicalItem) && CountIncoming() - before == quantity;

            int uncollected = present ? drop.Chunks.Count : 0;
            return SlotValue.MatchesChunkPickup(quantity, uncollected, CountIncoming() - before, received.Stack);
        });

        int CountIncoming()
        {
            int total = 0;
            foreach (Item? item in ctx.Farmer.Items)
                if (item?.QualifiedItemId == info.QualifiedItemId && item.Quality == info.Quality)
                    total += item.Stack;
            return total;
        }
    }

    private static bool RequestAnyFreeSlot(AtomicExecutionContext ctx, Replacement chosen, Func<bool> stillAvailable)
    {
        Farmer farmer = ctx.Farmer;
        GameLocation location = ctx.Mine;
        Item item = chosen.Item;
        int stack = item.Stack;
        int quality = item.Quality;
        double remainingSec = RemainingSeconds(farmer, ctx.Config);

        return ctx.AutomaticInventory.RequestDiscard(farmer, item, () =>
        {
            if (farmer.currentLocation != location || farmer.Items.Count < farmer.MaxItems
                || item.Stack != stack || item.Quality != quality || !stillAvailable()
                || !TryClassifyDiscard(farmer, ctx.Config, ctx.Config.ItemPolicy(location), ctx.Holdings,
                    item, chosen.Slot, Array.Empty<string>(), remainingSec, out _, out _))
                return false;

            for (int i = 0; i < farmer.MaxItems; i++)
            {
                Item? existing = farmer.Items[i];
                if (i == chosen.Slot)
                {
                    if (!ReferenceEquals(farmer.CursorSlotItem, item) && !ReferenceEquals(existing, item))
                        return false;
                }
                else if (existing is null)
                {
                    return false;
                }
            }
            return true;
        });
    }

    private static bool Request(AtomicExecutionContext ctx, Replacement chosen, Item incoming,
        IReadOnlyCollection<string> protectedIds, Func<Item?, bool> confirmIncoming)
    {
        Farmer farmer = ctx.Farmer;
        GameLocation location = ctx.Mine;
        Item item = chosen.Item;
        int stack = item.Stack;
        int quality = item.Quality;
        string[] excluded = protectedIds.ToArray();
        double remainingSec = RemainingSeconds(farmer, ctx.Config);

        return ctx.AutomaticInventory.RequestDiscard(farmer, item, () =>
        {
            if (farmer.currentLocation != location || farmer.Items.Count < farmer.MaxItems || item.Stack != stack || item.Quality != quality
                || !TryClassifyDiscard(farmer, ctx.Config, ctx.Config.ItemPolicy(location), ctx.Holdings,
                    item, chosen.Slot, excluded, remainingSec, out _, out _))
                return false;

            // Recheck capacity before both clicks. Only the slot vacated by our own cursor may be empty.
            Item? received = null;
            int remaining = incoming.Stack;
            for (int i = 0; i < farmer.MaxItems; i++)
            {
                Item? existing = farmer.Items[i];
                if (i == chosen.Slot)
                {
                    if (ReferenceEquals(farmer.CursorSlotItem, item))
                        received = existing;
                    else if (!ReferenceEquals(existing, item))
                        return false;
                }
                else if (existing is null)
                    return false;
                else if (existing.canStackWith(incoming))
                    remaining -= existing.maximumStackSize() - existing.Stack;
            }
            return (received is not null || remaining > 0) && confirmIncoming(received);
        });
    }

    private static Replacement? SelectForChest(Farmer farmer, ModConfig config, MiningItemPolicy policy,
        MiningValue valuation, InventoryHoldings? holdings, bool alreadyOpen)
    {
        if (farmer.Items.Count < farmer.MaxItems || farmer.freeSpotsInInventory() > 0)
            return null;

        double remainingSec = RemainingSeconds(farmer, config);
        SlotValue slots = new(incomingQuantity: 1);
        for (int i = farmer.MaxItems - 1; i >= 0; i--)
        {
            Item? existing = farmer.Items[i];
            if (existing is null)
                return null;

            if (!TryClassifyDiscard(farmer, config, policy, holdings, existing, i, Array.Empty<string>(),
                remainingSec, out int tier, out double retentionMult))
                continue;

            double unit = UnitValueForDiscard(farmer, config, valuation, existing);
            int refund = Utility.getTrashReclamationPrice(existing, farmer);
            slots.AddDiscard(i, existing.Stack, unit, refund, tier, retentionMult);
        }

        if (!slots.NeedsReplacement)
            return null;

        double menuCost = MenuBatch.Cost(2, alreadyOpen, !Context.IsMultiplayer, config.TimePreference);
        if (slots.Choose(incomingValue: 0, priority: true, menuCost, remainingSec, valuePerSecond: 0,
            futureTypes: 0, futureValue: 0) is not { } choice)
            return null;
        return new Replacement(choice.Slot, farmer.Items[choice.Slot], choice.Cost);
    }

    private static Replacement? Select(Farmer farmer, ModConfig config, MiningItemPolicy policy,
        MiningValue valuation, InventoryHoldings? holdings, Item incoming, double value, bool required,
        IReadOnlyCollection<string> protectedIds, double rate, bool alreadyOpen, out double menuCost)
    {
        menuCost = 0;
        string id = incoming.QualifiedItemId;
        if (farmer.Items.Count < farmer.MaxItems || (!required && !policy.ShouldMakeRoom(id))
            || farmer.couldInventoryAcceptThisItem(incoming))
            return null;

        double remainingSec = RemainingSeconds(farmer, config);
        SlotValue slots = new(incoming.Stack);
        for (int i = farmer.MaxItems - 1; i >= 0; i--)
        {
            Item? existing = farmer.Items[i];
            if (existing is null)
                return null;
            if (existing.canStackWith(incoming))
                slots.AddSpace(existing.maximumStackSize() - existing.Stack);

            if (existing.QualifiedItemId == id)
                continue;

            if (!TryClassifyDiscard(farmer, config, policy, holdings, existing, i, protectedIds,
                remainingSec, out int tier, out double retentionMult))
                continue;

            double unit = UnitValueForDiscard(farmer, config, valuation, existing);
            int refund = Utility.getTrashReclamationPrice(existing, farmer);
            slots.AddDiscard(i, existing.Stack, unit, refund, tier, retentionMult);
        }

        if (!slots.NeedsReplacement)
            return null;

        bool priority = required || policy.IsHarvestTarget(id) || policy.IsPriority(id);
        menuCost = rate * MenuBatch.Cost(2, alreadyOpen, !Context.IsMultiplayer, config.TimePreference);
        int futureTypes = 0;
        double futureValue = 0;
        if (!priority && rate > 0)
        {
            foreach (string target in policy.Targets)
                CountDemand(target, valuation.HarvestScore(target));
            foreach (string other in policy.Priorities)
                if (!policy.IsHarvestTarget(other))
                    CountDemand(other, valuation.Get(other));
            if (!policy.HasTargets)
                foreach (string ordinary in config.ItemValues.Keys)
                    if (policy.HandlingFor(ordinary) is null)
                        CountDemand(ordinary, valuation.Get(ordinary));
        }

        if (slots.Choose(value, priority, menuCost, remainingSec, rate, futureTypes, futureValue) is not { } choice)
            return null;
        return new Replacement(choice.Slot, farmer.Items[choice.Slot], choice.Cost);

        void CountDemand(string future, double price)
        {
            if (price <= 0 || future == id || farmer.couldInventoryAcceptThisItem(future, 1, 0))
                return;
            futureTypes++;
            futureValue += price;
        }
    }

    private static double UnitValueForDiscard(Farmer farmer, ModConfig config, MiningValue valuation, Item item)
    {
        if (item is StardewObject obj)
        {
            return config.ItemValues.ContainsKey(obj.QualifiedItemId)
                ? valuation.Get(obj)
                : Math.Max(0, obj.sellToStorePrice(farmer.UniqueMultiplayerID));
        }

        double sell = Math.Max(0, item.sellToStorePrice(farmer.UniqueMultiplayerID));
        return sell > 0 ? sell : 150.0;
    }

    private static double RemainingSeconds(Farmer farmer, ModConfig config) =>
        StrategicMdp.RemainingRealSeconds(SnapshotBuilder.ResolveDungeonKind(farmer.currentLocation),
            Game1.timeOfDay, config.NightProtectionTime ?? 2600, Context.IsMultiplayer);

    private static bool TryClassifyDiscard(
        Farmer farmer,
        ModConfig config,
        MiningItemPolicy policy,
        InventoryHoldings? holdings,
        Item item,
        int slotIndex,
        IReadOnlyCollection<string> excluded,
        double remainingSec,
        out int tier,
        out double retentionMultiplier)
    {
        tier = 0;
        retentionMultiplier = 1.0;

        string id = item.QualifiedItemId;
        if (slotIndex == farmer.CurrentToolIndex || item is Tool || !item.canBeTrashed()
            || id == StaircaseId || Mining.BlastItemIds.Contains(id) || excluded.Contains(id)
            || farmer.specialItems.Contains(item.ItemId))
            return false;

        if (item is StardewObject obj && (obj.IsRecipe || obj.orderData.Value is not null))
            return false;

        // Protect items the player intentionally carried into the mine at run start.
        if (holdings?.IsInitialCarry(item) == true)
            return false;

        ItemHandling? handling = policy.HandlingFor(id);
        bool explicitDiscard = handling == ItemHandling.Discard;
        if (!explicitDiscard && (policy.IsHarvestTarget(id) || policy.IsPriority(id)))
            return false;

        if (!explicitDiscard && IsProtectedSupply(farmer, config, id, remainingSec))
            return false;

        if (explicitDiscard)
        {
            tier = 0;
            retentionMultiplier = 1.0;
            return true;
        }

        int worldOwned = holdings?.GetWorldOwned(id) ?? 0;
        bool isNonStackable = item.maximumStackSize() <= 1;
        bool hasDuplicateStack = CountStacksInBackpack(farmer, id) > 1;
        double mult = SlotValue.RetentionMultiplier(worldOwned, isNonStackable, isExplicitDiscard: false, hasDuplicateStack);
        if (!double.IsFinite(mult))
            return false;

        tier = 1;
        retentionMultiplier = mult;
        return true;
    }

    private static int CountStacksInBackpack(Farmer farmer, string qualifiedId)
    {
        int stacks = 0;
        int limit = Math.Min(farmer.Items.Count, farmer.MaxItems);
        for (int i = 0; i < limit; i++)
        {
            if (farmer.Items[i]?.QualifiedItemId == qualifiedId)
                stacks++;
        }
        return stacks;
    }

    private static bool IsProtectedSupply(Farmer farmer, ModConfig config, string id, double remainingSec)
    {
        if (MatchesAny(config.DebuffRemedyItemIds, id))
            return true;

        int healRank = IndexOfMatch(config.HealingItemIds, id);
        if (healRank >= 0 && !HasSufficientHigherPriorityHealing(farmer, config.HealingItemIds, healRank, remainingSec))
            return true;

        int foodRank = IndexOfMatch(config.FoodBuffItemIds, id);
        if (foodRank >= 0 && !HasSufficientHigherPriorityBuff(farmer, config.FoodBuffItemIds, foodRank, remainingSec, defaultDurationSec: 420.0))
            return true;

        int drinkRank = IndexOfMatch(config.DrinkBuffItemIds, id);
        if (drinkRank >= 0 && !HasSufficientHigherPriorityBuff(farmer, config.DrinkBuffItemIds, drinkRank, remainingSec, defaultDurationSec: 240.0))
            return true;

        return false;
    }

    private static bool HasSufficientHigherPriorityHealing(Farmer farmer, string[] healingIds, int rank, double remainingSec)
    {
        if (rank <= 0)
            return false;

        double neededHealth = Math.Max(1000.0, remainingSec * 2.5);
        double availableHealth = 0.0;
        int limit = Math.Min(farmer.Items.Count, farmer.MaxItems);
        for (int i = 0; i < limit; i++)
        {
            if (farmer.Items[i] is not StardewObject obj || obj.Stack <= 0)
                continue;
            int idx = IndexOfMatch(healingIds, obj.QualifiedItemId);
            if (idx >= 0 && idx < rank)
            {
                availableHealth += Math.Max(0, obj.healthRecoveredOnConsumption()) * obj.Stack;
                if (availableHealth >= neededHealth)
                    return true;
            }
        }
        return false;
    }

    private static bool HasSufficientHigherPriorityBuff(Farmer farmer, string[] buffIds, int rank, double remainingSec, double defaultDurationSec)
    {
        if (rank <= 0)
            return false;

        double neededSeconds = Math.Max(120.0, remainingSec + 60.0);
        double availableSeconds = 0.0;
        int limit = Math.Min(farmer.Items.Count, farmer.MaxItems);
        for (int i = 0; i < limit; i++)
        {
            if (farmer.Items[i] is not StardewObject obj || obj.Stack <= 0)
                continue;
            int idx = IndexOfMatch(buffIds, obj.QualifiedItemId);
            if (idx >= 0 && idx < rank)
            {
                double each = obj.QualifiedItemId == "(O)279" ? 504.0 : defaultDurationSec;
                availableSeconds += each * obj.Stack;
                if (availableSeconds >= neededSeconds)
                    return true;
            }
        }
        return false;
    }

    private static int IndexOfMatch(string[] configuredIds, string qualifiedId)
    {
        for (int i = 0; i < configuredIds.Length; i++)
        {
            if (ModConfig.ItemMatches(configuredIds[i], qualifiedId))
                return i;
        }
        return -1;
    }

    private static bool CanDiscard(Farmer farmer, ModConfig config, MiningItemPolicy policy, StardewObject item,
        IReadOnlyCollection<string> excluded) =>
        policy.HandlingFor(item.QualifiedItemId) == ItemHandling.Discard
        && !excluded.Contains(item.QualifiedItemId)
        && !Mining.BlastItemIds.Contains(item.QualifiedItemId)
        && !IsProtectedByConfig(config, item.QualifiedItemId)
        && item.GetType() == typeof(StardewObject) && !item.bigCraftable.Value
        && !item.IsRecipe && item.orderData.Value is null
        && item.canBeTrashed() && !farmer.specialItems.Contains(item.ItemId);

    private static bool IsProtectedByConfig(ModConfig config, string id) =>
        MatchesAny(config.HealingItemIds, id)
        || MatchesAny(config.FoodBuffItemIds, id)
        || MatchesAny(config.DrinkBuffItemIds, id)
        || MatchesAny(config.DebuffRemedyItemIds, id);

    private static bool MatchesAny(string[] configuredIds, string qualifiedId) =>
        IndexOfMatch(configuredIds, qualifiedId) >= 0;
}
