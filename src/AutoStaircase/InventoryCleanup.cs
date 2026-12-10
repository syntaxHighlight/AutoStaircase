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
                || IsProtectedByConfig(config, id))
                continue;

            StardewObject? best = null;
            for (int slot = farmer.MaxItems - 1; slot >= 0; slot--)
            {
                if (farmer.Items[slot] is not StardewObject item || item.GetType() != typeof(StardewObject)
                    || item.QualifiedItemId != id || item.bigCraftable.Value || !item.canBeTrashed()
                    || farmer.specialItems.Contains(item.ItemId))
                    continue;

                if (best is null
                    || item.Quality < best.Quality
                    || (item.Quality == best.Quality && item.Stack < best.Stack))
                {
                    best = item;
                    if (best.Quality == 0 && best.Stack <= 1)
                        break;
                }
            }

            if (best is not null)
                return best;
        }

        return null;
    }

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
