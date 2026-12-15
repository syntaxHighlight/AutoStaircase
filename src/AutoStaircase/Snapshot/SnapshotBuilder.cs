using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using Microsoft.Xna.Framework;
using StardewModdingAPI;
using StardewValley;
using StardewValley.Locations;
using StardewValley.Monsters;
using StardewValley.Tools;
using StardewObject = StardewValley.Object;

namespace AutoStaircase;

internal enum PickaxePurpose
{
    Profit,
    Exit,
    TreasureShaft,
    ObstacleClear,
    VolcanoShard
}

internal enum VolcanoGoalKind
{
    Exit,
    Treasure,
    CinderShards,
    LavaLurk,
    Forage
}

internal sealed record BlastBinding(Mining.Candidate Candidate, bool IsFindExit);

internal sealed record PickaxeBinding(
    Point Rock,
    Point Stand,
    PickaxePurpose Purpose,
    MineObstacle.Approach? Obstacle = null);

internal sealed record LootBinding(
    Point Tile,
    Debris[] Drops,
    string[] ItemIds,
    bool Required,
    bool Special);

internal sealed record ExitBinding(MineExit Exit, Point Stand, int ShaftDamage);

internal sealed record VolcanoBinding(
    VolcanoTraversal.Action? TraversalAction,
    Point? ForageTile,
    VolcanoGoalKind Goal);

internal sealed record CombatBinding(
    Monster Monster,
    Point Approach,
    bool Priority,
    bool Required,
    FloorCombat.LavaLurkApproach? LurkApproach = null);

internal sealed class SnapshotBindings
{
    internal Dictionary<int, BlastBinding> Blasts { get; } = new();
    internal Dictionary<int, PickaxeBinding> Pickaxes { get; } = new();
    internal Dictionary<int, LootBinding> Loot { get; } = new();
    internal Dictionary<int, TreasureChest> Chests { get; } = new();
    internal Dictionary<int, ExitBinding> Exits { get; } = new();
    internal Dictionary<int, VolcanoBinding> VolcanoActions { get; } = new();
    internal Dictionary<int, CombatBinding> CombatTargets { get; } = new();
    internal RouteMap Routes { get; set; } = null!;

    internal void Clear()
    {
        Blasts.Clear();
        Pickaxes.Clear();
        Loot.Clear();
        Chests.Clear();
        Exits.Clear();
        VolcanoActions.Clear();
        CombatTargets.Clear();
    }
}

internal readonly record struct SnapshotInput(
    GameLocation Mine,
    Farmer Farmer,
    ModConfig Config,
    MotionController Motion,
    ReflexGate Reflex,
    Loot Loot,
    MiningValue Valuation,
    MiningItemPolicy Policy,
    IReadOnlyList<Mining.Pending> ActiveBlasts,
    IReadOnlySet<Debris> ChestRewards,
    int BombsUsed,
    int ProfitPickaxeSwings,
    int ExitSearches,
    int TreasureSearches,
    bool DescendFirst,
    bool SkipTreasureFloor,
    bool ReachedTarget,
    bool AllowBlasts,
    Func<Point, bool> IsRejectedStand,
    Func<Point, bool> IsRejectedPlacement,
    Func<(VolcanoTraversal.ActionKind, Point, Point), bool> IsRejectedVolcanoAction,
    Func<Point, bool> IsSkippedForage,
    Func<(Point, Point), bool> IsRejectedPickaxe,
    HashSet<Monster> AttemptedMonsters,
    Func<MineShaft, (int Levels, int Damage)> GetShaftForecast,
    double ValuePerSecond = 0.0,
    Mining.InventoryStock? PreScannedStock = null,
    IReadOnlyDictionary<string, int>? PreScannedStockMap = null,
    MenuTiming ChestReceiptTime = default,
    MenuTiming ShaftDelay = default,
    bool AllowRecovery = false,
    double ExplosiveCostMultiplier = 1.0,
    bool RecentBlastSettling = false,
    InventoryHoldings? Holdings = null);

internal readonly record struct BuiltSnapshot(
    FloorSnapshot Snapshot,
    SnapshotBindings Bindings,
    bool HasUnreachableTreasure);

