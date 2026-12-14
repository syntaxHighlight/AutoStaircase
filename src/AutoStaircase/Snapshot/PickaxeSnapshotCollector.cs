using System;
using System.Collections.Generic;
using Microsoft.Xna.Framework;
using StardewModdingAPI;
using StardewValley;
using StardewValley.Locations;
using StardewValley.Monsters;
using StardewValley.Objects;
using StardewValley.Tools;
using StardewObject = StardewValley.Object;

namespace AutoStaircase;

internal sealed partial class SnapshotBuilder
{
    private void CollectPickaxeCandidates(
        SnapshotInput input,
        Pickaxe pickaxe,
        RouteMap routes,
        Dictionary<Point, double> allStones,
        Dictionary<Point, double> valuableStones,
        Dictionary<Point, int> stoneIndexMap,
        double singleStoneExitProb,
        Func<Point, bool>? guaranteedExitPred,
        bool needExitSearch,
        bool searchingTreasureShaft,
        bool suppressOptionalWork,
        double moveTilesPerSecond,
        List<PickaxeActionNode> output)
    {
        GameLocation mine = input.Mine;
        ModConfig config = input.Config;
        double secondsPerSwing = ToolSwing.EstimatedSeconds(pickaxe, config.CancelPickaxeRecovery);
        double selectionSeconds = ToolControls.SelectionSeconds(input.Farmer, pickaxe);
        bool allowProfitPickaxe = !suppressOptionalWork && input.ProfitPickaxeSwings < ProfitPickaxeLimit;
        bool cinderTarget = mine is VolcanoDungeon && input.Policy.IsHarvestTarget(VolcanoDrops.CinderShardId);
        bool canExitSearch = needExitSearch && input.ExitSearches < config.FindExitAttempts;

        var profitPool = new List<(PickaxeActionNode Node, PickaxeBinding Binding, double Score)>(32);
        var exitPool = new List<(PickaxeActionNode Node, PickaxeBinding Binding, int Distance, bool Guaranteed)>(16);
        var obstaclePool = new List<(PickaxeActionNode Node, PickaxeBinding Binding, double UnlockScore)>(12);
        var back = mine.Map?.GetLayer("Back");
        int mapWidth = back?.LayerWidth ?? 0;
        int mapHeight = back?.LayerHeight ?? 0;

        bool hasUnreachableHighValueStone = false;
        if (!suppressOptionalWork && back is not null && valuableStones.Count > 0)
        {
            foreach (var (stTile, stVal) in valuableStones)
            {
                if (stVal >= 400.0 && !HasAnyReachableNeighbor(stTile, routes))
                {
                    hasUnreachableHighValueStone = true;
                    break;
                }
            }
        }

        foreach (var (tile, _) in allStones)
        {
            if (!mine.Objects.TryGetValue(tile.ToVector2(), out StardewObject? stone)
                || !stone.IsBreakableStone()
                || !MineObstacle.CanBreakStone(stone, pickaxe))
                continue;

            Point? bestStand = null;
            int bestDist = int.MaxValue;
            for (int d = 0; d < Navigation.Directions.Length; d++)
            {
                Point stand = tile + Navigation.Directions[d];
                if (input.IsRejectedStand(stand) || input.IsRejectedPickaxe((tile, stand)))
                    continue;
                if (routes.Distance(stand) is int dist && dist < bestDist)
                {
                    bestDist = dist;
                    bestStand = stand;
                }
            }

            if (bestStand is not Point approach)
                continue;

            int swings = EstimatePickaxeSwings(stone, pickaxe);
            double actionSeconds = selectionSeconds + swings * secondsPerSwing;
            int stoneIdx = stoneIndexMap.GetValueOrDefault(tile, -1);
            double value = valuableStones.GetValueOrDefault(tile, 0.0);
            bool isCinder = VolcanoDrops.IsCinderShardNode(stone.ItemId);
            bool guaranteedExit = guaranteedExitPred is not null && guaranteedExitPred(tile);

            // A. Profit ore / Cinder Shard pickaxe node.
            bool focusTargetsOnly = config.Goal == MiningGoal.TargetItems && input.Policy.HasTargets;
            if ((allowProfitPickaxe || isCinder) && (isCinder && cinderTarget || (value > 0.0 && (focusTargetsOnly || Mining.IsPickaxeNode(stone.ItemId, mine)))))
            {
                double effectiveVal = isCinder && cinderTarget ? Math.Max(value, 650.0) : value;
                var node = new PickaxeActionNode(
                    Id: 0, ToGrid(tile), ToGrid(approach), swings, actionSeconds, effectiveVal,
                    stoneIdx, singleStoneExitProb, guaranteedExit, UnlocksClusterValue: 0.0,
                    IsObstacleClear: false, IsCinderShard: isCinder);
                var purpose = isCinder && cinderTarget ? PickaxePurpose.VolcanoShard : PickaxePurpose.Profit;
                double rank = effectiveVal - (bestDist / moveTilesPerSecond + actionSeconds + Mining.PickupSettleSeconds)
                    * input.ValuePerSecond + (guaranteedExit ? 4000.0 : 0.0);
                profitPool.Add((node, new PickaxeBinding(tile, approach, purpose), rank));
            }
            // B. Exit-search or Treasure-shaft pickaxe node.
            else if (canExitSearch || searchingTreasureShaft || guaranteedExit)
            {
                var node = new PickaxeActionNode(
                    Id: 0, ToGrid(tile), ToGrid(approach), swings, actionSeconds, value,
                    stoneIdx, singleStoneExitProb, guaranteedExit, UnlocksClusterValue: 0.0,
                    IsObstacleClear: false, IsCinderShard: isCinder);
                var purpose = searchingTreasureShaft ? PickaxePurpose.TreasureShaft : PickaxePurpose.Exit;
                exitPool.Add((node, new PickaxeBinding(tile, approach, purpose), bestDist, guaranteedExit));
            }

            // C. 1-tile obstacle clear unlocking unreachable high-value cluster (>= 400g).
            if (hasUnreachableHighValueStone && bestDist <= 14 && swings <= 3)
            {
                double unlocked = EstimateUnlockedClusterValue(mine, tile, approach, routes, valuableStones,
                    mapWidth, mapHeight, back!, secondsPerSwing, moveTilesPerSecond, input.ValuePerSecond, out int clusterId);
                if (unlocked >= 400.0)
                {
                    var node = new PickaxeActionNode(
                        Id: 0, ToGrid(tile), ToGrid(approach), swings, actionSeconds, value,
                        stoneIdx, singleStoneExitProb, guaranteedExit, UnlocksClusterValue: unlocked,
                        IsObstacleClear: true, IsCinderShard: isCinder, UnlockedClusterId: clusterId);
                    obstaclePool.Add((node, new PickaxeBinding(tile, approach, PickaxePurpose.ObstacleClear),
                        unlocked / Math.Max(1.0, swings + bestDist * 0.5)));
                }
            }
        }

        // When zero-value ordinary stones were omitted from allStones (e.g. existing exit + targeted harvest),
        // scan boundary breakable ordinary stones blocking unreachable high-value target ore clusters.
        if (hasUnreachableHighValueStone && !needExitSearch && !searchingTreasureShaft && back is not null)
        {
            var unreachableValuable = new Dictionary<GridPoint, double>();
            foreach (var (stTile, stVal) in valuableStones)
            {
                if (stVal >= 400.0)
                    unreachableValuable[ToGrid(stTile)] = stVal;
            }

            List<GridPoint> boundaryStones = ObstacleClearScanner.FindBoundaryObstacles(
                unreachableValuable,
                isReachable: g => routes.Distance(new Point(g.X, g.Y)).HasValue,
                isBreakableStone: g =>
                {
                    var p = new Point(g.X, g.Y);
                    return !reservedStones.Contains(p)
                        && mine.Objects.TryGetValue(p.ToVector2(), out StardewObject? obj)
                        && obj.IsBreakableStone()
                        && MineObstacle.CanBreakStone(obj, pickaxe);
                },
                isPassableUnreachable: g =>
                {
                    if (back.Tiles[g.X, g.Y] is null)
                        return false;
                    return !mine.Objects.TryGetValue(new Vector2(g.X, g.Y), out StardewObject? obj) || obj.isPassable();
                },
                mapWidth,
                mapHeight);

            for (int i = 0; i < boundaryStones.Count; i++)
            {
                var tile = new Point(boundaryStones[i].X, boundaryStones[i].Y);
                if (allStones.ContainsKey(tile))
                    continue;
                if (!mine.Objects.TryGetValue(tile.ToVector2(), out StardewObject? stone))
                    continue;

                Point? bestStand = null;
                int bestDist = int.MaxValue;
                for (int d = 0; d < Navigation.Directions.Length; d++)
                {
                    Point stand = tile + Navigation.Directions[d];
                    if (input.IsRejectedStand(stand) || input.IsRejectedPickaxe((tile, stand)))
                        continue;
                    if (routes.Distance(stand) is int dist && dist < bestDist)
                    {
                        bestDist = dist;
                        bestStand = stand;
                    }
                }

                if (bestStand is not Point approach || bestDist > 14)
                    continue;

                int swings = EstimatePickaxeSwings(stone, pickaxe);
                if (swings > 3)
                    continue;

                double unlocked = EstimateUnlockedClusterValue(mine, tile, approach, routes, valuableStones,
                    mapWidth, mapHeight, back, secondsPerSwing, moveTilesPerSecond, input.ValuePerSecond, out int clusterId);
                if (unlocked >= 400.0)
                {
                    double actionSeconds = selectionSeconds + swings * secondsPerSwing;
                    bool guaranteedExit = guaranteedExitPred is not null && guaranteedExitPred(tile);
                    var node = new PickaxeActionNode(
                        Id: 0, ToGrid(tile), ToGrid(approach), swings, actionSeconds, Value: 0.0,
                        StoneIndex: -1, singleStoneExitProb, guaranteedExit, UnlocksClusterValue: unlocked,
                        IsObstacleClear: true, IsCinderShard: false, UnlockedClusterId: clusterId);
                    obstaclePool.Add((node, new PickaxeBinding(tile, approach, PickaxePurpose.ObstacleClear),
                        unlocked / Math.Max(1.0, swings + bestDist * 0.5)));
                }
            }
        }

        // Emit top profit pickaxes
        if (profitPool.Count > 0)
        {
            profitPool.Sort(static (a, b) => b.Score.CompareTo(a.Score));
            int count = Math.Min(MaxProfitPickaxeCandidates, profitPool.Count);
            for (int i = 0; i < count; i++)
            {
                var entry = profitPool[i];
                int id = AllocateId(MakePickaxeId(entry.Binding.Rock, entry.Binding.Stand, (int)entry.Binding.Purpose));
                output.Add(entry.Node with { Id = id });
                bindings.Pickaxes[id] = entry.Binding;
            }
        }

        // Emit top exit/treasure pickaxes
        if (exitPool.Count > 0)
        {
            exitPool.Sort(static (a, b) =>
            {
                int g = b.Guaranteed.CompareTo(a.Guaranteed);
                return g != 0 ? g : a.Distance.CompareTo(b.Distance);
            });
            int count = Math.Min(MaxExitPickaxeCandidates, exitPool.Count);
            for (int i = 0; i < count; i++)
            {
                var entry = exitPool[i];
                int id = AllocateId(MakePickaxeId(entry.Binding.Rock, entry.Binding.Stand, (int)entry.Binding.Purpose));
                output.Add(entry.Node with { Id = id });
                bindings.Pickaxes[id] = entry.Binding;
            }
        }

        // Emit top 1-tile obstacle clears
        if (obstaclePool.Count > 0)
        {
            obstaclePool.Sort(static (a, b) => b.UnlockScore.CompareTo(a.UnlockScore));
            int count = Math.Min(MaxObstacleClearCandidates, obstaclePool.Count);
            for (int i = 0; i < count; i++)
            {
                var entry = obstaclePool[i];
                int id = AllocateId(MakePickaxeId(entry.Binding.Rock, entry.Binding.Stand, (int)entry.Binding.Purpose));
                output.Add(entry.Node with { Id = id });
                bindings.Pickaxes[id] = entry.Binding;
            }
        }
    }

