using System;
using System.Diagnostics;
using Xunit;

namespace AutoStaircase.Tests;

public sealed class StrategicMdpTests
{
    private static StrategicState DefaultSkullState(
        MiningGoal goal = MiningGoal.MaxValue,
        int aggressiveness = 0,
        int timeOfDay = 1200,
        int closingTime = 2530,
        int depth = 50,
        int targetFloor = 100,
        int staircases = 30,
        int bombs = 40,
        int explosiveAmmo = 100,
        int staircaseCostOverride = 0,
        double observedRatePerSecond = 0) =>
        new(
            DungeonKind.SkullCavern,
            goal,
            aggressiveness,
            timeOfDay,
            closingTime,
            depth,
            targetFloor,
            staircases,
            bombs,
            explosiveAmmo,
            staircaseCostOverride,
            observedRatePerSecond);

    [Fact]
    public void StaircaseShadowCostDecreasesWithAbundanceAndApproachesZeroWhenSurplusExceedsRemainingTime()
    {
        var mdp = new StrategicMdp();

        ShadowPrices scarce = mdp.Evaluate(DefaultSkullState(depth: 30, staircases: 5));
        ShadowPrices moderate = mdp.Evaluate(DefaultSkullState(depth: 30, staircases: 40));
        ShadowPrices abundant = mdp.Evaluate(DefaultSkullState(depth: 30, staircases: 300));
        ShadowPrices lateSurplus = mdp.Evaluate(DefaultSkullState(
            timeOfDay: 2400, closingTime: 2530, depth: 30, staircases: 400));

        Assert.True(scarce.StaircaseShadowCost > moderate.StaircaseShadowCost,
            $"Expected scarce ({scarce.StaircaseShadowCost:F1}) > moderate ({moderate.StaircaseShadowCost:F1})");
        Assert.True(moderate.StaircaseShadowCost > abundant.StaircaseShadowCost,
            $"Expected moderate ({moderate.StaircaseShadowCost:F1}) > abundant ({abundant.StaircaseShadowCost:F1})");
        Assert.True(lateSurplus.StaircaseShadowCost < 1.0,
            $"Expected near-zero shadow cost when stairs exceed remaining time, got {lateSurplus.StaircaseShadowCost:F2}");
    }

    [Fact]
    public void StaircaseCostOverrideActsAsHardLowerBound()
    {
        var mdp = new StrategicMdp();

        ShadowPrices overridden = mdp.Evaluate(DefaultSkullState(
            timeOfDay: 2400, closingTime: 2530, depth: 300, staircases: 500, staircaseCostOverride: 850));

        Assert.True(overridden.StaircaseShadowCost >= 850.0,
            $"Expected StaircaseShadowCost >= 850, got {overridden.StaircaseShadowCost:F2}");
    }

    [Fact]
    public void DeepFloorsHaveHigherTimeOpportunityCostWhileShallowFloorsHaveHigherFloorGradient()
    {
        var mdp = new StrategicMdp();

        ShadowPrices shallow = mdp.Evaluate(DefaultSkullState(depth: 10, staircases: 20));
        ShadowPrices deep = mdp.Evaluate(DefaultSkullState(depth: 300, staircases: 20));

        Assert.True(deep.ValuePerSecond > shallow.ValuePerSecond,
            $"Expected deep ValuePerSecond ({deep.ValuePerSecond:F1}) > shallow ({shallow.ValuePerSecond:F1})");
        Assert.True(shallow.ExtraFloorBonus > deep.ExtraFloorBonus,
            $"Expected shallow ExtraFloorBonus ({shallow.ExtraFloorBonus:F1}) > deep ({deep.ExtraFloorBonus:F1})");
    }

    [Fact]
    public void AggressivenessOffsetsTimeCostStaircaseShadowCostAndFloorBonus()
    {
        var mdp = new StrategicMdp();

        ShadowPrices conservative = mdp.Evaluate(DefaultSkullState(aggressiveness: -50, depth: 60, staircases: 20));
        ShadowPrices neutral = mdp.Evaluate(DefaultSkullState(aggressiveness: 0, depth: 60, staircases: 20));
        ShadowPrices aggressive = mdp.Evaluate(DefaultSkullState(aggressiveness: 50, depth: 60, staircases: 20));

        Assert.True(aggressive.ValuePerSecond > neutral.ValuePerSecond);
        Assert.True(neutral.ValuePerSecond > conservative.ValuePerSecond);

        Assert.True(aggressive.StaircaseShadowCost < neutral.StaircaseShadowCost);
        Assert.True(neutral.StaircaseShadowCost < conservative.StaircaseShadowCost);

        Assert.True(aggressive.ExtraFloorBonus > neutral.ExtraFloorBonus);
        Assert.True(neutral.ExtraFloorBonus > conservative.ExtraFloorBonus);

        Assert.True(aggressive.FloorEntryThreshold > conservative.FloorEntryThreshold);
    }

