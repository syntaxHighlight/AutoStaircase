using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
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
    private void CollectVolcanoMainPath(
        VolcanoDungeon volcano,
        SnapshotInput input,
        RouteMap routes,
        List<VolcanoNode> volcanoNodes,
        ref bool hasExistingExit)
    {
        VolcanoTraversal.Action? action = VolcanoTraversal.Plan(
            volcano,
            input.Farmer,
            routes,
            input.IsRejectedStand,
            allowRock: true,
            allowCombat: FloorCombat.HasMelee(input.Farmer),
            rejectAction: a => input.IsRejectedVolcanoAction((a.Kind, a.Stand, a.Tile)));

        if (action is null)
            return;

        if (action.Kind == VolcanoTraversal.ActionKind.Exit)
            hasExistingExit = true;

        AddVolcanoTraversalNode(action, VolcanoGoalKind.Exit, value: 0.0,
            advancesMainPath: true, requiredForExit: true, volcanoNodes);
    }

    private void CollectVolcanoForage(
        VolcanoDungeon volcano,
        SnapshotInput input,
        RouteMap routes,
        List<VolcanoNode> volcanoNodes)
    {
        const string dragonToothId = VolcanoDrops.DragonToothId;
        ItemHandling? handling = input.Policy.HandlingFor(dragonToothId);
        bool focusTargetsOnly = input.Config.Goal == MiningGoal.TargetItems && input.Policy.HasTargets;
        if (handling == ItemHandling.Discard || (focusTargetsOnly && handling is null))
            return;

        bool isTarget = MiningItemPolicy.Includes(handling, ItemHandling.Target);
        double unitValue = isTarget
            ? Math.Max(input.Valuation.HarvestScore(dragonToothId), input.Valuation.Get(dragonToothId))
            : input.Valuation.Get(dragonToothId);
        if (!isTarget && unitValue <= 0)
            return;

        foreach (var (pos, item) in volcano.Objects.Pairs)
        {
            if (item.QualifiedItemId != dragonToothId || !item.IsSpawnedObject)
                continue;

            Point tile = pos.ToPoint();
            if (input.IsSkippedForage(tile))
                continue;

            Point? stand = FindNearestApproach8(input.Farmer, tile, routes, input.IsRejectedStand);
            if (stand is not Point approach)
                continue;

            double value = unitValue * item.Stack + (isTarget ? 1200.0 : 0.0);
            if (InventoryCleanup.ReplacementCost(input, dragonToothId, value) is not double replacement)
                continue;
            value -= replacement;
            int id = AllocateId((6 << 24) | (15 << 20) | ((tile.X & 0xFF) << 12) | ((tile.Y & 0xFF) << 4)
                | (EncodeStandDirection(tile, approach) & 0xF));
            volcanoNodes.Add(new VolcanoNode(
                id,
                VolcanoActionKind.Forage,
                ToGrid(tile),
                ToGrid(approach),
                Direction: 0,
                ChargeLevel: 0,
                ActionSeconds: 0.25,
                Value: value,
                AdvancesMainPath: false,
                RequiredForExit: false));
            bindings.VolcanoActions[id] = new VolcanoBinding(null, tile, VolcanoGoalKind.Forage);
        }
    }

    private void CollectVolcanoCinderShardObstruction(
        VolcanoDungeon volcano,
        SnapshotInput input,
        RouteMap routes,
        List<VolcanoNode> volcanoNodes)
    {
        var shardTiles = new HashSet<Point>();
        bool anyDirectlyReachable = false;
        foreach (var (pos, obj) in volcano.Objects.Pairs)
        {
            if (!VolcanoDrops.IsCinderShardNode(obj.ItemId) || !obj.IsBreakableStone())
                continue;
            Point tile = pos.ToPoint();
            shardTiles.Add(tile);
            if (!anyDirectlyReachable)
            {
                for (int d = 0; d < Navigation.Directions.Length; d++)
                {
                    Point stand = tile + Navigation.Directions[d];
                    if (routes.Distance(stand).HasValue && !input.IsRejectedStand(stand)
                        && !input.IsRejectedPickaxe((tile, stand)))
                    {
                        anyDirectlyReachable = true;
                        break;
                    }
                }
            }
        }

        if (shardTiles.Count == 0 || anyDirectlyReachable)
            return;

        var approaches = new HashSet<Point>();
        foreach (Point tile in shardTiles)
        {
            for (int d = 0; d < Navigation.Directions.Length; d++)
            {
                Point approach = tile + Navigation.Directions[d];
                if (!shardTiles.Contains(approach) && !input.IsRejectedStand(approach)
                    && !input.IsRejectedPickaxe((tile, approach)))
                    approaches.Add(approach);
            }
        }

        if (approaches.Count > 0 && VolcanoTraversal.PlanObstruction(volcano, input.Farmer, routes, approaches,
            input.IsRejectedStand, allowRock: input.ExitSearches < input.Config.FindExitAttempts,
            allowCombat: FloorCombat.HasMelee(input.Farmer),
            rejectAction: a => input.IsRejectedVolcanoAction((a.Kind, a.Stand, a.Tile))) is { } action)
        {
            double shardVal = Math.Max(400.0, input.Valuation.HarvestScore(VolcanoDrops.CinderShardId) * 2.5);
            AddVolcanoTraversalNode(action, VolcanoGoalKind.CinderShards, value: shardVal,
                advancesMainPath: false, requiredForExit: false, volcanoNodes);
        }
    }

    private void AddVolcanoTraversalNode(
        VolcanoTraversal.Action action,
        VolcanoGoalKind goal,
        double value,
        bool advancesMainPath,
        bool requiredForExit,
        List<VolcanoNode> volcanoNodes)
    {
        VolcanoActionKind kind = action.Kind switch
        {
            VolcanoTraversal.ActionKind.Exit => VolcanoActionKind.ExitWarp,
            VolcanoTraversal.ActionKind.CoolLava or VolcanoTraversal.ActionKind.RefillWater => VolcanoActionKind.WaterLava,
            _ => VolcanoActionKind.PressButton
        };

        int dir = Array.IndexOf(Navigation.Directions, action.Tile - action.Stand);
        int kindCode = (int)action.Kind;
        int id = AllocateId((6 << 24) | ((kindCode & 0xF) << 20) | ((action.Tile.X & 0xFF) << 12) | ((action.Tile.Y & 0xFF) << 4)
            | (EncodeStandDirection(action.Tile, action.Stand) & 0xF));
        volcanoNodes.Add(new VolcanoNode(
            id,
            kind,
            ToGrid(action.Tile),
            ToGrid(action.Stand),
            Math.Max(0, dir),
            action.WaterPower,
            action.EstimatedSeconds,
            value,
            advancesMainPath,
            requiredForExit));
        bindings.VolcanoActions[id] = new VolcanoBinding(action, null, goal);
    }

    private static Dictionary<Point, double> BuildBreakableStoneMap(
        GameLocation mine,
        Dictionary<Point, double> valuableStones,
        HashSet<Point> reserved,
        bool includeZeroValue)
    {
        if (!includeZeroValue)
            return valuableStones;

        var all = new Dictionary<Point, double>(valuableStones);
        foreach (var pair in mine.Objects.Pairs)
        {
            if (!pair.Value.IsBreakableStone())
                continue;
            Point tile = pair.Key.ToPoint();
            if (!reserved.Contains(tile))
                all.TryAdd(tile, 0.0);
        }
        return all;
    }

    private static double ComputeSingleStoneExitProb(GameLocation mine, Farmer farmer)
    {
        if (mine is not MineShaft shaft || shaft.ladderHasSpawned
            || shaft.mustKillAllMonstersToAdvance() || !shaft.shouldCreateLadderOnThisLevel())
            return 0.0;

        int stonesAfterBreak = Math.Max(1, shaft.stonesLeftOnThisLevel - 1);
        double chance = 0.02 + 1.0 / stonesAfterBreak + farmer.LuckLevel / 100.0 + Game1.player.DailyLuck / 5.0;
        if (shaft.EnemyCount == 0)
            chance += 0.04;
        if (farmer.hasBuff("dwarfStatue_1"))
            chance *= 1.25;
        return Math.Clamp(chance, 0.0, 1.0);
    }

    private void CollectLootClusters(
        SnapshotInput input,
        RouteMap routes,
        int pickupRadiusPixels,
        int ringClicks,
        List<LootClusterNode> output,
        out int freeSlots)
    {
        freeSlots = 0;
        input.Loot.CollectDrops(
            input.Mine,
            input.Farmer,
            input.Policy,
            input.Valuation,
            input.ChestRewards,
            pickupRadiusPixels,
            chestRewardsOnly: input.ReachedTarget,
            allowRecovery: input.AllowRecovery,
            dropBuffer,
            input.Holdings);

        if (dropBuffer.Count == 0)
            return;

        if (input.DescendFirst)
        {
            for (int i = dropBuffer.Count - 1; i >= 0; i--)
            {
                if (!dropBuffer[i].Required)
                    dropBuffer.RemoveAt(i);
            }
            if (dropBuffer.Count == 0)
                return;
        }

        Farmer farmer = input.Farmer;
        int standingRadius = Math.Max(32, pickupRadiusPixels - Math.Max(Navigation.CenterTolerance, 24));
        int clusterRadiusSq = standingRadius * standingRadius;
        var assigned = new bool[dropBuffer.Count];
        PickupStack[]? competing = Loot.CompetingStacks(farmer, dropBuffer, out freeSlots);

        for (int i = 0; i < dropBuffer.Count; i++)
        {
            if (assigned[i])
                continue;

            LootDrop seed = dropBuffer[i];
            assigned[i] = true;
            if (seed.Recovery && input.ActiveBlasts.Count > 0)
                continue;

            PickupStack stack = competing?[i] ?? default;
            var clusterDrops = new List<LootDrop>(4) { seed };
            Vector2 centroid = seed.Geometry.Center;
            bool allInMagnetRange = seed.InMagnetRange;
            bool approach = input.Loot.ShouldApproach(seed.Debris);
            Point? standTile = FindLootStandTile(routes, centroid, standingRadius, input.IsRejectedStand,
                seed.Recovery ? (input.Mine, seed.Debris, pickupRadiusPixels) : null, preferClosest: approach);
            if (standTile is null && (!allInMagnetRange || seed.Recovery))
                continue;

            // A centroid within reach does not imply every pile is within reach.
            // Keep a common stand, or leave the new pile available for a later stop.
            for (int j = i + 1; !approach && seed.CanAccept && stack.Quantity == 0 && j < dropBuffer.Count; j++)
            {
                LootDrop next = dropBuffer[j];
                if (assigned[j] || input.Loot.ShouldApproach(next.Debris) || !next.CanAccept || competing?[j].Quantity > 0
                    || Vector2.DistanceSquared(centroid, next.Geometry.Center) > clusterRadiusSq)
                    continue;

                Vector2 combined = (centroid * clusterDrops.Count + next.Geometry.Center) / (clusterDrops.Count + 1);
                clusterDrops.Add(next);
                if (standTile is not Point previous || !PullTracker.CanPullFrom(next, Navigation.TileCenter(previous), standingRadius))
                {
                    Point? shared = FindLootStandTile(routes, combined, standingRadius, input.IsRejectedStand,
                        drops: clusterDrops);
                    if (shared is null && !(allInMagnetRange && next.InMagnetRange))
                    {
                        clusterDrops.RemoveAt(clusterDrops.Count - 1);
                        continue;
                    }
                    standTile = shared;
                }
                assigned[j] = true;
                centroid = combined;
                allInMagnetRange &= next.InMagnetRange;
            }
            Point stand = standTile ?? farmer.TilePoint;

            double totalValue = 0.0;
            bool priority = false;
            bool required = false;
            bool special = false;
            bool allCanAccept = true;
            var debrisArray = new Debris[clusterDrops.Count];
            var idSet = new HashSet<string>(StringComparer.Ordinal);

            for (int k = 0; k < clusterDrops.Count; k++)
            {
                LootDrop d = clusterDrops[k];
                debrisArray[k] = d.Debris;
                idSet.Add(d.ItemInfo.QualifiedItemId);
                totalValue += d.Value;
                priority |= d.Special;
                required |= d.Required;
                special |= d.Special;
                if (!d.CanAccept)
                    allCanAccept = false;
            }

            // Skip only trivial distant clutter; keep nearby or in-magnet-range drops so blasted scatter is evaluated by the planner.
            if (!seed.Recovery && !required && !priority && !special && !allInMagnetRange
                && seed.DistanceHere > 3 * TileSize && input.ValuePerSecond > 0.0)
            {
                double minClusterValue = Math.Min(40.0, input.ValuePerSecond * 0.05);
                if (totalValue < minClusterValue)
                    continue;
            }

            // Blocked drops are separate candidates: at most one replacement before replanning.
            int clicks = 0;
            bool canMakeRoom = allCanAccept;
            if (!allCanAccept && InventoryCleanup.ReplacementCost(input, seed, idSet, out double menuCost) is double cost)
            {
                canMakeRoom = true;
                totalValue -= cost - menuCost;
                clicks = seed.Recovery ? 3 : 2;
            }

            // If non-required drops cannot fit and cannot make room, skip rather than stalling.
            if (!allCanAccept && !canMakeRoom && !required)
                continue;

            int id = AllocateId((3 << 24) | ((stand.X & 0xFFF) << 12) | (stand.Y & 0xFFF));
            MenuTiming menu = PickupMenu(clicks);
            MenuTiming withRings = PickupMenu(clicks + ringClicks);
            bool pullInMenu = seed.Recovery && !Context.IsMultiplayer;
            if (pullInMenu)
            {
                menu = menu.Observe(0, Mining.PickupSettleSeconds, clockRunning: false);
                withRings = withRings.Observe(0, Mining.PickupSettleSeconds, clockRunning: false);
            }
            output.Add(new LootClusterNode(
                id,
                ToGrid(stand),
                totalValue,
                priority,
                required,
                special,
                PullSeconds: pullInMenu ? 0 : Mining.PickupSettleSeconds,
                CanAccept: allCanAccept,
                CanMakeRoom: canMakeRoom,
                Menu: menu,
                WithRingChange: withRings,
                Stack: stack));

            var itemIds = new string[idSet.Count];
            idSet.CopyTo(itemIds);
            bindings.Loot[id] = new LootBinding(stand, debrisArray, itemIds, required, special);
        }
    }

    private static Point? FindLootStandTile(
        RouteMap routes,
        Vector2 centroid,
        int standingRadius,
        Func<Point, bool> isRejectedStand,
        (GameLocation Location, Debris Target, int Radius)? recovery = null,
        List<LootDrop>? drops = null, bool preferClosest = false)
    {
        // Bound tile centers in pixels. A pile on a tile edge can reach an extra row or column.
        int minX = (int)MathF.Ceiling((centroid.X - standingRadius - TileSize / 2) / TileSize);
        int maxX = (int)MathF.Floor((centroid.X + standingRadius - TileSize / 2) / TileSize);
        int minY = (int)MathF.Ceiling((centroid.Y - standingRadius - TileSize / 2) / TileSize);
        int maxY = (int)MathF.Floor((centroid.Y + standingRadius - TileSize / 2) / TileSize);
        Point? best = null;
        int bestDist = int.MaxValue;
        float bestPixelDistSq = float.PositiveInfinity;

        for (int y = minY; y <= maxY; y++)
        {
            for (int x = minX; x <= maxX; x++)
            {
                Point cand = new(x, y);
                if (isRejectedStand(cand) || routes.Distance(cand) is not int walkDist)
                    continue;

                Point tileCenter = Navigation.TileCenter(cand);
                if (drops is not null && !CoversAll(drops, tileCenter, standingRadius))
                    continue;
                if (recovery is { } r && !CanIsolate(r.Location, r.Target, tileCenter, r.Radius))
                    continue;

                float pixDistSq = Vector2.DistanceSquared(centroid, tileCenter.ToVector2());
                if (preferClosest
                    ? (pixDistSq, walkDist).CompareTo((bestPixelDistSq, bestDist)) < 0
                    : (walkDist, pixDistSq).CompareTo((bestDist, bestPixelDistSq)) < 0)
                {
                    bestDist = walkDist;
                    bestPixelDistSq = pixDistSq;
                    best = cand;
                }
            }
        }

        return best;
    }

    private static bool CoversAll(List<LootDrop> drops, Point position, int radius)
    {
        foreach (LootDrop drop in drops)
            if (!PullTracker.CanPullFrom(drop, position, radius))
                return false;
        return true;
    }

    private static bool CanIsolate(GameLocation location, Debris target, Point standing, int radius)
    {
        foreach (Debris other in location.debris)
        {
            if (!ReferenceEquals(other, target) && other.Chunks.Count > 0
                && (other.isEssentialItem() || PullTracker.IsInRange(PullTracker.GetGeometry(other).Center, standing, radius)))
                return false;
        }
        return true;
    }

    private void CollectCombatTargets(
        SnapshotInput input,
        RouteMap routes,
        Mining.InventoryStock stock,
        bool mustClearMonsters,
        bool needExitSearch,
        List<CombatTargetNode> combatNodes,
        List<VolcanoNode> volcanoNodes)
    {
        GameLocation mine = input.Mine;
        Farmer farmer = input.Farmer;
        ModConfig config = input.Config;

        bool CanBombMummy() => input.AllowBlasts && input.BombsUsed < config.BombsPerFloor
            && (stock.TotalBombs > 0 || stock.TotalAmmo > 0);

        var addedMonsters = new HashSet<Monster>();

        // 1. Priority monsters / Special slimes
        if (input.ActiveBlasts.Count == 0 && (config.PrioritizeSpecialSlimes || config.PriorityMonsterNames.Length > 0))
        {
            if (FloorCombat.FindPursuit(mine, farmer, () => routes, config, input.AttemptedMonsters,
                CanBombMummy, dragonToothOnly: false) is { } pursuit)
            {
                if (TryAddLavaLurkCooling(mine, input, routes, pursuit, value: 3600.0, volcanoNodes))
                {
                    addedMonsters.Add(pursuit.Monster);
                }
                else
                {
                    AddCombatNode(pursuit.Monster, pursuit.Stand, priority: true, required: false, value: 3500.0,
                        pursuit.LurkApproach, combatNodes, addedMonsters);
                }
            }
        }

        // 2. Volcano Lava Lurk for Dragon Tooth harvest target
        if (mine is VolcanoDungeon && input.ActiveBlasts.Count == 0 && !input.DescendFirst
            && input.Policy.IsHarvestTarget(VolcanoDrops.DragonToothId))
        {
            if (FloorCombat.FindPursuit(mine, farmer, () => routes, config, input.AttemptedMonsters,
                CanBombMummy, dragonToothOnly: true) is { } lurkPursuit
                && !addedMonsters.Contains(lurkPursuit.Monster))
            {
                if (TryAddLavaLurkCooling(mine, input, routes, lurkPursuit, value: 2600.0, volcanoNodes))
                {
                    addedMonsters.Add(lurkPursuit.Monster);
                }
                else
                {
                    AddCombatNode(lurkPursuit.Monster, lurkPursuit.Stand, priority: true, required: false, value: 2200.0,
                        lurkPursuit.LurkApproach, combatNodes, addedMonsters);
                }
            }
        }

        // 3. Infested floor clear or exit-search monster fight
        if (mustClearMonsters || (!input.DescendFirst && needExitSearch && input.ExitSearches < config.FindExitAttempts))
        {
            if (FloorCombat.FindTarget(mine, farmer, routes, config, input.AttemptedMonsters,
                infested: mustClearMonsters, canBombMummy: mustClearMonsters && CanBombMummy()) is { } target
                && !addedMonsters.Contains(target.Monster))
            {
                AddCombatNode(target.Monster, target.Stand, priority: mustClearMonsters,
                    required: mustClearMonsters, value: mustClearMonsters ? 2500.0 : 400.0,
                    lurkApproach: null, combatNodes, addedMonsters);
            }
        }
    }

    private bool TryAddLavaLurkCooling(
        GameLocation mine,
        SnapshotInput input,
        RouteMap routes,
        FloorCombat.Pursuit pursuit,
        double value,
        List<VolcanoNode> volcanoNodes)
    {
        if (mine is not VolcanoDungeon volcano || pursuit.LurkApproach is not { Attack: null, MeleeGoals: { Count: > 0 } goals })
            return false;

        goals.RemoveWhere(tile => input.IsRejectedStand(tile));
        if (goals.Count == 0)
            return false;

        if (VolcanoTraversal.PlanShortCoolingRoute(volcano, input.Farmer, routes, goals,
            tile => input.IsRejectedStand(tile) || !FloorCombat.CanStandClear(input.Farmer, tile, pursuit.Monster),
            action => input.IsRejectedVolcanoAction((action.Kind, action.Stand, action.Tile))
                || !FloorCombat.CanStandClear(input.Farmer, action.Stand, pursuit.Monster)) is not { } water)
            return false;

        AddVolcanoTraversalNode(water, VolcanoGoalKind.LavaLurk, value: value,
            advancesMainPath: false, requiredForExit: false, volcanoNodes);
        return true;
    }

    private void AddCombatNode(
        Monster monster,
        Point approach,
        bool priority,
        bool required,
        double value,
        FloorCombat.LavaLurkApproach? lurkApproach,
        List<CombatTargetNode> combatNodes,
        HashSet<Monster> addedMonsters)
    {
        addedMonsters.Add(monster);
        int id = AllocateId((7 << 24) | (RuntimeHelpers.GetHashCode(monster) & 0x00FFFFFF));
        double estSeconds = Math.Clamp(monster.Health / 120.0, 1.0, 5.0);
        combatNodes.Add(new CombatTargetNode(
            id,
            ToGrid(monster.TilePoint),
            ToGrid(approach),
            estSeconds,
            priority,
            required,
            value));
        bindings.CombatTargets[id] = new CombatBinding(monster, approach, priority, required, lurkApproach);
    }

    private static Point? FindNearestApproach8(Farmer farmer, Point target, RouteMap routes, Func<Point, bool> isRejectedStand)
    {
        if (Stairs.IsWithinReach(farmer, target) && !isRejectedStand(farmer.TilePoint))
            return farmer.TilePoint;

        Point? best = null;
        int bestDist = int.MaxValue;
        for (int i = 0; i < Adjacent8.Length; i++)
        {
            Point cand = target + Adjacent8[i];
            if (isRejectedStand(cand))
                continue;
            if (routes.Distance(cand) is int dist && dist < bestDist)
            {
                bestDist = dist;
                best = cand;
            }
        }
        return best;
    }

    private static int EstimatePickaxeSwings(StardewObject stone, Pickaxe pickaxe)
    {
        int hp = Math.Max(1, stone.MinutesUntilReady);
        int power = Math.Max(1, pickaxe.UpgradeLevel + 1 + pickaxe.additionalPower.Value);
        return Math.Clamp((hp + power - 1) / power, 1, 8);
    }

    private static bool CanFitItem(Farmer farmer, Item reward)
    {
        if (reward.QualifiedItemId == "(O)434")
            return true;

        farmer.GetItemReceiveBehavior(reward, out bool needsInventorySpace, out _);
        if (!needsInventorySpace)
            return true;

        if (farmer.Items.Count < farmer.MaxItems)
            return true;

        int remaining = reward.Stack;
        int limit = Math.Min(farmer.Items.Count, farmer.MaxItems);
        for (int slot = 0; slot < limit; slot++)
        {
            Item? existing = farmer.Items[slot];
            if (existing is null)
                return true;

            if (reward.canStackWith(existing))
            {
                int space = existing.maximumStackSize() - existing.Stack;
                if (space > 0)
                {
                    remaining -= space;
                    if (remaining <= 0)
                        return true;
                }
            }
        }

        return false;
    }
}
