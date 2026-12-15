using System;
using System.Collections.Generic;
using StardewValley;

namespace AutoStaircase;

/// <summary>
/// One-time run-start snapshot of world-wide item holdings (via Stardew 1.6 Utility.ForEachItem)
/// and the player's carried-in backpack items so inventory cleanup protects carried gear and
/// weights newly picked items by marginal scarcity.
/// </summary>
internal sealed class InventoryHoldings
{
    private readonly Dictionary<string, int> worldOwned = new(StringComparer.Ordinal);
    private readonly HashSet<Item> initialCarryItems = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<string, int> initialCarryCounts = new(StringComparer.Ordinal);

    internal void Capture(Farmer farmer)
    {
        Reset();
        if (farmer is null)
            return;

        var backpackCounts = new Dictionary<string, int>(StringComparer.Ordinal);
        int limit = Math.Min(farmer.Items.Count, farmer.MaxItems);
        for (int i = 0; i < limit; i++)
        {
            Item? item = farmer.Items[i];
            if (item is null || item.Stack <= 0)
                continue;

            initialCarryItems.Add(item);
            string id = item.QualifiedItemId;
            initialCarryCounts[id] = initialCarryCounts.GetValueOrDefault(id) + item.Stack;
            backpackCounts[id] = backpackCounts.GetValueOrDefault(id) + item.Stack;
        }

        try
        {
            Utility.ForEachItem(item =>
            {
                if (item is not null && item.Stack > 0)
                {
                    string id = item.QualifiedItemId;
                    worldOwned[id] = worldOwned.GetValueOrDefault(id) + item.Stack;
                }
                return true;
            });
        }
        catch
        {
            // Ignore any third-party container exception and fall back to zero external stock.
        }

        foreach (var (id, inBag) in backpackCounts)
        {
            if (worldOwned.TryGetValue(id, out int total))
                worldOwned[id] = Math.Max(0, total - inBag);
        }
    }

    internal int GetWorldOwned(string qualifiedItemId) =>
        worldOwned.GetValueOrDefault(qualifiedItemId);

    internal bool IsInitialCarry(Item item) =>
        initialCarryItems.Contains(item);

    internal void Reset()
    {
        worldOwned.Clear();
        initialCarryItems.Clear();
        initialCarryCounts.Clear();
    }
}
