using System;
using System.Collections.Generic;
using System.Diagnostics;
using Xunit;

namespace AutoStaircase.Tests;

public sealed class TimelinePlannerTests
{
    private static readonly ShadowPrices StandardPrices = new(
        ValuePerSecond: 200.0,
        StaircaseShadowCost: 400.0,
        ExtraFloorBonus: 120.0,
        FloorEntryThreshold: 150.0);

    private static double? EuclideanTime(GridPoint a, GridPoint b, double tilesPerSecond = 5.0) =>
        a.DistanceTo(b) / tilesPerSecond;

    [Theory]
    [InlineData(-50, 1, 120)]
    [InlineData(0, 1, 75.833333333)]
    [InlineData(50, 2, 0)]
    public void ShaftAndLadderCompareOnlyExtraTransitionTime(int preference, int chosen, double score)
    {
        var plan = new TimelinePlanner().Plan(new FloorSnapshot
        {
            HasExistingExit = true,
            TimePreference = preference,
            Exits = [
                new ExitNode(1, default, default, true, 2, true, 51),
                new ExitNode(2, default, default, false, 1, true, 0)
            ]
        }, StandardPrices);

        Assert.Equal(chosen, Assert.IsType<TakeExitIntent>(plan.PrimaryIntent).Exit.Id);
        Assert.Equal(score, plan.BaselineExitScore, 6);
    }

    [Fact]
    public void HarvestingWithSurplusStairsWalksToNearbyExitAndMinesProfitableOre()
    {
        var state = new StrategicState(DungeonKind.SkullCavern, MiningGoal.MaxValue, 0, 1200, 2500, 30, 100, 500, 0, 0, 0, 0);
        var surplus = StandardPrices with { StaircaseShadowCost = 0 };
        var stairs = new[] { new StaircasePlacementNode(new GridPoint(0, 1), default) };
        var nearby = new GridPoint(5, 0);
        var floor = new FloorSnapshot
        {
            HasExistingExit = true,
            Exits = [new ExitNode(1, nearby, nearby, false, 1, true, 0)],
            StaircasePlacements = stairs,
            MoveTilesPerSecond = 5
        };
        var planner = new TimelinePlanner();
        Assert.IsType<PlaceStaircaseIntent>(planner.Plan(floor, surplus).PrimaryIntent);
        Assert.IsType<TakeExitIntent>(planner.Plan(floor, surplus.ForStaircaseUse(state, false, floor)).PrimaryIntent);
        Assert.Equal(surplus, surplus.ForStaircaseUse(state, true, floor));
        Assert.Equal(surplus, surplus.ForStaircaseUse(state with { Goal = MiningGoal.ReachFloor }, false, floor));

        var sparseOre = new FloorSnapshot
        {
            StaircasePlacements = stairs,
            StoneValues = [200],
            Pickaxes = [new PickaxeActionNode(2, new GridPoint(1, 0), default, 1, 0.2, 200, 0, 0, false, 0, false, false)]
        };
        // With abundant surplus staircases, a single low-margin ore below FloorEntryThreshold is skipped via staircase.
        Assert.IsType<PlaceStaircaseIntent>(planner.Plan(sparseOre, surplus).PrimaryIntent);
        Assert.IsType<PlaceStaircaseIntent>(planner.Plan(sparseOre, surplus.ForStaircaseUse(state, false, sparseOre)).PrimaryIntent);

        var richOre = new FloorSnapshot
        {
            StaircasePlacements = stairs,
            StoneValues = [450],
            Pickaxes = [new PickaxeActionNode(2, new GridPoint(1, 0), default, 1, 0.2, 450, 0, 0, false, 0, false, false)]
        };
        Assert.IsType<SwingPickaxeIntent>(planner.Plan(richOre, surplus.ForStaircaseUse(state, false, richOre)).PrimaryIntent);
    }

    [Fact]
    public void StaircaseAddsOnePlacementUpdatePlusSelectionBeforeSharedDescent()
    {
        var adjacent = new GridPoint(1, 0);
        TimelinePlan Plan(int selection) => new TimelinePlanner().Plan(new FloorSnapshot
        {
            HasExistingExit = true,
            Exits = [new ExitNode(1, adjacent, adjacent, false, 1, true, 0)],
            StaircasePlacements = [new StaircasePlacementNode(new GridPoint(0, 1), default)],
            StaircaseSelectionSeconds = selection / 60d,
            DistanceSecondsProvider = (a, b) => a == b ? 0 : 2.5 / 60d
        }, StandardPrices with { StaircaseShadowCost = 0 });

        Assert.IsType<PlaceStaircaseIntent>(Plan(0).PrimaryIntent);
        Assert.Equal(-200 / 60d, Plan(0).BaselineExitScore, 6);
        Assert.Equal(-400 / 60d, Plan(1).BaselineExitScore, 6);
        Assert.IsType<TakeExitIntent>(Plan(2).PrimaryIntent);
    }

    [Theory]
    [InlineData(-50, 0)]
    [InlineData(0, 5)]
    [InlineData(50, 20)]
    public void PausedMenuIsPricedSeparatelyFromGameTimeAndDoesNotAdvanceFuse(int preference, double pausedCost)
    {
        var snapshot = new FloorSnapshot
        {
            TimePreference = preference,
            ActiveBlasts = [new ActiveBlastNode(default, 0, 0.1, 0, default, 0, default)],
            Loot = [new LootClusterNode(1, default, 500, false, false, false, 0.05, false, true,
                Menu: new MenuTiming(0.05, 0.15))],
            HasExistingExit = true,
            Exits = [new ExitNode(2, default, default, false, 1, true, 0)]
        };

        var plan = new TimelinePlanner().Plan(snapshot, StandardPrices);
        Assert.IsType<SweepLootIntent>(plan.PrimaryIntent);
        Assert.Equal(500 - 20 - pausedCost, plan.ExpectedScore, 6);
    }

    [Fact]
    public void CombinedRingAndReplacementMenuUsesOneBatchAndOnePausedPull()
    {
        var snapshot = new FloorSnapshot
        {
            TimePreference = 50,
            RingChange = new MenuTiming(0.02, 0.1),
            Loot = [new LootClusterNode(1, default, 500, false, false, false, 0, false, true,
                Menu: new MenuTiming(0.02, 0.4), WithRingChange: new MenuTiming(0.02, 0.46))],
            HasExistingExit = true,
            Exits = [new ExitNode(2, default, default, false, 1, true, 0)]
        };
        var plan = new TimelinePlanner().Plan(snapshot, StandardPrices);
        Assert.IsType<SweepLootIntent>(plan.PrimaryIntent);
        Assert.Equal(408, plan.ExpectedScore, 6);
    }

    [Theory]
    [InlineData(false, -50, 29)]
    [InlineData(false, 0, 80)]
    [InlineData(false, 50, 233)]
    [InlineData(true, -50, 233)]
    public void FirstChestPricesTheOpeningAndReceipt(bool multiplayer, int preference, int updates)
    {
        var plan = new TimelinePlanner().Plan(new FloorSnapshot
        {
            Chests = [new ChestNode(1, default, default, false, true, false,
                VanillaActionTiming.InitialChestReceipt(multiplayer))],
            TimePreference = preference,
            HasExistingExit = true,
            Exits = [new ExitNode(2, default, default, false, 1, true, 0)]
        }, StandardPrices);
        Assert.Equal(5000 - updates / 60d * 200, plan.ExpectedScore, 6);
    }

    [Theory]
    [InlineData(-50, 0, 4, 0)]
    [InlineData(0, 0, 4, 200)]
    [InlineData(50, 0, 4, 800)]
    [InlineData(-50, 4, 4, 800)]
    [InlineData(0, 1, 3, 300)]
    public void RequiredChestChargesReceiptTimeWithoutSkippingTheReward(int preference, double game, double real, double cost)
    {
        var chest = new ChestNode(9, default, default, false, true, false, new MenuTiming(game, real));
        var plan = new TimelinePlanner().Plan(new FloorSnapshot
        {
            Chests = [chest],
            TimePreference = preference,
            HasExistingExit = true,
            Exits = [new ExitNode(10, default, default, false, 1, true, 0)]
        }, StandardPrices);
        Assert.Equal(9, Assert.IsType<OpenChestIntent>(plan.PrimaryIntent).Chest.Id);
        Assert.Equal(5000 - cost, plan.ExpectedScore, 6);
    }

    [Theory]
    [InlineData(2, 2)]
    [InlineData(12, 1)]
    public void SweepOnlyExecutesThePlannedDropsAtItsFirstStand(int secondX, int expectedCount)
    {
        var origin = new GridPoint(2, 0);
        var exit = new GridPoint(14, 0);
        var snapshot = new FloorSnapshot
        {
            PlayerTile = origin,
            PickupTilesResolved = true,
            MoveTilesPerSecond = 5,
            Loot =
            [
                new LootClusterNode(1, origin, 900, false, false, false, 0.3, true, true),
                new LootClusterNode(2, new GridPoint(secondX, 0), 1000, false, false, false, 0.3, true, true)
            ],
            HasExistingExit = true,
            Exits = [new ExitNode(3, exit, exit, false, 1, true, 0)]
        };
        var plan = new TimelinePlanner().Plan(snapshot, StandardPrices, budgetMilliseconds: 20);
        Assert.Equal(2, plan.PlannedNodeIds.Count);
        var sweep = Assert.IsType<SweepLootIntent>(plan.PrimaryIntent);
        Assert.Equal(origin, sweep.TargetTile);
        Assert.Equal(expectedCount, sweep.LootIds.Length);
        Assert.Equal(expectedCount == 2 ? exit : new GridPoint(secondX, 0), sweep.LeadTile);
        if (expectedCount == 1)
            Assert.Equal(1, sweep.LootIds[0]);
    }

    [Fact]
    public void PickupLeadsTowardNextMiningStandWithoutTargetingTheRock()
    {
        var stand = new GridPoint(4, 0);
        var exit = new GridPoint(8, 0);
        var plan = new TimelinePlanner().Plan(new FloorSnapshot
        {
            PickupTilesResolved = true,
            Loot = [new LootClusterNode(1, default, 900, true, true, true, 0.3, true, true)],
            StoneValues = [1000],
            Pickaxes = [new PickaxeActionNode(2, new GridPoint(4, 1), stand, 1, 0.2, 1000, 0, 0, false, 0, false, false)],
            HasExistingExit = true,
            Exits = [new ExitNode(3, exit, exit, false, 1, true, 0)]
        }, StandardPrices, budgetMilliseconds: 20);

        Assert.Equal(stand, Assert.IsType<SweepLootIntent>(plan.PrimaryIntent).LeadTile);
    }

    [Fact]
    public void SimultaneousPickupChargesOnlyTheLongestPull()
    {
        var snapshot = new FloorSnapshot
        {
            PickupTilesResolved = true,
            Loot =
            [
                new LootClusterNode(1, default, 500, false, false, false, 0.2, true, true),
                new LootClusterNode(2, default, 400, false, false, false, 0.3, true, true),
                new LootClusterNode(3, default, 300, false, false, false, 0.1, true, true)
            ],
            HasExistingExit = true,
            Exits = [new ExitNode(4, default, default, false, 1, true, 0)]
        };
        var plan = new TimelinePlanner().Plan(snapshot, StandardPrices, budgetMilliseconds: 20);
        Assert.Equal(3, Assert.IsType<SweepLootIntent>(plan.PrimaryIntent).LootIds.Length);
        Assert.Equal(1200 - 0.3 * 200, plan.ExpectedScore, 6);
    }

    [Theory]
    [InlineData(1, 1, 0, 1, 1)] // one empty slot, different types
    [InlineData(1, 0, 0, 2, 2)] // same type shares the new stack
    [InlineData(1, 0, 0, 1, 1)] // a new stack that is already full
    [InlineData(0, 0, 1, 999, 1)] // one unit of space in an existing stack
    [InlineData(0, 0, 2, 999, 2)]
    [InlineData(2, 1, 0, 1, 2)]
    public void GroundLootSharesCapacityAcrossStops(int slots, int group, int room, int limit, int expected)
    {
        var snapshot = new FloorSnapshot
        {
            FreeSlots = slots,
            PickupTilesResolved = true,
            Loot =
            [
                new LootClusterNode(1, default, 500, false, false, false, 0, true, true,
                    Stack: new PickupStack(0, 1, room, limit)),
                new LootClusterNode(2, new GridPoint(1, 0), 2000, false, false, false, 0, true, true,
                    Stack: new PickupStack(group, 1, room, limit))
            ],
            HasExistingExit = true,
            Exits = [new ExitNode(3, default, default, false, 1, true, 0)]
        };
        var plan = new TimelinePlanner().Plan(snapshot, StandardPrices, budgetMilliseconds: 20);
        Assert.Equal(expected, plan.PlannedNodeIds.Count);
        Assert.Contains(2, plan.PlannedNodeIds);
    }

