using System;
using System.Collections.Generic;
using Xunit;

namespace AutoStaircase.Tests;

public sealed class BlastPlannerTests
{
    [Theory]
    [InlineData(1, false)]
    [InlineData(96, false)]
    [InlineData(96, true)]
    public void FindsAQualifyingPairWhenTheGreedyBlastUsesBothOfItsBestRocks(int greedyVariants, bool someVariation)
    {
        var values = new Dictionary<int, double> { [1] = 60, [2] = 60, [3] = 80, [4] = 80 };
        var options = new List<BlastPlanner.Stop<int, string>>();
        for (int i = 0; i < greedyVariants; i++)
        {
            values.Add(i + 10, 1);
            int[] rocks = someVariation ? new[] { 1, 2, i + 10 } : new[] { 1, 2 };
            options.Add(Stop($"greedy{i}", i + 1, rocks, minimum: 80));
        }
        options.Add(Stop("left", 2, new[] { 1, 3 }, cost: 30, minimum: 80));
        options.Add(Stop("right", 3, new[] { 2, 4 }, cost: 30, minimum: 80));

        Assert.Equal(new[] { "left", "right" }, Search(options.ToArray(), values, minimum: 190, slots: 2));
    }

    [Fact]
    public void WalkCostUsesTheSuppliedRouteInsteadOfGeometricCloseness()
    {
        var values = new Dictionary<int, double> { [1] = 200, [2] = 180 };
        var options = new[] { Stop("across wall", 1, new[] { 1 }), Stop("open path", 5, new[] { 2 }) };
        int? AroundWall(int from, int to) => to == 1 ? 20 : Math.Abs(to - from);

        Assert.Equal(new[] { "open path" }, Search(options, values, slots: 1, distance: AroundWall));
        Assert.Equal(new[] { "across wall" }, Search(options, values, slots: 1, distance: AroundWall, timeValuePerSecond: 0));
    }

    [Fact]
    public void AnExistingExitChargesDetoursAndRejectsStopsThatCannotReachIt()
    {
        var values = new Dictionary<int, double> { [1] = 130, [2] = 100, [3] = 300 };
        var options = new[]
        {
            Stop("detour", -2, new[] { 1 }), Stop("on path", 5, new[] { 2 }), Stop("no way out", 12, new[] { 3 })
        };
        int? Distance(int from, int to) => from == 12 && to != 12 ? null : Math.Abs(to - from);

        Assert.Equal(new[] { "detour" }, Search(options[..2], values, slots: 1));
        Assert.Equal(new[] { "no way out" },
            Search(options, values, slots: 1, distance: Distance, toExit: tile => tile == 0 ? null : Distance(tile, 8)));
        Assert.Equal(new[] { "on path" },
            Search(options, values, slots: 1, distance: Distance, toExit: tile => Distance(tile, 8)));
    }

    [Fact]
    public void AnExistingExitUsesTheLastRetreatAndKeepsWalkingTimeThatOverlapsTheFuse()
    {
        var values = new Dictionary<int, double> { [1] = 100, [2] = 100 };
        var options = new[]
        {
            Stop("first", 1, new[] { 1 }) with { End = 4, ActionSeconds = 5, PickupSeconds = 2 },
            Stop("second", 6, new[] { 2 }) with { End = 8, ActionSeconds = 4, PickupSeconds = 1 }
        };
        var stock = new Dictionary<string, int> { ["bomb"] = 2 };

        var plan = BlastPlanner.Search(options, 0, values, stock, (from, to) => Math.Abs(to - from),
            2, 100, 35, 130, 1, 10, toExit: tile => 10 - tile);

        Assert.Equal(new[] { "first", "second" }, plan.Actions);
        Assert.Equal(130, plan.Net);
    }

    [Fact]
    public void FloorThresholdAppliesAfterWalkingCost()
    {
        var values = new Dictionary<int, double> { [1] = 140, [2] = 125 };
        var options = new[] { Stop("ineligible", 5, new[] { 1 }), Stop("qualifies", 2, new[] { 2 }) };

        Assert.Equal(new[] { "qualifies" }, Search(options, values, minimum: 100, slots: 1));
        Assert.Empty(Search(options, values, minimum: 106, slots: 1));
    }

    [Fact]
    public void ProductionTimePrefersTheFasterOfEqualYields()
    {
        var values = new Dictionary<int, double> { [1] = 100 };
        var options = new[]
        {
            Stop("slow", 1, new[] { 1 }) with { ActionSeconds = 4 },
            Stop("fast", 1, new[] { 1 }) with { ActionSeconds = 1 }
        };

        Assert.Equal(new[] { "fast" }, Search(options, values, slots: 1, timeValuePerSecond: 10));
        Assert.Equal(new[] { "slow" }, Search(options, values, slots: 1, timeValuePerSecond: 0));
    }

