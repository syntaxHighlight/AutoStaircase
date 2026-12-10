using System;
using System.Collections.Generic;
using Microsoft.Xna.Framework;
using StardewValley;
using StardewObject = StardewValley.Object;

namespace AutoStaircase;

internal static class PickaxePlanner
{
    private const double PickaxeSwingSeconds = 0.55;

    internal static Mining.PickaxeTarget? Plan(GameLocation mine, Farmer farmer, RouteMap routes, ModConfig config,
        int remainingSwings, bool requireFloorThreshold, Func<Point, int?>? toExit = null,
        Func<Point, bool>? isRejectedStand = null, double? timeValueOverride = null,
        MiningValue? valuation = null, IReadOnlyDictionary<Point, double>? precomputedStones = null)
    {
        if (remainingSwings <= 0 || farmer.Stamina <= 2 || ToolSwing.AvailablePickaxe(farmer) is not { } tool)
            return null;

        double timeValue = timeValueOverride ?? Mining.TimeValuePerSecond(mine, farmer, config);
        double walkCost = timeValue * Navigation.SecondsPerTile(farmer);
        double swingCost = timeValue * PickaxeSwingSeconds * tool.AnimationSpeedModifier;
        if (toExit?.Invoke(routes.Origin) is not int directToExit)
        {
            toExit = null;
            directToExit = 0;
        }

        MiningItemPolicy policy = config.ItemPolicy(mine);
        bool hasTargets = policy.HasTargets;
        int stopLimit = hasTargets ? 2 : BlastPlanner.MaximumStops;
        int power = Math.Max(1, Math.Max(1, tool.UpgradeLevel + 1) + tool.additionalPower.Value);
        IReadOnlyDictionary<Point, double> stones = precomputedStones
            ?? Mining.ScanStoneValues(mine, farmer, config, findExit: false, pickaxeOnly: true, valuation);

        var candidates = new List<(Point Rock, Point Stand, int Swings, double Value, int ToExit)>();
        foreach (var (tile, value) in stones)
        {
            if (!mine.Objects.TryGetValue(tile.ToVector2(), out StardewObject? stone)
                || !stone.IsBreakableStone()
                || !MineObstacle.CanBreakStone(stone, tool)
                || (!hasTargets && !Mining.IsPickaxeNode(stone.ItemId, mine)))
                continue;

            int swings = Math.Max(1, (int)Math.Ceiling((double)stone.MinutesUntilReady / power));
            double valueAfterSwing = value - swings * swingCost - timeValue * Mining.PickupSettleSeconds;
            if (swings > remainingSwings || valueAfterSwing <= 0)
                continue;

            if (toExit is null && stopLimit <= 1)
            {
                if (routes.NearestAdjacent(tile) is not Point nearest)
                    continue;
                if (isRejectedStand?.Invoke(nearest) != true)
                {
                    candidates.Add((tile, nearest, swings, valueAfterSwing, 0));
                    continue;
                }
            }

            foreach (Point direction in Navigation.Directions)
            {
                Point stand = tile + direction;
                if (routes.Distance(stand) is null || isRejectedStand?.Invoke(stand) == true)
                    continue;

                int? tail = toExit is null ? 0 : toExit(stand);
                if (tail is int exitWalk)
                    candidates.Add((tile, stand, swings, valueAfterSwing, exitWalk));
            }
        }

        Mining.PickaxeTarget? first = null;
        Point from = routes.Origin;
        double total = 0;
        int totalWalk = 0;
        int extraWalk = 0;
        for (int stop = 0; stop < stopLimit && remainingSwings > 0; stop++)
        {
            int best = -1;
            int bestWalk = 0;
            int bestExtraWalk = 0;
            double bestNet = 0;
            for (int i = 0; i < candidates.Count; i++)
            {
                var candidate = candidates[i];
                if (candidate.Swings > remainingSwings || routes.Distance(from, candidate.Stand) is not int distance)
                    continue;
                int walk = totalWalk + distance;
                int extra = DecisionRules.ExtraDistance(walk, candidate.ToExit, directToExit);
                // Charge only the detour added by this stop to the route scored so far.
                double net = candidate.Value - (extra - extraWalk) * walkCost;
                if (net > bestNet)
                {
                    best = i;
                    bestWalk = walk;
                    bestExtraWalk = extra;
                    bestNet = net;
                }
            }
            if (best < 0)
                break;

            var picked = candidates[best];
            candidates.RemoveAll(candidate => candidate.Rock == picked.Rock);
            first ??= new Mining.PickaxeTarget(picked.Rock, picked.Stand, picked.Swings, bestNet);
            total += bestNet;
            totalWalk = bestWalk;
            extraWalk = bestExtraWalk;
            remainingSwings -= picked.Swings;
            from = picked.Stand;
        }

        return first is { } target && (!requireFloorThreshold || total >= config.FloorMinimumNet)
            ? target with { Net = total } : null;
    }
}
