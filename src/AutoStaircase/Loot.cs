using System;
using System.Collections.Generic;
using Microsoft.Xna.Framework;
using StardewValley;
using StardewValley.Locations;

namespace AutoStaircase;

internal readonly record struct DropItemInfo(string QualifiedItemId, int Quality, Item? PhysicalItem)
{
    internal Item Materialize() => PhysicalItem ?? ItemRegistry.Create(QualifiedItemId, 1, Quality);
}

internal readonly record struct DropGeometry(Vector2 Center, Vector2 Min, Vector2 Max)
{
    public float DistanceFrom(Point point) => Math.Max(
        Math.Max(Math.Abs(Min.X - point.X), Math.Abs(Max.X - point.X)),
        Math.Max(Math.Abs(Min.Y - point.Y), Math.Abs(Max.Y - point.Y)));

    public float PullDistanceFrom(Point point) => Math.Max(Math.Abs(Min.X - point.X), Math.Abs(Max.X - point.X))
        + Math.Max(Math.Abs(Min.Y - point.Y), Math.Abs(Max.Y - point.Y));
}

internal readonly record struct LootDrop(Debris Debris, DropItemInfo ItemInfo, DropGeometry Geometry,
    float DistanceHere, double Value, bool Required, bool Special, bool InMagnetRange, bool CanAccept, bool Recovery = false);

internal sealed class Loot
{
    private readonly PullTracker pullTracker = new();
    private readonly Dictionary<string, string?> qualifiedIdCache = new(StringComparer.Ordinal);
    private readonly HashSet<Debris> skipped = [];

    internal void SkipDrop(Debris drop)
    {
        skipped.Add(drop);
        pullTracker.ForgetDrop(drop);
    }

    internal bool IsSkipped(Debris drop) => skipped.Contains(drop);

    internal bool ShouldApproach(Debris drop) => pullTracker.ShouldApproach(drop);

    internal void SetUnsettled(List<LootDrop> drops) => pullTracker.SetUnsettled(drops);

    internal bool CanBeginPullPause(GameLocation location, Farmer farmer) =>
        pullTracker.CanBeginPullPause(location, farmer);

    internal void BeginPullPause() => pullTracker.BeginPullPause();

    internal bool ContinuePullPause(GameLocation location, Farmer farmer) =>
        pullTracker.ContinuePullPause(location, farmer, out _);

    internal bool ShouldReplanPickup(List<LootDrop> drops, Point standing)
    {
        bool replan = false;
        foreach (LootDrop drop in drops)
        {
            var action = pullTracker.ObserveWait(drop, standing);
            if (action == DecisionRules.PickupAction.Skip)
                SkipDrop(drop.Debris);
            replan |= action != DecisionRules.PickupAction.Wait;
        }
        return replan;
    }

    internal void Reset()
    {
        skipped.Clear();
        pullTracker.Reset();
    }

    internal void CollectDrops(
        GameLocation location,
        Farmer farmer,
        MiningItemPolicy policy,
        MiningValue valuation,
        IReadOnlySet<Debris> chestRewards,
        int magneticRadius,
        bool chestRewardsOnly,
        bool allowRecovery,
        List<LootDrop> output)
    {
        output.Clear();
        if (location.debris.Count == 0)
            return;

        Point position = farmer.StandingPixel;

        foreach (Debris debris in location.debris)
        {
            if (debris.Chunks.Count == 0 || skipped.Contains(debris) || PullTracker.IsPulledByOtherPlayer(farmer, debris))
                continue;

            if (!TryGetDropInfo(debris, out DropItemInfo itemInfo))
                continue;

            bool chestReward = chestRewards.Contains(debris);
            if (chestRewardsOnly && !chestReward)
                continue;

            ItemHandling? handling = policy.HandlingFor(itemInfo.QualifiedItemId);
            bool target = MiningItemPolicy.Includes(handling, ItemHandling.Target);
            bool priority = MiningItemPolicy.Includes(handling, ItemHandling.Priority);
            bool required = chestReward || (location is VolcanoDungeon && target);
            bool recovery = handling == ItemHandling.Discard && !required;
            if (recovery && (!allowRecovery
                || debris.debrisType.Value != Debris.DebrisType.OBJECT
                || debris.item is not StardewValley.Object || debris.Chunks.Count != 1))
                continue;

            double stackValue = recovery ? Utility.getTrashReclamationPrice(debris.item, farmer)
                : StackValue(policy, valuation, debris, itemInfo);
            bool special = chestReward || target || priority;
            bool nearbyPriority = policy.HasTargets && priority && !target && !chestReward;

            if (!required && !special && stackValue <= 0)
                continue;

            DropGeometry geometry = PullTracker.GetGeometry(debris);
            float distanceHere = geometry.DistanceFrom(position);
            bool inMagnetRange = debris.isEssentialItem() || PullTracker.IsInRange(geometry.Center, position, magneticRadius);
            if (nearbyPriority && !inMagnetRange && !required)
                continue;

            bool canAccept = CanAccept(farmer, debris, in itemInfo);
            if (recovery && canAccept)
                continue;
            output.Add(new LootDrop(debris, itemInfo, geometry, distanceHere, stackValue, required, special, inMagnetRange, canAccept, recovery));
        }
    }