    [Fact]
    public void ShortlistUsesProductionTimeToChooseBetweenEquivalentBlastAreas()
    {
        var values = new Dictionary<int, double> { [1] = 100 };
        var options = new BlastPlanner.Stop<int, string>[40];
        for (int i = 0; i < options.Length - 1; i++)
            options[i] = Stop($"slow {i}", 1, new[] { 1 }) with { PickupSeconds = 4 };
        options[^1] = Stop("fast pickup", 1, new[] { 1 }) with { PickupSeconds = 1 };

        Assert.Equal(new[] { "fast pickup" }, Search(options, values, slots: 1, timeValuePerSecond: 10));
    }

    [Fact]
    public void ShortlistBoundsRetreatDistanceQueries()
    {
        var values = new Dictionary<int, double> { [1] = 100 };
        var options = new BlastPlanner.Stop<int, string>[40];
        for (int i = 0; i < options.Length; i++)
            options[i] = Stop($"approach {i}", i + 1, new[] { 1 }) with { End = i + 2 };

        int retreatQueries = 0;
        int? Distance(int from, int to)
        {
            if (from != 0)
                retreatQueries++;
            return Math.Abs(to - from);
        }

        Assert.Equal(new[] { "approach 0" }, Search(options, values, slots: 1, distance: Distance));
        Assert.InRange(retreatQueries, 1, 36);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(0d)]
    public void ProductionTimeSkipsAnActionWhoseCostsConsumeItsEntireYield(double? minimum)
    {
        var values = new Dictionary<int, double> { [1] = 100 };
        var options = new[] { Stop("slow", 1, new[] { 1 }) with { ActionSeconds = 8, PickupSeconds = 1 } };

        Assert.Empty(Search(options, values, minimum: minimum, timeValuePerSecond: 10));
        Assert.Equal(new[] { "slow" }, Search(options, values, minimum: minimum, timeValuePerSecond: 0));
    }

    [Fact]
    public void ProductionTimeFindsACombinationThatMeetsTheFloorThreshold()
    {
        var values = new Dictionary<int, double> { [1] = 80, [2] = 80, [3] = 190 };
        var options = new[]
        {
            Stop("first", 1, new[] { 1 }) with { ActionSeconds = 1, PickupSeconds = 1 },
            Stop("second", 2, new[] { 2 }) with { ActionSeconds = 1, PickupSeconds = 1 },
            Stop("slow", 2, new[] { 3 }) with { ActionSeconds = 17 }
        };

        Assert.Equal(new[] { "first", "second" },
            Search(options, values, minimum: 100, slots: 2, timeValuePerSecond: 10));
        Assert.Empty(Search(options, values, minimum: 101, slots: 2, timeValuePerSecond: 10));
    }

    [Theory]
    [InlineData(5, 20)]
    [InlineData(1, 40)]
    public void ProductionTimeOverlapsRetreatWithTheActionAndChargesPickupSeparately(double actionSeconds, double net)
    {
        var values = new Dictionary<int, double> { [1] = 100 };
        var options = new[]
        {
            Stop("retreat", 1, new[] { 1 }) with { End = 4, ActionSeconds = actionSeconds, PickupSeconds = 2 }
        };

        var stock = new Dictionary<string, int> { ["bomb"] = 1 };
        var plan = FindPlan(net);
        Assert.Equal(new[] { "retreat" }, plan.Actions);
        Assert.Equal(net, plan.Net);

        var empty = FindPlan(net + 1);
        Assert.Empty(empty.Actions);
        Assert.Equal(0, empty.Net);

        BlastPlanner.Plan<string> FindPlan(double minimum) => BlastPlanner.Search(options, 0, values, stock,
            (from, to) => Math.Abs(to - from), 1, 100, 35, minimum, 1, 10);
    }

    [Fact]
    public void ALongRouteCanConsumeItsEntireYield()
    {
        var values = new Dictionary<int, double> { [1] = 105 };
        var options = new[] { Stop("long route", 20, new[] { 1 }) };

        Assert.Empty(Search(options, values, minimum: 100));
        Assert.Empty(Search(options, values, minimum: null));
    }

    [Fact]
    public void ZeroTimePriceStillRequiresStrictlyPositiveYield()
    {
        var values = new Dictionary<int, double> { [1] = 100 };
        var options = new[] { Stop("break even", 1, new[] { 1 }, cost: 100) };

        Assert.Empty(Search(options, values, minimum: 0, timeValuePerSecond: 0));
    }

