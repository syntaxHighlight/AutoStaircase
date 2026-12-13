using System;
using System.Collections.Generic;

namespace AutoStaircase.QuickTest;

internal static class BenchmarkInventory
{
    // Menu slots may expose the very same instance as the cursor during a transfer.
    internal static IEnumerable<T> OwnedItems<T>(IEnumerable<T?> backpack, T? cursor, T? leftRing, T? rightRing)
        where T : class
    {
        var seen = new HashSet<T>(ReferenceEqualityComparer.Instance);
        foreach (T? item in backpack)
            if (item is not null && seen.Add(item))
                yield return item;
        foreach (T? item in new[] { cursor, leftRing, rightRing })
            if (item is not null && seen.Add(item))
                yield return item;
    }

    internal static Dictionary<string, int> Gains(Dictionary<string, int>? before, Dictionary<string, int> after)
    {
        var gains = new Dictionary<string, int>(StringComparer.Ordinal);
        if (before is null)
            return gains;
        foreach (var (id, count) in after)
        {
            int delta = count - before.GetValueOrDefault(id);
            if (delta > 0)
                gains[id] = delta;
        }
        return gains;
    }
}