internal sealed partial class SnapshotBuilder
{
    private const int MaxPlacedBlastCandidates = 28;
    private const int MaxSlingshotCandidates = 24;
    private const int MaxProfitPickaxeCandidates = 16;
    private const int MaxExitPickaxeCandidates = 6;
    private const int MaxObstacleClearCandidates = 6;
    private const int ProfitPickaxeLimit = 12;
    private const int TileSize = 64;

    private static readonly Point[] Adjacent8 =
    [
        new(0, -1), new(1, 0), new(0, 1), new(-1, 0),
        new(1, -1), new(1, 1), new(-1, 1), new(-1, -1)
    ];

    private readonly SnapshotBindings bindings = new();
    private readonly HashSet<int> usedIds = new();
    private readonly Dictionary<string, int> stockBuffer = new(StringComparer.Ordinal);
    private readonly List<Point> pendingCoverage = new();
    private readonly Dictionary<Point, Point?> pickupStands = new();
    private readonly HashSet<Point> reservedStones = new();
    private readonly List<LootDrop> dropBuffer = new(32);
    private readonly List<int> coveredIndexBuffer = new(180);
    private readonly BlastGeometry.StoneGrid reusableStoneGrid = new();
    private readonly Dictionary<Point, int> stoneIndexMapBuf = new();
    private readonly Dictionary<string, double> geologyBuffer = new(StringComparer.Ordinal);
    private readonly List<Point> placeableCentersBuffer = new(256);
    private readonly List<Point> safeEdgeTilesBuffer = new(256);
    private readonly Queue<Point> obstacleFloodQueue = new(24);
    private readonly HashSet<Point> obstacleFloodVisited = new();
    private bool[] occupiedGridBuffer = Array.Empty<bool>();
    private bool[] placeableMaskBuffer = Array.Empty<bool>();

    internal void Reset()
    {
        bindings.Clear();
        bindings.Routes = null!;
        usedIds.Clear();
        stockBuffer.Clear();
        reservedStones.Clear();
        pickupStands.Clear();
        dropBuffer.Clear();
        coveredIndexBuffer.Clear();
        stoneIndexMapBuf.Clear();
        geologyBuffer.Clear();
        placeableCentersBuffer.Clear();
        safeEdgeTilesBuffer.Clear();
        obstacleFloodQueue.Clear();
        obstacleFloodVisited.Clear();
    }