    [Fact]
    public void RouteRanksTheRequiredRetreatAndUsesItAsTheNextOrigin()
    {
        var values = new Dictionary<int, double> { [1] = 110, [2] = 110, [3] = 75 };
        var options = new[]
        {
            Stop("retreat", 1, new[] { 1 }) with { End = 7 },
            Stop("from retreat", 7, new[] { 2 }),
            Stop("close alternative", 2, new[] { 3 })
        };

        Assert.Equal(new[] { "close alternative" }, Search(options, values, slots: 1));
        Assert.Equal(new[] { "retreat", "from retreat" }, Search(options, values, minimum: 150, slots: 2));
    }

    [Fact]
    public void NearbyIndependentBlastStartsBeforeTheMoreValuableFarBlast()
    {
        var values = new Dictionary<int, double> { [1] = 120, [2] = 60 };
        var options = new[]
        {
            Stop("far", 10, new[] { 1 }, cost: 10, minimum: 20),
            Stop("near", 1, new[] { 2 }, cost: 10, minimum: 20)
        };

        Assert.Equal(new[] { "near", "far" }, Search(options, values, minimum: 60, slots: 2));
    }

    [Fact]
    public void NearbyBlastCannotUseRocksTheFartherBlastNeedsToQualify()
    {
        var values = new Dictionary<int, double> { [1] = 90, [2] = 50, [3] = 50 };
        var options = new[]
        {
            Stop("far", 10, new[] { 1, 2 }, cost: 30, minimum: 90),
            Stop("near", 1, new[] { 2, 3 }, cost: 10, minimum: 30)
        };

        Assert.Equal(new[] { "far", "near" }, Search(options, values, minimum: 131, slots: 2, secondsPerTile: 0.1));
        Assert.Empty(Search(options, values, minimum: 132, slots: 2, secondsPerTile: 0.1));
    }

    [Fact]
    public void NearbyBlastCanStartWhenTwoLaterBlastsMustTradeOrder()
    {
        var values = new Dictionary<int, double> { [1] = 1200, [2] = 450, [3] = 250, [4] = 550, [5] = 350 };
        var options = new[]
        {
            Stop("a", 10, new[] { 1, 4 }, cost: 500, minimum: 300),
            Stop("b", 5, new[] { 2, 4, 5 }, cost: 300, minimum: 200),
            Stop("c", 1, new[] { 3, 5 }, cost: 150, minimum: 100)
        };

        Assert.Equal(new[] { "c", "b", "a" }, Search(options, values, minimum: 1750));
    }

    [Theory]
    [InlineData(50, 3, false)]
    [InlineData(70, 1, false)]
    [InlineData(70, 3, true)]
    public void RouteCanOnlyUseAvailableStockAndMustKeepItsHealthReserve(int health, int stock, bool qualifies)
    {
        var values = new Dictionary<int, double> { [1] = 70, [2] = 70 };
        var options = new[]
        {
            Stop("first", 1, new[] { 1 }) with { Damage = 15 },
            Stop("second", 2, new[] { 2 }) with { Damage = 15 }
        };

        var route = Search(options, values, minimum: 120, slots: 2, health: health, stock: stock);
        Assert.Equal(qualifies ? 2 : 0, route.Count);
    }

    [Fact]
    public void UnreachableLegAndUnreachableRetreatAreNotExecutableRoutes()
    {
        var values = new Dictionary<int, double> { [1] = 95, [2] = 115 };
        var options = new[]
        {
            Stop("first", 1, new[] { 1 }), Stop("second", 2, new[] { 2 }),
            Stop("cannot retreat", 3, new[] { 2 }) with { End = 4 }
        };
        int? Distance(int from, int to) => from == 0 ? to : null;

        Assert.Empty(Search(options, values, minimum: 150, distance: Distance));
        Assert.Equal(new[] { "second" }, Search(options, values, minimum: 95, distance: Distance));
    }

