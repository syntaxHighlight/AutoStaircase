using System.Collections.Generic;
using AutoStaircase.QuickTest;
using Xunit;

namespace AutoStaircase.Tests;

public class BenchmarkInventoryTests
{
    private sealed record Stack(string Id, int Count);

    private static Dictionary<string, int> Snapshot(Stack?[] bag, Stack? cursor, Stack? left, Stack? right)
    {
        var counts = new Dictionary<string, int>();
        foreach (var item in BenchmarkInventory.OwnedItems(bag, cursor, left, right))
            counts[item.Id] = counts.GetValueOrDefault(item.Id) + item.Count;
        return counts;
    }

    [Fact]
    public void MovingRingsAndHoldingAStackDoNotCreateGainsOrLosses()
    {
        Stack ring = new("ring", 1), spare = new("spare", 1), stones = new("stone", 17);
        var before = Snapshot([stones, spare], null, ring, new("ring", 1));
        var after = Snapshot([ring, null], stones, spare, new("ring", 1));
        Assert.Equal(2, before["ring"]);
        Assert.Equal(17, after["stone"]);
        Assert.Empty(BenchmarkInventory.Gains(before, after));
        Assert.Empty(BenchmarkInventory.Gains(after, before));
    }

    [Fact]
    public void CursorAliasCountsOnceButASeparateStackStillCounts()
    {
        Stack item = new("stone", 5);
        var end = Snapshot([item, new("stone", 5)], item, null, null);
        Assert.Equal(10, end["stone"]);
        Assert.Equal(5, BenchmarkInventory.Gains(new() { ["stone"] = 5 }, end)["stone"]);
    }

    [Fact]
    public void FailedStartDoesNotReportTheKitAsLoot()
    {
        Assert.Empty(BenchmarkInventory.Gains(null, new() { ["stone"] = 999 }));
    }
}