    internal BuiltSnapshot Build(SnapshotInput input)
    {
        bindings.Clear();
        usedIds.Clear();
        reservedStones.Clear();
        pickupStands.Clear();

        GameLocation mine = input.Mine;
        Farmer farmer = input.Farmer;
        ModConfig config = input.Config;
        MotionController motion = input.Motion;

        RouteMap routes = motion.GetRouteMap(mine, farmer);
        bindings.Routes = routes;
        motion.Pathfinder.EnsureGrid(mine, farmer);

        DungeonKind dungeon = ResolveDungeonKind(mine);
        int floor = ResolveDungeonDepth(mine, dungeon);
        float baseSpeed = farmer.getMovementSpeed();
        if (farmer.movementDirections.Count > 1)
            baseSpeed /= 0.707f;
        double moveTilesPerSecond = Math.Max(1.0, baseSpeed * 60.0 / TileSize);
        bool allowDiagonal = config.DiagonalMovement;

        double? DistanceSeconds(GridPoint from, GridPoint to)
        {
            double? tiles = motion.Pathfinder.EstimateDistanceTiles(
                new Point(from.X, from.Y),
                new Point(to.X, to.Y),
                allowDiagonal,
                routes);
            return tiles.HasValue ? tiles.Value / moveTilesPerSecond : null;
        }

        int planningHealth = input.ActiveBlasts.Count == 0
            ? input.Reflex.HealthAfterAvailableRiskHealing(farmer, config)
            : Mining.OverlapHealth(farmer, input.ActiveBlasts);
        int effectiveHealth = input.ActiveBlasts.Count == 0
            ? Math.Max(farmer.health, planningHealth)
            : planningHealth;
        int pickupRadiusPixels = input.Reflex.PickupRadius(farmer, config);
        int ringClicks = input.Reflex.PickupClicks(farmer, config);
        MenuTiming ringChange = PickupMenu(ringClicks);
        double ringSeconds = TimeCost.Seconds(ringChange.Game, ringChange.Real, config.TimePreference);
        double magnetRadiusTiles = Math.Max(1.0, (double)pickupRadiusPixels / TileSize);
        Rectangle retreatBaseBox = BlastGeometry.RetreatCollisionBaseBox(farmer);

        int standingRadius = Math.Max(32, pickupRadiusPixels - Navigation.CenterTolerance);
        Point? PickupStand(Point center)
        {
            if (!pickupStands.TryGetValue(center, out Point? stand))
            {
                stand = FindLootStandTile(routes, Navigation.TileCenter(center).ToVector2(), standingRadius, input.IsRejectedStand);
                pickupStands.Add(center, stand);
            }
            return stand;
        }

        bool isRewardFloor = Treasure.IsRewardFloor(mine);
        bool mustClearMonsters = mine is MineShaft ms && ms.mustKillAllMonstersToAdvance();
        bool isInfested = mustClearMonsters && mine is MineShaft infestedShaft && infestedShaft.shouldCreateLadderOnThisLevel();

        // 1. Exits (MineShaft ladders/shafts)
        var exitNodes = new List<ExitNode>(4);
        bool hasSafeShaft = false;
        if (mine is MineShaft shaft)
        {
            CollectMineExits(shaft, farmer, config, routes, planningHealth, input.ActiveBlasts.Count,
                input.IsRejectedStand, input.GetShaftForecast, exitNodes, out hasSafeShaft);
        }

        bool hasExistingExit = exitNodes.Count > 0;
        bool searchingTreasureShaft = mine is MineShaft treasureShaft
            && !treasureShaft.ladderHasSpawned
            && treasureShaft.shouldCreateLadderOnThisLevel()
            && !mustClearMonsters
            && !input.DescendFirst
            && !input.SkipTreasureFloor
            && !input.ReachedTarget
            && config.SearchTreasureShafts
            && config.AutoShafts
            && isRewardFloor
            && !hasSafeShaft
            && input.TreasureSearches < config.TreasureShaftAttempts;

        // 2. Chests (and obstacle clearing if a chest is blocked by breakable rocks/crates/lava)
        var chestNodes = new List<ChestNode>(4);
        var volcanoNodes = new List<VolcanoNode>(8);
        var blastNodes = new List<BlastActionNode>(32);
        var pickaxeNodes = new List<PickaxeActionNode>(24);
        CollectChests(input, routes, planningHealth, chestNodes, volcanoNodes, pickaxeNodes, blastNodes,
            out bool hasUnreachableTreasure, out bool clearingChestObstacle);

        // 3. Stock (bombs + slingshot ammo) - reuse pre-scanned inventory stock from ReplanContinuous when available.
        Mining.InventoryStock inventoryStock;
        Dictionary<string, int> stockSnapshot;
        if (input.PreScannedStock.HasValue && input.PreScannedStockMap is not null)
        {
            inventoryStock = input.PreScannedStock.Value;
            stockSnapshot = new Dictionary<string, int>(input.PreScannedStockMap, StringComparer.Ordinal);
        }
        else
        {
            inventoryStock = Mining.ScanInventoryStock(mine, farmer, stockBuffer);
            stockSnapshot = new Dictionary<string, int>(stockBuffer, StringComparer.Ordinal);
        }
        Slingshot? shotTool = inventoryStock.ShotTool;

        double singleStoneExitProb = ComputeSingleStoneExitProb(mine, farmer);
        Func<Point, bool>? guaranteedExitPred = config.PredictStoneExit
            && mine is MineShaft predShaft
            && MineExpedition.IsSkullCavern(predShaft)
            && !Context.IsMultiplayer
            ? StoneExitPrediction.OnNextBreak(predShaft, farmer)
            : null;

        // Cache per-item slot replacement cost once per snapshot and amortize across a typical ore stack
        // instead of subtracting the full slot cost from each individual dropped unit.
        const double typicalClusterStack = 4.0;
        var slotCostCache = new Dictionary<string, double?>(StringComparer.Ordinal);
        double NetPrice(string itemId, double value)
        {
            if (value <= 0)
                return 0;
            string id = MineStoneRolls.QualifyObjectId(itemId);
            if (input.Policy.HandlingFor(id) == ItemHandling.Discard)
                return 0;
            if (!slotCostCache.TryGetValue(id, out double? slotCost))
            {
                slotCost = InventoryCleanup.BaseSlotReplacementCost(input, id);
                slotCostCache.Add(id, slotCost);
            }
            if (slotCost is not double cost)
                return 0;
            if (cost <= 0)
                return value;
            return value * typicalClusterStack <= cost ? 0 : Math.Max(0, value - cost / typicalClusterStack);
        }
        bool focusTargetsOnly = config.Goal == MiningGoal.TargetItems && input.Policy.HasTargets;
        Mining.StoneDropEvaluator? sharedDropEvaluator = null;
        Mining.StoneDropEvaluator GetDropEvaluator() =>
            sharedDropEvaluator ??= Mining.CreateStoneDropEvaluator(
                mine, farmer, input.Valuation, useHarvestScore: focusTargetsOnly, geologyBuffer, NetPrice);

        // 4. Active Blasts
        var activeBlastNodes = input.ActiveBlasts.Count > 0
            ? BuildActiveBlasts(input, routes, retreatBaseBox, GetDropEvaluator(), PickupStand,
                singleStoneExitProb, guaranteedExitPred, searchingTreasureShaft, magnetRadiusTiles, moveTilesPerSecond)
            : [];

        double activeFuse = 0;
        foreach (ActiveBlastNode active in activeBlastNodes)
            activeFuse = Math.Max(activeFuse, active.RemainingSeconds);

        double rankExitBonus = !hasExistingExit ? Math.Max(500.0, input.ValuePerSecond * 10.0) : 0.0;
        (BlastActionNode Node, double Score) RankBlast(BlastActionNode node, double grossValue, double walk)
        {
            Point center = new(node.WeightedLootCenter.X, node.WeightedLootCenter.Y);
            Point end = new(node.RetreatTile.X, node.RetreatTile.Y);
            bool alreadyInRange = node.RetreatTile.ChebyshevTo(node.WeightedLootCenter) * TileSize <= standingRadius;
            Point? pickup = grossValue <= 0 ? null : alreadyInRange ? end : PickupStand(center);
            double? pickupWalk = pickup is Point tile
                ? DistanceSeconds(node.RetreatTile, ToGrid(tile))
                : grossValue > 0 && node.StoneIndices.Length > 0
                    ? node.RetreatTile.DistanceTo(node.WeightedLootCenter) / Math.Max(0.1, moveTilesPerSecond)
                    : null;
            if (pickupWalk.HasValue)
                pickupWalk += node.ScatterSweepSeconds;
            double net = BlastCandidateFilter.PickupNet(grossValue, pickupWalk, 0, input.ValuePerSecond, ringSeconds);
            double retreat = DistanceSeconds(node.Stand, node.RetreatTile) ?? double.PositiveInfinity;
            double exitScore = node.GuaranteedExit ? rankExitBonus : node.ExitCreationProbability * rankExitBonus;
            double score = BlastCandidateFilter.Estimate(node, net + exitScore, walk, retreat, activeFuse, input.ValuePerSecond, 0);
            return (node with { WeightedLootCenter = pickup is Point p ? ToGrid(p) : node.WeightedLootCenter, CanCollect = net > 0 }, score);
        }

        // 5. Staircase Placements (MineShaft only)
        var staircaseNodes = new List<StaircasePlacementNode>(8);
        if (mine is MineShaft stairShaft && !input.ReachedTarget && Stairs.Has(farmer)
            && stairShaft.shouldCreateLadderOnThisLevel())
        {
            CollectStaircasePlacements(stairShaft, farmer, routes, input.IsRejectedStand, input.IsRejectedPlacement, staircaseNodes);
        }

        // 6. Volcano main-path actions & forage
        if (mine is VolcanoDungeon volcano && !input.ReachedTarget)
        {
            CollectVolcanoMainPath(volcano, input, routes, volcanoNodes, ref hasExistingExit);
            if (!input.DescendFirst)
                CollectVolcanoForage(volcano, input, routes, volcanoNodes);
        }

        bool skipClear = isInfested && staircaseNodes.Count > 0 && (config.PreferInfestedStaircase || input.DescendFirst);
        bool needsCombatClear = mustClearMonsters && !hasExistingExit && !skipClear;

        // 7. Stones, Blasts, Pickaxes, 1-Tile Obstacle Clears
        double[] stoneValues = Array.Empty<double>();

        bool hasPendingChest = chestNodes.Count > 0 || clearingChestObstacle || hasUnreachableTreasure;
        bool suppressOptionalWork = input.DescendFirst || input.SkipTreasureFloor || input.ReachedTarget || hasPendingChest;
        bool needExitSearch = mine is MineShaft exitShaft
            && !hasExistingExit
            && !mustClearMonsters
            && !hasPendingChest
            && !(input.DescendFirst && staircaseNodes.Count > 0)
            && exitShaft.shouldCreateLadderOnThisLevel()
            && !input.ReachedTarget;

        if (!input.ReachedTarget && !hasPendingChest)
        {
            Dictionary<Point, double> valuableStones = !suppressOptionalWork && !mustClearMonsters
                ? Mining.ScanStoneValues(mine, farmer, config, findExit: false, pickaxeOnly: false,
                    valuation: input.Valuation, sharedEvaluator: GetDropEvaluator())
                : new Dictionary<Point, double>();

            foreach (Point reserved in reservedStones)
                valuableStones.Remove(reserved);

            Dictionary<Point, double>? allBreakableStones = null;
            if (needExitSearch || searchingTreasureShaft || valuableStones.Count > 0)
            {
                allBreakableStones = BuildBreakableStoneMap(mine, valuableStones, reservedStones,
                    includeZeroValue: needExitSearch || searchingTreasureShaft);
            }

            if (allBreakableStones is { Count: > 0 })
            {
                var backLayer = mine.Map?.GetLayer("Back");
                int mapWidth = backLayer?.LayerWidth ?? 0;
                int mapHeight = backLayer?.LayerHeight ?? 0;
                bool hasStoneGrid = mapWidth > 0 && mapHeight > 0
                    && reusableStoneGrid.TryPopulate(allBreakableStones, mapWidth, mapHeight, stoneIndexMapBuf, out stoneValues);
                if (!hasStoneGrid)
                {
                    stoneIndexMapBuf.Clear();
                    stoneValues = new double[allBreakableStones.Count];
                    int sIdx = 0;
                    foreach (var (tile, val) in allBreakableStones)
                    {
                        stoneIndexMapBuf[tile] = sIdx;
                        stoneValues[sIdx] = val;
                        sIdx++;
                    }
                }

                int remainingFloorBlasts = Math.Max(0, config.BombsPerFloor - input.BombsUsed);
                bool canScanBlasts = input.AllowBlasts
                    && remainingFloorBlasts > 0
                    && input.ActiveBlasts.Count < config.MaxPendingExplosions
                    && !input.DescendFirst
                    && !mustClearMonsters
                    && !hasPendingChest
                    && (!suppressOptionalWork || needExitSearch);
                if (canScanBlasts && hasStoneGrid)
                {
                    if (inventoryStock.TotalBombs > 0)
                    {
                        CollectPlacedBlastCandidates(input, routes, inventoryStock, reusableStoneGrid,
                            mapWidth, mapHeight, effectiveHealth, singleStoneExitProb, guaranteedExitPred,
                            needExitSearch, magnetRadiusTiles, moveTilesPerSecond, RankBlast, blastNodes);
                    }

                    if (shotTool is not null && inventoryStock.TotalAmmo > 0)
                    {
                        CollectSlingshotCandidates(input, shotTool, routes, allBreakableStones, reusableStoneGrid,
                            retreatBaseBox, effectiveHealth, singleStoneExitProb, guaranteedExitPred,
                            needExitSearch, magnetRadiusTiles, moveTilesPerSecond, RankBlast, blastNodes);
                    }
                }

                if (!mustClearMonsters && farmer.Stamina > 2 && ToolSwing.AvailablePickaxe(farmer) is { } pickaxe)
                {
                    CollectPickaxeCandidates(input, pickaxe, routes, allBreakableStones, valuableStones,
                        stoneIndexMapBuf, singleStoneExitProb, guaranteedExitPred,
                        needExitSearch, searchingTreasureShaft, suppressOptionalWork, moveTilesPerSecond, pickaxeNodes);
                }

                // Volcano Cinder Shard obstruction if shards exist behind lava/rock.
                if (mine is VolcanoDungeon cinderVolcano && !suppressOptionalWork
                    && input.Policy.IsHarvestTarget(VolcanoDrops.CinderShardId)
                    && farmer.Stamina > 2 && ToolSwing.AvailablePickaxe(farmer) is not null)
                {
                    CollectVolcanoCinderShardObstruction(cinderVolcano, input, routes, volcanoNodes);
                }
            }

            if (input.AllowBlasts && input.BombsUsed < config.BombsPerFloor)
                CollectDownedMummyBlasts(input, routes, planningHealth, shotTool, needsCombatClear, blastNodes);

            // Ordinary mines / Skull Cavern blocking obstacles (rocks/crates/twigs/weeds/trees/boulders)
            // when route to an existing exit or staircase placement is blocked.
            if (mine is MineShaft obsShaft && !hasExistingExit
                && input.ActiveBlasts.Count == 0 && !input.ReachedTarget)
            {
                CollectBlockingMineObstacle(obsShaft, input, routes, staircaseNodes.Count > 0,
                    planningHealth, pickaxeNodes, blastNodes);
            }
        }

        // 8. Ground Loot Clusters
        var lootNodes = new List<LootClusterNode>(16);
        int freeSlots = 0;
        if (!input.SkipTreasureFloor)
        {
            int lootPickupRadius = input.ActiveBlasts.Count == 0 ? pickupRadiusPixels : farmer.GetAppliedMagneticRadius();
            int lootRingClicks = input.ActiveBlasts.Count == 0 ? ringClicks : 0;
            CollectLootClusters(input, routes, lootPickupRadius, lootRingClicks, lootNodes, out freeSlots);
        }

        // 9. Combat Targets (Priority monsters, Special slimes, Lava Lurks, Infested clears, Exit-search monsters)
        var combatNodes = new List<CombatTargetNode>(6);
        if (!input.ReachedTarget && !input.SkipTreasureFloor)
        {
            CollectCombatTargets(input, routes, inventoryStock, needsCombatClear, needExitSearch,
                combatNodes, volcanoNodes);
        }

        var snapshot = new FloorSnapshot
        {
            Blasts = blastNodes,
            Pickaxes = pickaxeNodes,
            Loot = lootNodes,
            Chests = chestNodes,
            Exits = exitNodes,
            VolcanoActions = volcanoNodes,
            CombatTargets = combatNodes,
            ActiveBlasts = activeBlastNodes,
            StaircasePlacements = staircaseNodes,
            StoneValues = stoneValues,
            PlayerTile = ToGrid(farmer.TilePoint),
            MoveTilesPerSecond = moveTilesPerSecond,
            Health = effectiveHealth,
            MinimumRemainingHealth = Math.Max(1, config.MinimumBombHealth),
            MagnetRadiusTiles = magnetRadiusTiles,
            PickupTilesResolved = true,
            FreeSlots = freeSlots,
            TimePreference = config.TimePreference,
            ShaftDelay = input.ShaftDelay,
            RingChange = ringChange,
            StaircaseSelectionSeconds = staircaseNodes.Count > 0 ? ToolControls.SelectionSeconds(farmer, Stairs.FindStair(farmer)) : 0,
            Stock = stockSnapshot,
            MaxPendingBlasts = config.MaxPendingExplosions,
            RemainingFloorBlasts = Math.Max(0, config.BombsPerFloor - input.BombsUsed),
            BombsUsedOnFloor = input.BombsUsed,
            RecentBlastSettling = input.RecentBlastSettling,
            Dungeon = dungeon,
            Floor = floor,
            MustClearMonsters = mustClearMonsters,
            HasExistingExit = hasExistingExit,
            AutoCollectTreasure = config.AutoCollectTreasure,
            SkipInfestedWithStaircase = config.PreferInfestedStaircase || input.DescendFirst,
            SearchTreasureShafts = searchingTreasureShaft,
            IsRewardFloor = isRewardFloor,
            IsInfested = isInfested,
            DistanceSecondsProvider = DistanceSeconds
        };

        return new BuiltSnapshot(snapshot, bindings, hasUnreachableTreasure);
    }