    [Fact]
    public void ReplanningReleasesThePreviousPickupWhenTheFloorChanges()
    {
        var planner = new TimelinePlanner();
        var remote = new LootClusterNode(1, new GridPoint(5, 0), 1000, false, false, false, 0.3, true, true,
            Stack: new PickupStack(0, 1, 0, 1));
        var nearby = remote with { Id = 2, Tile = default, Value = 2000, Stack = new PickupStack(1, 1, 0, 1) };
        TimelinePlan Plan(LootClusterNode[] drops, IReadOnlyList<int>? previous = null, bool reachable = true) =>
            planner.Plan(new FloorSnapshot
            {
                FreeSlots = 1,
                PickupTilesResolved = true,
                Loot = drops,
                HasExistingExit = true,
                Exits = [new ExitNode(3, default, default, false, 1, true, 0)],
                DistanceSecondsProvider = (a, b) => a == b || reachable ? EuclideanTime(a, b) : null
            }, StandardPrices, previousPlannedNodeIds: previous, budgetMilliseconds: 20);

        var original = Plan([remote]);
        Assert.Equal(1, Assert.Single(original.PlannedNodeIds));
        // Five tiles each way plus the pull cost 460g. A prior plan cannot override that cost.
        var previous = original.PlannedNodeIds;
        Assert.IsType<TakeExitIntent>(Plan([remote with { Value = 450 }], previous).PrimaryIntent);
        Assert.IsType<TakeExitIntent>(Plan([remote], previous, reachable: false).PrimaryIntent);
        Assert.IsType<TakeExitIntent>(Plan([], previous).PrimaryIntent);
        Assert.Equal(2, Assert.Single(Plan([remote, nearby], previous).PlannedNodeIds));
    }

    [Fact]
    public void RecoveryRefundMustCoverDetourEvenWhenNoExitExists()
    {
        var planner = new TimelinePlanner();
        TimelinePlan Plan(int tiles) => planner.Plan(new FloorSnapshot
        {
            MoveTilesPerSecond = 5,
            PickupTilesResolved = true,
            Loot = [new LootClusterNode(1, new GridPoint(tiles, 0), 120, false, false, false, 0, false, true,
                Menu: new MenuTiming(0, 0.4))]
        }, StandardPrices);

        Assert.Equal(60, Plan(1).ExpectedScore, 6);
        Assert.IsType<HandoffIntent>(Plan(3).PrimaryIntent);
    }

    [Fact]
    public void MenuPreferenceChangesShortlistAndOnlyOneReplacementIsPlanned()
    {
        var drops = new LootClusterNode[49];
        for (int i = 0; i < 48; i++)
            drops[i] = new LootClusterNode(i + 1, default, 500, false, false, false, 0, false, true);
        drops[48] = drops[0] with { Id = 49, Value = 510, Menu = new MenuTiming(0, 0.1) };

        TimelinePlan Plan(int preference) => new TimelinePlanner().Plan(new FloorSnapshot
        {
            TimePreference = preference,
            Loot = drops,
            HasExistingExit = true,
            Exits = [new ExitNode(51, default, default, false, 1, true, 0)]
        }, StandardPrices, budgetMilliseconds: 20);

        Assert.Equal(49, Assert.Single(Plan(-50).PlannedNodeIds));
        Assert.NotEqual(49, Assert.Single(Plan(50).PlannedNodeIds));
    }

    [Fact]
    public void PendingCoverageReservesSharedStonesUntilTheLastPendingActionEnds()
    {
        var reserved = new HashSet<int>();
        var added = new List<int>();
        PendingCoverage.Claim([1, 2], reserved, added);
        Assert.Equal(new[] { 1, 2 }, added);
        PendingCoverage.Claim([2, 3], reserved, added);
        Assert.Equal(new[] { 3 }, added);
        PendingCoverage.Claim([2, 3], reserved, added);
        Assert.Empty(added);

        // Next frame the first action has missed. The second is still settling.
        reserved.Clear();
        PendingCoverage.Claim([2, 3], reserved, added);
        Assert.DoesNotContain(1, reserved);
        Assert.Contains(2, reserved);
        reserved.Clear();
        PendingCoverage.Claim([1, 2], reserved, added);
        Assert.Equal(new[] { 1, 2 }, added);
    }

    [Fact]
    public void RemoteBlastNeedsCollectibleNetValueUnlessItCanCreateAnExit()
    {
        var shot = new BlastActionNode(1, new GridPoint(20, 0), default, default, "(O)441", 100, 0,
            0.2, 0.1, true, [0], new GridPoint(20, 0), 0, false, true);
        var planner = new TimelinePlanner();
        TimelinePlan Plan(double? travel, bool seekExit = false, bool canCollect = true) => planner.Plan(new FloorSnapshot
        {
            Blasts = [shot with { GuaranteedExit = seekExit, CanCollect = canCollect }],
            Stock = new Dictionary<string, int> { ["(O)441"] = 1 },
            StoneValues = [900],
            PickupTilesResolved = true,
            HasExistingExit = !seekExit,
            Exits = seekExit ? [] : [new ExitNode(2, default, default, false, 1, true, 0)],
            DistanceSecondsProvider = (_, _) => travel
        }, StandardPrices);

        double near = BlastCandidateFilter.PickupNet(900, 1, 0, 200);
        Assert.Equal(640, near);
        Assert.Equal(480, BlastCandidateFilter.Estimate(shot, near, 0, 0, 0, 200, 0), 6);
        Assert.Equal(280, Plan(1).ExpectedScore, 6); // Also walk back to the existing exit.
        Assert.IsType<TakeExitIntent>(Plan(5).PrimaryIntent);
        Assert.IsType<TakeExitIntent>(Plan(null).PrimaryIntent);
        Assert.IsType<TakeExitIntent>(Plan(0, canCollect: false).PrimaryIntent);
        var search = Plan(null, seekExit: true);
        Assert.IsType<ShootExplosiveIntent>(search.PrimaryIntent);
        Assert.Equal(Plan(0, seekExit: true, canCollect: false).ExpectedScore, search.ExpectedScore, 6);
        Assert.IsType<TakeExitIntent>(Plan(null).PrimaryIntent);
    }

    [Fact]
    public void ActiveBlastFuseInterleavesProfitableSlingshotShotBeforeWaiting()
    {
        var planner = new TimelinePlanner();
        var shot = new BlastActionNode(
            Id: 42,
            Center: new GridPoint(7, 0),
            Stand: new GridPoint(4, 0),
            RetreatTile: new GridPoint(4, 0),
            ItemId: "(O)441",
            Cost: 300,
            Damage: 0,
            FuseSeconds: 0.15,
            ActionSeconds: 0.25,
            IsSlingshot: true,
            StoneIndices: new[] { 0 },
            WeightedLootCenter: new GridPoint(7, 0),
            ExitCreationProbability: 0.0,
            GuaranteedExit: false,
            CanOverlapFuse: true);

        var snapshot = new FloorSnapshot
        {
            PlayerTile = new GridPoint(4, 0),
            MoveTilesPerSecond = 5.0,
            MagnetRadiusTiles = 2.0,
            StoneValues = new[] { 800.0 },
            Stock = new Dictionary<string, int> { ["(O)441"] = 10 },
            Blasts = new[] { shot },
            ActiveBlasts = new[]
            {
                new ActiveBlastNode(
                    Center: new GridPoint(0, 0),
                    RadiusTiles: 4.0,
                    RemainingSeconds: 2.0,
                    Damage: 0,
                    ExpectedLootCenter: new GridPoint(0, 0),
                    ExpectedValue: 2000.0,
                    SafeEdgeTile: new GridPoint(4, 0))
            },
            StaircasePlacements = new[] { new StaircasePlacementNode(new GridPoint(4, 0), new GridPoint(4, 0)) },
            DistanceSecondsProvider = (a, b) => EuclideanTime(a, b)
        };

        TimelinePlan plan = planner.Plan(snapshot, StandardPrices);

        var shootIntent = Assert.IsType<ShootExplosiveIntent>(plan.PrimaryIntent);
        Assert.Equal(42, shootIntent.Shot.Id);
        Assert.True(plan.IsMiningActivity);
        Assert.True(plan.ExpectedScore > plan.BaselineExitScore);
    }

    [Fact]
    public void ParallelBombAndSlingshotTimelineBeatsBombAloneByAbsorbingShotInFuseWindow()
    {
        var planner = new TimelinePlanner();

        var bomb = new BlastActionNode(
            Id: 10,
            Center: new GridPoint(0, 0),
            Stand: new GridPoint(0, 0),
            RetreatTile: new GridPoint(4, 0),
            ItemId: "(O)287",
            Cost: 1000,
            Damage: 0,
            FuseSeconds: 2.6,
            ActionSeconds: 0.15,
            IsSlingshot: false,
            StoneIndices: new[] { 0, 1 },
            WeightedLootCenter: new GridPoint(0, 0),
            ExitCreationProbability: 0.0,
            GuaranteedExit: false,
            CanOverlapFuse: true);

        var shot = new BlastActionNode(
            Id: 20,
            Center: new GridPoint(7, 0),
            Stand: new GridPoint(4, 0),
            RetreatTile: new GridPoint(4, 0),
            ItemId: "(O)441",
            Cost: 300,
            Damage: 0,
            FuseSeconds: 0.15,
            ActionSeconds: 0.25,
            IsSlingshot: true,
            StoneIndices: new[] { 2 },
            WeightedLootCenter: new GridPoint(7, 0),
            ExitCreationProbability: 0.0,
            GuaranteedExit: false,
            CanOverlapFuse: true);

        var bombOnlySnapshot = new FloorSnapshot
        {
            PlayerTile = new GridPoint(0, 0),
            MoveTilesPerSecond = 5.0,
            MagnetRadiusTiles = 2.0,
            StoneValues = new[] { 1500.0, 1500.0, 650.0 },
            Stock = new Dictionary<string, int> { ["(O)287"] = 5, ["(O)441"] = 10 },
            Blasts = new[] { bomb },
            StaircasePlacements = new[] { new StaircasePlacementNode(new GridPoint(0, 0), new GridPoint(0, 0)) },
            HasExistingExit = true,
            Exits = new[] { new ExitNode(1, new GridPoint(0, 1), new GridPoint(0, 1), false, 1.0, true, 0) },
            DistanceSecondsProvider = (a, b) => EuclideanTime(a, b)
        };

        var combinedSnapshot = new FloorSnapshot
        {
            PlayerTile = new GridPoint(0, 0),
            MoveTilesPerSecond = 5.0,
            MagnetRadiusTiles = 2.0,
            StoneValues = new[] { 1500.0, 1500.0, 650.0 },
            Stock = new Dictionary<string, int> { ["(O)287"] = 5, ["(O)441"] = 10 },
            Blasts = new[] { bomb, shot },
            StaircasePlacements = new[] { new StaircasePlacementNode(new GridPoint(0, 0), new GridPoint(0, 0)) },
            HasExistingExit = true,
            Exits = new[] { new ExitNode(1, new GridPoint(0, 1), new GridPoint(0, 1), false, 1.0, true, 0) },
            DistanceSecondsProvider = (a, b) => EuclideanTime(a, b)
        };

        TimelinePlan bombOnlyPlan = planner.Plan(bombOnlySnapshot, StandardPrices);
        TimelinePlan combinedPlan = planner.Plan(combinedSnapshot, StandardPrices);

        var placeBomb = Assert.IsType<PlaceBombIntent>(combinedPlan.PrimaryIntent);
        Assert.Equal(10, placeBomb.Blast.Id);
        Assert.Equal(new[] { 10, 20 }, combinedPlan.PlannedNodeIds);
        // The slingshot yields 650 - 300 = 350g net with zero extra fuse wait because it fits inside the 2.6s fuse.
        Assert.True(combinedPlan.ExpectedScore > bombOnlyPlan.ExpectedScore + 250.0,
            $"Expected parallel bomb+shot ({combinedPlan.ExpectedScore:F1}) to exceed bomb-only ({bombOnlyPlan.ExpectedScore:F1}) by > 250g");
    }

    [Fact]
    public void ActiveBlastWithNoSideActionsEmitsPrepositionIntentThenWaitIntentAtSafeEdge()
    {
        var planner = new TimelinePlanner();
        var active = new ActiveBlastNode(
            Center: new GridPoint(10, 10),
            RadiusTiles: 4.0,
            RemainingSeconds: 1.8,
            Damage: 0,
            ExpectedLootCenter: new GridPoint(10, 10),
            ExpectedValue: 2200.0,
            SafeEdgeTile: new GridPoint(10, 6));

        var awaySnapshot = new FloorSnapshot
        {
            PlayerTile = new GridPoint(10, 2),
            MoveTilesPerSecond = 5.0,
            MagnetRadiusTiles = 2.0,
            ActiveBlasts = new[] { active },
            StaircasePlacements = new[] { new StaircasePlacementNode(new GridPoint(10, 2), new GridPoint(10, 2)) },
            DistanceSecondsProvider = (a, b) => EuclideanTime(a, b)
        };

        TimelinePlan awayPlan = planner.Plan(awaySnapshot, StandardPrices);
        var prep = Assert.IsType<PrepositionForBlastIntent>(awayPlan.PrimaryIntent);
        Assert.Equal(new GridPoint(10, 6), prep.EdgeTile);
        Assert.Equal(1.8, prep.RemainingSeconds, 3);
        Assert.True(awayPlan.IsMiningActivity);

        var atEdgeSnapshot = new FloorSnapshot
        {
            PlayerTile = new GridPoint(10, 6),
            MoveTilesPerSecond = 5.0,
            MagnetRadiusTiles = 2.0,
            ActiveBlasts = new[] { active },
            StaircasePlacements = new[] { new StaircasePlacementNode(new GridPoint(10, 6), new GridPoint(10, 6)) },
            DistanceSecondsProvider = (a, b) => EuclideanTime(a, b)
        };

        TimelinePlan atEdgePlan = planner.Plan(atEdgeSnapshot, StandardPrices);
        var wait = Assert.IsType<WaitForActiveBlastsIntent>(atEdgePlan.PrimaryIntent);
        Assert.Equal(1.8, wait.RemainingSeconds, 3);
        Assert.True(atEdgePlan.IsMiningActivity);
    }