    [Fact]
    public void ObservedHarvestRateSmoothlyBlendsWithModelTimeValue()
    {
        var mdp = new StrategicMdp();

        ShadowPrices lowObserved = mdp.Evaluate(DefaultSkullState(depth: 120, observedRatePerSecond: 150));
        ShadowPrices highObserved = mdp.Evaluate(DefaultSkullState(depth: 120, observedRatePerSecond: 1400));

        Assert.True(highObserved.ValuePerSecond > lowObserved.ValuePerSecond,
            $"Expected high observed rate ({highObserved.ValuePerSecond:F1}) > low ({lowObserved.ValuePerSecond:F1})");
    }

    [Fact]
    public void ReachFloorGoalBoostsDescentPriorityBeforeTargetInSkullCavernAndMines()
    {
        var mdp = new StrategicMdp();

        ShadowPrices skullMax = mdp.Evaluate(DefaultSkullState(goal: MiningGoal.MaxValue, depth: 40, targetFloor: 100));
        ShadowPrices skullReachBefore = mdp.Evaluate(DefaultSkullState(goal: MiningGoal.ReachFloor, depth: 40, targetFloor: 100));
        ShadowPrices skullReachAfter = mdp.Evaluate(DefaultSkullState(goal: MiningGoal.ReachFloor, depth: 120, targetFloor: 100));

        Assert.True(skullReachBefore.ExtraFloorBonus > skullMax.ExtraFloorBonus * 2.0,
            $"Expected ReachFloor bonus ({skullReachBefore.ExtraFloorBonus:F1}) >> MaxValue ({skullMax.ExtraFloorBonus:F1})");
        Assert.True(skullReachBefore.ExtraFloorBonus > skullReachAfter.ExtraFloorBonus * 2.0,
            $"Expected ReachFloor bonus before target ({skullReachBefore.ExtraFloorBonus:F1}) >> after ({skullReachAfter.ExtraFloorBonus:F1})");

        ShadowPrices minesMax = mdp.Evaluate(new StrategicState(
            DungeonKind.Mines, MiningGoal.MaxValue, 0, 1200, 2530, 50, 120, 15, 20, 0, 0, 0));
        ShadowPrices minesReach = mdp.Evaluate(new StrategicState(
            DungeonKind.Mines, MiningGoal.ReachFloor, 0, 1200, 2530, 50, 120, 15, 20, 0, 0, 0));

        Assert.True(minesReach.ExtraFloorBonus > minesMax.ExtraFloorBonus * 2.0);
        Assert.True(minesReach.FloorEntryThreshold > minesMax.FloorEntryThreshold);
    }

    [Fact]
    public void TargetItemsGoalProducesDistinctFinitePricesAcrossAllDungeons()
    {
        var mdp = new StrategicMdp();

        foreach (DungeonKind dungeon in new[] { DungeonKind.SkullCavern, DungeonKind.Mines, DungeonKind.Volcano })
        {
            ShadowPrices prices = mdp.Evaluate(new StrategicState(
                dungeon, MiningGoal.TargetItems, 0, 1200, 2530, 5, 10, 10, 10, 20, 0, 200));

            Assert.True(double.IsFinite(prices.ValuePerSecond) && prices.ValuePerSecond > 0);
            Assert.True(double.IsFinite(prices.StaircaseShadowCost) && prices.StaircaseShadowCost >= 0);
            Assert.True(double.IsFinite(prices.ExtraFloorBonus) && prices.ExtraFloorBonus > 0);
            Assert.True(double.IsFinite(prices.FloorEntryThreshold) && prices.FloorEntryThreshold >= 0);
        }
    }

