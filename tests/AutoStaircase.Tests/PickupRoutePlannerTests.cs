using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Xunit;
using static AutoStaircase.PickupRoutePlanner;

namespace AutoStaircase.Tests;

public sealed class PickupRoutePlannerTests
{
    private const byte Up = 1;
    private const byte Right = 2;
    private const byte Down = 4;
    private const byte Left = 8;
    private static readonly Cell Start = new(0, 0);

    [Fact]
    public void RejectsTheReverseOfAOneWayEdgeAndADeadEndWhenAnExitIsKnown()
    {
        Cell above = new(0, -1);
        Cell deadEnd = new(1, 0);
        Cell exit = new(0, 1);
        var graph = new Dictionary<Cell, Node>
        {
            [Start] = new(Right | Down, 1),
            [above] = new(Down, 2),
            [deadEnd] = new(0, null),
            [exit] = new(0, 0)
        };
        var drops = new[] { At(1, 32, -32), At(2, 110, 32) };

        Assert.Null(Search(Planner(graph, drops, exit, radius: 32)));
    }

    [Fact]
    public void WalksThroughAnAttractionAreaThatNeitherTileCenterTouches()
    {
        Cell exit = new(1, 0);
        var graph = new Dictionary<Cell, Node> { [Start] = new(Right, 1), [exit] = new(0, 0) };
        var prize = At(1, 64, 47);
        var plan = Search(Planner(graph, [prize], exit, radius: 24, speed: 16));

        Assert.NotNull(plan);
        Assert.Equal(new[] { new Step(exit, 0) }, plan.Steps);
        Assert.Equal(new[] { 1 }, plan.CoveredIds);
        Assert.Equal(prize.Value, plan.Score);
    }

    [Fact]
    public void UsesTheRectangleAndCanWaitAtTheActualStandingPixel()
    {
        var graph = new Dictionary<Cell, Node> { [Start] = new(0, null) };
        var standingPixel = new Vector2(27, 27);
        var prize = At(1, 73, 73);
        var plan = Search(new PickupRoutePlanner(tile => graph.GetValueOrDefault(tile), Start, standingPixel,
            null, [prize], 50, 16, 1, 0));

        Assert.NotNull(plan);
        Assert.Equal(Start, Assert.Single(plan.Steps).Tile);
        Assert.True(plan.Steps[0].WaitUpdates > 0);
        Assert.Equal(new[] { 1 }, plan.CoveredIds);
    }

    [Fact]
    public void CarriesPullPositionAndVelocityAcrossWalkingEdges()
    {
        Cell middle = new(1, 0);
        Cell exit = new(2, 0);
        var graph = new Dictionary<Cell, Node> { [Start] = new(Right, 2), [middle] = new(Right, 1), [exit] = new(0, 0) };
        var prize = At(1, 221.5f, 32);
        var walk = Search(Planner(graph, [prize], exit, radius: 150, speed: 32, ordinaryDetourCap: 0));
        var sprint = Search(Planner(graph, [prize], exit, radius: 150, speed: 64, ordinaryDetourCap: 0));

        Assert.NotNull(walk);
        Assert.Equal(new[] { new Step(middle, 0), new Step(exit, 0) }, walk.Steps);
        Assert.Equal(new[] { 1 }, walk.FirstLegCoveredIds);
        Assert.Equal(prize.Value, walk.Score);
        Assert.NotNull(sprint);
        Assert.Contains(sprint.Steps, step => step.WaitUpdates > 0);
        Assert.True(sprint.Score < walk.Score);
    }

    [Fact]
    public void RetainsEarlierPullMotionAcrossAShortBreakInAttraction()
    {
        Cell east = new(1, 0);
        Cell south = new(1, 1);
        Cell corner = new(2, 1);
        Cell exit = new(2, 0);
        var graph = new Dictionary<Cell, Node>
        {
            [Start] = new(Right, 4), [east] = new(Down, 3), [south] = new(Right, 2), [corner] = new(Up, 1), [exit] = new(0, 0)
        };
        var prize = At(1, 175, -27.5f);
        var plan = Search(Planner(graph, [prize], exit, radius: 100, speed: 64, ordinaryDetourCap: 0));

        Assert.NotNull(plan);
        Assert.Equal(new[] { new Step(east, 0), new Step(south, 0), new Step(corner, 0), new Step(exit, 0) }, plan.Steps);
        Assert.Equal(prize.Value, plan.Score);
        Assert.Empty(plan.FirstLegCoveredIds);
    }