    [Fact]
    public void ExitCreationProbabilityBonusBreaksTieInFavorOfExitRevealingBlast()
    {
        var planner = new TimelinePlanner();

        var lowExitBlast = new BlastActionNode(
            Id: 101,
            Center: new GridPoint(3, 0),
            Stand: new GridPoint(3, 0),
            RetreatTile: new GridPoint(3, 3),
            ItemId: "(O)287",
            Cost: 1000,
            Damage: 0,
            FuseSeconds: 2.6,
            ActionSeconds: 0.15,
            IsSlingshot: false,
            StoneIndices: new[] { 0 },
            WeightedLootCenter: new GridPoint(3, 0),
            ExitCreationProbability: 0.04,
            GuaranteedExit: false,
            CanOverlapFuse: true);

        var highExitBlast = new BlastActionNode(
            Id: 102,
            Center: new GridPoint(-3, 0),
            Stand: new GridPoint(-3, 0),
            RetreatTile: new GridPoint(-3, 3),
            ItemId: "(O)287",
            Cost: 1000,
            Damage: 0,
            FuseSeconds: 2.6,
            ActionSeconds: 0.15,
            IsSlingshot: false,
            StoneIndices: new[] { 1 },
            WeightedLootCenter: new GridPoint(-3, 0),
            ExitCreationProbability: 0.65,
            GuaranteedExit: false,
            CanOverlapFuse: true);

        var snapshot = new FloorSnapshot
        {
            PlayerTile = new GridPoint(0, 0),
            MoveTilesPerSecond = 5.0,
            StoneValues = new[] { 2400.0, 2400.0 },
            Stock = new Dictionary<string, int> { ["(O)287"] = 1 },
            Blasts = new[] { lowExitBlast, highExitBlast },
            HasExistingExit = false,
            StaircasePlacements = new[] { new StaircasePlacementNode(new GridPoint(0, 0), new GridPoint(0, 0)) },
            DistanceSecondsProvider = (a, b) => EuclideanTime(a, b)
        };

        TimelinePlan plan = planner.Plan(snapshot, StandardPrices);

        var bombIntent = Assert.IsType<PlaceBombIntent>(plan.PrimaryIntent);
        Assert.Equal(102, bombIntent.Blast.Id);
    }

    [Fact]
    public void OneTileObstacleClearUnlocksHighValueClusterBehindIt()
    {
        var planner = new TimelinePlanner();

        var obstacleRock = new PickaxeActionNode(
            Id: 301,
            Rock: new GridPoint(2, 0),
            Stand: new GridPoint(1, 0),
            Swings: 1,
            ActionSeconds: 0.45,
            Value: 10.0,
            StoneIndex: 0,
            ExitCreationProbability: 0.02,
            GuaranteedExit: false,
            UnlocksClusterValue: 2600.0,
            IsObstacleClear: true,
            IsCinderShard: false);

        var snapshot = new FloorSnapshot
        {
            PlayerTile = new GridPoint(0, 0),
            MoveTilesPerSecond = 5.0,
            StoneValues = new[] { 10.0 },
            Pickaxes = new[] { obstacleRock },
            HasExistingExit = true,
            Exits = new[] { new ExitNode(1, new GridPoint(0, 1), new GridPoint(0, 1), false, 1.0, true, 0) },
            DistanceSecondsProvider = (a, b) => EuclideanTime(a, b)
        };

        TimelinePlan plan = planner.Plan(snapshot, StandardPrices);

        var swing = Assert.IsType<SwingPickaxeIntent>(plan.PrimaryIntent);
        Assert.Equal(301, swing.Node.Id);
        Assert.True(plan.IsMiningActivity);
        Assert.True(plan.ExpectedScore > plan.BaselineExitScore + 1500.0);
    }

    [Fact]
    public void VolcanoSkipsMarginalSideRouteWhenChangingRowsConsumesItsGain()
    {
        TimelinePlan Plan(int slot, double speed)
        {
            int selection = VanillaActionTiming.SelectionUpdates(slot, 0, false);
            double seconds = VanillaActionTiming.WateringSeconds(false, 1, speed, selection);
            return new TimelinePlanner().Plan(new FloorSnapshot
            {
                Dungeon = DungeonKind.Volcano,
                HasExistingExit = true,
                Exits = [new ExitNode(1, default, default, false, 1, true, 0)],
                VolcanoActions = [new VolcanoNode(2, VolcanoActionKind.WaterLava,
                    new GridPoint(0, 1), default, 2, 1, seconds, 276, false, false)]
            }, StandardPrices with { FloorEntryThreshold = 0 });
        }

        Assert.IsType<VolcanoActionIntent>(Plan(0, 1).PrimaryIntent);
        Assert.IsType<TakeExitIntent>(Plan(13, 1).PrimaryIntent);
        Assert.IsType<VolcanoActionIntent>(Plan(13, 0.66).PrimaryIntent);
    }

    [Fact]
    public void VolcanoPrefersMainPathHarvestOverCostlySideDetour()
    {
        var planner = new TimelinePlanner();
        var volcanoPrices = new ShadowPrices(
            ValuePerSecond: 180.0,
            StaircaseShadowCost: 0.0,
            ExtraFloorBonus: 1800.0,
            FloorEntryThreshold: 120.0);

        var onMainPathTooth = new VolcanoNode(
            Id: 501,
            Kind: VolcanoActionKind.Forage,
            TargetTile: new GridPoint(15, 1),
            Stand: new GridPoint(15, 1),
            Direction: 1,
            ChargeLevel: 0,
            ActionSeconds: 0.25,
            Value: 1100.0,
            AdvancesMainPath: true,
            RequiredForExit: false);

        var farSideDetourTooth = new VolcanoNode(
            Id: 502,
            Kind: VolcanoActionKind.Forage,
            TargetTile: new GridPoint(0, 24),
            Stand: new GridPoint(0, 24),
            Direction: 2,
            ChargeLevel: 0,
            ActionSeconds: 0.25,
            Value: 1200.0,
            AdvancesMainPath: false,
            RequiredForExit: false);

        var snapshot = new FloorSnapshot
        {
            Dungeon = DungeonKind.Volcano,
            Floor = 4,
            PlayerTile = new GridPoint(0, 0),
            MoveTilesPerSecond = 5.0,
            HasExistingExit = true,
            Exits = new[]
            {
                new ExitNode(900, new GridPoint(30, 0), new GridPoint(30, 0), false, 1.0, true, 0)
            },
            VolcanoActions = new[] { onMainPathTooth, farSideDetourTooth },
            DistanceSecondsProvider = (a, b) => EuclideanTime(a, b)
        };

        TimelinePlan plan = planner.Plan(snapshot, volcanoPrices);

        var action = Assert.IsType<VolcanoActionIntent>(plan.PrimaryIntent);
        Assert.Equal(501, action.Action.Id);
        Assert.True(plan.IsMiningActivity);
        Assert.DoesNotContain(502, plan.PlannedNodeIds);
    }

    [Fact]
    public void HardRulesHandleChestsRequiredFullInventoryAndInfestedStaircaseSkip()
    {
        var planner = new TimelinePlanner();

        var chest = new ChestNode(700, new GridPoint(3, 0), new GridPoint(2, 0), false, CanAccept: true, CanMakeRoom: false);
        var manualChestSnapshot = new FloorSnapshot
        {
            PlayerTile = new GridPoint(0, 0),
            AutoCollectTreasure = false,
            Chests = new[] { chest }
        };
        TimelinePlan manualChestPlan = planner.Plan(manualChestSnapshot, StandardPrices);
        var chestHandoff = Assert.IsType<HandoffIntent>(manualChestPlan.PrimaryIntent);
        Assert.Equal("status.treasure-unopened", chestHandoff.ReasonKey);
        Assert.False(manualChestPlan.IsMiningActivity);

        var autoChestSnapshot = new FloorSnapshot
        {
            PlayerTile = new GridPoint(0, 0),
            AutoCollectTreasure = true,
            Chests = new[] { chest }
        };
        TimelinePlan autoChestPlan = planner.Plan(autoChestSnapshot, StandardPrices);
        var openChest = Assert.IsType<OpenChestIntent>(autoChestPlan.PrimaryIntent);
        Assert.Equal(700, openChest.Chest.Id);
        Assert.True(autoChestPlan.IsMiningActivity);

        var fullLootSnapshot = new FloorSnapshot
        {
            PlayerTile = new GridPoint(0, 0),
            Loot = new[]
            {
                new LootClusterNode(800, new GridPoint(1, 0), 2000, Priority: true, Required: true, Special: true,
                    PullSeconds: 0.2, CanAccept: false, CanMakeRoom: false)
            }
        };
        TimelinePlan fullLootPlan = planner.Plan(fullLootSnapshot, StandardPrices);
        var fullHandoff = Assert.IsType<HandoffIntent>(fullLootPlan.PrimaryIntent);
        Assert.Equal("status.inventory-full", fullHandoff.ReasonKey);

        var infestedSnapshot = new FloorSnapshot
        {
            PlayerTile = new GridPoint(0, 0),
            IsInfested = true,
            MustClearMonsters = true,
            SkipInfestedWithStaircase = true,
            HasExistingExit = false,
            CombatTargets = new[]
            {
                new CombatTargetNode(900, new GridPoint(5, 0), new GridPoint(4, 0), 3.0, false, true, 50)
            },
            StaircasePlacements = new[] { new StaircasePlacementNode(new GridPoint(0, 1), new GridPoint(0, 0)) }
        };
        TimelinePlan infestedPlan = planner.Plan(infestedSnapshot, StandardPrices);
        Assert.IsType<PlaceStaircaseIntent>(infestedPlan.PrimaryIntent);
        Assert.False(infestedPlan.IsMiningActivity);
    }

    [Fact]
    public void DenseFloorRespectsRealTimeBudget()
    {
        var planner = new TimelinePlanner();
        var snapshot = DenseFloor();
        planner.Plan(snapshot, StandardPrices, budgetMilliseconds: 2.0);

        var sw = Stopwatch.StartNew();
        TimelinePlan plan = planner.Plan(snapshot, StandardPrices, budgetMilliseconds: 2.0);
        sw.Stop();

        Assert.True(sw.Elapsed.TotalMilliseconds < 10.0,
            $"Dense floor plan took {sw.Elapsed.TotalMilliseconds:F2}ms (budget 2.0ms)");
        Assert.True(plan.ExpectedScore > plan.BaselineExitScore);
    }

    [Theory]
    [InlineData(20)]
    [InlineData(200)]
    public void DenseFloorDeterminismAndWarmStartAtEqualSearchProgress(int checksPerMillisecond)
    {
        long now = 0;
        long step = Stopwatch.Frequency / (1000 * checksPerMillisecond);
        var planner = new TimelinePlanner { Timestamp = () => now += step };
        var snapshot = DenseFloor();

        TimelinePlan run1 = planner.Plan(snapshot, StandardPrices, budgetMilliseconds: 2.0);
        TimelinePlan run2 = planner.Plan(snapshot, StandardPrices, budgetMilliseconds: 2.0);
        TimelinePlan warmStarted = planner.Plan(snapshot, StandardPrices, previousPlannedNodeIds: run1.PlannedNodeIds, budgetMilliseconds: 2.0);

        Assert.Equal(run1.PrimaryIntent, run2.PrimaryIntent);
        Assert.Equal(run1.PlannedNodeIds, run2.PlannedNodeIds);
        Assert.True(warmStarted.ExpectedScore >= run1.ExpectedScore - 1e-6);
        Assert.True(run1.ExpectedScore > run1.BaselineExitScore);
    }

    private static FloorSnapshot DenseFloor()
    {
        const int stoneCount = 140;
        var stoneValues = new double[stoneCount];
        var blasts = new List<BlastActionNode>();
        var pickaxes = new List<PickaxeActionNode>();
        var loot = new List<LootClusterNode>();

        for (int i = 0; i < stoneCount; i++)
            stoneValues[i] = (i % 5 == 0) ? 550.0 : 90.0;

        for (int i = 0; i < 60; i++)
        {
            int x = (i % 10) * 3;
            int y = (i / 10) * 3;
            int s0 = (i * 2) % stoneCount;
            int s1 = (s0 + 1) % stoneCount;
            int s2 = (s0 + 2) % stoneCount;
            bool isShot = (i % 3) == 0;
            blasts.Add(new BlastActionNode(
                Id: 1000 + i,
                Center: new GridPoint(x, y),
                Stand: new GridPoint(Math.Max(0, x - 2), y),
                RetreatTile: new GridPoint(Math.Max(0, x - 4), y),
                ItemId: isShot ? "(O)441" : "(O)287",
                Cost: isShot ? 300 : 1000,
                Damage: 0,
                FuseSeconds: isShot ? 0.15 : 2.6,
                ActionSeconds: isShot ? 0.25 : 0.15,
                IsSlingshot: isShot,
                StoneIndices: new[] { s0, s1, s2 },
                WeightedLootCenter: new GridPoint(x, y),
                ExitCreationProbability: 0.12,
                GuaranteedExit: false,
                CanOverlapFuse: true));
        }

        for (int i = 0; i < 20; i++)
        {
            pickaxes.Add(new PickaxeActionNode(
                Id: 2000 + i,
                Rock: new GridPoint(i, 1),
                Stand: new GridPoint(i, 0),
                Swings: 1,
                ActionSeconds: 0.4,
                Value: stoneValues[i],
                StoneIndex: i,
                ExitCreationProbability: 0.03,
                GuaranteedExit: false,
                UnlocksClusterValue: i == 5 ? 1800.0 : 0.0,
                IsObstacleClear: i == 5,
                IsCinderShard: false));
        }

        for (int i = 0; i < 10; i++)
        {
            loot.Add(new LootClusterNode(
                Id: 3000 + i,
                Tile: new GridPoint(i * 2, 2),
                Value: 350.0,
                Priority: i == 0,
                Required: false,
                Special: i == 0,
                PullSeconds: 0.2,
                CanAccept: true,
                CanMakeRoom: true));
        }

        return new FloorSnapshot
        {
            Floor = 145,
            PlayerTile = new GridPoint(0, 0),
            MoveTilesPerSecond = 6.0,
            MagnetRadiusTiles = 2.5,
            StoneValues = stoneValues,
            Stock = new Dictionary<string, int> { ["(O)287"] = 20, ["(O)441"] = 50 },
            Blasts = blasts,
            Pickaxes = pickaxes,
            Loot = loot,
            HasExistingExit = true,
            Exits = new[] { new ExitNode(1, new GridPoint(25, 12), new GridPoint(25, 12), true, 6.0, true, 0) },
            StaircasePlacements = new[] { new StaircasePlacementNode(new GridPoint(0, 1), new GridPoint(0, 0)) },
            DistanceSecondsProvider = (a, b) => EuclideanTime(a, b, 6.0)
        };
    }