    [Fact]
    public void VolcanoPricesIncreaseUrgencyWhenRemainingTimeIsTight()
    {
        var mdp = new StrategicMdp();

        ShadowPrices plentyTime = mdp.Evaluate(new StrategicState(
            DungeonKind.Volcano, MiningGoal.MaxValue, 0, 800, 2530, 2, 10, 0, 10, 0, 0, 0));
        ShadowPrices tightTime = mdp.Evaluate(new StrategicState(
            DungeonKind.Volcano, MiningGoal.MaxValue, 0, 2300, 2530, 2, 10, 0, 10, 0, 0, 0));
        ShadowPrices reachForge = mdp.Evaluate(new StrategicState(
            DungeonKind.Volcano, MiningGoal.ReachFloor, 0, 1400, 2530, 2, 10, 0, 10, 0, 0, 0));
        ShadowPrices maxValMid = mdp.Evaluate(new StrategicState(
            DungeonKind.Volcano, MiningGoal.MaxValue, 0, 1400, 2530, 2, 10, 0, 10, 0, 0, 0));

        Assert.True(tightTime.ValuePerSecond > plentyTime.ValuePerSecond);
        Assert.True(tightTime.ExtraFloorBonus > plentyTime.ExtraFloorBonus);
        Assert.True(reachForge.ExtraFloorBonus > maxValMid.ExtraFloorBonus);
    }

    [Fact]
    public void ClosingTimeBoundaryReturnsFiniteNonNegativePrices()
    {
        var mdp = new StrategicMdp();

        foreach (DungeonKind dungeon in new[] { DungeonKind.SkullCavern, DungeonKind.Mines, DungeonKind.Volcano })
        {
            ShadowPrices atClose = mdp.Evaluate(new StrategicState(
                dungeon, MiningGoal.MaxValue, 0, 2530, 2530, 50, 100, 20, 10, 10, 0, 0));

            Assert.True(double.IsFinite(atClose.ValuePerSecond) && atClose.ValuePerSecond >= 0);
            Assert.True(double.IsFinite(atClose.StaircaseShadowCost) && atClose.StaircaseShadowCost >= 0);
            Assert.True(double.IsFinite(atClose.ExtraFloorBonus) && atClose.ExtraFloorBonus >= 0);
            Assert.True(double.IsFinite(atClose.FloorEntryThreshold) && atClose.FloorEntryThreshold >= 0);
        }
    }

    [Fact]
    public void SkullCavernDpTableIsCachedAndFastToQuery()
    {
        var mdp = new StrategicMdp();

        var swSolve = Stopwatch.StartNew();
        ShadowPrices first = mdp.Evaluate(DefaultSkullState(depth: 40, staircases: 25));
        swSolve.Stop();

        Assert.Equal(1, mdp.CachedTableCount);
        Assert.True(swSolve.Elapsed.TotalMilliseconds < 250.0,
            $"Initial DP solve took {swSolve.Elapsed.TotalMilliseconds:F2}ms");

        var swQuery = Stopwatch.StartNew();
        for (int i = 0; i < 1000; i++)
        {
            ShadowPrices p = mdp.Evaluate(DefaultSkullState(
                timeOfDay: 800 + (i % 15) * 100,
                depth: (i * 7) % 600,
                staircases: i % 300,
                aggressiveness: (i % 101) - 50));
            Assert.True(p.ValuePerSecond > 0);
        }
        swQuery.Stop();

        Assert.Equal(1, mdp.CachedTableCount);
        Assert.True(swQuery.Elapsed.TotalMilliseconds < 100.0,
            $"1000 cached DP queries took {swQuery.Elapsed.TotalMilliseconds:F2}ms");
        Assert.True(first.ValuePerSecond > 0);

        // Changing static goal parameter builds a second cached table.
        _ = mdp.Evaluate(DefaultSkullState(goal: MiningGoal.TargetItems));
        Assert.Equal(2, mdp.CachedTableCount);
    }

