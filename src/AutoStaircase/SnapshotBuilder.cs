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
    Mining.ShotRelease? LastShot,
    double ValuePerSecond = 0.0,
    Mining.InventoryStock? PreScannedStock = null,
    IReadOnlyDictionary<string, int>? PreScannedStockMap = null,
    MenuTiming ChestReceiptTime = default,
    MenuTiming ShaftDelay = default,
    bool AllowRecovery = false);

internal readonly record struct BuiltSnapshot(
    FloorSnapshot Snapshot,
    SnapshotBindings Bindings,
    bool HasUnreachableTreasure);

internal sealed class SnapshotBuilder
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

        // Predict per-unit capacity costs before random drop quantities are known.
        // Actual debris gets a fresh whole-stack quote in CollectLootClusters.
        double NetPrice(string itemId, double value)
        {
            if (value <= 0)
                return 0;
            string id = MineStoneRolls.QualifyObjectId(itemId);
            if (input.Policy.HandlingFor(id) == ItemHandling.Discard)
                return 0;
            return InventoryCleanup.ReplacementCost(input, id, value) is double cost ? Math.Max(0, value - cost) : 0;
        }
        Mining.StoneDropEvaluator? sharedDropEvaluator = null;
        Mining.StoneDropEvaluator GetDropEvaluator() =>
            sharedDropEvaluator ??= Mining.CreateStoneDropEvaluator(
                mine, farmer, input.Valuation, useHarvestScore: input.Policy.HasTargets, geologyBuffer, NetPrice);

        // 4. Active Blasts
        var activeBlastNodes = input.ActiveBlasts.Count > 0
            ? BuildActiveBlasts(input, routes, retreatBaseBox, GetDropEvaluator(), PickupStand,
                singleStoneExitProb, guaranteedExitPred, searchingTreasureShaft)
            : [];

        double activeFuse = 0;
        foreach (ActiveBlastNode active in activeBlastNodes)
            activeFuse = Math.Max(activeFuse, active.RemainingSeconds);

        (BlastActionNode Node, double Score) RankBlast(BlastActionNode node, double grossValue, double walk)
        {
            Point center = new(node.WeightedLootCenter.X, node.WeightedLootCenter.Y);
            Point end = new(node.RetreatTile.X, node.RetreatTile.Y);
            bool alreadyInRange = node.RetreatTile.ChebyshevTo(node.WeightedLootCenter) * TileSize <= standingRadius;
            Point? pickup = grossValue <= 0 ? null : alreadyInRange ? end : PickupStand(center);
            double? pickupWalk = pickup is Point tile ? DistanceSeconds(node.RetreatTile, ToGrid(tile)) : null;
            double net = BlastCandidateFilter.PickupNet(grossValue, pickupWalk, 0, input.ValuePerSecond, ringSeconds);
            double retreat = DistanceSeconds(node.Stand, node.RetreatTile) ?? double.PositiveInfinity;
            double score = BlastCandidateFilter.Estimate(node, net, walk, retreat, activeFuse, input.ValuePerSecond, 5000);
            return (node with { WeightedLootCenter = pickup is Point p ? ToGrid(p) : node.Center, CanCollect = net > 0 }, score);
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
                            needExitSearch, moveTilesPerSecond, RankBlast, blastNodes);
                    }

                    if (shotTool is not null && inventoryStock.TotalAmmo > 0)
                    {
                        CollectSlingshotCandidates(input, shotTool, routes, allBreakableStones, reusableStoneGrid,
                            retreatBaseBox, effectiveHealth, singleStoneExitProb, guaranteedExitPred,
                            needExitSearch, moveTilesPerSecond, RankBlast, blastNodes);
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

            // Downed mummies can be finished with a blast even during combat/infested floors.
            if (input.AllowBlasts && input.BombsUsed < config.BombsPerFloor)
                CollectDownedMummyBlasts(input, routes, planningHealth, blastNodes);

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
            CollectLootClusters(input, routes, pickupRadiusPixels, ringClicks, lootNodes, out freeSlots);

        // 9. Combat Targets (Priority monsters, Special slimes, Lava Lurks, Infested clears, Exit-search monsters)
        var combatNodes = new List<CombatTargetNode>(6);
        if (!input.ReachedTarget && !input.SkipTreasureFloor)
        {
            CollectCombatTargets(input, routes, planningHealth, mustClearMonsters, needExitSearch,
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
                IsVolcanoWarp: false,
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

            Item? firstItem = Treasure.FirstItem(reward.Chest);
            bool canAccept = dropsContents || firstItem is null || CanFitItem(farmer, firstItem);
            bool canMakeRoom = !canAccept && firstItem is not null
                && InventoryCleanup.CanFreeSlot(farmer, config, input.Policy, input.Valuation, firstItem);

            int id = AllocateId((4 << 24) | ((reward.Tile.X & 0xFFF) << 12) | (reward.Tile.Y & 0xFFF));
            chestNodes.Add(new ChestNode(id, ToGrid(reward.Tile), ToGrid(approach),
                RequiresManualHandoff: false, canAccept, canMakeRoom,
                ReceiptTime: dropsContents || firstItem?.QualifiedItemId == "(O)434" ? default : input.ChestReceiptTime));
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
                    allowCombat: CanClearVolcanoMonsters(farmer, config),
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

    private List<ActiveBlastNode> BuildActiveBlasts(
        SnapshotInput input,
        RouteMap routes,
        Rectangle retreatBaseBox,
        Mining.StoneDropEvaluator dropEvaluator,
        Func<Point, Point?> pickupStand,
        double singleStoneExitProb,
        Func<Point, bool>? guaranteedExitPred,
        bool searchingTreasureShaft)
    {
        var active = input.ActiveBlasts;
        if (active.Count == 0)
            return [];

        var result = new List<ActiveBlastNode>(active.Count);
        Farmer farmer = input.Farmer;
        ModConfig config = input.Config;

        int totalPendingDamage = 0;
        bool hasUndetonated = false;
        for (int i = 0; i < active.Count; i++)
        {
            if (!active[i].HasDetonated)
            {
                hasUndetonated = true;
                totalPendingDamage += active[i].PotentialDamage(farmer);
            }
        }
        bool canTankAll = config.AllowTankBombs
            && DecisionRules.CanAcceptDamage(farmer.health, totalPendingDamage, config.MinimumBombHealth);

        // Single-pass shared safe tile collection when avoiding undetonated active blasts.
        bool builtSharedSafeTiles = false;

        for (int i = 0; i < active.Count; i++)
        {
            Mining.Pending pending = active[i];
            double remaining = Math.Max(0.0, pending.OverlapSeconds);
            int damage = pending.PotentialDamage(farmer);

            // A confirmed miss releases its stones immediately, even during marker settlement.
            PendingCoverage.Claim(pending.Missed ? Array.Empty<Point>() : pending.CoveredStones,
                reservedStones, pendingCoverage);
            Mining.EvaluateCoveredStones(
                input.Mine,
                dropEvaluator,
                pendingCoverage,
                guaranteedExitPred,
                out double expectedValue,
                out double sumX,
                out double sumY,
                out int liveCoveredStones,
                out bool guaranteedExit);

            Point lootCenter = expectedValue > 0.0
                ? new Point((int)Math.Round(sumX / expectedValue), (int)Math.Round(sumY / expectedValue))
                : pending.Center;

            if (expectedValue > 0)
            {
                if (pickupStand(lootCenter) is Point pickup)
                    lootCenter = pickup;
                else
                    expectedValue = 0;
            }

            double exitProb = singleStoneExitProb > 0.0 && liveCoveredStones > 0
                ? 1.0 - Math.Pow(1.0 - singleStoneExitProb, liveCoveredStones)
                : 0.0;
            bool mustWait = pending.IsMummyBlast || pending.IsObstacleBlast || searchingTreasureShaft;

            bool canTankThis = pending.HasDetonated
                || (!pending.RequiresRetreat && (damage == 0 || canTankAll));

            Point safeEdge;
            if (!hasUndetonated || (canTankThis && (active.Count == 1 || canTankAll)))
            {
                // No undetonated blast needs avoidance for this target: search locally around lootCenter first.
                safeEdge = FindLocalSafeEdgeTile(routes, farmer.TilePoint, retreatBaseBox, active, pending, lootCenter, canTankThis);
            }
            else if (!canTankThis)
            {
                // Avoids all undetonated blasts: share a single pass over routes.Tiles across all non-tankable blasts.
                if (!builtSharedSafeTiles)
                {
                    CollectAllSafeTiles(routes, retreatBaseBox, active, safeEdgeTilesBuffer);
                    builtSharedSafeTiles = true;
                }
                safeEdge = PickNearestSafeTile(routes, farmer.TilePoint, safeEdgeTilesBuffer, lootCenter);
            }
            else
            {
                safeEdge = FindLocalSafeEdgeTile(routes, farmer.TilePoint, retreatBaseBox, active, pending, lootCenter, canTankThis);
            }

            result.Add(new ActiveBlastNode(
                ToGrid(pending.Center),
                pending.Radius,
                remaining,
                canTankThis ? 0 : damage,
                ToGrid(lootCenter),
                expectedValue,
                ToGrid(safeEdge),
                ExitCreationProbability: exitProb,
                GuaranteedExit: guaranteedExit,
                MustWait: mustWait));
        }

        return result;
    }

    private static bool IsSafeFromActiveBlasts(
        Rectangle retreatBaseBox,
        Point tile,
        IReadOnlyList<Mining.Pending> allActive,
        Mining.Pending? ignoredBlast)
    {
        for (int i = 0; i < allActive.Count; i++)
        {
            Mining.Pending b = allActive[i];
            if (b.HasDetonated || ReferenceEquals(b, ignoredBlast))
                continue;
            if (!BlastGeometry.IsOutsideBlastDamage(retreatBaseBox, tile, b.DamageArea)
                || (b.SecondaryDamageArea is Rectangle alt && !BlastGeometry.IsOutsideBlastDamage(retreatBaseBox, tile, alt)))
                return false;
        }
        return true;
    }

    private static void CollectAllSafeTiles(
        RouteMap routes,
        Rectangle retreatBaseBox,
        IReadOnlyList<Mining.Pending> allActive,
        List<Point> output)
    {
        output.Clear();
        foreach (Point tile in routes.Tiles)
        {
            if (routes.OriginNeedsDeparture && tile == routes.Origin)
                continue;
            if (IsSafeFromActiveBlasts(retreatBaseBox, tile, allActive, ignoredBlast: null))
                output.Add(tile);
        }
    }

    private static Point PickNearestSafeTile(
        RouteMap routes,
        Point fallbackTile,
        List<Point> safeTiles,
        Point lootCenter)
    {
        Point best = fallbackTile;
        int bestLootDistSq = int.MaxValue;
        int bestWalk = int.MaxValue;
        bool foundSafe = false;

        for (int i = 0; i < safeTiles.Count; i++)
        {
            Point tile = safeTiles[i];
            int dx = tile.X - lootCenter.X;
            int dy = tile.Y - lootCenter.Y;
            int lootDistSq = dx * dx + dy * dy;
            if (foundSafe && lootDistSq > bestLootDistSq)
                continue;

            int walk = routes.Distance(tile) ?? int.MaxValue;
            if (!foundSafe || lootDistSq < bestLootDistSq || walk < bestWalk)
            {
                foundSafe = true;
                best = tile;
                bestLootDistSq = lootDistSq;
                bestWalk = walk;
            }
        }

        return best;
    }

    private static Point FindLocalSafeEdgeTile(
        RouteMap routes,
        Point farmerTile,
        Rectangle retreatBaseBox,
        IReadOnlyList<Mining.Pending> allActive,
        Mining.Pending targetBlast,
        Point lootCenter,
        bool canTankTarget)
    {
        Mining.Pending? ignored = canTankTarget ? targetBlast : null;
        const int localRadius = 6;
        Point best = farmerTile;
        int bestLootDistSq = int.MaxValue;
        int bestWalk = int.MaxValue;
        bool foundSafe = false;

        for (int dy = -localRadius; dy <= localRadius; dy++)
        {
            int dySq = dy * dy;
            for (int dx = -localRadius; dx <= localRadius; dx++)
            {
                int lootDistSq = dx * dx + dySq;
                if (foundSafe && lootDistSq > bestLootDistSq)
                    continue;

                Point tile = new(lootCenter.X + dx, lootCenter.Y + dy);
                if (routes.OriginNeedsDeparture && tile == routes.Origin)
                    continue;
                if (routes.Distance(tile) is not int walk)
                    continue;
                if (!IsSafeFromActiveBlasts(retreatBaseBox, tile, allActive, ignored))
                    continue;

                if (!foundSafe || lootDistSq < bestLootDistSq || walk < bestWalk)
                {
                    foundSafe = true;
                    best = tile;
                    bestLootDistSq = lootDistSq;
                    bestWalk = walk;
                }
            }
        }

        if (foundSafe)
            return best;

        // Fallback to full scan only if no safe tile exists within localRadius of lootCenter.
        foreach (Point tile in routes.Tiles)
        {
            if (routes.OriginNeedsDeparture && tile == routes.Origin)
                continue;
            if (!IsSafeFromActiveBlasts(retreatBaseBox, tile, allActive, ignored))
                continue;

            int dx = tile.X - lootCenter.X;
            int dy = tile.Y - lootCenter.Y;
            int lootDistSq = dx * dx + dy * dy;
            if (foundSafe && lootDistSq > bestLootDistSq)
                continue;

            int walk = routes.Distance(tile) ?? int.MaxValue;
            if (!foundSafe || lootDistSq < bestLootDistSq || walk < bestWalk)
            {
                foundSafe = true;
                best = tile;
                bestLootDistSq = lootDistSq;
                bestWalk = walk;
            }
        }

        return best;
    }

    private void CollectStaircasePlacements(
        MineShaft shaft,
        Farmer farmer,
        RouteMap routes,
        Func<Point, bool> isRejectedStand,
        Func<Point, bool> isRejectedPlacement,
        List<StaircasePlacementNode> output)
    {
        const int maxPlacements = 12;
        var seenBuckets = new HashSet<long>();

        static long StairBucketKey(Point p) => ((long)(p.X >> 3) << 32) | (uint)(p.Y >> 3);

        // Prefer tiles reachable from the current position first for immediate baseline exit.
        Point farmerTile = farmer.TilePoint;
        if (!isRejectedStand(farmerTile) && FindPlacementBeside(shaft, farmer, farmerTile, isRejectedPlacement) is Point localTile)
        {
            output.Add(new StaircasePlacementNode(ToGrid(localTile), ToGrid(farmerTile)));
            seenBuckets.Add(StairBucketKey(farmerTile));
        }

        // Also sample spatially distributed placements across reachable regions so remote clusters
        // are not penalized with a fake return trip back to the initial tile.
        foreach (Point stand in routes.Tiles)
        {
            if (isRejectedStand(stand))
                continue;
            if (routes.Distance(stand) is null)
                continue;

            long bucket = StairBucketKey(stand);
            if (output.Count > 0 && seenBuckets.Contains(bucket))
                continue;

            if (FindPlacementBeside(shaft, farmer, stand, isRejectedPlacement) is Point tile)
            {
                output.Add(new StaircasePlacementNode(ToGrid(tile), ToGrid(stand)));
                seenBuckets.Add(bucket);
                if (output.Count >= maxPlacements)
                    return;
            }
        }
    }

    internal static Point? FindPlacementBeside(MineShaft mine, Farmer farmer, Point stand, Func<Point, bool>? isRejected = null)
    {
        // Check orthogonal neighbors first, then diagonals, then stand itself (staircase can be placed under or adjacent).
        for (int i = 0; i < Adjacent8.Length; i++)
        {
            Point tile = stand + Adjacent8[i];
            if (isRejected?.Invoke(tile) == true)
                continue;
            if (IsValidPlacementFrom(mine, farmer, stand, tile))
                return tile;
        }

        if (isRejected?.Invoke(stand) != true && IsValidPlacementFrom(mine, farmer, stand, stand))
            return stand;

        return null;
    }

    private static bool IsValidPlacementFrom(MineShaft mine, Farmer farmer, Point stand, Point tile)
    {
        if (!Stairs.IsCandidateTile(mine, tile))
            return false;

        if (stand == farmer.TilePoint)
            return Stairs.CanPlace(mine, farmer, tile);

        // Ensure tile is within Chebyshev radius 1 of stand and not blocked by temporary objects/warps.
        return Math.Abs(tile.X - stand.X) <= 1 && Math.Abs(tile.Y - stand.Y) <= 1;
    }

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
            allowCombat: CanClearVolcanoMonsters(input.Farmer, input.Config),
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
        if (handling == ItemHandling.Discard || (input.Policy.HasTargets && handling is null))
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
            allowCombat: CanClearVolcanoMonsters(input.Farmer, input.Config),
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

    private void CollectPlacedBlastCandidates(
        SnapshotInput input,
        RouteMap routes,
        Mining.InventoryStock inventoryStock,
        BlastGeometry.StoneGrid stoneGrid,
        int mapWidth,
        int mapHeight,
        int effectiveHealth,
        double singleStoneExitProb,
        Func<Point, bool>? guaranteedExitPred,
        bool seekingExit,
        double moveTilesPerSecond,
        Func<BlastActionNode, double, double, (BlastActionNode Node, double Score)> rankBlast,
        List<BlastActionNode> output)
    {
        GameLocation mine = input.Mine;
        Farmer farmer = input.Farmer;
        ModConfig config = input.Config;
        if (!Mining.CanPlaceBomb(mine, farmer))
            return;

        StardewObject? sampleBomb = inventoryStock.FirstPlacedBomb;
        if (sampleBomb is null)
            return;

        int gridSize = mapWidth * mapHeight;
        bool hasOccupied = Mining.BuildOccupiedGrid(mine, mapWidth, mapHeight, ref occupiedGridBuffer);
        if (placeableMaskBuffer.Length < gridSize)
            placeableMaskBuffer = new bool[gridSize];
        Mining.BuildPlaceableCenters(mine, routes, mapWidth, mapHeight,
            input.ActiveBlasts, input.IsRejectedStand,
            hasOccupied ? occupiedGridBuffer : null, placeableMaskBuffer, sampleBomb, placeableCentersBuffer);
        if (placeableCentersBuffer.Count == 0)
            return;

        var rawCandidates = new List<(BlastActionNode Node, Mining.Candidate Cand, bool IsFindExit, int ItemCode)>(64);
        var candidateMetas = new List<BlastCandidateMeta>(64);
        Span<(Point Stand, int Distance)> validStands = stackalloc (Point, int)[Mining.PlacementOffsets.Length];
        bool hasActiveBlasts = input.ActiveBlasts.Count > 0;

        for (int b = 0; b < Mining.BlastTypes.Length; b++)
        {
            var (itemId, radius) = Mining.BlastTypes[b];
            if (itemId == Mining.ExplosiveAmmo)
                continue;

            int stock = inventoryStock.GetBombCount(itemId, out StardewObject? bomb);
            if (stock <= 0 || bomb is null)
                continue;

            int cost = config.BombCost(itemId);
            double placementSeconds = 0.18 + ToolControls.SelectionSeconds(farmer, bomb);
            int damage = Mining.BlastDamage(farmer, radius);
            bool canTank = (damage == 0) || (config.AllowTankBombs
                && DecisionRules.CanAcceptDamage(effectiveHealth, damage, config.MinimumBombHealth));
            Point[] offsets = BlastGeometry.BlastOffsets(radius);
            int itemCode = itemId == Mining.CherryBombId ? 1 : itemId == Mining.BombId ? 2 : 3;

            for (int i = 0; i < placeableCentersBuffer.Count; i++)
            {
                Point center = placeableCentersBuffer[i];
                if (!stoneGrid.TryCollectCovered(center, radius, offsets, mapHeight, coveredIndexBuffer,
                    out double grossValue, out double sumX, out double sumY, guaranteedExitPred, out bool guaranteedExit))
                    continue;

                int coveredCount = coveredIndexBuffer.Count;
                if (!seekingExit && !guaranteedExit && grossValue < cost * 0.35)
                    continue;
                if (seekingExit && !guaranteedExit && grossValue <= 0.0 && coveredCount < 3)
                    continue;

                int standCount = Mining.CollectSortedStands(routes, center, int.MaxValue, input.IsRejectedStand, validStands);
                if (standCount == 0)
                    continue;

                double exitProb = singleStoneExitProb > 0.0
                    ? 1.0 - Math.Pow(1.0 - singleStoneExitProb, coveredCount)
                    : 0.0;

                int added = 0;
                Point firstStand = default;
                int[]? sharedIndices = null;
                ulong stoneSetHash = 0;
                Point lootCenter = default;

                for (int s = 0; s < standCount && added < 2; s++)
                {
                    var (stand, dist) = validStands[s];
                    if (added > 0 && Mining.SameApproach(firstStand, stand))
                        continue;

                    if (hasActiveBlasts && !Mining.IsSafeFromPending(farmer, stand, input.ActiveBlasts))
                        continue;

                    Point? retreat = null;
                    int effectiveDamage;
                    bool canOverlap;

                    if (canTank)
                    {
                        effectiveDamage = damage;
                        canOverlap = true;
                    }
                    else
                    {
                        retreat = Mining.FindRetreat(routes, farmer, stand, center, radius);
                        if (retreat is null)
                            continue;
                        effectiveDamage = 0;
                        canOverlap = false;
                    }

                    // Allocate final int[] only after value threshold, stand, and retreat checks all succeed.
                    if (sharedIndices is null)
                    {
                        sharedIndices = coveredIndexBuffer.ToArray();
                        stoneSetHash = BlastCandidateFilter.ComputeStoneSetHash(sharedIndices);
                        lootCenter = grossValue > 0.0
                            ? new Point((int)Math.Round(sumX / grossValue), (int)Math.Round(sumY / grossValue))
                            : center;
                    }

                    var node = new BlastActionNode(
                        Id: 0,
                        ToGrid(center),
                        ToGrid(stand),
                        ToGrid(retreat ?? stand),
                        itemId,
                        cost,
                        effectiveDamage,
                        Mining.BombFuseSeconds,
                        ActionSeconds: placementSeconds,
                        IsSlingshot: false,
                        AimPixelX: 0,
                        AimPixelY: 0,
                        sharedIndices,
                        ToGrid(lootCenter),
                        exitProb,
                        guaranteedExit,
                        canOverlap);

                    var cand = new Mining.Candidate(stand, center, retreat, itemId);
                    (node, double rankScore) = rankBlast(node, grossValue, dist / moveTilesPerSecond);
                    if (!node.CanCollect && !seekingExit && !guaranteedExit)
                        continue;
                    bool isFindExit = seekingExit && (!node.CanCollect || grossValue < cost);
                    rawCandidates.Add((node, cand, isFindExit, itemCode));
                    candidateMetas.Add(new BlastCandidateMeta(
                        ToGrid(center),
                        rankScore,
                        coveredCount,
                        guaranteedExit,
                        stoneSetHash));
                    firstStand = stand;
                    added++;
                }
            }
        }

        if (rawCandidates.Count == 0)
            return;

        // Pre-filter to top MaxPlacedBlastCandidates with spatial-bucket and stone-set diversity.
        List<int> keptOrder = BlastCandidateFilter.SelectIndices(
            candidateMetas,
            MaxPlacedBlastCandidates,
            seekingExit,
            exitReserve: 8);

        for (int i = 0; i < keptOrder.Count; i++)
        {
            var entry = rawCandidates[keptOrder[i]];
            int id = AllocateId(MakeBlastId(entry.Cand.Center, entry.Cand.Stand, entry.ItemCode));
            BlastActionNode finalNode = entry.Node with { Id = id };
            output.Add(finalNode);
            bindings.Blasts[id] = new BlastBinding(entry.Cand, entry.IsFindExit);
        }
    }

    private void CollectSlingshotCandidates(
        SnapshotInput input,
        Slingshot shotTool,
        RouteMap routes,
        Dictionary<Point, double> allBreakableStones,
        BlastGeometry.StoneGrid stoneGrid,
        Rectangle retreatBaseBox,
        int effectiveHealth,
        double singleStoneExitProb,
        Func<Point, bool>? guaranteedExitPred,
        bool seekingExit,
        double moveTilesPerSecond,
        Func<BlastActionNode, double, double, (BlastActionNode Node, double Score)> rankBlast,
        List<BlastActionNode> output)
    {
        Farmer farmer = input.Farmer;
        ModConfig config = input.Config;

        List<ExplosiveShotPlanner.ShotCandidate> shots = ExplosiveShotPlanner.FindShotCandidates(
            input.Mine,
            farmer,
            shotTool,
            routes,
            allBreakableStones,
            stoneGrid,
            Mining.ExplosiveAmmoRadius,
            SlingshotFire.RangeTiles,
            maxWalk: int.MaxValue,
            isRejectedStand: input.IsRejectedStand,
            reservedStones: reservedStones,
            includeExitOnlyShots: seekingExit,
            maxApproachesPerImpact: 2);

        if (shots.Count == 0)
            return;

        int cost = config.BombCost(Mining.ExplosiveAmmo);
        int fullDamage = Mining.BlastDamage(farmer, Mining.ExplosiveAmmoRadius);
        double chargeRemaining = ExplosiveShotPlanner.ShotChargeRemaining(shotTool, input.LastShot);
        bool hasActiveBlasts = input.ActiveBlasts.Count > 0;

        var rawCandidates = new List<(BlastActionNode Node, Mining.Candidate Cand, bool IsFindExit)>(shots.Count);
        var candidateMetas = new List<BlastCandidateMeta>(shots.Count);

        for (int i = 0; i < shots.Count; i++)
        {
            ExplosiveShotPlanner.ShotCandidate shot = shots[i];
            if (hasActiveBlasts && (Mining.IsPendingCenter(input.ActiveBlasts, shot.Center)
                || !Mining.IsSafeFromPending(farmer, shot.Stand, input.ActiveBlasts)))
                continue;

            int selfDamage = ExplosiveShotPlanner.ConservativeDamageAtTile(
                retreatBaseBox, shot.Stand, shot.Impact, Mining.ExplosiveAmmoRadius, fullDamage);

            if (selfDamage > 0 && (!config.AllowTankBombs
                || !DecisionRules.CanAcceptDamage(effectiveHealth, selfDamage, config.MinimumBombHealth)))
                continue;

            double grossValue = 0.0;
            double sumX = 0.0;
            double sumY = 0.0;
            bool guaranteedExit = false;
            coveredIndexBuffer.Clear();

            for (int c = 0; c < shot.Stones.Length; c++)
            {
                Point st = shot.Stones[c];
                int sIdx = stoneGrid.GetStoneIndex(st.X, st.Y);
                if (sIdx >= 0)
                {
                    coveredIndexBuffer.Add(sIdx);
                    double val = stoneGrid.GetStoneValue(sIdx);
                    if (val > 0.0)
                    {
                        grossValue += val;
                        sumX += st.X * val;
                        sumY += st.Y * val;
                    }
                }
                if (!guaranteedExit && guaranteedExitPred is not null && guaranteedExitPred(st))
                    guaranteedExit = true;
            }

            if (!seekingExit && !guaranteedExit && grossValue < cost * 0.35)
                continue;

            int stoneCount = coveredIndexBuffer.Count;
            if (stoneCount == 0)
                continue;
            double exitProb = singleStoneExitProb > 0.0 && stoneCount > 0
                ? 1.0 - Math.Pow(1.0 - singleStoneExitProb, stoneCount)
                : 0.0;

            Point lootCenter = grossValue > 0.0
                ? new Point((int)Math.Round(sumX / grossValue), (int)Math.Round(sumY / grossValue))
                : shot.Center;

            int[] finalIndices = coveredIndexBuffer.Count > 0 ? coveredIndexBuffer.ToArray() : Array.Empty<int>();

            double fuseSec = shot.FlightUpdates * ExplosiveShotPlanner.FixedFrameSeconds;
            double actionSec = 0.25 + chargeRemaining + ToolControls.SelectionSeconds(farmer, shotTool);

            var node = new BlastActionNode(
                Id: 0,
                ToGrid(shot.Center),
                ToGrid(shot.Stand),
                ToGrid(shot.Stand),
                Mining.ExplosiveAmmo,
                cost,
                selfDamage,
                fuseSec,
                actionSec,
                IsSlingshot: true,
                AimPixelX: shot.Aim.X,
                AimPixelY: shot.Aim.Y,
                finalIndices,
                ToGrid(lootCenter),
                exitProb,
                guaranteedExit,
                CanOverlapFuse: true);

            var cand = new Mining.Candidate(shot.Stand, shot.Center, Retreat: null, Mining.ExplosiveAmmo,
                ShotTarget: shot.Aim, ShootingTool: shotTool, ShotFlightUpdates: shot.FlightUpdates);
            (node, double rankScore) = rankBlast(node, grossValue, shot.Distance / moveTilesPerSecond);
            if (!node.CanCollect && !seekingExit && !guaranteedExit)
                continue;
            bool isFindExit = seekingExit && (!node.CanCollect || grossValue < cost);
            rawCandidates.Add((node, cand, isFindExit));
            candidateMetas.Add(new BlastCandidateMeta(
                ToGrid(shot.Center),
                rankScore,
                stoneCount,
                guaranteedExit,
                BlastCandidateFilter.ComputeStoneSetHash(finalIndices)));
        }

        if (rawCandidates.Count == 0)
            return;

        List<int> keptOrder = BlastCandidateFilter.SelectIndices(
            candidateMetas,
            MaxSlingshotCandidates,
            seekingExit,
            exitReserve: 6);

        for (int i = 0; i < keptOrder.Count; i++)
        {
            var entry = rawCandidates[keptOrder[i]];
            int id = AllocateId(MakeBlastId(entry.Cand.Center, entry.Cand.Stand, itemCode: 4));
            BlastActionNode finalNode = entry.Node with { Id = id };
            output.Add(finalNode);
            bindings.Blasts[id] = new BlastBinding(entry.Cand, entry.IsFindExit);
        }
    }

    private void CollectDownedMummyBlasts(
        SnapshotInput input,
        RouteMap routes,
        int planningHealth,
        List<BlastActionNode> output)
    {
        var characters = input.Mine.characters;
        for (int i = 0; i < characters.Count; i++)
        {
            if (characters[i] is not Mummy { Health: > 0, IsInvisible: false } mummy || mummy.reviveTimer.Value <= 0)
                continue;
            if (input.AttemptedMonsters.Contains(mummy))
                continue;

            if (Mining.PlanMummyBlast(input.Mine, input.Farmer, routes, input.Config, mummy, planningHealth) is not { } cand)
                continue;

            bool isShot = cand.ItemId == Mining.ExplosiveAmmo;
            int cost = input.Config.BombCost(cand.ItemId);
            int damage = cand.Retreat is null ? Mining.BlastDamage(input.Farmer, cand.ItemId) : 0;
            int id = AllocateId(MakeBlastId(cand.Center, cand.Stand, itemCode: 9));

            output.Add(new BlastActionNode(
                id,
                ToGrid(cand.Center),
                ToGrid(cand.Stand),
                ToGrid(cand.Retreat ?? cand.Stand),
                cand.ItemId,
                cost,
                damage,
                isShot ? cand.ShotFlightUpdates * ExplosiveShotPlanner.FixedFrameSeconds : Mining.BombFuseSeconds,
                ActionSeconds: isShot
                    ? 0.25 + ExplosiveShotPlanner.ShotChargeRemaining(cand.ShootingTool, input.LastShot)
                        + ToolControls.SelectionSeconds(input.Farmer, cand.ShootingTool)
                    : 0.18 + ToolControls.SelectionSeconds(input.Farmer, Mining.FindBomb(input.Farmer, cand.ItemId)),
                IsSlingshot: isShot,
                AimPixelX: cand.ShotTarget.X,
                AimPixelY: cand.ShotTarget.Y,
                StoneIndices: Array.Empty<int>(),
                ToGrid(cand.Center),
                ExitCreationProbability: 0.0,
                GuaranteedExit: false,
                CanOverlapFuse: isShot || cand.Retreat is null,
                BonusValue: 3500.0,
                IsMandatory: true));
            bindings.Blasts[id] = new BlastBinding(cand, IsFindExit: false);
            break;
        }
    }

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
            if ((allowProfitPickaxe || isCinder) && (isCinder && cinderTarget || (value > 0.0 && (input.Policy.HasTargets || Mining.IsPickaxeNode(stone.ItemId, mine)))))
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
                    mapWidth, mapHeight, back!);
                if (unlocked >= 400.0)
                {
                    var node = new PickaxeActionNode(
                        Id: 0, ToGrid(tile), ToGrid(approach), swings, actionSeconds, value,
                        stoneIdx, singleStoneExitProb, guaranteedExit, UnlocksClusterValue: unlocked,
                        IsObstacleClear: true, IsCinderShard: isCinder);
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
                    mapWidth, mapHeight, back);
                if (unlocked >= 400.0)
                {
                    double actionSeconds = selectionSeconds + swings * secondsPerSwing;
                    bool guaranteedExit = guaranteedExitPred is not null && guaranteedExitPred(tile);
                    var node = new PickaxeActionNode(
                        Id: 0, ToGrid(tile), ToGrid(approach), swings, actionSeconds, Value: 0.0,
                        StoneIndex: -1, singleStoneExitProb, guaranteedExit, UnlocksClusterValue: unlocked,
                        IsObstacleClear: true, IsCinderShard: false);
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
        xTile.Layers.Layer back)
    {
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
                    unlockedValue += stoneVal;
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

        return unlockedValue;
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
            dropBuffer);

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
        int standingRadius = Math.Max(32, pickupRadiusPixels - Navigation.CenterTolerance);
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
            Point? standTile = FindLootStandTile(routes, centroid, standingRadius, input.IsRejectedStand,
                seed.Recovery ? (input.Mine, seed.Debris, pickupRadiusPixels) : null);
            if (standTile is null && (!allInMagnetRange || seed.Recovery))
                continue;

            // A centroid within reach does not imply every pile is within reach.
            // Keep a common stand, or leave the new pile available for a later stop.
            for (int j = i + 1; seed.CanAccept && stack.Quantity == 0 && j < dropBuffer.Count; j++)
            {
                LootDrop next = dropBuffer[j];
                if (assigned[j] || !next.CanAccept || competing?[j].Quantity > 0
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

            // Skip low-value ordinary clutter (especially distant single stones/slimes) to avoid cross-map detours.
            if (!seed.Recovery && !required && !priority && !special && input.ValuePerSecond > 0.0)
            {
                double minClusterValue = allInMagnetRange
                    ? input.ValuePerSecond * 0.10
                    : input.ValuePerSecond * 0.25;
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
        List<LootDrop>? drops = null)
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
                if (walkDist < bestDist || (walkDist == bestDist && pixDistSq < bestPixelDistSq))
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
        int planningHealth,
        bool mustClearMonsters,
        bool needExitSearch,
        List<CombatTargetNode> combatNodes,
        List<VolcanoNode> volcanoNodes)
    {
        GameLocation mine = input.Mine;
        Farmer farmer = input.Farmer;
        ModConfig config = input.Config;

        bool CanBombMummy() => input.AllowBlasts
            && Mining.HasUsableExplosive(mine, farmer, config, config.BombsPerFloor - input.BombsUsed, planningHealth);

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
                infested: mustClearMonsters, canBombMummy: CanBombMummy()) is { } target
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

    private static bool CanClearVolcanoMonsters(Farmer farmer, ModConfig config)
    {
        var items = farmer.Items;
        for (int i = 0; i < items.Count; i++)
        {
            if (items[i] is MeleeWeapon { maxDamage.Value: > 0 })
                return true;
        }
        return SlingshotCombat.FindLoadedWeapon(farmer, config.WeaponIds) is not null;
    }
}