    [Fact]
    public void OfflineMultiFloorMonteCarloExpeditionShowsStableMdpAndAlnsYield()
    {
        var mdp = new StrategicMdp();
        var planner = new TimelinePlanner();
        var rng = new Random(20261210);

        int depth = 1;
        int staircases = 120;
        int bombs = 80;
        int ammo = 200;
        double elapsedRealSeconds = 0.0;
        const double totalDayRealSeconds = 900.0; // ~16.7 Skull Cavern game hours (08:00 -> 24:40)
        double totalNetGold = 0.0;
        int floorsVisited = 0;
        int shotsFired = 0;
        int bombsPlaced = 0;

        while (elapsedRealSeconds < totalDayRealSeconds)
        {
            floorsVisited++;
            int gameMinutesElapsed = (int)(elapsedRealSeconds / 0.9);
            int currentMinutes = 8 * 60 + gameMinutesElapsed;
            int timeOfDay = (currentMinutes / 60) * 100 + (currentMinutes % 60);
            double observedRate = elapsedRealSeconds > 15.0 ? Math.Max(0.0, totalNetGold / elapsedRealSeconds) : 0.0;

            ShadowPrices prices = mdp.Evaluate(new StrategicState(
                DungeonKind.SkullCavern,
                MiningGoal.MaxValue,
                Aggressiveness: 10,
                TimeOfDay: timeOfDay,
                ClosingTime: 2530,
                Depth: depth,
                TargetFloor: 0,
                Staircases: staircases,
                Bombs: bombs,
                ExplosiveAmmo: ammo,
                StaircaseCostOverride: 0,
                ObservedRatePerSecond: observedRate));

            // Generate synthetic floor rich in iridium as depth grows.
            double depthRichness = 1.0 - Math.Exp(-depth / 220.0);
            int clusterCount = 4 + rng.Next(4);
            var stoneValues = new double[clusterCount * 3];
            var blasts = new List<BlastActionNode>();
            for (int c = 0; c < clusterCount; c++)
            {
                double baseNodeVal = 120.0 + depthRichness * 1100.0 * (0.4 + rng.NextDouble() * 1.2);
                stoneValues[c * 3] = baseNodeVal;
                stoneValues[c * 3 + 1] = baseNodeVal * 0.85;
                stoneValues[c * 3 + 2] = baseNodeVal * 0.65;

                int x = 3 + rng.Next(14);
                int y = rng.Next(10);
                var center = new GridPoint(x, y);
                var stand = new GridPoint(Math.Max(0, x - 2), y);
                var retreat = new GridPoint(Math.Max(0, x - 4), y);

                blasts.Add(new BlastActionNode(
                    Id: c * 2 + 1,
                    Center: center,
                    Stand: stand,
                    RetreatTile: retreat,
                    ItemId: "(O)287",
                    Cost: 1000,
                    Damage: 0,
                    FuseSeconds: 2.6,
                    ActionSeconds: 0.15,
                    IsSlingshot: false,
                    StoneIndices: new[] { c * 3, c * 3 + 1, c * 3 + 2 },
                    WeightedLootCenter: center,
                    ExitCreationProbability: 0.25,
                    GuaranteedExit: false,
                    CanOverlapFuse: true));

                blasts.Add(new BlastActionNode(
                    Id: c * 2 + 2,
                    Center: center,
                    Stand: retreat,
                    RetreatTile: retreat,
                    ItemId: "(O)441",
                    Cost: 300,
                    Damage: 0,
                    FuseSeconds: 0.15,
                    ActionSeconds: 0.25,
                    IsSlingshot: true,
                    StoneIndices: new[] { c * 3, c * 3 + 1 },
                    WeightedLootCenter: center,
                    ExitCreationProbability: 0.15,
                    GuaranteedExit: false,
                    CanOverlapFuse: true));
            }

            bool hasShaft = rng.NextDouble() < 0.20;
            bool hasExit = hasShaft || rng.NextDouble() < 0.25;
            var exits = hasExit
                ? new[]
                {
                    new ExitNode(
                        Id: 999,
                        Tile: new GridPoint(6, 4),
                        Stand: new GridPoint(6, 4),
                        IsShaft: hasShaft,
                        ExpectedFallLevels: hasShaft ? 6.0 : 1.0,
                        SafeForHealth: true,
                        HealthNeeded: 0)
                }
                : Array.Empty<ExitNode>();

            var stairPlacements = staircases > 0
                ? new[] { new StaircasePlacementNode(new GridPoint(1, 0), new GridPoint(0, 0)) }
                : Array.Empty<StaircasePlacementNode>();

            var snapshot = new FloorSnapshot
            {
                Dungeon = DungeonKind.SkullCavern,
                Floor = depth,
                PlayerTile = new GridPoint(0, 0),
                MoveTilesPerSecond = 6.0,
                MagnetRadiusTiles = 2.0,
                StoneValues = stoneValues,
                Stock = new Dictionary<string, int> { ["(O)287"] = bombs, ["(O)441"] = ammo },
                Blasts = blasts,
                Exits = exits,
                HasExistingExit = hasExit,
                StaircasePlacements = stairPlacements,
                DistanceSecondsProvider = (a, b) => EuclideanTime(a, b, 6.0)
            };

            TimelinePlan plan = planner.Plan(snapshot, prices, budgetMilliseconds: 2.0);

            switch (plan.PrimaryIntent)
            {
                case PlaceStaircaseIntent:
                    Assert.True(staircases > 0);
                    staircases--;
                    elapsedRealSeconds += 1.2;
                    depth += 1;
                    break;

                case TakeExitIntent exitIntent:
                    elapsedRealSeconds += (snapshot.DistanceSeconds(snapshot.PlayerTile, exitIntent.Exit.Stand) ?? 1.0) + 0.6;
                    depth += exitIntent.Exit.IsShaft ? rng.Next(3, 9) : 1;
                    break;

                case PlaceBombIntent bombIntent:
                {
                    Assert.True(bombs > 0);
                    bombs--;
                    bombsPlaced++;
                    double yield = 0.0;
                    foreach (int idx in bombIntent.Blast.StoneIndices)
                        yield += stoneValues[idx];
                    totalNetGold += yield - bombIntent.Blast.Cost;
                    elapsedRealSeconds += 3.8;
                    bool foundShaft = rng.NextDouble() < 0.20;
                    if (staircases > 0 && rng.NextDouble() < 0.4)
                    {
                        staircases--;
                        depth += 1;
                    }
                    else
                    {
                        depth += foundShaft ? rng.Next(3, 9) : 1;
                    }
                    break;
                }

                case ShootExplosiveIntent shotIntent:
                {
                    Assert.True(ammo > 0);
                    ammo--;
                    shotsFired++;
                    double yield = 0.0;
                    foreach (int idx in shotIntent.Shot.StoneIndices)
                        yield += stoneValues[idx];
                    totalNetGold += yield - shotIntent.Shot.Cost;
                    elapsedRealSeconds += 1.6;
                    if (staircases > 0 && !hasExit)
                    {
                        staircases--;
                        depth += 1;
                    }
                    else
                    {
                        depth += hasShaft ? rng.Next(3, 9) : 1;
                    }
                    break;
                }

                default:
                    elapsedRealSeconds += 2.0;
                    depth += 1;
                    break;
            }
        }

        Assert.True(depth >= 120, $"Expected MDP+ALNS to descend deep into Skull Cavern, reached floor {depth}");
        Assert.True(floorsVisited >= 80, $"Expected active descent across floors, visited {floorsVisited}");
        Assert.True(totalNetGold > 40_000.0, $"Expected strong net gold yield, got {totalNetGold:F0}g");
        Assert.True(bombsPlaced + shotsFired > 10, $"Expected active explosive mining, bombs={bombsPlaced}, shots={shotsFired}");
        Assert.True(staircases >= 0 && bombs >= 0 && ammo >= 0);
    }

    [Fact]
    public void ActiveBlastBlocksNonOverlappingOrMaxPendingBlastAndWaitsAtSafeEdge()
    {
        var planner = new TimelinePlanner();
        var active = new ActiveBlastNode(
            Center: new GridPoint(0, 0),
            RadiusTiles: 4.0,
            RemainingSeconds: 2.0,
            Damage: 0,
            ExpectedLootCenter: new GridPoint(0, 0),
            ExpectedValue: 2000.0,
            SafeEdgeTile: new GridPoint(4, 0));

        var nonOverlapBomb = new BlastActionNode(
            Id: 41,
            Center: new GridPoint(4, 0),
            Stand: new GridPoint(4, 0),
            RetreatTile: new GridPoint(4, 0),
            ItemId: "(O)287",
            Cost: 1000,
            Damage: 0,
            FuseSeconds: 2.6,
            ActionSeconds: 0.15,
            IsSlingshot: false,
            StoneIndices: new[] { 0 },
            WeightedLootCenter: new GridPoint(4, 0),
            ExitCreationProbability: 0.0,
            GuaranteedExit: false,
            CanOverlapFuse: false);

        var nonOverlapSnapshot = new FloorSnapshot
        {
            PlayerTile = new GridPoint(6, 0),
            MoveTilesPerSecond = 5.0,
            MagnetRadiusTiles = 2.0,
            StoneValues = new[] { 3500.0 },
            Stock = new Dictionary<string, int> { ["(O)287"] = 5 },
            Blasts = new[] { nonOverlapBomb },
            ActiveBlasts = new[] { active },
            MaxPendingBlasts = 6,
            StaircasePlacements = new[] { new StaircasePlacementNode(new GridPoint(6, 0), new GridPoint(6, 0)) },
            DistanceSecondsProvider = (a, b) => EuclideanTime(a, b)
        };

        TimelinePlan nonOverlapPlan = planner.Plan(nonOverlapSnapshot, StandardPrices);
        var prep = Assert.IsType<PrepositionForBlastIntent>(nonOverlapPlan.PrimaryIntent);
        Assert.Equal(new GridPoint(4, 0), prep.EdgeTile);

        var overlappingShot = new BlastActionNode(
            Id: 42,
            Center: new GridPoint(7, 0),
            Stand: new GridPoint(4, 0),
            RetreatTile: new GridPoint(4, 0),
            ItemId: "(O)441",
            Cost: 300,
            Damage: 0,
            FuseSeconds: 0.15,
            ActionSeconds: 0.25,
            IsSlingshot: true,
            StoneIndices: new[] { 0 },
            WeightedLootCenter: new GridPoint(7, 0),
            ExitCreationProbability: 0.0,
            GuaranteedExit: false,
            CanOverlapFuse: true);

        var maxPendingSnapshot = new FloorSnapshot
        {
            PlayerTile = new GridPoint(4, 0),
            MoveTilesPerSecond = 5.0,
            MagnetRadiusTiles = 2.0,
            StoneValues = new[] { 3500.0 },
            Stock = new Dictionary<string, int> { ["(O)441"] = 10 },
            Blasts = new[] { overlappingShot },
            ActiveBlasts = new[] { active },
            MaxPendingBlasts = 1,
            StaircasePlacements = new[] { new StaircasePlacementNode(new GridPoint(4, 0), new GridPoint(4, 0)) },
            DistanceSecondsProvider = (a, b) => EuclideanTime(a, b)
        };

        TimelinePlan maxPendingPlan = planner.Plan(maxPendingSnapshot, StandardPrices);
        var wait = Assert.IsType<WaitForActiveBlastsIntent>(maxPendingPlan.PrimaryIntent);
        Assert.Equal(2.0, wait.RemainingSeconds, 3);
    }