    [Fact]
    public void ExtendedRemainingTimeBeyondHorizonNeverProducesNaN()
    {
        var mdp = new StrategicMdp();

        // Includes exact tLo == tHi trigger (remainingSec = 1093.5 -> 545 to 2600) and much wider spans.
        var cases = new[]
        {
            (TimeOfDay: 0, ClosingTime: 2600),
            (TimeOfDay: 545, ClosingTime: 2600),
            (TimeOfDay: 600, ClosingTime: 2600),
            (TimeOfDay: 600, ClosingTime: 3000)
        };

        foreach ((int timeOfDay, int closingTime) in cases)
        {
            ShadowPrices prices = mdp.Evaluate(DefaultSkullState(
                timeOfDay: timeOfDay,
                closingTime: closingTime,
                depth: 80,
                staircases: 40));

            Assert.True(double.IsFinite(prices.ValuePerSecond) && prices.ValuePerSecond > 0.0,
                $"Invalid ValuePerSecond={prices.ValuePerSecond} for {timeOfDay}->{closingTime}");
            Assert.True(double.IsFinite(prices.StaircaseShadowCost) && prices.StaircaseShadowCost >= 0.0,
                $"Invalid StaircaseShadowCost={prices.StaircaseShadowCost} for {timeOfDay}->{closingTime}");
            Assert.True(double.IsFinite(prices.ExtraFloorBonus) && prices.ExtraFloorBonus >= 0.0,
                $"Invalid ExtraFloorBonus={prices.ExtraFloorBonus} for {timeOfDay}->{closingTime}");
            Assert.True(double.IsFinite(prices.FloorEntryThreshold) && prices.FloorEntryThreshold >= 0.0,
                $"Invalid FloorEntryThreshold={prices.FloorEntryThreshold} for {timeOfDay}->{closingTime}");
        }
    }

    [Fact]
    public void MultiplayerSkullCavernUsesSevenTenthsSecondPerGameMinuteClock()
    {
        // 12:00 -> 22:00 = 600 in-game minutes.
        double singleSkull = StrategicMdp.RemainingRealSeconds(DungeonKind.SkullCavern, 1200, 2200, isMultiplayer: false);
        double multiSkull = StrategicMdp.RemainingRealSeconds(DungeonKind.SkullCavern, 1200, 2200, isMultiplayer: true);
        double singleMines = StrategicMdp.RemainingRealSeconds(DungeonKind.Mines, 1200, 2200, isMultiplayer: false);
        double multiMines = StrategicMdp.RemainingRealSeconds(DungeonKind.Mines, 1200, 2200, isMultiplayer: true);
        double multiVolcano = StrategicMdp.RemainingRealSeconds(DungeonKind.Volcano, 1200, 2200, isMultiplayer: true);

        Assert.Equal(540.0, singleSkull, 6);
        Assert.Equal(420.0, multiSkull, 6);
        Assert.Equal(420.0, singleMines, 6);
        Assert.Equal(420.0, multiMines, 6);
        Assert.Equal(420.0, multiVolcano, 6);

        var mdp = new StrategicMdp();
        ShadowPrices spPrices = mdp.Evaluate(new StrategicState(
            DungeonKind.SkullCavern, MiningGoal.MaxValue, 0, 2200, 2530, 30, 100, 120, 40, 100, 0, 0, IsMultiplayer: false));
        ShadowPrices mpPrices = mdp.Evaluate(new StrategicState(
            DungeonKind.SkullCavern, MiningGoal.MaxValue, 0, 2200, 2530, 30, 100, 120, 40, 100, 0, 0, IsMultiplayer: true));

        Assert.True(double.IsFinite(mpPrices.ValuePerSecond) && mpPrices.ValuePerSecond > 0.0);
        Assert.True(double.IsFinite(mpPrices.StaircaseShadowCost) && mpPrices.StaircaseShadowCost >= 0.0);
        // Less remaining real time in multiplayer means large staircase stocks are even less scarce.
        Assert.True(mpPrices.StaircaseShadowCost <= spPrices.StaircaseShadowCost + 1e-6,
            $"Expected multiplayer shadow cost ({mpPrices.StaircaseShadowCost:F2}) <= singleplayer ({spPrices.StaircaseShadowCost:F2})");
    }

    [Fact]
    public void HighObservedHarvestRateQuicklyElevatesDeepOpportunityCostWithoutCollapsingOnLowHistory()
    {
        var mdp = new StrategicMdp();

        ShadowPrices baseline = mdp.Evaluate(DefaultSkullState(depth: 1200, staircases: 30, observedRatePerSecond: 0));
        ShadowPrices highObserved = mdp.Evaluate(DefaultSkullState(depth: 1200, staircases: 30, observedRatePerSecond: 3500));
        ShadowPrices lowObserved = mdp.Evaluate(DefaultSkullState(depth: 1200, staircases: 30, observedRatePerSecond: 100));

        Assert.True(highObserved.ValuePerSecond > baseline.ValuePerSecond * 1.6,
            $"Expected high observed rate ({highObserved.ValuePerSecond:F1}) >> baseline ({baseline.ValuePerSecond:F1})");
        Assert.True(lowObserved.ValuePerSecond > baseline.ValuePerSecond * 0.7,
            $"Expected low observed rate ({lowObserved.ValuePerSecond:F1}) to stay protected near baseline ({baseline.ValuePerSecond:F1})");
    }