    [Fact]
    public void KeepsTheHigherYieldCorridorAcrossAnEqualLengthMerge()
    {
        Cell east = new(1, 0);
        Cell south = new(0, 1);
        Cell merge = new(1, 1);
        Cell exit = new(2, 1);
        var graph = new Dictionary<Cell, Node>
        {
            [Start] = new(Right | Down, 3), [east] = new(Down, 2), [south] = new(Right, 2),
            [merge] = new(Right, 1), [exit] = new(0, 0)
        };
        var drops = new[] { At(1, 123, 4, 50), At(2, 6, 127, 85), At(3, 180, 111) with { Required = true } };
        var plan = Search(Planner(graph, drops, exit, radius: 48, ordinaryDetourCap: 0));

        Assert.NotNull(plan);
        Assert.Equal(new[] { new Step(south, 0), new Step(merge, 0), new Step(exit, 0) }, plan.Steps);
        Assert.Equal(new[] { 2, 3 }, plan.CoveredIds.OrderBy(id => id));
        Assert.Equal(new[] { 2 }, plan.FirstLegCoveredIds);
        Assert.Equal(185, plan.Score);
    }

    [Fact]
    public void CountsAnOverlappingPileOnlyOnceAndOnlyAfterAllItsChunks()
    {
        Cell east = new(1, 0);
        Cell end = new(2, 0);
        var graph = new Dictionary<Cell, Node> { [Start] = new(Right, 2), [east] = new(Right | Left, 1), [end] = new(Left, 0) };
        Drop split = At(1, 46, 32) with { Chunks = [new(new Vector2(46, 32), Vector2.Zero), new(new Vector2(160, 32), Vector2.Zero)] };
        Drop overlap = At(2, 164, 32, 40);
        var plan = Search(Planner(graph, [split, overlap], end, radius: 37, speed: 32));

        Assert.NotNull(plan);
        Assert.Equal(new[] { new Step(east, 0), new Step(end, 0) }, plan.Steps);
        Assert.Equal(new[] { 1, 2 }, plan.CoveredIds.OrderBy(id => id));
        Assert.Equal(140, plan.Score);

        graph[east] = new Node(0, 0);
        graph[Start] = new Node(Right, 1);
        Assert.Null(Search(Planner(graph, [split], east, radius: 37, speed: 32)));
    }

    [Fact]
    public void RefusesUnreadyDropsAndDoesNotCountAttractionAsCollection()
    {
        Cell exit = new(1, 0);
        var graph = new Dictionary<Cell, Node> { [Start] = new(Right, 1), [exit] = new(0, 0) };
        var drops = new[] { At(1, 195, 32), At(2, 96, 32) with { Ready = false, Required = true } };

        Assert.Null(Search(Planner(graph, drops, exit, radius: 128, speed: 64, timeValuePerTick: 100)));
    }

    [Fact]
    public void GivesAnAlreadyRequiredDropPriorityOverAnOptionalProfitableRoute()
    {
        Cell east = new(1, 0);
        Cell south = new(0, 1);
        Cell exit = new(1, 1);
        var graph = new Dictionary<Cell, Node>
        {
            [Start] = new(Right | Down, 2), [east] = new(Down, 1), [south] = new(Right, 1), [exit] = new(0, 0)
        };
        var drops = new[] { At(1, 145, -15, 250), At(2, -68, 185, 1) with { Required = true } };
        var plan = Search(Planner(graph, drops, exit, radius: 110, timeValuePerTick: 10));

        Assert.NotNull(plan);
        Assert.Equal(new[] { 2 }, plan.CoveredIds);
        Assert.Equal(new Step(south, 0), plan.Steps[0]);
        Assert.True(plan.Score < 0);
    }