    [Fact]
    public void ActiveBlastWithExitCreationProbabilityOrMustWaitIsNotAbandonedForExit()
    {
        var planner = new TimelinePlanner();

        // Ladder-searching bomb with zero ore value but high exit creation probability should be awaited.
        var ladderSearchSnapshot = new FloorSnapshot
        {
            PlayerTile = new GridPoint(0, 0),
            MoveTilesPerSecond = 5.0,
            HasExistingExit = false,
            ActiveBlasts = new[]
            {
                new ActiveBlastNode(
                    Center: new GridPoint(3, 0),
                    RadiusTiles: 4.0,
                    RemainingSeconds: 1.0,
                    Damage: 0,
                    ExpectedLootCenter: new GridPoint(3, 0),
                    ExpectedValue: 0.0,
                    SafeEdgeTile: new GridPoint(0, 0),
                    ExitCreationProbability: 0.90,
                    GuaranteedExit: false,
                    MustWait: false)
            },
            StaircasePlacements = new[] { new StaircasePlacementNode(new GridPoint(0, 0), new GridPoint(0, 0)) },
            DistanceSecondsProvider = (a, b) => EuclideanTime(a, b)
        };

        TimelinePlan ladderSearchPlan = planner.Plan(ladderSearchSnapshot, StandardPrices);
        Assert.IsType<WaitForActiveBlastsIntent>(ladderSearchPlan.PrimaryIntent);
        Assert.True(ladderSearchPlan.ExpectedScore > ladderSearchPlan.BaselineExitScore);

        // Mummy-finisher / shaft-search bomb with MustWait == true must not be abandoned even when an exit is at feet.
        var mustWaitAwaySnapshot = new FloorSnapshot
        {
            PlayerTile = new GridPoint(0, 0),
            MoveTilesPerSecond = 5.0,
            HasExistingExit = true,
            Exits = new[] { new ExitNode(1, new GridPoint(0, 0), new GridPoint(0, 0), false, 1.0, true, 0) },
            ActiveBlasts = new[]
            {
                new ActiveBlastNode(
                    Center: new GridPoint(5, 0),
                    RadiusTiles: 4.0,
                    RemainingSeconds: 2.0,
                    Damage: 0,
                    ExpectedLootCenter: new GridPoint(5, 0),
                    ExpectedValue: 0.0,
                    SafeEdgeTile: new GridPoint(2, 0),
                    ExitCreationProbability: 0.0,
                    GuaranteedExit: false,
                    MustWait: true)
            },
            DistanceSecondsProvider = (a, b) => EuclideanTime(a, b)
        };

        TimelinePlan mustWaitAwayPlan = planner.Plan(mustWaitAwaySnapshot, StandardPrices);
        var prep = Assert.IsType<PrepositionForBlastIntent>(mustWaitAwayPlan.PrimaryIntent);
        Assert.Equal(new GridPoint(2, 0), prep.EdgeTile);

        var mustWaitAtEdgeSnapshot = new FloorSnapshot
        {
            PlayerTile = new GridPoint(2, 0),
            MoveTilesPerSecond = 5.0,
            HasExistingExit = true,
            Exits = new[] { new ExitNode(1, new GridPoint(0, 0), new GridPoint(0, 0), false, 1.0, true, 0) },
            ActiveBlasts = mustWaitAwaySnapshot.ActiveBlasts,
            DistanceSecondsProvider = (a, b) => EuclideanTime(a, b)
        };

        TimelinePlan mustWaitAtEdgePlan = planner.Plan(mustWaitAtEdgeSnapshot, StandardPrices);
        Assert.IsType<WaitForActiveBlastsIntent>(mustWaitAtEdgePlan.PrimaryIntent);
    }

    [Fact]
    public void SweepLootIntentExitTileUsesPassableStandTileInsteadOfBlockedExitTile()
    {
        var planner = new TimelinePlanner();
        var blockedExitTile = new GridPoint(6, 0);
        var passableExitStand = new GridPoint(5, 0);

        var skullSnapshot = new FloorSnapshot
        {
            PlayerTile = new GridPoint(0, 0),
            MoveTilesPerSecond = 5.0,
            MagnetRadiusTiles = 2.0,
            HasExistingExit = true,
            Loot = new[]
            {
                new LootClusterNode(77, new GridPoint(2, 0), 1500.0, Priority: true, Required: false, Special: false,
                    PullSeconds: 0.1, CanAccept: true, CanMakeRoom: true)
            },
            Exits = new[]
            {
                new ExitNode(88, blockedExitTile, passableExitStand, false, 1.0, true, 0)
            },
            DistanceSecondsProvider = (a, b) =>
                (a == blockedExitTile || b == blockedExitTile) ? null : EuclideanTime(a, b)
        };

        TimelinePlan skullPlan = planner.Plan(skullSnapshot, StandardPrices);
        var skullSweep = Assert.IsType<SweepLootIntent>(skullPlan.PrimaryIntent);
        Assert.Equal(passableExitStand, skullSweep.LeadTile);

        var blockedWarpTile = new GridPoint(8, 0);
        var passableWarpStand = new GridPoint(7, 0);
        var volcanoSnapshot = new FloorSnapshot
        {
            Dungeon = DungeonKind.Volcano,
            Floor = 3,
            PlayerTile = new GridPoint(0, 0),
            MoveTilesPerSecond = 5.0,
            MagnetRadiusTiles = 2.0,
            HasExistingExit = true,
            Loot = new[]
            {
                new LootClusterNode(78, new GridPoint(2, 0), 1500.0, Priority: true, Required: false, Special: false,
                    PullSeconds: 0.1, CanAccept: true, CanMakeRoom: true)
            },
            VolcanoActions = new[]
            {
                new VolcanoNode(89, VolcanoActionKind.ExitWarp, blockedWarpTile, passableWarpStand,
                    0, 0, 0.2, 0.0, AdvancesMainPath: true, RequiredForExit: false)
            },
            DistanceSecondsProvider = (a, b) =>
                (a == blockedWarpTile || b == blockedWarpTile) ? null : EuclideanTime(a, b)
        };

        TimelinePlan volcanoPlan = planner.Plan(volcanoSnapshot, StandardPrices);
        var volcanoSweep = Assert.IsType<SweepLootIntent>(volcanoPlan.PrimaryIntent);
        Assert.Equal(passableWarpStand, volcanoSweep.LeadTile);
    }

    [Fact]
    public void UnreachableChestsReturnTreasureUnreachableHandoffInsteadOfDescending()
    {
        var planner = new TimelinePlanner();
        var unreachableStand = new GridPoint(9, 10);

        var snapshot = new FloorSnapshot
        {
            PlayerTile = new GridPoint(0, 0),
            AutoCollectTreasure = true,
            HasExistingExit = true,
            Chests = new[]
            {
                new ChestNode(701, new GridPoint(10, 10), unreachableStand, RequiresManualHandoff: false,
                    CanAccept: true, CanMakeRoom: true)
            },
            Exits = new[]
            {
                new ExitNode(1, new GridPoint(1, 0), new GridPoint(1, 0), false, 1.0, true, 0)
            },
            DistanceSecondsProvider = (a, b) =>
                (a == unreachableStand || b == unreachableStand) ? null : EuclideanTime(a, b)
        };

        TimelinePlan plan = planner.Plan(snapshot, StandardPrices);
        var handoff = Assert.IsType<HandoffIntent>(plan.PrimaryIntent);
        Assert.Equal("status.treasure-unreachable", handoff.ReasonKey);
        Assert.False(plan.IsMiningActivity);
    }

    [Fact]
    public void OverlappingBlastsDoNotDoubleCountExitCreationProbability()
    {
        var planner = new TimelinePlanner();
        var blastA = new BlastActionNode(
            Id: 601,
            Center: new GridPoint(3, 0),
            Stand: new GridPoint(3, 0),
            RetreatTile: new GridPoint(0, 0),
            ItemId: "(O)287",
            Cost: 1000,
            Damage: 0,
            FuseSeconds: 2.6,
            ActionSeconds: 0.15,
            IsSlingshot: false,
            StoneIndices: new[] { 0 },
            WeightedLootCenter: new GridPoint(3, 0),
            ExitCreationProbability: 0.75,
            GuaranteedExit: false,
            CanOverlapFuse: true);

        var blastB = blastA with { Id = 602 };

        var snapshot = new FloorSnapshot
        {
            PlayerTile = new GridPoint(0, 0),
            MoveTilesPerSecond = 5.0,
            StoneValues = new[] { 50.0 },
            Stock = new Dictionary<string, int> { ["(O)287"] = 5 },
            Blasts = new[] { blastA, blastB },
            HasExistingExit = false,
            DistanceSecondsProvider = (a, b) => EuclideanTime(a, b)
        };

        TimelinePlan plan = planner.Plan(snapshot, StandardPrices);
        Assert.IsType<PlaceBombIntent>(plan.PrimaryIntent);
        Assert.Single(plan.PlannedNodeIds);
    }

    [Fact]
    public void BlastCandidateFilterPreservesClusterDiversityAndUsesDynamicValuePerSecond()
    {
        // Cluster A has 25 high-scoring variants that would crowd out Clusters B and C without diversity.
        var metas = new List<BlastCandidateMeta>();
        for (int i = 0; i < 25; i++)
        {
            metas.Add(new BlastCandidateMeta(
                Center: new GridPoint(4 + (i % 2), 4 + ((i / 2) % 2)),
                RankScore: 3000.0 - i * 10.0,
                StoneCount: 8,
                GuaranteedExit: false,
                StoneSetHash: BlastCandidateFilter.ComputeStoneSetHash(new[] { i % 3, (i % 3) + 1 })));
        }

        int clusterBIndex = metas.Count;
        metas.Add(new BlastCandidateMeta(
            Center: new GridPoint(18, 12),
            RankScore: 1900.0,
            StoneCount: 6,
            GuaranteedExit: false,
            StoneSetHash: BlastCandidateFilter.ComputeStoneSetHash(new[] { 100, 101 })));

        int clusterCIndex = metas.Count;
        metas.Add(new BlastCandidateMeta(
            Center: new GridPoint(26, 4),
            RankScore: 1400.0,
            StoneCount: 5,
            GuaranteedExit: false,
            StoneSetHash: BlastCandidateFilter.ComputeStoneSetHash(new[] { 200, 201 })));

        List<int> selected = BlastCandidateFilter.SelectIndices(metas, limit: 24, seekingExit: false, exitReserve: 0);

        Assert.Equal(24, selected.Count);
        Assert.Contains(clusterBIndex, selected);
        Assert.Contains(clusterCIndex, selected);

        // Dynamic ValuePerSecond changes near vs far cluster ranking (replaces hardcoded 60.0).
        double nearLowVps = BlastCandidateFilter.ComputeRankScore(grossValue: 1400, cost: 300, walkSeconds: 1.0, valuePerSecond: 60.0, guaranteedExit: false);
        double farLowVps = BlastCandidateFilter.ComputeRankScore(grossValue: 2000, cost: 300, walkSeconds: 5.0, valuePerSecond: 60.0, guaranteedExit: false);
        Assert.True(farLowVps > nearLowVps, "At low ValuePerSecond, higher gross far cluster should rank higher");

        double nearHighVps = BlastCandidateFilter.ComputeRankScore(grossValue: 1400, cost: 300, walkSeconds: 1.0, valuePerSecond: 250.0, guaranteedExit: false);
        double farHighVps = BlastCandidateFilter.ComputeRankScore(grossValue: 2000, cost: 300, walkSeconds: 5.0, valuePerSecond: 250.0, guaranteedExit: false);
        Assert.True(nearHighVps > farHighVps, "At high ValuePerSecond, closer cluster should rank higher");
    }

    [Fact]
    public void PriorityMummyAndMandatoryObstacleBlastsAreSelectedOnFloorWithExistingExit()
    {
        var planner = new TimelinePlanner();
        var exitAtFeet = new[] { new ExitNode(1, new GridPoint(0, 0), new GridPoint(0, 0), false, 1.0, true, 0) };

        // An optional priority finisher must pay for itself.
        var mummyBlast = new BlastActionNode(
            Id: 701,
            Center: new GridPoint(2, 0),
            Stand: new GridPoint(1, 0),
            RetreatTile: new GridPoint(1, 0),
            ItemId: "(O)287",
            Cost: 1000,
            Damage: 0,
            FuseSeconds: 2.6,
            ActionSeconds: 0.18,
            IsSlingshot: false,
            StoneIndices: Array.Empty<int>(),
            WeightedLootCenter: new GridPoint(2, 0),
            ExitCreationProbability: 0.0,
            GuaranteedExit: false,
            CanOverlapFuse: true,
            BonusValue: 3500.0,
            IsMandatory: false);

        var mummySnapshot = new FloorSnapshot
        {
            PlayerTile = new GridPoint(0, 0),
            MoveTilesPerSecond = 5.0,
            Stock = new Dictionary<string, int> { ["(O)287"] = 5 },
            Blasts = new[] { mummyBlast },
            HasExistingExit = true,
            Exits = exitAtFeet,
            DistanceSecondsProvider = (a, b) => EuclideanTime(a, b)
        };

        TimelinePlan mummyPlan = planner.Plan(mummySnapshot, StandardPrices);
        var mummyIntent = Assert.IsType<PlaceBombIntent>(mummyPlan.PrimaryIntent);
        Assert.Equal(701, mummyIntent.Blast.Id);
        Assert.True(mummyPlan.ExpectedScore > mummyPlan.BaselineExitScore);

        var infested = new FloorSnapshot
        {
            IsInfested = true,
            MustClearMonsters = true,
            Stock = mummySnapshot.Stock,
            Blasts = [mummyBlast with { BonusValue = 0, IsMandatory = true }],
            DistanceSecondsProvider = (a, b) => EuclideanTime(a, b)
        };
        Assert.IsType<PlaceBombIntent>(planner.Plan(infested, StandardPrices).PrimaryIntent);

        var obstacleBlast = mummyBlast with { Id = 702, BonusValue = 5000.0, IsMandatory = true };
        var obstacleSnapshot = new FloorSnapshot
        {
            PlayerTile = new GridPoint(0, 0),
            MoveTilesPerSecond = 5.0,
            Stock = new Dictionary<string, int> { ["(O)287"] = 5 },
            Blasts = new[] { obstacleBlast },
            HasExistingExit = true,
            Exits = exitAtFeet,
            DistanceSecondsProvider = (a, b) => EuclideanTime(a, b)
        };

        TimelinePlan obstaclePlan = planner.Plan(obstacleSnapshot, StandardPrices);
        var obstacleIntent = Assert.IsType<PlaceBombIntent>(obstaclePlan.PrimaryIntent);
        Assert.Equal(702, obstacleIntent.Blast.Id);
        Assert.True(obstaclePlan.ExpectedScore > obstaclePlan.BaselineExitScore);
    }