    [Fact]
    public void DeepSkullCavernWithAbundantStaircasesStrengthensEntryScreeningAndTimeCost()
    {
        var mdp = new StrategicMdp();

        ShadowPrices scarce = mdp.Evaluate(DefaultSkullState(depth: 2000, staircases: 20));
        ShadowPrices abundant = mdp.Evaluate(DefaultSkullState(depth: 2000, staircases: 2500));

        Assert.True(abundant.ValuePerSecond > scarce.ValuePerSecond * 1.4,
            $"Expected abundant-stair deep ValuePerSecond ({abundant.ValuePerSecond:F1}) >> scarce ({scarce.ValuePerSecond:F1})");
        Assert.True(abundant.FloorEntryThreshold > scarce.FloorEntryThreshold * 1.9,
            $"Expected abundant-stair deep FloorEntryThreshold ({abundant.FloorEntryThreshold:F1}) >> scarce ({scarce.FloorEntryThreshold:F1})");
        Assert.True(abundant.StaircaseShadowCost < 1.0,
            $"Expected near-zero staircase shadow cost when stairs far exceed remaining time, got {abundant.StaircaseShadowCost:F2}");
    }

    [Fact]
    public void EffectiveYieldMultiplierScalesStaircaseShadowCostAndExtraFloorBonusProportionally()
    {
        var mdp = new StrategicMdp();

        ShadowPrices baseline = mdp.Evaluate(DefaultSkullState(depth: 120, staircases: 30, observedRatePerSecond: 0));
        ShadowPrices highObserved = mdp.Evaluate(DefaultSkullState(depth: 120, staircases: 30, observedRatePerSecond: 2500));

        double rateRatio = highObserved.ValuePerSecond / baseline.ValuePerSecond;
        double stairRatio = highObserved.StaircaseShadowCost / baseline.StaircaseShadowCost;
        double floorRatio = highObserved.ExtraFloorBonus / baseline.ExtraFloorBonus;

        Assert.True(rateRatio > 1.5, $"Expected observed rate to elevate ValuePerSecond, ratio={rateRatio:F2}");
        Assert.InRange(stairRatio, rateRatio * 0.99, rateRatio * 1.01);
        Assert.InRange(floorRatio, rateRatio * 0.99, rateRatio * 1.01);

        // Ordinary Mines non-ReachFloor ExtraFloorBonus also scales with observed harvest rate.
        ShadowPrices minesBase = mdp.Evaluate(new StrategicState(
            DungeonKind.Mines, MiningGoal.MaxValue, 0, 1200, 2530, 50, 120, 15, 20, 0, 0, 0));
        ShadowPrices minesHigh = mdp.Evaluate(new StrategicState(
            DungeonKind.Mines, MiningGoal.MaxValue, 0, 1200, 2530, 50, 120, 15, 20, 0, 0, 400));

        Assert.True(minesHigh.ExtraFloorBonus > minesBase.ExtraFloorBonus * 1.5,
            $"Expected Mines ExtraFloorBonus to scale with observed rate ({minesHigh.ExtraFloorBonus:F1} vs {minesBase.ExtraFloorBonus:F1})");
    }