    internal static DungeonKind ResolveDungeonKind(GameLocation location) => location switch
    {
        VolcanoDungeon or Caldera => DungeonKind.Volcano,
        MineShaft shaft when MineExpedition.IsSkullCavern(shaft) => DungeonKind.SkullCavern,
        _ => DungeonKind.Mines
    };

    internal static int ResolveDungeonDepth(GameLocation location, DungeonKind dungeon) => dungeon switch
    {
        DungeonKind.SkullCavern => Math.Max(1, MineExpedition.Level(location) - MineShaft.bottomOfMineLevel),
        DungeonKind.Volcano => Math.Max(0, MineExpedition.Level(location)),
        _ => Math.Max(1, MineExpedition.Level(location))
    };

    private int AllocateId(int preferred)
    {
        int id = preferred;
        while (!usedIds.Add(id))
            id++;
        return id;
    }

    private static int EncodeStandDirection(Point target, Point stand) =>
        (Math.Sign(stand.X - target.X) + 1) * 3 + (Math.Sign(stand.Y - target.Y) + 1);

    private static int MakeBlastId(Point center, Point stand, int itemCode) =>
        (1 << 24) | ((center.X & 0xFF) << 16) | ((center.Y & 0xFF) << 8)
        | ((EncodeStandDirection(center, stand) & 0xF) << 4) | (itemCode & 0xF);

