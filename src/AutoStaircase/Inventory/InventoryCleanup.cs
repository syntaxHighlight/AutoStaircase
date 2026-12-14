using StardewModdingAPI;
using StardewValley;
using StardewObject = StardewValley.Object;

namespace AutoStaircase;

internal static partial class InventoryCleanup
{
    private readonly record struct Replacement(int Slot, StardewObject Item, double Cost);

    internal static double? ReplacementCost(in SnapshotInput input, string qualifiedItemId, double value)
    {
        if (input.Farmer.couldInventoryAcceptThisItem(qualifiedItemId, 1, 0))
            return 0;

        if (!input.Policy.HasDiscards)
            return null;
        return Select(input.Farmer, input.Config, input.Policy, input.Valuation,
            ItemRegistry.Create(qualifiedItemId), value, required: false, Array.Empty<string>(),
            input.ValuePerSecond, alreadyOpen: false, out _)?.Cost;
    }

    internal static double? BaseSlotReplacementCost(in SnapshotInput input, string qualifiedItemId)
    {
        if (input.Farmer.couldInventoryAcceptThisItem(qualifiedItemId, 1, 0))
            return 0;

        if (!input.Policy.HasDiscards)
            return null;
        return Select(input.Farmer, input.Config, input.Policy, input.Valuation,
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
        return Select(input.Farmer, input.Config, input.Policy, input.Valuation, drop.ItemInfo.Materialize(),
            drop.Value, drop.Required, protectedIds, input.ValuePerSecond, alreadyOpen: false, out menuCost)?.Cost;
    }

    internal static bool CanFreeSlot(Farmer farmer, ModConfig config, MiningItemPolicy policy,
        MiningValue valuation, Item chestItem) =>
        Select(farmer, config, policy, valuation, chestItem, 0, true, Array.Empty<string>(), 0, false, out _) is not null;

    internal static bool CanFreeSlot(AtomicExecutionContext ctx, Debris drop, DropItemInfo info,
        IReadOnlyCollection<string> protectedIds, bool required) =>
        SelectDrop(ctx, drop, info, protectedIds, required) is not null;

    private static Replacement? SelectDrop(AtomicExecutionContext ctx, Debris drop, DropItemInfo info,
        IReadOnlyCollection<string> protectedIds, bool required) =>
        Select(ctx.Farmer, ctx.Config, ctx.Policy, ctx.Valuation, info.Materialize(),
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

    internal static bool TryFreeSlot(AtomicExecutionContext ctx, Item incoming, Func<bool> stillAvailable, bool required = true)
    {
        var replacement = Select(ctx.Farmer, ctx.Config, ctx.Policy, ctx.Valuation, incoming,
            ctx.Valuation.Get(incoming) * incoming.Stack, required, Array.Empty<string>(), ctx.ValuePerSecond,
            ctx.AutomaticInventory.HasWork, out _);
        return replacement is { } chosen && Request(ctx, chosen, incoming, Array.Empty<string>(), received => received is null && stillAvailable());
    }

    private static bool Request(AtomicExecutionContext ctx, Replacement chosen, Item incoming,
        IReadOnlyCollection<string> protectedIds, Func<Item?, bool> confirmIncoming)
    {
        Farmer farmer = ctx.Farmer;
        GameLocation location = ctx.Mine;
        StardewObject item = chosen.Item;
        int stack = item.Stack;
        int quality = item.Quality;
        string[] excluded = protectedIds.ToArray();
        return ctx.AutomaticInventory.RequestDiscard(farmer, item, () =>
        {
            if (farmer.currentLocation != location || farmer.Items.Count < farmer.MaxItems || item.Stack != stack || item.Quality != quality
                || !CanDiscard(farmer, ctx.Config, ctx.Config.ItemPolicy(location), item, excluded))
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

    private static Replacement? Select(Farmer farmer, ModConfig config, MiningItemPolicy policy,
        MiningValue valuation, Item incoming, double value, bool required, IReadOnlyCollection<string> protectedIds,
        double rate, bool alreadyOpen, out double menuCost)
    {
        menuCost = 0;
        string id = incoming.QualifiedItemId;
        if (!policy.HasDiscards || farmer.Items.Count < farmer.MaxItems || (!required && !policy.ShouldMakeRoom(id))
            || farmer.couldInventoryAcceptThisItem(incoming))
            return null;

        SlotValue slots = new(incoming.Stack);
        for (int i = farmer.MaxItems - 1; i >= 0; i--)
        {
            Item? existing = farmer.Items[i];
            if (existing is null)
                return null;
            if (existing.canStackWith(incoming))
                slots.AddSpace(existing.maximumStackSize() - existing.Stack);

            if (existing is not StardewObject obj || obj.QualifiedItemId == id
                || !CanDiscard(farmer, config, policy, obj, protectedIds))
                continue;

            double unit = config.ItemValues.ContainsKey(obj.QualifiedItemId)
                ? valuation.Get(obj) : Math.Max(0, obj.sellToStorePrice(farmer.UniqueMultiplayerID));
            slots.AddDiscard(i, obj.Stack, unit, Utility.getTrashReclamationPrice(obj, farmer));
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
        double seconds = StrategicMdp.RemainingRealSeconds(SnapshotBuilder.ResolveDungeonKind(farmer.currentLocation),
            Game1.timeOfDay, config.NightProtectionTime ?? 2600, Context.IsMultiplayer);
        if (slots.Choose(value, priority, menuCost, seconds, rate, futureTypes, futureValue) is not { } choice)
            return null;
        return new Replacement(choice.Slot, (StardewObject)farmer.Items[choice.Slot], choice.Cost);

        void CountDemand(string future, double price)
        {
            if (price <= 0 || future == id || farmer.couldInventoryAcceptThisItem(future, 1, 0))
                return;
            futureTypes++;
            futureValue += price;
        }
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

    private static bool MatchesAny(string[] configuredIds, string qualifiedId)
    {
        for (int i = 0; i < configuredIds.Length; i++)
        {
            if (ModConfig.ItemMatches(configuredIds[i], qualifiedId))
                return true;
        }

        return false;
    }
}