    [Fact]
    public void ReachFloorVirtualIncentiveIsNotDepressedByLowObservedGoldRate()
    {
        var mdp = new StrategicMdp();

        ShadowPrices skullBase = mdp.Evaluate(DefaultSkullState(
            goal: MiningGoal.ReachFloor, depth: 40, targetFloor: 100, staircases: 30, observedRatePerSecond: 0));
        ShadowPrices skullLowObs = mdp.Evaluate(DefaultSkullState(
            goal: MiningGoal.ReachFloor, depth: 40, targetFloor: 100, staircases: 30, observedRatePerSecond: 25));

        // Virtual ReachFloorStepReward (4200) must not be pulled down by low observed gold/sec;
        // only the pure ore gradient component responds to ObservedRatePerSecond.
        Assert.True(skullLowObs.ExtraFloorBonus >= 4200.0,
            $"Expected Skull ReachFloor ExtraFloorBonus >= 4200, got {skullLowObs.ExtraFloorBonus:F1}");
        Assert.True(skullLowObs.ExtraFloorBonus >= skullBase.ExtraFloorBonus * 0.90,
            $"Low observed gold rate should not depress ReachFloor virtual bonus ({skullLowObs.ExtraFloorBonus:F1} vs {skullBase.ExtraFloorBonus:F1})");

        // When remaining time is tight for reaching TargetFloor, virtual dV/dt dominates ValuePerSecond
        // and must NOT be pulled down by low observed gold rate.
        ShadowPrices skullTightBase = mdp.Evaluate(DefaultSkullState(
            goal: MiningGoal.ReachFloor, timeOfDay: 2400, closingTime: 2530, depth: 40, targetFloor: 100, staircases: 10, observedRatePerSecond: 0));
        ShadowPrices skullTightLowObs = mdp.Evaluate(DefaultSkullState(
            goal: MiningGoal.ReachFloor, timeOfDay: 2400, closingTime: 2530, depth: 40, targetFloor: 100, staircases: 10, observedRatePerSecond: 25));
        Assert.True(skullTightLowObs.ValuePerSecond >= skullTightBase.ValuePerSecond * 0.95,
            $"Low observed gold rate should not depress tight-horizon ReachFloor ValuePerSecond ({skullTightLowObs.ValuePerSecond:F1} vs {skullTightBase.ValuePerSecond:F1})");

        ShadowPrices minesBase = mdp.Evaluate(new StrategicState(
            DungeonKind.Mines, MiningGoal.ReachFloor, 0, 1200, 2530, 40, 100, 15, 20, 0, 0, 0));
        ShadowPrices minesLowObs = mdp.Evaluate(new StrategicState(
            DungeonKind.Mines, MiningGoal.ReachFloor, 0, 1200, 2530, 40, 100, 15, 20, 0, 0, 15));
        Assert.True(minesLowObs.ExtraFloorBonus >= minesBase.ExtraFloorBonus - 1e-6);

        ShadowPrices volcanoBase = mdp.Evaluate(new StrategicState(
            DungeonKind.Volcano, MiningGoal.ReachFloor, 0, 1400, 2530, 2, 10, 0, 10, 0, 0, 0));
        ShadowPrices volcanoLowObs = mdp.Evaluate(new StrategicState(
            DungeonKind.Volcano, MiningGoal.ReachFloor, 0, 1400, 2530, 2, 10, 0, 10, 0, 0, 15));
        Assert.True(volcanoLowObs.ExtraFloorBonus >= volcanoBase.ExtraFloorBonus - 1e-6);
    }

    [Fact]
    public void LowExplosiveStockTransitionsSmoothlyWithoutZeroCliff()
    {
        var mdp = new StrategicMdp();

        ShadowPrices b0 = mdp.Evaluate(DefaultSkullState(depth: 150, staircases: 20, bombs: 0, explosiveAmmo: 0));
        ShadowPrices b1 = mdp.Evaluate(DefaultSkullState(depth: 150, staircases: 20, bombs: 1, explosiveAmmo: 0));
        ShadowPrices b6 = mdp.Evaluate(DefaultSkullState(depth: 150, staircases: 20, bombs: 6, explosiveAmmo: 0));
        ShadowPrices b12 = mdp.Evaluate(DefaultSkullState(depth: 150, staircases: 20, bombs: 12, explosiveAmmo: 0));

        Assert.True(b12.ValuePerSecond > b6.ValuePerSecond && b6.ValuePerSecond > b1.ValuePerSecond && b1.ValuePerSecond > b0.ValuePerSecond,
            $"Expected monotonic smooth ramp: {b0.ValuePerSecond:F1} < {b1.ValuePerSecond:F1} < {b6.ValuePerSecond:F1} < {b12.ValuePerSecond:F1}");

        double totalSpan = b12.ValuePerSecond - b0.ValuePerSecond;
        double firstStep = b1.ValuePerSecond - b0.ValuePerSecond;
        Assert.True(firstStep < totalSpan * 0.20,
            $"Expected smooth 0->1 bomb transition (< 20% of span), got {firstStep / totalSpan:P1}");
    }