    private double EstimateUnlockedClusterValue(
        GameLocation mine,
        Point rock,
        Point stand,
        RouteMap routes,
        Dictionary<Point, double> valuableStones,
        int mapWidth,
        int mapHeight,
        xTile.Layers.Layer back,
        double secondsPerSwing,
        double moveTilesPerSecond,
        double valuePerSecond,
        out int clusterId)
    {
        clusterId = 0;
        obstacleFloodQueue.Clear();
        obstacleFloodVisited.Clear();
        obstacleFloodVisited.Add(rock);
        obstacleFloodVisited.Add(stand);

        bool hasUnreachableSeed = false;
        for (int d = 0; d < Navigation.Directions.Length; d++)
        {
            Point nb = rock + Navigation.Directions[d];
            if (nb == stand || (uint)nb.X >= (uint)mapWidth || (uint)nb.Y >= (uint)mapHeight)
                continue;
            if (routes.Distance(nb).HasValue)
                continue;
            if (back.Tiles[nb.X, nb.Y] is null)
                continue;

            hasUnreachableSeed = true;
            if (obstacleFloodVisited.Add(nb))
                obstacleFloodQueue.Enqueue(nb);
        }

        if (!hasUnreachableSeed)
            return 0.0;

        double unlockedValue = 0.0;
        int unlockedCount = 0;
        int minClusterKey = int.MaxValue;
        int visitedCount = 0;
        const int maxFloodNodes = 16;

        while (obstacleFloodQueue.Count > 0 && visitedCount < maxFloodNodes)
        {
            Point cur = obstacleFloodQueue.Dequeue();
            visitedCount++;

            if (valuableStones.TryGetValue(cur, out double stoneVal))
            {
                // Count value only if this stone has no reachable adjacent stand in current routes.
                if (!HasAnyReachableNeighbor(cur, routes))
                {
                    unlockedValue += stoneVal;
                    unlockedCount++;
                    int key = cur.Y * mapWidth + cur.X;
                    if (key < minClusterKey)
                        minClusterKey = key;
                }
                continue;
            }

            if (mine.Objects.TryGetValue(cur.ToVector2(), out StardewObject? obj) && !obj.isPassable())
                continue;

            for (int d = 0; d < Navigation.Directions.Length; d++)
            {
                Point next = cur + Navigation.Directions[d];
                if ((uint)next.X >= (uint)mapWidth || (uint)next.Y >= (uint)mapHeight)
                    continue;
                if (routes.Distance(next).HasValue || back.Tiles[next.X, next.Y] is null)
                    continue;
                if (obstacleFloodVisited.Add(next))
                    obstacleFloodQueue.Enqueue(next);
            }
        }

        if (unlockedCount == 0)
            return 0.0;

        clusterId = minClusterKey;
        double harvestSeconds = unlockedCount * (secondsPerSwing * 2.0 + 1.0 / Math.Max(1.0, moveTilesPerSecond));
        return Math.Max(0.0, unlockedValue - harvestSeconds * valuePerSecond);
    }