    [Fact]
    public void ObstacleClearScannerFindsSingleOrdinaryStoneBlockingTargetOreOnExitFloor()
    {
        // Reachable region is x <= 4; ordinary stone at (5, 3) blocks high-value target ore at (6, 3).
        var ordinaryRock = new GridPoint(5, 3);
        var targetOre = new GridPoint(6, 3);
        var valuableStones = new Dictionary<GridPoint, double>
        {
            [targetOre] = 1600.0
        };

        List<GridPoint> boundary = ObstacleClearScanner.FindBoundaryObstacles(
            valuableStones,
            isReachable: g => g.X >= 0 && g.X <= 4 && g.Y >= 0 && g.Y < 8,
            isBreakableStone: g => g == ordinaryRock,
            isPassableUnreachable: _ => false,
            mapWidth: 12,
            mapHeight: 8);

        Assert.Single(boundary);
        Assert.Equal(ordinaryRock, boundary[0]);

        // Resulting 1-tile obstacle clear pickaxe node is selected even on a floor with an existing exit.
        var planner = new TimelinePlanner();
        var clearNode = new PickaxeActionNode(
            Id: 801,
            Rock: ordinaryRock,
            Stand: new GridPoint(4, 3),
            Swings: 1,
            ActionSeconds: 0.34,
            Value: 0.0,
            StoneIndex: -1,
            ExitCreationProbability: 0.0,
            GuaranteedExit: false,
            UnlocksClusterValue: 1600.0,
            IsObstacleClear: true,
            IsCinderShard: false);

        var snapshot = new FloorSnapshot
        {
            PlayerTile = new GridPoint(3, 3),
            MoveTilesPerSecond = 5.0,
            Pickaxes = new[] { clearNode },
            HasExistingExit = true,
            Exits = new[] { new ExitNode(1, new GridPoint(3, 3), new GridPoint(3, 3), false, 1.0, true, 0) },
            DistanceSecondsProvider = (a, b) => EuclideanTime(a, b)
        };

        TimelinePlan plan = planner.Plan(snapshot, StandardPrices);
        var swing = Assert.IsType<SwingPickaxeIntent>(plan.PrimaryIntent);
        Assert.Equal(801, swing.Node.Id);
    }

    [Fact]
    public void RemoteClusterWithOnlyInitialStaircasePlacementDoesNotIncurFakeReturnTrip()
    {
        var planner = new TimelinePlanner();

        // Remote cluster 25 tiles away (5.0s walk at 5 tiles/s).
        // With a fake 5.0s return trip back to (0, 0) to place a staircase, net gain would be negative/below threshold.
        var remoteBlast = new BlastActionNode(
            Id: 901,
            Center: new GridPoint(25, 0),
            Stand: new GridPoint(25, 0),
            RetreatTile: new GridPoint(25, 0),
            ItemId: "(O)287",
            Cost: 1000,
            Damage: 0,
            FuseSeconds: 2.6,
            ActionSeconds: 0.18,
            IsSlingshot: false,
            StoneIndices: new[] { 0 },
            WeightedLootCenter: new GridPoint(25, 0),
            ExitCreationProbability: 0.0,
            GuaranteedExit: false,
            CanOverlapFuse: true);

        var snapshot = new FloorSnapshot
        {
            PlayerTile = new GridPoint(0, 0),
            MoveTilesPerSecond = 5.0,
            MagnetRadiusTiles = 2.0,
            StoneValues = new[] { 3400.0 },
            Stock = new Dictionary<string, int> { ["(O)287"] = 5 },
            Blasts = new[] { remoteBlast },
            HasExistingExit = false,
            StaircasePlacements = new[] { new StaircasePlacementNode(new GridPoint(1, 0), new GridPoint(0, 0)) },
            DistanceSecondsProvider = (a, b) => EuclideanTime(a, b)
        };

        TimelinePlan plan = planner.Plan(snapshot, StandardPrices);
        var bombIntent = Assert.IsType<PlaceBombIntent>(plan.PrimaryIntent);
        Assert.Equal(901, bombIntent.Blast.Id);
        Assert.True(plan.ExpectedScore > plan.BaselineExitScore + StandardPrices.FloorEntryThreshold,
            $"Expected remote cluster to beat baseline + entry threshold without fake return trip ({plan.ExpectedScore:F1} vs {plan.BaselineExitScore + StandardPrices.FloorEntryThreshold:F1})");
    }

    [Fact]
    public void HighDensityOver128StonesZeroAllocationMaskHandlesMultiClusterBlasts()
    {
        var planner = new TimelinePlanner();
        const int stoneCount = 220;
        var stoneValues = new double[stoneCount];
        stoneValues[135] = 900.0;
        stoneValues[190] = 900.0;
        stoneValues[215] = 1200.0;

        // Blast A and Blast B both cover stone 190 (> 128); Blast B adds stone 215.
        var blastA = new BlastActionNode(
            Id: 1101,
            Center: new GridPoint(2, 0),
            Stand: new GridPoint(2, 0),
            RetreatTile: new GridPoint(2, 0),
            ItemId: "(O)441",
            Cost: 300,
            Damage: 0,
            FuseSeconds: 0.15,
            ActionSeconds: 0.25,
            IsSlingshot: true,
            StoneIndices: new[] { 135, 190 },
            WeightedLootCenter: new GridPoint(2, 0),
            ExitCreationProbability: 0.0,
            GuaranteedExit: false,
            CanOverlapFuse: true);

        var blastB = blastA with
        {
            Id = 1102,
            Center = new GridPoint(4, 0),
            Stand = new GridPoint(4, 0),
            RetreatTile = new GridPoint(4, 0),
            StoneIndices = new[] { 190, 215 },
            WeightedLootCenter = new GridPoint(4, 0)
        };

        var blastDuplicate = blastA with { Id = 1103 };

        var snapshot = new FloorSnapshot
        {
            PlayerTile = new GridPoint(0, 0),
            MoveTilesPerSecond = 5.0,
            MagnetRadiusTiles = 2.0,
            StoneValues = stoneValues,
            Stock = new Dictionary<string, int> { ["(O)441"] = 10 },
            Blasts = new[] { blastA, blastB, blastDuplicate },
            HasExistingExit = true,
            Exits = new[] { new ExitNode(1, new GridPoint(0, 0), new GridPoint(0, 0), false, 1.0, true, 0) },
            DistanceSecondsProvider = (a, b) => EuclideanTime(a, b)
        };

        TimelinePlan plan = planner.Plan(snapshot, StandardPrices);

        Assert.IsType<ShootExplosiveIntent>(plan.PrimaryIntent);
        // Should schedule both 1101 and 1102 (distinct stones 135, 190, 215) without double-counting 190 or scheduling duplicate 1103.
        Assert.Equal(2, plan.PlannedNodeIds.Count);
        Assert.DoesNotContain(1103, plan.PlannedNodeIds);
        // Max possible gross value is 900 + 900 + 1200 = 3000 (not 3900 from double-counting stone 190).
        Assert.True(plan.ExpectedScore < 3000.0 - 600.0,
            $"Expected score ({plan.ExpectedScore:F1}) to reflect no double-counting of stone index 190 (>128)");
        Assert.True(plan.ExpectedScore > 1500.0);
    }

    [Fact]
    public void MultiWaveCrossMapBlastsSettleLocallyWithoutEndOfSequenceBacktrack()
    {
        var planner = new TimelinePlanner();

        // Cluster A near origin, Cluster B 25 tiles away, exit at Cluster B.
        // With event-driven settlement, Cluster A detonates and is swept locally before walking to Cluster B.
        var bombA = new BlastActionNode(
            Id: 1201,
            Center: new GridPoint(0, 0),
            Stand: new GridPoint(0, 0),
            RetreatTile: new GridPoint(4, 0),
            ItemId: "(O)287",
            Cost: 1000,
            Damage: 0,
            FuseSeconds: 2.6,
            ActionSeconds: 0.15,
            IsSlingshot: false,
            StoneIndices: new[] { 0 },
            WeightedLootCenter: new GridPoint(0, 0),
            ExitCreationProbability: 0.0,
            GuaranteedExit: false,
            CanOverlapFuse: true);

        var bombB = new BlastActionNode(
            Id: 1202,
            Center: new GridPoint(25, 0),
            Stand: new GridPoint(25, 0),
            RetreatTile: new GridPoint(21, 0),
            ItemId: "(O)287",
            Cost: 1000,
            Damage: 0,
            FuseSeconds: 2.6,
            ActionSeconds: 0.15,
            IsSlingshot: false,
            StoneIndices: new[] { 1 },
            WeightedLootCenter: new GridPoint(25, 0),
            ExitCreationProbability: 0.0,
            GuaranteedExit: false,
            CanOverlapFuse: true);

        var snapshot = new FloorSnapshot
        {
            PlayerTile = new GridPoint(0, 0),
            MoveTilesPerSecond = 5.0,
            MagnetRadiusTiles = 2.0,
            StoneValues = new[] { 2600.0, 2600.0 },
            Stock = new Dictionary<string, int> { ["(O)287"] = 5 },
            Blasts = new[] { bombA, bombB },
            HasExistingExit = true,
            Exits = new[] { new ExitNode(1, new GridPoint(25, 0), new GridPoint(25, 0), false, 1.0, true, 0) },
            DistanceSecondsProvider = (a, b) => EuclideanTime(a, b)
        };

        TimelinePlan plan = planner.Plan(snapshot, StandardPrices);

        var place = Assert.IsType<PlaceBombIntent>(plan.PrimaryIntent);
        Assert.Equal(1201, place.Blast.Id);
        Assert.Equal(new[] { 1201, 1202 }, plan.PlannedNodeIds);
        // Gross = 5200, Cost = 2000 => Net before time = 3200.
        // Local settlement total time ~12.0s => score ~800; old end-of-sequence backtrack (~20s) would be deeply negative!
        Assert.True(plan.ExpectedScore > 500.0,
            $"Expected event-driven local settlement to avoid cross-map backtrack (got score {plan.ExpectedScore:F1})");
    }

    [Fact]
    public void NonOverlappingFuseBlastsSettlePreviousDetonationInPlaceBeforeMovingOn()
    {
        var planner = new TimelinePlanner();

        var bombA = new BlastActionNode(
            Id: 1301,
            Center: new GridPoint(0, 0),
            Stand: new GridPoint(0, 0),
            RetreatTile: new GridPoint(4, 0),
            ItemId: "(O)287",
            Cost: 1000,
            Damage: 0,
            FuseSeconds: 2.0,
            ActionSeconds: 0.15,
            IsSlingshot: false,
            StoneIndices: new[] { 0 },
            WeightedLootCenter: new GridPoint(0, 0),
            ExitCreationProbability: 0.0,
            GuaranteedExit: false,
            CanOverlapFuse: false);

        var bombB = new BlastActionNode(
            Id: 1302,
            Center: new GridPoint(20, 0),
            Stand: new GridPoint(20, 0),
            RetreatTile: new GridPoint(16, 0),
            ItemId: "(O)287",
            Cost: 1000,
            Damage: 0,
            FuseSeconds: 2.0,
            ActionSeconds: 0.15,
            IsSlingshot: false,
            StoneIndices: new[] { 1 },
            WeightedLootCenter: new GridPoint(20, 0),
            ExitCreationProbability: 0.0,
            GuaranteedExit: false,
            CanOverlapFuse: false);

        var snapshot = new FloorSnapshot
        {
            PlayerTile = new GridPoint(0, 0),
            MoveTilesPerSecond = 5.0,
            MagnetRadiusTiles = 2.0,
            StoneValues = new[] { 2600.0, 2600.0 },
            Stock = new Dictionary<string, int> { ["(O)287"] = 5 },
            Blasts = new[] { bombA, bombB },
            HasExistingExit = true,
            Exits = new[] { new ExitNode(1, new GridPoint(20, 0), new GridPoint(20, 0), false, 1.0, true, 0) },
            DistanceSecondsProvider = (a, b) => EuclideanTime(a, b)
        };

        TimelinePlan plan = planner.Plan(snapshot, StandardPrices);

        Assert.Equal(new[] { 1301, 1302 }, plan.PlannedNodeIds);
        // Gross 5200 - Cost 2000 = 3200. Local in-place settlement takes ~9.8s => score ~1240.
        // Without in-place settlement, backtracking 40 tiles at sequence end would drop score below 0.
        Assert.True(plan.ExpectedScore > 900.0,
            $"Expected non-overlapping fuse to settle bomb A in place before moving to bomb B (score {plan.ExpectedScore:F1})");
    }

