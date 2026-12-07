using StardewValley;
using StardewObject = StardewValley.Object;

namespace AutoStaircase;

internal static class InventoryCleanup
{
    internal static bool TryFreeSlot(Farmer farmer, ModConfig config, MiningItemPolicy policy, IReadOnlyCollection<string> incomingItemIds)
    {
        if (FindDiscardableStack(farmer, config, policy, incomingItemIds) is not { } item)
            return false;

        farmer.removeItemFromInventory(item);
        Utility.trashItem(item);
        return true;
    }

    internal static bool CanFreeSlot(Farmer farmer, ModConfig config, MiningItemPolicy policy, IReadOnlyCollection<string> incomingItemIds) =>
        FindDiscardableStack(farmer, config, policy, incomingItemIds) is not null;

    private static StardewObject? FindDiscardableStack(Farmer farmer, ModConfig config, MiningItemPolicy policy, IReadOnlyCollection<string> incomingItemIds)
    {
        if (incomingItemIds.Count == 0 || policy.DiscardOrder.Length == 0 || farmer.Items.Count < farmer.MaxItems)
            return null;

        for (int slot = 0; slot < farmer.MaxItems; slot++)
        {
            if (farmer.Items[slot] is null)
                return null;
        }

        foreach (string id in policy.DiscardOrder)
        {
            if (incomingItemIds.Contains(id) || Mining.BlastItemIds.Contains(id)
                || config.HealingItemIds.Concat(config.FoodBuffItemIds).Concat(config.DrinkBuffItemIds)
                    .Any(preferred => ModConfig.ItemMatches(preferred, id)))
                continue;

            for (int slot = farmer.MaxItems - 1; slot >= 0; slot--)
            {
                if (farmer.Items[slot] is not StardewObject item || item.GetType() != typeof(StardewObject)
                    || item.QualifiedItemId != id || item.bigCraftable.Value || !item.canBeTrashed()
                    || farmer.specialItems.Contains(item.ItemId))
                    continue;

                return item;
            }
        }

        return null;
    }
}