    private static bool HasAnyReachableNeighbor(Point tile, RouteMap routes)
    {
        for (int d = 0; d < Navigation.Directions.Length; d++)
        {
            if (routes.Distance(tile + Navigation.Directions[d]).HasValue)
                return true;
        }
        return false;
    }

    private void CollectBlockingMineObstacle(
        MineShaft shaft,
        SnapshotInput input,
        RouteMap routes,
        bool hasStairPlacement,
        int planningHealth,
        List<PickaxeActionNode> pickaxeNodes,
        List<BlastActionNode> blastNodes)
    {
        var approaches = new HashSet<Point>();
        foreach (MineExit exit in Stairs.GetExits(shaft))
        {
            if (exit.IsShaft && (!input.Config.AutoShafts || !MineExpedition.IsSkullCavern(shaft)))
                continue;
            for (int d = 0; d < Adjacent8.Length; d++)
            {
                Point cand = exit.Tile + Adjacent8[d];
                if (!input.IsRejectedStand(cand))
                    approaches.Add(cand);
            }
        }

        var goalPriorities = new List<Func<Point, bool>>(2);
        if (approaches.Count > 0)
            goalPriorities.Add(approaches.Contains);
        if (!hasStairPlacement && Stairs.Has(input.Farmer) && shaft.shouldCreateLadderOnThisLevel())
        {
            goalPriorities.Add(tile => !input.IsRejectedStand(tile)
                && FindPlacementBeside(shaft, input.Farmer, tile, input.IsRejectedPlacement).HasValue);
        }

        if (goalPriorities.Count == 0)
            return;

        TryCollectObstacleForGoals(shaft, input, routes, goalPriorities, planningHealth,
            pickaxeNodes, blastNodes, unlockValue: 3500.0);
    }