    [Fact]
    public void BoundaryConsistencyAcrossStairsDepthAndClosingTime()
    {
        var mdp = new StrategicMdp();

        // 1. stairs > 1000 continuity at maximum horizon.
        ShadowPrices s999 = mdp.Evaluate(DefaultSkullState(timeOfDay: 600, closingTime: 2600, depth: 80, staircases: 999));
        ShadowPrices s1000 = mdp.Evaluate(DefaultSkullState(timeOfDay: 600, closingTime: 2600, depth: 80, staircases: 1000));
        ShadowPrices s1001 = mdp.Evaluate(DefaultSkullState(timeOfDay: 600, closingTime: 2600, depth: 80, staircases: 1001));
        ShadowPrices s1500 = mdp.Evaluate(DefaultSkullState(timeOfDay: 600, closingTime: 2600, depth: 80, staircases: 1500));

        Assert.True(Math.Abs(s1000.StaircaseShadowCost - s1001.StaircaseShadowCost) < 1.0,
            $"Expected continuity across stairs=1000->1001 ({s1000.StaircaseShadowCost:F2} vs {s1001.StaircaseShadowCost:F2})");
        Assert.True(s999.StaircaseShadowCost >= s1000.StaircaseShadowCost - 1e-6);
        Assert.True(s1001.StaircaseShadowCost >= s1500.StaircaseShadowCost - 1e-6);

        // 2. depth >= 1195 continuity and smooth decay beyond 1200.
        ShadowPrices d1194 = mdp.Evaluate(DefaultSkullState(depth: 1194, staircases: 30));
        ShadowPrices d1195 = mdp.Evaluate(DefaultSkullState(depth: 1195, staircases: 30));
        ShadowPrices d1200 = mdp.Evaluate(DefaultSkullState(depth: 1200, staircases: 30));
        ShadowPrices d1600 = mdp.Evaluate(DefaultSkullState(depth: 1600, staircases: 30));

        Assert.InRange(d1195.ExtraFloorBonus, d1194.ExtraFloorBonus * 0.95, d1194.ExtraFloorBonus * 1.05);
        Assert.InRange(d1200.ExtraFloorBonus, d1195.ExtraFloorBonus * 0.95, d1195.ExtraFloorBonus * 1.05);
        Assert.True(d1600.ExtraFloorBonus < d1200.ExtraFloorBonus * 0.5,
            $"Expected ExtraFloorBonus to decay past depth 1200 ({d1600.ExtraFloorBonus:F2} vs {d1200.ExtraFloorBonus:F2})");

        // ReachFloor with targetFloor > 1200 stays continuous across 1195/1200 without double-counting.
        ShadowPrices reach1194 = mdp.Evaluate(DefaultSkullState(goal: MiningGoal.ReachFloor, depth: 1194, targetFloor: 1500));
        ShadowPrices reach1202 = mdp.Evaluate(DefaultSkullState(goal: MiningGoal.ReachFloor, depth: 1202, targetFloor: 1500));
        Assert.InRange(reach1202.ExtraFloorBonus, reach1194.ExtraFloorBonus * 0.95, reach1194.ExtraFloorBonus * 1.05);

        // 3. remainingSec <= 0 consistency across all three dungeons and both MaxValue and ReachFloor.
        foreach (DungeonKind dungeon in new[] { DungeonKind.SkullCavern, DungeonKind.Mines, DungeonKind.Volcano })
        {
            foreach (MiningGoal goal in new[] { MiningGoal.MaxValue, MiningGoal.ReachFloor })
            {
                ShadowPrices atClose = mdp.Evaluate(new StrategicState(
                    dungeon, goal, 0, 2530, 2530, 5, 10, 20, 10, 10, 0, 0));

                Assert.True(double.IsFinite(atClose.ValuePerSecond) && atClose.ValuePerSecond >= 1.0);
                Assert.Equal(0.0, atClose.StaircaseShadowCost, 6);
                Assert.Equal(0.0, atClose.ExtraFloorBonus, 6);
                Assert.True(double.IsFinite(atClose.FloorEntryThreshold) && atClose.FloorEntryThreshold >= 0.0);
            }
        }
    }