    private static int MakePickaxeId(Point rock, Point stand, int purposeCode) =>
        (2 << 24) | ((rock.X & 0xFF) << 16) | ((rock.Y & 0xFF) << 8)
        | ((EncodeStandDirection(rock, stand) & 0xF) << 4) | (purposeCode & 0xF);

    private static GridPoint ToGrid(Point p) => new(p.X, p.Y);

    private void CollectMineExits(
        MineShaft shaft,
        Farmer farmer,
        ModConfig config,
        RouteMap routes,
        int planningHealth,
        int activeBlastCount,
        Func<Point, bool> isRejectedStand,
        Func<MineShaft, (int Levels, int Damage)> getShaftForecast,
        List<ExitNode> exitNodes,
        out bool hasSafeShaft)
    {
        hasSafeShaft = false;
        IReadOnlyList<MineExit> exits = Stairs.GetExits(shaft);
        if (exits.Count == 0)
            return;

        (int Levels, int Damage)? shaftForecast = null;
        for (int i = 0; i < exits.Count; i++)
        {
            MineExit exit = exits[i];
            if (exit.IsShaft && (!config.AutoShafts || !MineExpedition.IsSkullCavern(shaft)))
                continue;

            Point? stand = FindNearestApproach8(farmer, exit.Tile, routes, isRejectedStand);
            if (stand is not Point approach)
                continue;

            double expectedLevels = 1.0;
            bool safeForHealth = true;
            int healthNeeded = 0;
            int shaftDamage = 0;

            if (exit.IsShaft)
            {
                var (levels, damage) = shaftForecast ??= getShaftForecast(shaft);
                expectedLevels = Math.Max(1, levels);
                shaftDamage = damage;
                healthNeeded = damage + Math.Max(1, config.ShaftMinimumHealth);
                safeForHealth = DecisionRules.CanAcceptDamage(farmer.health, damage, config.ShaftMinimumHealth)
                    || (config.HealBeforeRiskyActions && activeBlastCount == 0
                        && DecisionRules.CanAcceptDamage(planningHealth, damage, config.ShaftMinimumHealth));
                if (safeForHealth)
                    hasSafeShaft = true;
            }

            int id = AllocateId((5 << 24) | ((exit.Tile.X & 0xFFF) << 12) | (exit.Tile.Y & 0xFFF));
            exitNodes.Add(new ExitNode(
                id,
                ToGrid(exit.Tile),
                ToGrid(approach),
                exit.IsShaft,
                expectedLevels,
                safeForHealth,
                healthNeeded));
            bindings.Exits[id] = new ExitBinding(exit, approach, shaftDamage);
        }
    }