    [Fact]
    public void ChargesTheExitSuffixAndPermitsAChosenSpecialDropBeyondTheOrdinaryCap()
    {
        Cell east = new(1, 0);
        Cell fartherEast = new(2, 0);
        Cell south = new(0, 1);
        Cell exit = new(0, 2);
        var graph = new Dictionary<Cell, Node>
        {
            [Start] = new(Right | Down, 2), [east] = new(Left | Right, 3), [fartherEast] = new(Left, 4),
            [south] = new(Down | Up, 1), [exit] = new(0, 0)
        };
        var prize = At(1, 125, 32);
        var ordinary = At(2, 190, 32, 300);

        Assert.Null(Search(Planner(graph, [prize, ordinary], exit, radius: 40, ordinaryDetourCap: 1)));
        var special = Search(Planner(graph, [prize with { Special = true }, ordinary], exit, radius: 40, ordinaryDetourCap: 1));
        Assert.NotNull(special);
        Assert.Equal(new Step(east, 0), Assert.Single(special.Steps));
        Assert.Equal(new[] { 1 }, special.CoveredIds);
        Assert.Equal(92, special.Score);
    }

    [Fact]
    public void BreaksEqualValueTiesUsingWalkTimeThroughTheExit()
    {
        Cell east = new(1, 0);
        Cell fartherEast = new(2, 0);
        Cell south = new(0, 1);
        Cell fartherSouth = new(0, 2);
        Cell exit = new(1, 2);
        var graph = new Dictionary<Cell, Node>
        {
            [Start] = new(Right | Down, 3), [east] = new(Right, 4), [fartherEast] = new(Down, 3),
            [new Cell(2, 1)] = new(Down, 2), [new Cell(2, 2)] = new(Left, 1),
            [south] = new(Down, 2), [fartherSouth] = new(Right, 1), [exit] = new(0, 0)
        };
        var drops = new[] { At(1, 125, 32), At(2, 8, 175) };
        var plan = Search(Planner(graph, drops, exit, radius: 40, timeValuePerTick: 0));

        Assert.NotNull(plan);
        Assert.Equal(new Step(south, 0), plan.Steps[0]);
        Assert.Equal(new[] { 2 }, plan.CoveredIds);
    }

    [Fact]
    public void StopsAtTheDeadlineAndResumesWithOneExpansionPerCall()
    {
        Cell east = new(1, 0);
        Cell south = new(0, 1);
        Cell exit = new(1, 1);
        var graph = new Dictionary<Cell, Node>
        {
            [Start] = new(Right | Down, 2), [east] = new(Down, 1), [south] = new(Right, 1), [exit] = new(0, 0)
        };
        var drops = new[] { At(1, 130, 0), At(2, 5, 135, 125) };
        int lookups = 0;
        Node? GetNode(Cell tile)
        {
            lookups++;
            return graph.TryGetValue(tile, out Node node) ? node : null;
        }

        var split = new PickupRoutePlanner(GetNode, Start, Start.Center, exit, drops, 49, 16, 1, 0);
        Assert.False(split.Advance(0, 10));
        Assert.False(split.Advance(long.MaxValue, 0));
        Assert.Equal(0, lookups);
        bool finished = false;
        for (int i = 0; !finished && i < 1000; i++)
        {
            int before = lookups;
            finished = split.Advance(long.MaxValue, 1);
            Assert.InRange(lookups - before, 0, i == 0 ? 2 : 1);
        }

        Assert.True(finished);
        var uninterrupted = Search(Planner(graph, drops, exit, radius: 49, ordinaryDetourCap: 0));
        Assert.NotNull(uninterrupted);
        Assert.NotNull(split.Best);
        Assert.Equal(uninterrupted.Steps, split.Best.Steps);
        Assert.Equal(uninterrupted.CoveredIds.OrderBy(id => id), split.Best.CoveredIds.OrderBy(id => id));
        Assert.Equal(uninterrupted.Score, split.Best.Score);
    }