    private bool TryCollectObstacleForGoals(
        MineShaft shaft,
        SnapshotInput input,
        RouteMap routes,
        IReadOnlyList<Func<Point, bool>> goalPriorities,
        int planningHealth,
        List<PickaxeActionNode> pickaxeNodes,
        List<BlastActionNode> blastNodes,
        double unlockValue)
    {
        int remainingBlasts = Math.Max(0, input.Config.BombsPerFloor - input.BombsUsed);
        var obstacles = MineObstacle.Find(shaft, input.Farmer, allowBlast: input.AllowBlasts && remainingBlasts > 0);
        if (obstacles.Count == 0)
            return false;

        MineObstacle.Approach? blocked = input.Motion.Navigation.FindBlockingObstacle(
            shaft, input.Farmer, routes, obstacles, goalPriorities,
            input.IsRejectedStand,
            path => input.IsRejectedPickaxe((path.Tile, path.Stand)),
            allowsCrossing: null);

        if (blocked is not { } route)
            return false;

        if (route.Obstacle.Tool is not null)
        {
            double swingSeconds = route.Obstacle.Tool is Pickaxe pickaxe
                ? ToolSwing.EstimatedSeconds(pickaxe, input.Config.CancelPickaxeRecovery) : 0.52;
            int id = AllocateId(MakePickaxeId(route.Tile, route.Stand, purposeCode: 5));
            pickaxeNodes.Add(new PickaxeActionNode(
                id,
                ToGrid(route.Tile),
                ToGrid(route.Stand),
                Swings: 2,
                ActionSeconds: 2 * swingSeconds + ToolControls.SelectionSeconds(input.Farmer, route.Obstacle.Tool),
                Value: 0.0,
                StoneIndex: -1,
                ExitCreationProbability: 1.0,
                GuaranteedExit: true,
                UnlocksClusterValue: unlockValue,
                IsObstacleClear: true,
                IsCinderShard: false));
            bindings.Pickaxes[id] = new PickaxeBinding(route.Tile, route.Stand, PickaxePurpose.ObstacleClear, route);
            return true;
        }

        // Unbreakable by pickaxe: try placing a bomb that covers route.Tile.
        if (input.AllowBlasts && remainingBlasts > 0 && Mining.CanPlaceBomb(shaft, input.Farmer))
        {
            for (int b = 0; b < Mining.BlastTypes.Length; b++)
            {
                var (itemId, radius) = Mining.BlastTypes[b];
                if (itemId == Mining.ExplosiveAmmo || Mining.FindBomb(input.Farmer, itemId) is not { } bomb)
                    continue;

                Point center = route.Stand;
                if (!bomb.canBePlacedHere(shaft, center.ToVector2()))
                    continue;

                int dmg = Mining.BlastDamage(input.Farmer, radius);
                bool canTank = dmg == 0 || (input.Config.AllowTankBombs
                    && DecisionRules.CanAcceptDamage(planningHealth, dmg, input.Config.MinimumBombHealth));
                Point? retreat = canTank ? null : Mining.FindRetreat(routes, input.Farmer, route.Stand, center, radius);
                if (!canTank && retreat is null)
                    continue;

                int id = AllocateId(MakeBlastId(center, route.Stand, itemCode: 8));
                blastNodes.Add(new BlastActionNode(
                    id, ToGrid(center), ToGrid(route.Stand), ToGrid(retreat ?? route.Stand),
                    itemId, input.Config.BombCost(itemId), canTank ? dmg : 0,
                    Mining.BombFuseSeconds, 0.18 + ToolControls.SelectionSeconds(input.Farmer, bomb), false, 0, 0, Array.Empty<int>(),
                    ToGrid(center), ExitCreationProbability: 0.0, GuaranteedExit: false, CanOverlapFuse: canTank,
                    BonusValue: unlockValue, IsMandatory: true));
                bindings.Blasts[id] = new BlastBinding(
                    new Mining.Candidate(route.Stand, center, retreat, itemId, RouteRock: route.Tile),
                    IsFindExit: true);
                return true;
            }
        }

        return false;
    }

    private static MenuTiming PickupMenu(int clicks) => new(
        MenuBatch.Cost(clicks, false, !Context.IsMultiplayer, TimeCost.Minimum),
        MenuBatch.Cost(clicks, false, !Context.IsMultiplayer, TimeCost.Maximum));
}