    [Fact]
    public void UnexplodedMinefieldDefersLootPickupUntilThreateningBlastDetonates()
    {
        var planner = new TimelinePlanner();

        // Blast A detonates at 0.5s at (0,0) with 2200g loot.
        // Blast B detonates at 3.5s with RadiusTiles=4.0 covering (0,0) from (1,0).
        var overlappingMinefieldSnapshot = new FloorSnapshot
        {
            PlayerTile = new GridPoint(5, 0),
            MoveTilesPerSecond = 5.0,
            MagnetRadiusTiles = 2.0,
            HasExistingExit = true,
            Exits = new[] { new ExitNode(1, new GridPoint(0, 0), new GridPoint(0, 0), false, 1.0, true, 0) },
            ActiveBlasts = new[]
            {
                new ActiveBlastNode(
                    Center: new GridPoint(0, 0),
                    RadiusTiles: 4.0,
                    RemainingSeconds: 0.5,
                    Damage: 20,
                    ExpectedLootCenter: new GridPoint(0, 0),
                    ExpectedValue: 2200.0,
                    SafeEdgeTile: new GridPoint(4, 0)),
                new ActiveBlastNode(
                    Center: new GridPoint(1, 0),
                    RadiusTiles: 4.0,
                    RemainingSeconds: 3.5,
                    Damage: 20,
                    ExpectedLootCenter: new GridPoint(1, 0),
                    ExpectedValue: 0.0,
                    SafeEdgeTile: new GridPoint(5, 0))
            },
            DistanceSecondsProvider = (a, b) => EuclideanTime(a, b)
        };

        // Same setup except Blast B is far away at (15,0) and does NOT threaten (0,0).
        var nonOverlappingSnapshot = new FloorSnapshot
        {
            PlayerTile = new GridPoint(5, 0),
            MoveTilesPerSecond = 5.0,
            MagnetRadiusTiles = 2.0,
            HasExistingExit = true,
            Exits = new[] { new ExitNode(1, new GridPoint(0, 0), new GridPoint(0, 0), false, 1.0, true, 0) },
            ActiveBlasts = new[]
            {
                new ActiveBlastNode(
                    Center: new GridPoint(0, 0),
                    RadiusTiles: 4.0,
                    RemainingSeconds: 0.5,
                    Damage: 20,
                    ExpectedLootCenter: new GridPoint(0, 0),
                    ExpectedValue: 2200.0,
                    SafeEdgeTile: new GridPoint(4, 0)),
                new ActiveBlastNode(
                    Center: new GridPoint(15, 0),
                    RadiusTiles: 4.0,
                    RemainingSeconds: 3.5,
                    Damage: 20,
                    ExpectedLootCenter: new GridPoint(15, 0),
                    ExpectedValue: 0.0,
                    SafeEdgeTile: new GridPoint(11, 0))
            },
            DistanceSecondsProvider = (a, b) => EuclideanTime(a, b)
        };

        TimelinePlan overlapPlan = planner.Plan(overlappingMinefieldSnapshot, StandardPrices);
        TimelinePlan clearPlan = planner.Plan(nonOverlappingSnapshot, StandardPrices);

        // In overlappingMinefieldSnapshot, sweeping (0,0) MUST be deferred until t >= 3.5s,
        // incurring the extra ~3.0s wait (~600g) relative to sweeping (0,0) at t=0.5s.
        Assert.True(overlapPlan.ExpectedScore <= 2200.0 - 3.5 * StandardPrices.ValuePerSecond,
            $"Expected minefield-deferred pickup score ({overlapPlan.ExpectedScore:F1}) to include waiting until t=3.5s");
        // In nonOverlappingSnapshot, Blast A at (0,0) is safe at t=0.5s and Blast B has 0 expected value,
        // so both wait until Blast B expires, or Blast A is swept immediately at t=0.5s without blocking on (15,0).
        Assert.True(clearPlan.ExpectedScore >= overlapPlan.ExpectedScore);
    }

    [Fact]
    public void NextActionOutsideBlastRadiusSkipsForcedRetreatTileDetour()
    {
        var planner = new TimelinePlanner();

        // Bomb at (0,0) with RetreatTile in the OPPOSITE direction (-6,0), while next action is at (8,0) (outside radius 5).
        var bombWithOppositeRetreat = new BlastActionNode(
            Id: 1401,
            Center: new GridPoint(0, 0),
            Stand: new GridPoint(0, 0),
            RetreatTile: new GridPoint(-6, 0),
            ItemId: "(O)287",
            Cost: 1000,
            Damage: 0,
            FuseSeconds: 2.6,
            ActionSeconds: 0.15,
            IsSlingshot: false,
            StoneIndices: new[] { 0 },
            WeightedLootCenter: new GridPoint(0, 0),
            ExitCreationProbability: 0.0,
            GuaranteedExit: false,
            CanOverlapFuse: true);

        var bombNoRetreat = bombWithOppositeRetreat with { RetreatTile = new GridPoint(0, 0) };

        var safeNextPickaxe = new PickaxeActionNode(
            Id: 1402,
            Rock: new GridPoint(9, 0),
            Stand: new GridPoint(8, 0),
            Swings: 1,
            ActionSeconds: 1.0,
            Value: 1800.0,
            StoneIndex: 1,
            ExitCreationProbability: 0.0,
            GuaranteedExit: false,
            UnlocksClusterValue: 0.0,
            IsObstacleClear: false,
            IsCinderShard: false);

        var oppositeRetreatSnapshot = new FloorSnapshot
        {
            PlayerTile = new GridPoint(0, 0),
            MoveTilesPerSecond = 5.0,
            MagnetRadiusTiles = 2.0,
            StoneValues = new[] { 2600.0, 1800.0 },
            Stock = new Dictionary<string, int> { ["(O)287"] = 5 },
            Blasts = new[] { bombWithOppositeRetreat },
            Pickaxes = new[] { safeNextPickaxe },
            HasExistingExit = true,
            Exits = new[] { new ExitNode(1, new GridPoint(0, 0), new GridPoint(0, 0), false, 1.0, true, 0) },
            DistanceSecondsProvider = (a, b) => EuclideanTime(a, b)
        };

        var noRetreatSnapshot = new FloorSnapshot
        {
            PlayerTile = new GridPoint(0, 0),
            MoveTilesPerSecond = 5.0,
            MagnetRadiusTiles = 2.0,
            StoneValues = new[] { 2600.0, 1800.0 },
            Stock = new Dictionary<string, int> { ["(O)287"] = 5 },
            Blasts = new[] { bombNoRetreat },
            Pickaxes = new[] { safeNextPickaxe },
            HasExistingExit = true,
            Exits = new[] { new ExitNode(1, new GridPoint(0, 0), new GridPoint(0, 0), false, 1.0, true, 0) },
            DistanceSecondsProvider = (a, b) => EuclideanTime(a, b)
        };

        TimelinePlan oppositePlan = planner.Plan(oppositeRetreatSnapshot, StandardPrices);
        TimelinePlan noRetreatPlan = planner.Plan(noRetreatSnapshot, StandardPrices);

        Assert.Equal(new[] { 1401, 1402 }, oppositePlan.PlannedNodeIds);
        // Because Stand=(8,0) is outside Bomb's safe radius (5 tiles), the 12-tile (-6,0) round-trip detour (480g) is skipped!
        Assert.True(Math.Abs(oppositePlan.ExpectedScore - noRetreatPlan.ExpectedScore) < 1e-6,
            $"Expected opposite-direction RetreatTile detour to be skipped (opposite={oppositePlan.ExpectedScore:F1} vs noRetreat={noRetreatPlan.ExpectedScore:F1})");
    }

    [Fact]
    public void MultipleActiveBlastsPrepositionAvoidsOtherBlastRadius()
    {
        var planner = new TimelinePlanner();

        // Blast 0 (soonest) has SafeEdgeTile (4,0), which falls inside Blast 1's radius (Center (6,0), Radius 4.0).
        // Blast 1's SafeEdgeTile (10,0) is outside both blasts.
        var snapshotWithSafeAlternative = new FloorSnapshot
        {
            PlayerTile = new GridPoint(12, 0),
            MoveTilesPerSecond = 5.0,
            MagnetRadiusTiles = 2.0,
            ActiveBlasts = new[]
            {
                new ActiveBlastNode(
                    Center: new GridPoint(0, 0),
                    RadiusTiles: 4.0,
                    RemainingSeconds: 1.0,
                    Damage: 25,
                    ExpectedLootCenter: new GridPoint(0, 0),
                    ExpectedValue: 2000.0,
                    SafeEdgeTile: new GridPoint(4, 0)),
                new ActiveBlastNode(
                    Center: new GridPoint(6, 0),
                    RadiusTiles: 4.0,
                    RemainingSeconds: 2.0,
                    Damage: 25,
                    ExpectedLootCenter: new GridPoint(6, 0),
                    ExpectedValue: 2000.0,
                    SafeEdgeTile: new GridPoint(10, 0))
            },
            StaircasePlacements = new[] { new StaircasePlacementNode(new GridPoint(12, 0), new GridPoint(12, 0)) },
            DistanceSecondsProvider = (a, b) => EuclideanTime(a, b)
        };

        TimelinePlan altPlan = planner.Plan(snapshotWithSafeAlternative, StandardPrices);
        var prep = Assert.IsType<PrepositionForBlastIntent>(altPlan.PrimaryIntent);
        Assert.Equal(new GridPoint(10, 0), prep.EdgeTile);

        // When every SafeEdgeTile falls inside another active blast's radius, wait in place instead of walking into danger.
        var snapshotNoSafeEdge = new FloorSnapshot
        {
            PlayerTile = new GridPoint(12, 0),
            MoveTilesPerSecond = 5.0,
            MagnetRadiusTiles = 2.0,
            ActiveBlasts = new[]
            {
                new ActiveBlastNode(
                    Center: new GridPoint(0, 0),
                    RadiusTiles: 4.0,
                    RemainingSeconds: 1.0,
                    Damage: 25,
                    ExpectedLootCenter: new GridPoint(0, 0),
                    ExpectedValue: 2000.0,
                    SafeEdgeTile: new GridPoint(4, 0)),
                new ActiveBlastNode(
                    Center: new GridPoint(6, 0),
                    RadiusTiles: 4.0,
                    RemainingSeconds: 2.0,
                    Damage: 25,
                    ExpectedLootCenter: new GridPoint(6, 0),
                    ExpectedValue: 2000.0,
                    SafeEdgeTile: new GridPoint(2, 0))
            },
            StaircasePlacements = new[] { new StaircasePlacementNode(new GridPoint(12, 0), new GridPoint(12, 0)) },
            DistanceSecondsProvider = (a, b) => EuclideanTime(a, b)
        };

        TimelinePlan waitPlan = planner.Plan(snapshotNoSafeEdge, StandardPrices);
        Assert.IsType<WaitForActiveBlastsIntent>(waitPlan.PrimaryIntent);
    }

    [Fact]
    public void NetLosingPlanDoesNotStayOnFloorDueToActiveCommitmentBonus()
    {
        var planner = new TimelinePlanner();

        // Pickaxe node at (3,0) worth 220g; walk 0.6s + swing 0.4s + return to exit 0.6s = 1.6s * 200g/s = 320g => net -100g.
        // Old activeCommitmentBonus (+250g) would have made Score = +150g > 0 and trapped the player on the floor.
        var losingPickaxe = new PickaxeActionNode(
            Id: 1501,
            Rock: new GridPoint(4, 0),
            Stand: new GridPoint(3, 0),
            Swings: 1,
            ActionSeconds: 0.4,
            Value: 220.0,
            StoneIndex: 0,
            ExitCreationProbability: 0.0,
            GuaranteedExit: false,
            UnlocksClusterValue: 0.0,
            IsObstacleClear: false,
            IsCinderShard: false);

        var losingSnapshot = new FloorSnapshot
        {
            PlayerTile = new GridPoint(0, 0),
            MoveTilesPerSecond = 5.0,
            StoneValues = new[] { 220.0 },
            Pickaxes = new[] { losingPickaxe },
            HasExistingExit = true,
            Exits = new[] { new ExitNode(1, new GridPoint(0, 0), new GridPoint(0, 0), false, 1.0, true, 0) },
            DistanceSecondsProvider = (a, b) => EuclideanTime(a, b)
        };

        TimelinePlan exitPlan = planner.Plan(losingSnapshot, StandardPrices, previousPlannedNodeIds: new[] { 1501 });
        Assert.IsType<TakeExitIntent>(exitPlan.PrimaryIntent);

        // Debounce still works when BOTH plans are genuinely profitable and within activeCommitmentBonus:
        // Pickaxe A (1502) and Pickaxe B (1503) target mutually exclusive stone 0; B is 1 tile closer (+80g round-trip < 250g debounce).
        var profitA = losingPickaxe with { Id = 1502, Rock = new GridPoint(3, 0), Stand = new GridPoint(2, 0), Value = 940.0, StoneIndex = 0 };
        var profitB = losingPickaxe with { Id = 1503, Rock = new GridPoint(-2, 0), Stand = new GridPoint(-1, 0), Value = 940.0, StoneIndex = 0 };
        var debounceSnapshot = new FloorSnapshot
        {
            PlayerTile = new GridPoint(0, 0),
            MoveTilesPerSecond = 5.0,
            StoneValues = new[] { 940.0 },
            Pickaxes = new[] { profitA, profitB },
            HasExistingExit = true,
            Exits = new[] { new ExitNode(1, new GridPoint(0, 0), new GridPoint(0, 0), false, 1.0, true, 0) },
            DistanceSecondsProvider = (a, b) => EuclideanTime(a, b)
        };

        // Without previous plan, B (1503) wins as first step.
        TimelinePlan freshPlan = planner.Plan(debounceSnapshot, StandardPrices);
        var freshSwing = Assert.IsType<SwingPickaxeIntent>(freshPlan.PrimaryIntent);
        Assert.Equal(1503, freshSwing.Node.Id);

        // With previous primary 1502, debounce keeps 1502 first because the gain from switching is < activeCommitmentBonus.
        TimelinePlan committedPlan = planner.Plan(debounceSnapshot, StandardPrices, previousPlannedNodeIds: new[] { 1502 });
        var committedSwing = Assert.IsType<SwingPickaxeIntent>(committedPlan.PrimaryIntent);
        Assert.Equal(1502, committedSwing.Node.Id);
    }