    [Fact]
    public void ComparesTwoEighteenStepCorridorsWithinThePerUpdateExpansionBudget()
    {
        var scenario = LongCorridors();
        var planner = Planner(scenario.Graph, scenario.Drops, scenario.Exit, radius: 58, speed: 8, ordinaryDetourCap: 0);
        for (int frame = 0; frame < 7; frame++)
            planner.Advance(long.MaxValue, 20);

        Assert.NotNull(planner.Best);
        Assert.Equal(new Step(new Cell(0, 1), 0), planner.Best.Steps[0]);
        Assert.Equal(new[] { 2 }, planner.Best.CoveredIds);
    }

    [Fact]
    public void FindsTheIncidentalDropBeforeTheSharedTailOnEqualExitRoutes()
    {
        Cell start = new(5, 8);
        Cell exit = new(21, 8);
        var graph = new Dictionary<Cell, Node>();
        foreach (int row in new[] { 5, 11 })
        {
            var path = new List<Cell>();
            int vertical = Math.Sign(row - start.Y);
            for (int y = start.Y; y != row; y += vertical)
                path.Add(new Cell(start.X, y));
            for (int x = 5; x < 18; x++)
                path.Add(new Cell(x, row));
            for (int y = row; y != start.Y; y -= vertical)
                path.Add(new Cell(18, y));
            for (int x = 18; x <= 21; x++)
                path.Add(new Cell(x, 8));

            for (int i = 0; i < path.Count; i++)
            {
                byte edges = 0;
                if (i > 0)
                    edges |= Direction(path[i], path[i - 1]);
                if (i < path.Count - 1)
                    edges |= Direction(path[i], path[i + 1]);
                graph[path[i]] = new Node((byte)(graph.GetValueOrDefault(path[i]).DirectionMask | edges), path.Count - i - 1);
            }
        }

        Cell primary = new(20, 8);
        Cell incidental = new(11, 11);
        Drop[] drops = [At(1, primary.Center.X, primary.Center.Y, 400), At(2, incidental.Center.X, incidental.Center.Y, 25)];
        var planner = new PickupRoutePlanner(tile => graph.TryGetValue(tile, out Node node) ? node : null,
            start, start.Center, exit, drops, 128, 5.5f, 2.5, 8);

        planner.Advance(long.MaxValue, 30);
        Assert.NotNull(planner.Best);
        Assert.Equal(new Step(new Cell(5, 9), 0), planner.Best.Steps[0]);
        Assert.Contains(2, planner.Best.CoveredIds);
        for (int frame = 0; frame < 3; frame++)
            planner.Advance(long.MaxValue, 64);
        Assert.Equal(new Step(new Cell(5, 9), 0), planner.Best.Steps[0]);
        Assert.Equal(new[] { 1, 2 }, planner.Best.CoveredIds.OrderBy(id => id));

        static byte Direction(Cell from, Cell to) => to.X > from.X ? Right : to.X < from.X ? Left : to.Y > from.Y ? Down : Up;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void KeepsAWaitAlongTheExitRouteWhenItCanCollectTwoOpposingDrops(bool alreadySelected)
    {
        Cell start = new(10, 8);
        Cell exit = new(18, 8);
        Node? GetNode(Cell tile) => tile.X is >= 4 and <= 20 && tile.Y is >= 4 and <= 12
            ? new Node((byte)((tile.Y > 4 ? Up : 0) | (tile.X < 20 ? Right : 0)
                | (tile.Y < 12 ? Down : 0) | (tile.X > 4 ? Left : 0)), Math.Abs(tile.X - exit.X) + Math.Abs(tile.Y - exit.Y))
            : null;

        Drop shard = At(1, 290, 544, 400) with
        {
            Chunks = [new Chunk(new Vector2(290, 544), new Vector2(0.8f, 0))], Required = alreadySelected, Special = true
        };
        Drop iridium = At(2, 1123, 544) with { Special = true };
        var planner = new PickupRoutePlanner(GetNode, start, start.Center, exit, [shard, iridium], 384, 5.5f, 2.5, 8);
        for (int frame = 0; frame < 7; frame++)
            planner.Advance(long.MaxValue, 64);

        Assert.NotNull(planner.Best);
        Assert.Equal(new[] { 1, 2 }, planner.Best.CoveredIds.OrderBy(id => id));
        Assert.True(planner.Best.Steps[0].WaitUpdates > 0);
        Cell previous = start;
        foreach (Step step in planner.Best.Steps)
        {
            Assert.Equal(new Cell(previous.X + (step.WaitUpdates == 0 ? 1 : 0), previous.Y), step.Tile);
            previous = step.Tile;
        }
        Assert.True(planner.Best.Score >= 455);
    }

    [Theory]
    [InlineData(89f, 44f)]
    [InlineData(92f, 42f)]
    [InlineData(96f, 48f)]
    [InlineData(98f, 44f)]
    public void HandlesStandingPixelNearExitBoundaryWithSidewaysOffsetWithoutNaNOrReversal(float startX, float startY)
    {
        Cell exit = new(1, 0);
        var graph = new Dictionary<Cell, Node> { [Start] = new(Right, 1), [exit] = new(0, 0) };
        var standingPixel = new Vector2(startX, startY);
        var prize = At(1, 152, 32, 100);
        var plan = Search(new PickupRoutePlanner(tile => graph.TryGetValue(tile, out Node node) ? node : null,
            Start, standingPixel, exit, [prize], 64, 16, 1, 0));

        Assert.NotNull(plan);
        Assert.Equal(new[] { new Step(exit, 0) }, plan.Steps);
        Assert.Equal(new[] { 1 }, plan.CoveredIds);
        Assert.True(double.IsFinite(plan.Score));
        Assert.Equal(prize.Value, plan.Score);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RestoresDetourPruningAfterCollectingAllPriorityDropsWhileKeepingOnRouteOrdinaryDrops(bool required)
    {
        Cell up = new(0, -1);
        Cell priorityCell = new(1, -1);
        Cell mid = new(1, 0);
        Cell branch = new(2, 0);
        Cell detourCell = new(2, 1);
        Cell exit = new(3, 0);
        var graph = new Dictionary<Cell, Node>
        {
            [Start] = new(Up, 3),
            [up] = new(Right | Down, 4),
            [priorityCell] = new(Down | Left, 3),
            [mid] = new(Up | Right, 2),
            [branch] = new(Left | Right | Down, 1),
            [detourCell] = new(Up, 2),
            [exit] = new(Left, 0)
        };

        var drops = new[]
        {
            At(1, priorityCell.Center.X, priorityCell.Center.Y, 100) with { Special = !required, Required = required },
            At(2, branch.Center.X, branch.Center.Y, 100),
            At(3, detourCell.Center.X, detourCell.Center.Y, 5000)
        };

        var plan = Search(Planner(graph, drops, exit, radius: 32, speed: 16, timeValuePerTick: 1, ordinaryDetourCap: 0));

        Assert.NotNull(plan);
        Assert.Equal(new[] { 1, 2 }, plan.CoveredIds.OrderBy(id => id));
        Assert.Equal(new[] { new Step(up, 0), new Step(priorityCell, 0), new Step(mid, 0), new Step(branch, 0) },
            plan.Steps);
    }

    [Fact]
    public void CachesExternalGetNodeCallbacksPerCellWithinASearch()
    {
        Cell east = new(1, 0);
        Cell south = new(0, 1);
        Cell exit = new(1, 1);
        Cell deadEnd = new(2, 0);
        Cell wall = new(1, -1);
        var graph = new Dictionary<Cell, Node>
        {
            [Start] = new(Right | Down, 2),
            [east] = new(Up | Right | Down | Left, 1),
            [south] = new(Up | Right, 1),
            [exit] = new(Up | Left, 0),
            [deadEnd] = new(Left, null)
        };

        var callbackCounts = new Dictionary<Cell, int>();
        Node? CountingGetNode(Cell tile)
        {
            callbackCounts[tile] = callbackCounts.GetValueOrDefault(tile) + 1;
            return graph.TryGetValue(tile, out Node node) ? node : null;
        }

        var drops = new[]
        {
            At(1, east.Center.X, east.Center.Y, 50),
            At(2, south.Center.X, south.Center.Y, 80),
            At(3, exit.Center.X, exit.Center.Y, 100)
        };

        var plan = Search(new PickupRoutePlanner(CountingGetNode, Start, Start.Center, exit, drops, 20, 16, 1, 4));

        Assert.NotNull(plan);
        Assert.Equal(1, callbackCounts[Start]);
        Assert.Equal(1, callbackCounts[exit]);
        Assert.Equal(1, callbackCounts[wall]);
        Assert.Equal(1, callbackCounts[deadEnd]);
        Assert.All(callbackCounts, entry => Assert.Equal(1, entry.Value));
    }

    [Fact]
    public void DistinguishesCollectedSubsetsInStateKeyBeyond64Drops()
    {
        Cell upper = new(1, 0);
        Cell lower1 = new(0, 1);
        Cell lower2 = new(0, 2);
        Cell lower3 = new(1, 2);
        Cell merge = new(1, 1);
        Cell exit = new(2, 1);
        var graph = new Dictionary<Cell, Node>
        {
            [Start] = new(Right | Down, 3),
            [upper] = new(Down, 2),
            [lower1] = new(Down, 4),
            [lower2] = new(Right, 3),
            [lower3] = new(Up, 2),
            [merge] = new(Right, 1),
            [exit] = new(Left, 0)
        };

        var drops = new List<Drop>(67);
        for (int id = 1; id <= 64; id++)
            drops.Add(At(id, 2000 + id * 10, 2000, 1));
        drops.Add(At(65, upper.Center.X, upper.Center.Y, 10));
        drops.Add(At(66, lower2.Center.X, lower2.Center.Y, 300));
        drops.Add(At(67, exit.Center.X, exit.Center.Y, 100) with { Required = true });

        var plan = Search(Planner(graph, drops, exit, radius: 20, speed: 16, timeValuePerTick: 1, ordinaryDetourCap: 4));

        Assert.NotNull(plan);
        Assert.Equal(new[] { 66, 67 }, plan.CoveredIds.OrderBy(id => id));
        Assert.Equal(392, plan.Score);
    }

    private static (Dictionary<Cell, Node> Graph, IReadOnlyList<Drop> Drops, Cell Exit) LongCorridors()
    {
        Cell merge = new(16, 0);
        Cell exit = new(17, 0);
        var graph = new Dictionary<Cell, Node>
        {
            [Start] = new(Up | Down, 19), [merge] = new(Right, 1), [exit] = new(0, 0)
        };
        for (int x = 0; x <= 16; x++)
        {
            graph[new Cell(x, -1)] = new(x < 16 ? Right : Down, 18 - x);
            graph[new Cell(x, 1)] = new(x < 16 ? Right : Up, 18 - x);
        }

        var drops = new List<Drop> { At(1, 1000, -56, 65), At(2, 1000, 120, 145) };
        for (int i = 0; i < 22; i++)
            drops.Add(At(3 + i, i * 32, 224));
        return (graph, drops, exit);
    }

    private static Drop At(int id, float x, float y, double value = 100) =>
        new(id, [new Chunk(new Vector2(x, y), Vector2.Zero)], value, false, false, false, true);

    private static PickupRoutePlanner Planner(Dictionary<Cell, Node> graph, IReadOnlyList<Drop> drops, Cell? exit,
        float radius, float speed = 16, double timeValuePerTick = 1, int ordinaryDetourCap = 20) =>
        new(tile => graph.TryGetValue(tile, out Node node) ? node : null, Start, Start.Center,
            exit, drops, radius, speed, timeValuePerTick, ordinaryDetourCap);

    private static Plan? Search(PickupRoutePlanner planner)
    {
        Assert.True(planner.Advance(long.MaxValue, 100_000));
        return planner.Best;
    }
}