    internal static double StackValue(MiningItemPolicy policy, MiningValue valuation, Debris debris, DropItemInfo info)
    {
        double unit = policy.IsHarvestTarget(info.QualifiedItemId)
            ? valuation.HarvestScore(info.QualifiedItemId)
            : valuation.Get(info.QualifiedItemId, info.Quality, info.PhysicalItem);
        return unit * (debris.item?.Stack ?? debris.Chunks.Count);
    }

    internal bool HasActivePullingLoot(GameLocation location, Farmer farmer, MiningItemPolicy policy, MiningValue valuation)
    {
        if (location.debris.Count == 0)
            return false;

        Point position = farmer.StandingPixel;
        int radius = farmer.GetAppliedMagneticRadius();
        bool hasTargets = policy.HasTargets;

        foreach (Debris debris in location.debris)
        {
            if (debris.Chunks.Count == 0 || skipped.Contains(debris) || PullTracker.IsPulledByOtherPlayer(farmer, debris))
                continue;

            if (!PullTracker.HasNativePull(farmer, debris))
                continue;

            if (!debris.isEssentialItem() && !PullTracker.IsInRange(PullTracker.GetGeometry(debris).Center, position, radius))
                continue;

            if (!TryGetDropInfo(debris, out DropItemInfo info))
                continue;

            ItemHandling? handling = policy.HandlingFor(info.QualifiedItemId);
            if (handling == ItemHandling.Discard)
                continue;

            double val = hasTargets
                ? valuation.HarvestScore(info.QualifiedItemId)
                : valuation.Get(info.QualifiedItemId, info.Quality, info.PhysicalItem);
            if (val > 0 || MiningItemPolicy.Includes(handling, ItemHandling.Priority) || MiningItemPolicy.Includes(handling, ItemHandling.Target))
                return true;
        }

        return false;
    }

    internal bool TryGetDropInfo(Debris debris, out DropItemInfo info)
    {
        if (debris.Chunks.Count == 0)
        {
            info = default;
            return false;
        }

        Debris.DebrisType type = debris.debrisType.Value;
        if (type is not (Debris.DebrisType.ARCHAEOLOGY or Debris.DebrisType.OBJECT or Debris.DebrisType.RESOURCE))
        {
            info = default;
            return false;
        }

        if (debris.item is { } physical)
        {
            int quality = type == Debris.DebrisType.RESOURCE ? 0 : physical.Quality;
            info = new DropItemInfo(physical.QualifiedItemId, quality, physical);
            return true;
        }

        if (debris.itemId.Value is not { Length: > 0 } rawId)
        {
            info = default;
            return false;
        }

        if (!qualifiedIdCache.TryGetValue(rawId, out string? qualified))
        {
            qualified = ItemRegistry.QualifyItemId(rawId);
            qualifiedIdCache[rawId] = qualified;
        }

        if (string.IsNullOrEmpty(qualified))
        {
            info = default;
            return false;
        }

        int debrisQuality = type == Debris.DebrisType.RESOURCE ? 0 : debris.itemQuality;
        info = new DropItemInfo(qualified, debrisQuality, PhysicalItem: null);
        return true;
    }