    [Fact]
    public void AlnsOutperformsPureGreedyOnOverlappingMultiClusterFloor()
    {
        var planner = new TimelinePlanner();

        // Classic greedy trap:
        // Stones: 0=700, 1=700, 2=420, 3=420.
        // BigTrap covers {0, 1} = 1400, cost 500 => standalone +900 (highest single node!).
        // Left    covers {0, 2} = 1120, cost 500 => standalone +620.
        // Right   covers {1, 3} = 1120, cost 500 => standalone +620.
        // Pure greedy picks [BigTrap] first, leaving stone 2 (420 < 500) and stone 3 (420 < 500) unprofitable and stopping!
        // ALNS destroys BigTrap and discovers [Left, Right] covering all 4 stones (2240 - 1000 = +1240 >> +900).
        var bigTrap = new BlastActionNode(
            Id: 1601,
            Center: new GridPoint(1, 0),
            Stand: new GridPoint(0, 0),
            RetreatTile: new GridPoint(0, 0),
            ItemId: "(O)441",
            Cost: 500,
            Damage: 0,
            FuseSeconds: 0.15,
            ActionSeconds: 0.25,
            IsSlingshot: true,
            StoneIndices: new[] { 0, 1 },
            WeightedLootCenter: new GridPoint(1, 0),
            ExitCreationProbability: 0.0,
            GuaranteedExit: false,
            CanOverlapFuse: true);

        var leftShot = bigTrap with
        {
            Id = 1602,
            Center = new GridPoint(1, -1),
            StoneIndices = new[] { 0, 2 },
            WeightedLootCenter = new GridPoint(1, -1)
        };

        var rightShot = bigTrap with
        {
            Id = 1603,
            Center = new GridPoint(1, 1),
            StoneIndices = new[] { 1, 3 },
            WeightedLootCenter = new GridPoint(1, 1)
        };

        var snapshot = new FloorSnapshot
        {
            PlayerTile = new GridPoint(0, 0),
            MoveTilesPerSecond = 5.0,
            MagnetRadiusTiles = 2.0,
            StoneValues = new[] { 700.0, 700.0, 420.0, 420.0 },
            Stock = new Dictionary<string, int> { ["(O)441"] = 10 },
            Blasts = new[] { bigTrap, leftShot, rightShot },
            HasExistingExit = true,
            Exits = new[] { new ExitNode(1, new GridPoint(0, 0), new GridPoint(0, 0), false, 1.0, true, 0) },
            DistanceSecondsProvider = (a, b) => EuclideanTime(a, b)
        };

        TimelinePlan plan = planner.Plan(snapshot, StandardPrices, budgetMilliseconds: 5.0);

        Assert.Equal(2, plan.PlannedNodeIds.Count);
        Assert.Contains(1602, plan.PlannedNodeIds);
        Assert.Contains(1603, plan.PlannedNodeIds);
        Assert.DoesNotContain(1601, plan.PlannedNodeIds);
    }

    [Fact]
    public void SquareBlastGeometryTreatsMegaBombDiagonalCornerAsThreatened()
    {
        var planner = new TimelinePlanner();

        // Mega Bomb at (0,0) has RadiusTiles=8.0 (damage box [-7,7]x[-7,7]).
        // Diagonal tile (6,6) has Euclidean distance 8.49 >= 8.0, but Chebyshev distance 6 < 8.0 -> still inside danger!
        var snapshot = new FloorSnapshot
        {
            PlayerTile = new GridPoint(12, 0),
            MoveTilesPerSecond = 5.0,
            MagnetRadiusTiles = 2.0,
            ActiveBlasts = new[]
            {
                new ActiveBlastNode(
                    Center: new GridPoint(0, 0),
                    RadiusTiles: 8.0,
                    RemainingSeconds: 2.0,
                    Damage: 40,
                    ExpectedLootCenter: new GridPoint(0, 0),
                    ExpectedValue: 2500.0,
                    SafeEdgeTile: new GridPoint(8, 0)),
                new ActiveBlastNode(
                    Center: new GridPoint(12, 6),
                    RadiusTiles: 8.0,
                    RemainingSeconds: 3.0,
                    Damage: 40,
                    ExpectedLootCenter: new GridPoint(12, 6),
                    ExpectedValue: 2500.0,
                    SafeEdgeTile: new GridPoint(6, 6))
            },
            StaircasePlacements = new[] { new StaircasePlacementNode(new GridPoint(12, 0), new GridPoint(12, 0)) },
            DistanceSecondsProvider = (a, b) => EuclideanTime(a, b)
        };

        // SafeEdgeTile (8,0) is at Chebyshev 6 from (12,6) -> inside Blast 1's square.
        // SafeEdgeTile (6,6) is at Chebyshev 6 from (0,0) -> inside Blast 0's square.
        // Neither safe edge is safe under square geometry, so planner must wait in place instead of prepositioning.
        TimelinePlan plan = planner.Plan(snapshot, StandardPrices);
        Assert.IsType<WaitForActiveBlastsIntent>(plan.PrimaryIntent);
    }

    [Fact]
    public void NonBlastStepInsidePendingUntankableBlastSquareWaitsForDetonation()
    {
        var planner = new TimelinePlanner();

        // Untankable active blast at (0,0) with RadiusTiles=6.0 detonates in 3.0s.
        // A loot drop sits at (4,4) (Euclidean 5.66, Chebyshev 4 < 6) — inside the blast square.
        // Waiting 3.0s at 200g/s costs 600g, so a 350g drop inside the blast zone is NOT worth waiting for,
        // whereas if the planner ignored the blast zone for Loot it would falsely think it takes ~0.5s (100g) and grab it.
        var snapshot = new FloorSnapshot
        {
            PlayerTile = new GridPoint(7, 4),
            MoveTilesPerSecond = 6.0,
            Health = 60,
            MinimumRemainingHealth = 45,
            MagnetRadiusTiles = 2.0,
            HasExistingExit = true,
            Exits = new[] { new ExitNode(1, new GridPoint(8, 4), new GridPoint(8, 4), false, 1.0, true, 0) },
            ActiveBlasts = new[]
            {
                new ActiveBlastNode(
                    Center: new GridPoint(0, 0),
                    RadiusTiles: 6.0,
                    RemainingSeconds: 3.0,
                    Damage: 40,
                    ExpectedLootCenter: new GridPoint(0, 0),
                    ExpectedValue: 0.0,
                    SafeEdgeTile: new GridPoint(6, 4))
            },
            Loot = new[]
            {
                new LootClusterNode(901, new GridPoint(4, 4), Value: 350.0, Priority: false, Required: false, Special: false,
                    PullSeconds: 0.2, CanAccept: true, CanMakeRoom: false)
            },
            DistanceSecondsProvider = (a, b) => EuclideanTime(a, b, 6.0)
        };

        TimelinePlan plan = planner.Plan(snapshot, StandardPrices);
        Assert.IsType<TakeExitIntent>(plan.PrimaryIntent);
    }

    [Fact]
    public void AdjacentObstacleClearPickaxesDoNotDoubleCountSameUnlockedCluster()
    {
        var planner = new TimelinePlanner();

        // Two adjacent blocking stones both unlock the same cluster (UnlockedClusterId = 42, net value 900g).
        // Breaking one is profitable (900g - cost); breaking the second must NOT award another 900g.
        var snapshot = new FloorSnapshot
        {
            PlayerTile = new GridPoint(0, 0),
            MoveTilesPerSecond = 5.0,
            HasExistingExit = true,
            Exits = new[] { new ExitNode(1, new GridPoint(0, 0), new GridPoint(0, 0), false, 1.0, true, 0) },
            StoneValues = new[] { 0.0, 0.0 },
            Pickaxes = new[]
            {
                new PickaxeActionNode(501, new GridPoint(1, 0), new GridPoint(0, 0), Swings: 1, ActionSeconds: 0.5,
                    Value: 0.0, StoneIndex: 0, ExitCreationProbability: 0.0, GuaranteedExit: false,
                    UnlocksClusterValue: 900.0, IsObstacleClear: true, IsCinderShard: false, UnlockedClusterId: 42),
                new PickaxeActionNode(502, new GridPoint(1, 1), new GridPoint(0, 1), Swings: 1, ActionSeconds: 0.5,
                    Value: 0.0, StoneIndex: 1, ExitCreationProbability: 0.0, GuaranteedExit: false,
                    UnlocksClusterValue: 900.0, IsObstacleClear: true, IsCinderShard: false, UnlockedClusterId: 42)
            },
            DistanceSecondsProvider = (a, b) => EuclideanTime(a, b)
        };

        TimelinePlan plan = planner.Plan(snapshot, StandardPrices);
        Assert.Single(plan.PlannedNodeIds);
    }

    [Fact]
    public void FreshBlastedGroundLootIsCollectedWithoutChargingFloorEntryThreshold()
    {
        var planner = new TimelinePlanner();
        var highEntryPrices = new ShadowPrices(
            ValuePerSecond: 200.0,
            StaircaseShadowCost: 250.0,
            ExtraFloorBonus: 120.0,
            FloorEntryThreshold: 1200.0);

        // Non-priority ground loot worth 350g at 2 tiles away (0.4s walk + 0.25s pull = 130g time cost -> +220g net).
        // Even with FloorEntryThreshold = 1200g and empty previousPlannedNodeIds, ground loot must be collected.
        var snapshot = new FloorSnapshot
        {
            PlayerTile = new GridPoint(0, 0),
            MoveTilesPerSecond = 5.0,
            HasExistingExit = false,
            StaircasePlacements = new[] { new StaircasePlacementNode(new GridPoint(0, 1), new GridPoint(0, 0)) },
            Loot = new[]
            {
                new LootClusterNode(701, new GridPoint(2, 0), Value: 350.0, Priority: false, Required: false,
                    Special: false, PullSeconds: 0.25, CanAccept: true, CanMakeRoom: true)
            },
            DistanceSecondsProvider = (a, b) => EuclideanTime(a, b)
        };

        TimelinePlan plan = planner.Plan(snapshot, highEntryPrices, previousPlannedNodeIds: Array.Empty<int>());
        Assert.IsType<SweepLootIntent>(plan.PrimaryIntent);
    }

    [Fact]
    public void ActiveBlastWithTemporarilyUnreachableLootCenterStillWaitsToCollect()
    {
        var planner = new TimelinePlanner();
        var lootCenter = new GridPoint(4, 0);

        // Unexploded stones currently block pathing to lootCenter (DistanceSecondsProvider returns null),
        // while SafeEdgeTile (2, 0) is reachable. The planner must wait/preposition rather than abandoning the blast.
        var snapshot = new FloorSnapshot
        {
            PlayerTile = new GridPoint(0, 0),
            MoveTilesPerSecond = 5.0,
            HasExistingExit = true,
            Exits = new[] { new ExitNode(1, new GridPoint(0, 0), new GridPoint(0, 0), false, 1.0, true, 0) },
            ActiveBlasts = new[]
            {
                new ActiveBlastNode(
                    Center: lootCenter,
                    RadiusTiles: 5.0,
                    RemainingSeconds: 1.0,
                    Damage: 0,
                    ExpectedLootCenter: lootCenter,
                    ExpectedValue: 1200.0,
                    SafeEdgeTile: new GridPoint(2, 0))
            },
            DistanceSecondsProvider = (a, b) => (a == lootCenter || b == lootCenter) ? null : EuclideanTime(a, b)
        };

        TimelinePlan plan = planner.Plan(snapshot, StandardPrices);
        Assert.True(plan.PrimaryIntent is PrepositionForBlastIntent or WaitForActiveBlastsIntent,
            $"Expected waiting/prepositioning for active blast, got {plan.PrimaryIntent.GetType().Name}");
    }

    [Fact]
    public void BlastWithHighScatterSweepTimeIsRejectedWhenNotWorthCollecting()
    {
        var planner = new TimelinePlanner();
        var prices = new ShadowPrices(
            ValuePerSecond: 400.0,
            StaircaseShadowCost: 250.0,
            ExtraFloorBonus: 100.0,
            FloorEntryThreshold: 0.0);

        FloorSnapshot MakeSnapshot(double scatterSweepSeconds) => new()
        {
            PlayerTile = new GridPoint(0, 0),
            MoveTilesPerSecond = 5.0,
            HasExistingExit = true,
            Exits = [new ExitNode(1, new GridPoint(0, 0), new GridPoint(0, 0), false, 1.0, true, 0)],
            Stock = new Dictionary<string, int> { ["(O)287"] = 10 },
            StoneValues = [2500.0],
            Blasts =
            [
                new BlastActionNode(
                    Id: 401,
                    Center: new GridPoint(2, 0),
                    Stand: new GridPoint(1, 0),
                    RetreatTile: new GridPoint(1, 0),
                    ItemId: "(O)287",
                    Cost: 600,
                    Damage: 0,
                    FuseSeconds: 2.0,
                    ActionSeconds: 0.2,
                    IsSlingshot: false,
                    StoneIndices: [0],
                    WeightedLootCenter: new GridPoint(2, 0),
                    ExitCreationProbability: 0.0,
                    GuaranteedExit: false,
                    CanOverlapFuse: true,
                    ScatterSweepSeconds: scatterSweepSeconds)
            ],
            DistanceSecondsProvider = (a, b) => EuclideanTime(a, b)
        };

        // Compact cluster (0s scatter) is profitable to blast and collect.
        TimelinePlan compact = planner.Plan(MakeSnapshot(0.0), prices);
        Assert.IsType<PlaceBombIntent>(compact.PrimaryIntent);

        // Widely scattered cluster (4.5s extra sweep) costs 4.5 * 400 = 1800g to sweep -> not worth blasting.
        TimelinePlan scattered = planner.Plan(MakeSnapshot(4.5), prices);
        Assert.IsType<TakeExitIntent>(scattered.PrimaryIntent);
    }
}