    [Fact]
    public void ReachFloorExtraFloorBonusDecaysSmoothlyNearClosingTime()
    {
        var mdp = new StrategicMdp();
        // 2520 -> 2530 = 10 in-game minutes = 9s in single-player Skull Cavern (< 15s horizon decay window).
        ShadowPrices plentyTime = mdp.Evaluate(DefaultSkullState(goal: MiningGoal.ReachFloor, timeOfDay: 2400, closingTime: 2530, depth: 20, targetFloor: 100));
        ShadowPrices nearClose = mdp.Evaluate(DefaultSkullState(goal: MiningGoal.ReachFloor, timeOfDay: 2520, closingTime: 2530, depth: 20, targetFloor: 100));

        Assert.True(nearClose.ExtraFloorBonus > 0.0 && nearClose.ExtraFloorBonus < plentyTime.ExtraFloorBonus * 0.75,
            $"Expected near-close ReachFloor ExtraFloorBonus ({nearClose.ExtraFloorBonus:F1}) to decay smoothly below full ({plentyTime.ExtraFloorBonus:F1})");
    }

    [Fact]
    public void YieldScaleScalesOreShadowPricesProportionally()
    {
        var mdp = new StrategicMdp();

        ShadowPrices basePrices = mdp.Evaluate(DefaultSkullState(depth: 120, staircases: 30) with { YieldScale = 1.0 });
        ShadowPrices doubled = mdp.Evaluate(DefaultSkullState(depth: 120, staircases: 30) with { YieldScale = 2.0 });
        ShadowPrices halved = mdp.Evaluate(DefaultSkullState(depth: 120, staircases: 30) with { YieldScale = 0.5 });

        Assert.InRange(doubled.ValuePerSecond / basePrices.ValuePerSecond, 1.99, 2.01);
        Assert.InRange(doubled.StaircaseShadowCost / basePrices.StaircaseShadowCost, 1.99, 2.01);
        Assert.InRange(doubled.ExtraFloorBonus / basePrices.ExtraFloorBonus, 1.99, 2.01);

        Assert.InRange(halved.ValuePerSecond / basePrices.ValuePerSecond, 0.49, 0.51);
        Assert.InRange(halved.StaircaseShadowCost / basePrices.StaircaseShadowCost, 0.49, 0.51);
        Assert.InRange(halved.ExtraFloorBonus / basePrices.ExtraFloorBonus, 0.49, 0.51);
    }

    [Fact]
    public void ExplosiveCostMultiplierIncreasesSmoothlyWhenStockIsLow()
    {
        double plenty = StrategicMdp.ExplosiveCostMultiplier(bombs: 40, explosiveAmmo: 100, remainingSeconds: 600);
        double moderate = StrategicMdp.ExplosiveCostMultiplier(bombs: 15, explosiveAmmo: 0, remainingSeconds: 600);
        double scarce = StrategicMdp.ExplosiveCostMultiplier(bombs: 3, explosiveAmmo: 0, remainingSeconds: 600);
        double empty = StrategicMdp.ExplosiveCostMultiplier(bombs: 0, explosiveAmmo: 0, remainingSeconds: 600);

        Assert.Equal(1.0, plenty, 6);
        Assert.True(moderate > plenty && scarce > moderate && empty >= scarce);
        Assert.InRange(empty, 1.79, 1.81);
    }

    [Fact]
    public void ForStaircaseUseAdaptsCostAndEntryThresholdToStaircaseAbundance()
    {
        var basePrices = new ShadowPrices(ValuePerSecond: 200, StaircaseShadowCost: 0, ExtraFloorBonus: 120, FloorEntryThreshold: 150);
        var noExitFloor = new FloorSnapshot
        {
            HasExistingExit = false,
            StaircasePlacements = [new StaircasePlacementNode(new GridPoint(0, 1), default)]
        };

        var scarceState = DefaultSkullState(timeOfDay: 1200, closingTime: 2530, depth: 50, staircases: 20);
        var abundantState = DefaultSkullState(timeOfDay: 1200, closingTime: 2530, depth: 50, staircases: 500);

        ShadowPrices scarceAdjusted = basePrices.ForStaircaseUse(scarceState, descendFirst: false, noExitFloor);
        ShadowPrices abundantAdjusted = basePrices.ForStaircaseUse(abundantState, descendFirst: false, noExitFloor);

        Assert.True(abundantAdjusted.StaircaseShadowCost < scarceAdjusted.StaircaseShadowCost,
            $"Expected abundant stair floor ({abundantAdjusted.StaircaseShadowCost:F1}) < scarce ({scarceAdjusted.StaircaseShadowCost:F1})");
        Assert.Equal(basePrices.FloorEntryThreshold, abundantAdjusted.FloorEntryThreshold, 6);
        Assert.True(scarceAdjusted.FloorEntryThreshold < abundantAdjusted.FloorEntryThreshold);
    }
}