    private void CollectChests(
        SnapshotInput input,
        RouteMap routes,
        int planningHealth,
        List<ChestNode> chestNodes,
        List<VolcanoNode> volcanoNodes,
        List<PickaxeActionNode> pickaxeNodes,
        List<BlastActionNode> blastNodes,
        out bool hasUnreachableTreasure,
        out bool clearingChestObstacle)
    {
        hasUnreachableTreasure = false;
        clearingChestObstacle = false;
        GameLocation mine = input.Mine;
        Farmer farmer = input.Farmer;
        ModConfig config = input.Config;

        if (input.DescendFirst || (config.SkipTreasureFloors && MineExpedition.IsSkullCavern(mine)))
            return;

        IReadOnlyList<TreasureChest> unopened = Treasure.GetUnopened(mine);
        if (unopened.Count == 0)
            return;

        if (mine is VolcanoDungeon && !config.AutoCollectTreasure)
            return;

        if (!config.AutoCollectTreasure)
        {
            TreasureChest first = unopened[0];
            int id = AllocateId((4 << 24) | ((first.Tile.X & 0xFFF) << 12) | (first.Tile.Y & 0xFFF));
            chestNodes.Add(new ChestNode(id, ToGrid(first.Tile), ToGrid(farmer.TilePoint),
                RequiresManualHandoff: true, CanAccept: false, CanMakeRoom: false));
            bindings.Chests[id] = first;
            return;
        }

        bool dropsContents = mine is VolcanoDungeon;
        for (int i = 0; i < unopened.Count; i++)
        {
            TreasureChest reward = unopened[i];
            Point? stand = FindNearestApproach8(farmer, reward.Tile, routes, input.IsRejectedStand);
            if (stand is not Point approach)
                continue;

            bool canAccept = dropsContents || farmer.freeSpotsInInventory() > 0;
            bool canMakeRoom = !canAccept
                && InventoryCleanup.CanFreeSlotForChest(farmer, config, input.Policy, input.Valuation, input.Holdings);

            int id = AllocateId((4 << 24) | ((reward.Tile.X & 0xFFF) << 12) | (reward.Tile.Y & 0xFFF));
            chestNodes.Add(new ChestNode(id, ToGrid(reward.Tile), ToGrid(approach),
                RequiresManualHandoff: false, canAccept, canMakeRoom,
                ReceiptTime: dropsContents ? default : input.ChestReceiptTime));
            bindings.Chests[id] = reward;
        }

        if (chestNodes.Count > 0)
            return;

        // Chests exist on the floor, but none are directly reachable yet: try clearing blocking obstacles first.
        var approaches = new HashSet<Point>();
        for (int i = 0; i < unopened.Count; i++)
        {
            Point chestTile = unopened[i].Tile;
            for (int d = 0; d < Adjacent8.Length; d++)
            {
                Point cand = chestTile + Adjacent8[d];
                if (!input.IsRejectedStand(cand))
                    approaches.Add(cand);
            }
        }

        if (approaches.Count > 0)
        {
            if (mine is VolcanoDungeon volcano)
            {
                if (VolcanoTraversal.PlanObstruction(volcano, farmer, routes, approaches,
                    input.IsRejectedStand, allowRock: true,
                    allowCombat: FloorCombat.HasMelee(farmer),
                    rejectAction: a => input.IsRejectedVolcanoAction((a.Kind, a.Stand, a.Tile))) is { } action)
                {
                    AddVolcanoTraversalNode(action, VolcanoGoalKind.Treasure, value: 4500.0,
                        advancesMainPath: true, requiredForExit: true, volcanoNodes);
                    clearingChestObstacle = true;
                    return;
                }
            }
            else if (mine is MineShaft chestShaft
                && TryCollectObstacleForGoals(chestShaft, input, routes, [approaches.Contains],
                    planningHealth, pickaxeNodes, blastNodes, unlockValue: 5000.0))
            {
                clearingChestObstacle = true;
                return;
            }
        }

        hasUnreachableTreasure = true;
    }

}
