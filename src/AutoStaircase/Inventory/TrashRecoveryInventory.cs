using StardewModdingAPI;
using StardewValley;
using StardewObject = StardewValley.Object;

namespace AutoStaircase;

internal static partial class InventoryCleanup
{
    private static bool CanRecover(Farmer farmer, ModConfig config, MiningItemPolicy policy, Debris target,
        double rate, out int slot, out int refund)
    {
        slot = -1;
        refund = 0;
        if (!TrashRecovery.Enabled(Context.IsMultiplayer, config.AllowMultiplayerTrashRecovery)
            || target.debrisType.Value != Debris.DebrisType.OBJECT || target.Chunks.Count != 1
            || target.item is not StardewObject drop || farmer.Items.Count < farmer.MaxItems
            || !CanDiscard(farmer, config, policy, drop, Array.Empty<string>())
            || farmer.couldInventoryAcceptThisItem(drop) || PullTracker.IsPulledByOtherPlayer(farmer, target))
            return false;

        refund = Utility.getTrashReclamationPrice(drop, farmer);
        // Travel is priced separately in the planner. A successful swap consumes no lasting capacity.
        double seconds = MenuBatch.Cost(3, false, !Context.IsMultiplayer, config.TimePreference)
            + TimeCost.Seconds(Context.IsMultiplayer ? Mining.PickupSettleSeconds : 0,
                Mining.PickupSettleSeconds, config.TimePreference);
        if (!TrashRecovery.Profitable(refund, 0, rate * seconds, 0))
            return false;

        for (int i = farmer.MaxItems - 1; i >= 0; i--)
        {
            Item? existing = farmer.Items[i];
            // Even a partial merge loses identity and makes the refund impossible to isolate.
            if (existing is null || existing.canStackWith(drop) && existing.Stack < existing.maximumStackSize())
                return false;
            if (slot < 0 && i != farmer.CurrentToolIndex && existing is StardewObject obj
                && obj.GetType() == typeof(StardewObject) && obj.QualifiedItemId != drop.QualifiedItemId
                && !obj.bigCraftable.Value && !obj.IsRecipe && obj.orderData.Value is null
                && !farmer.specialItems.Contains(obj.ItemId) && obj.canBeTrashed())
                slot = i;
        }
        return slot >= 0;
    }

    internal static bool TryRecover(AtomicExecutionContext ctx, Debris target)
    {
        Farmer farmer = ctx.Farmer;
        GameLocation location = ctx.Mine;
        if (ctx.AutomaticInventory.HasWork || !TrashRecovery.Enabled(Context.IsMultiplayer, ctx.Config.AllowMultiplayerTrashRecovery)
            || !ctx.IsPickupSafe())
            return false;

        foreach (Debris debris in location.debris)
        {
            if (debris.Chunks.Count == 0 || !InRange(debris))
                continue;
            if (!ReferenceEquals(target, debris))
                return false;
        }

        if (target.item is not StardewObject expected || target.Chunks.Count == 0 || !location.debris.Contains(target)
            || !InRange(target) || ctx.ChestRewards.Contains(target) || ctx.Loot.IsSkipped(target)
            || !CanRecover(farmer, ctx.Config, ctx.Policy, target, ctx.ValuePerSecond, out int slot, out int refund))
            return false;

        var original = (StardewObject)farmer.Items[slot];
        var inventory = farmer.Items.Select(item => (Item: item, Count: item.Stack, Quality: item.Quality)).ToArray();
        int count = expected.Stack;
        int quality = expected.Quality;
        int waits = 0;
        return ctx.AutomaticInventory.RequestHold(farmer, original, Decide);

        bool InRange(Debris debris) => debris.isEssentialItem() || PullTracker.HasNativePull(farmer, debris)
            || PullTracker.IsInRange(PullTracker.GetGeometry(debris).Center, farmer.StandingPixel, farmer.GetAppliedMagneticRadius());

        HoldDecision Decide(StardewObject? candidate)
        {
            if (farmer.currentLocation != location || !ctx.IsPickupSafe()
                || !TrashRecovery.Enabled(Context.IsMultiplayer, ctx.Config.AllowMultiplayerTrashRecovery)
                || farmer.Items.Count != inventory.Length || expected.Stack != count || expected.Quality != quality
                || !CanDiscard(farmer, ctx.Config, ctx.Config.ItemPolicy(location), expected, Array.Empty<string>())
                || Utility.getTrashReclamationPrice(expected, farmer) != refund)
                return HoldDecision.Abort;

            for (int i = 0; i < inventory.Length; i++)
            {
                var before = inventory[i];
                if (i != slot && (!ReferenceEquals(before.Item, farmer.Items[i])
                    || before.Item.Stack != before.Count || before.Item.Quality != before.Quality))
                    return HoldDecision.Abort;
            }

            if (candidate is not null)
                return ReferenceEquals(expected, candidate) && !location.debris.Contains(target)
                    ? HoldDecision.Trash : HoldDecision.Abort;

            if (++waits > 120 || !ReferenceEquals(target.item, expected) || target.Chunks.Count == 0
                || !location.debris.Contains(target) || !InRange(target) || PullTracker.IsPulledByOtherPlayer(farmer, target))
            {
                ctx.Loot.SkipDrop(target);
                return HoldDecision.Return;
            }
            return HoldDecision.Wait;
        }
    }
}