    // Individual pickup checks can all succeed against the same last slot.
    // Preserve ordinary clustering when the whole set fits; otherwise keep the
    // competing drops independent so the planner can choose the better subset.
    internal static PickupStack[]? CompetingStacks(Farmer farmer, List<LootDrop> drops, out int freeSlots)
    {
        freeSlots = farmer.MaxItems;
        for (int i = 0; i < Math.Min(farmer.MaxItems, farmer.Items.Count); i++)
            if (farmer.Items[i] is not null)
                freeSlots--;
        if (freeSlots >= drops.Count)
            return null;

        var stacks = new PickupStack[drops.Count];
        var groups = new List<(Item Item, int Space, int Quantity)>();
        int needed = 0;
        for (int i = 0; i < drops.Count; i++)
        {
            LootDrop drop = drops[i];
            if (!drop.CanAccept)
                continue; // Replacement and temporary recovery have separate costs.

            Item item = drop.ItemInfo.Materialize();
            farmer.GetItemReceiveBehavior(item, out bool needsSpace, out _);
            if (!needsSpace)
                continue;
            int group = 0;
            while (group < groups.Count && !groups[group].Item.canStackWith(item))
                group++;
            if (group == groups.Count)
            {
                int room = 0;
                foreach (Item? existing in farmer.Items)
                    if (existing is not null && existing.canStackWith(item))
                        room += Math.Max(0, existing.maximumStackSize() - existing.Stack);
                groups.Add((item, room, 0));
            }

            var (representative, space, prior) = groups[group];
            int limit = Math.Max(1, item.maximumStackSize());
            int units = drop.Debris.item?.Stack ?? drop.Debris.Chunks.Count;
            int accepted = Math.Min(units, space + freeSlots * limit);
            // Resource chunks are picked up separately. Price only what fits now.
            if (accepted < units)
                drops[i] = drop with { Value = drop.Value * accepted / units };

            var stack = new PickupStack(group, accepted, space, limit);
            stacks[i] = stack;
            needed += stack.SlotsFor(prior + accepted) - stack.SlotsFor(prior);
            groups[group] = (representative, space, prior + accepted);
        }
        if (needed <= freeSlots)
            return null;

        for (int i = 0; i < stacks.Length; i++)
            if (stacks[i] is { Quantity: > 0 } stack && groups[stack.Group].Quantity <= stack.ExistingSpace)
                stacks[i] = default;
        return stacks;
    }

    internal static bool CanAccept(Farmer farmer, Debris debris, in DropItemInfo info)
    {
        // Physical item stacks travel as one item. Resource debris is collected one chunk at a time.
        if (info.PhysicalItem is { } physical && debris.debrisType.Value != Debris.DebrisType.RESOURCE)
            return farmer.couldInventoryAcceptThisItem(physical);

        var items = farmer.Items;
        int maxItems = farmer.MaxItems;
        if (items.Count < maxItems)
            return true;

        int limit = Math.Min(items.Count, maxItems);
        for (int slot = 0; slot < limit; slot++)
        {
            Item? existing = items[slot];
            if (existing is null)
                return true;

            if (existing.QualifiedItemId == info.QualifiedItemId
                && existing.Quality == info.Quality
                && existing.Stack < existing.maximumStackSize()
                && existing.GetType() == typeof(StardewValley.Object)
                && existing is StardewValley.Object obj
                && !obj.bigCraftable.Value
                && !obj.IsRecipe
                && obj.preserve.Value is null
                && string.IsNullOrEmpty(obj.preservedParentSheetIndex.Value)
                && obj.orderData.Value is null)
                return true;
        }

        // Fall back to the native check when the bag is full so non-inventory pickups (e.g. Qi Gems,
        // Golden Walnuts, Gold Coins) and special receive behaviors match Stardew 1.6.15 exactly.
        return farmer.couldInventoryAcceptThisItem(info.QualifiedItemId, 1, info.Quality);
    }
}