    [Fact]
    public void TracksMoreThan128StonesAccuratelyAcrossShortlistMaskOpsAndMultiStepSearch()
    {
        var values = new Dictionary<int, double>();
        var options = new List<BlastPlanner.Stop<int, string>>();

        // Register 152 stones (ids 0..151: lo, hi, and lower bits of extra[0]).
        for (int i = 0; i < 38; i++)
        {
            var stones = new int[4];
            for (int k = 0; k < 4; k++)
            {
                int stone = i * 4 + k + 1;
                values[stone] = 1;
                stones[k] = stone;
            }
            options.Add(Stop($"filler{i}", 100 + i, stones));
        }

        // Stones 153 & 154 -> ids 152 & 153 (extra[0] only, extra.Length == 1).
        values[153] = 60;
        values[154] = 80;
        options.Add(Stop("first", 1, new[] { 153, 154 }, cost: 30, minimum: 80));
        options.Add(Stop("firstSlow", 1, new[] { 153, 154 }, cost: 30, minimum: 80) with { ActionSeconds = 5 });

        // Register stones 155..194 -> ids 154..193 (crosses 192 boundary into extra[1]).
        for (int i = 0; i < 10; i++)
        {
            var stones = new int[4];
            for (int k = 0; k < 4; k++)
            {
                int stone = 155 + i * 4 + k;
                values[stone] = 1;
                stones[k] = stone;
            }
            options.Add(Stop($"filler{38 + i}", 150 + i, stones));
        }

        // Stones 195..197 -> ids 194..196 (extra[1], extra.Length == 2).
        values[195] = 60;
        values[196] = 80;
        values[197] = 80;
        options.Add(Stop("second", 8, new[] { 195, 196 }, cost: 30, minimum: 80));
        options.Add(Stop("greedy", 1, new[] { 153, 195 }, cost: 0, minimum: 80));
        options.Add(Stop("third", 9, new[] { 153, 195, 197 }, cost: 40, minimum: 35));

        var stock = new Dictionary<string, int> { ["bomb"] = 3 };
        var plan = BlastPlanner.Search(options.ToArray(), 0, values, stock, (from, to) => Math.Abs(to - from),
            3, 100, 35, 170, 1, 10);

        Assert.Equal(new[] { "first", "second", "third" }, plan.Actions);
        Assert.Equal(170, plan.Net);

        var missedFloor = BlastPlanner.Search(options.ToArray(), 0, values, stock, (from, to) => Math.Abs(to - from),
            3, 100, 35, 171, 1, 10);
        Assert.Empty(missedFloor.Actions);
        Assert.Equal(0, missedFloor.Net);
    }

    [Fact]
    public void SkipsFullyCoveredZeroGainCandidatesInsteadOfAddingRedundantStops()
    {
        var simpleValues = new Dictionary<int, double> { [1] = 60, [2] = 60 };
        var simpleOptions = new[]
        {
            Stop("cover", 1, new[] { 1, 2 }),
            Stop("redundant", 1, new[] { 1 })
        };

        Assert.Equal(new[] { "cover" }, Search(simpleOptions, simpleValues, slots: 2, timeValuePerSecond: 0));

        // 25 redundant stops covering the same rock {1} at tile 1 would produce 26*25 zero-gain depth-1
        // pairs with score 90, saturating NextFrontier (top 24 + 12 seenFirst) and evicting ["cover", "step2"]
        // (score 85) if not skipped via (net == 0 && !anyUnclaimed).
        var values = new Dictionary<int, double>
        {
            [1] = 100, [2] = 85, [3] = 80
        };
        var options = new List<BlastPlanner.Stop<int, string>>
        {
            Stop("cover", 1, new[] { 1 })
        };

        for (int i = 0; i < 25; i++)
            options.Add(Stop($"redundant{i}", 1, new[] { 1 }));

        options.Add(Stop("step2", 10, new[] { 2 }));
        options.Add(Stop("step3", 11, new[] { 3 }));

        var stock = new Dictionary<string, int> { ["bomb"] = 3 };
        var plan = BlastPlanner.Search(options.ToArray(), 0, values, stock, (from, to) => Math.Abs(to - from),
            3, 100, 35, 155, 1, 10);

        Assert.Equal(new[] { "cover", "step2", "step3" }, plan.Actions);
        Assert.Equal(155, plan.Net);
    }

    private static BlastPlanner.Stop<int, string> Stop(string action, int tile, int[] rocks, int cost = 0, int minimum = 0)
        => new(action, tile, tile, rocks, "bomb", cost, minimum, 0);

    private static IReadOnlyList<string> Search(BlastPlanner.Stop<int, string>[] options, Dictionary<int, double> values,
        double? minimum = 0, int slots = 4, int health = 100, int stock = 4,
        Func<int, int, int?>? distance = null, double secondsPerTile = 1, double timeValuePerSecond = 10,
        Func<int, int?>? toExit = null) => BlastPlanner.Search(options, 0, values,
            new Dictionary<string, int> { ["bomb"] = stock }, distance ?? ((from, to) => Math.Abs(to - from)),
            slots, health, 35, minimum, secondsPerTile, timeValuePerSecond, toExit).Actions;
}
