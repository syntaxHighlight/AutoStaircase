using System.Collections.Generic;
using Xunit;

namespace AutoStaircase.Tests;

public sealed class DecisionRulesTests
{
    [Theory]
    [InlineData(false, false, false, 0, false)]
    [InlineData(true, false, false, 0, true)]
    [InlineData(false, true, false, 0, true)]
    [InlineData(true, true, false, 1, false)]
    [InlineData(true, true, true, 0, false)]
    public void MummyFinisherRequiresPurposeAndNoPreviousOrPendingBlast(
        bool required, bool priority, bool attempted, int pending, bool expected)
    {
        Assert.Equal(expected, DecisionRules.ShouldFinishMummy(required, priority, attempted, pending));
    }

    [Fact]
    public void LostShorelineAllowsRepeatedRescansAndResetsOnReacquisition()
    {
        var wait = new DecisionRules.LurkWait();
        for (int tick = 0; tick < 299; tick++)
            Assert.True(wait.Continue(hasApproach: false));
        Assert.True(wait.Waiting);
        Assert.True(wait.Continue(hasApproach: true));
        Assert.False(wait.Waiting);

        for (int tick = 0; tick < 299; tick++)
            Assert.True(wait.Continue(hasApproach: false));
        Assert.False(wait.Continue(hasApproach: false));
    }

    [Theory]
    [InlineData(false, 60)]
    [InlineData(true, 180)]
    public void StalledPickupApproachesOnceBeforeGivingUp(bool special, int limit)
    {
        Assert.Equal(DecisionRules.PickupAction.Wait, DecisionRules.StalledPickup(23, special, false));
        Assert.Equal(DecisionRules.PickupAction.Approach, DecisionRules.StalledPickup(24, special, false));
        Assert.Equal(DecisionRules.PickupAction.Wait, DecisionRules.StalledPickup(25, special, true));
        Assert.Equal(DecisionRules.PickupAction.Wait, DecisionRules.StalledPickup(limit - 1, special, true));
        Assert.Equal(DecisionRules.PickupAction.Skip, DecisionRules.StalledPickup(limit, special, true));
    }

    [Theory]
    [InlineData(false, 121, true)]
    [InlineData(true, 121, false)]
    [InlineData(true, 0, true)]
    [InlineData(true, 40, true)]
    [InlineData(true, 80, true)]
    [InlineData(true, null, true)]
    public void SkullCavernOrderRestrictsEatingOnlyInsideItsMineArea(bool active, int? area, bool allowed)
    {
        Assert.Equal(allowed, DecisionRules.FoodAllowedByOrder(active, area));
    }

    [Theory]
    [InlineData(36, 16, 20, true)]
    [InlineData(35, 16, 20, false)]
    [InlineData(16, 16, 0, false)]
    [InlineData(19, 0, 20, false)]
    public void DamageRequiresSurvivingWithTheConfiguredReserve(
        int health, int maximumDamage, int minimumRemainingHealth, bool expected)
    {
        Assert.Equal(expected, DecisionRules.CanAcceptDamage(health, maximumDamage, minimumRemainingHealth));
    }

    [Theory]
    [InlineData(0, 1, 1, 8, true)]
    [InlineData(1, 1, 1, 8, false)]
    [InlineData(1, 2, 1, 8, true)]
    [InlineData(2, 2, 2, 8, false)]
    [InlineData(3, 4, 3, 8, true)]
    [InlineData(4, 4, 4, 8, false)]
    [InlineData(5, 6, 8, 8, false)]
    [InlineData(5, 6, 7, 8, true)]
    public void BlastSchedulingRequiresRoomInBothBudgets(int pending, int pendingLimit,
        int usedOnFloor, int floorLimit, bool expected)
    {
        Assert.Equal(expected, DecisionRules.CanScheduleBlast(pending, pendingLimit, usedOnFloor, floorLimit));
    }

    [Theory]
    [InlineData(false, 25, 0.99f, 19, false, false)]
    [InlineData(false, 18, 1, 20, true, false)]
    [InlineData(false, 18, 1, 20, false, true)]
    [InlineData(true, 4, 1, 20, false, false)]
    [InlineData(true, 5, 0, 4, false, false)]
    [InlineData(true, 5, 0, 5, true, false)]
    [InlineData(true, 5, 0, 5, false, true)]
    public void ShotWaitsForNativeDrawAndReleaseConditions(
        bool legacy, int dragUpdates, float charge, int armDistance, bool canPlaySound, bool expected)
    {
        Assert.Equal(expected, VanillaActionTiming.CanReleaseShot(legacy, dragUpdates, charge, armDistance, canPlaySound));
    }

    [Fact]
    public void EveryDrawIncludesFreshChargeAndAReleaseUpdate()
    {
        Assert.Equal(19d / 60, VanillaActionTiming.DrawSeconds(false, 0.3f), 8);
        Assert.Equal(6d / 60, VanillaActionTiming.DrawSeconds(true, 0.3f), 8);
    }

    [Theory]
    [InlineData(30, 8, false, 8)]
    [InlineData(30, 8, true, 15)]
    [InlineData(96, 4, true, 4)]
    [InlineData(99, 3, false, 1)]
    [InlineData(100, 8, true, 15)]
    public void ShaftFallUsesTheNativeRollAndStopsAtTheFloor100Reward(int depth, int roll, bool longFall, int expected)
    {
        Assert.Equal(expected, DecisionRules.ShaftFallLevels(depth, roll, longFall));
    }

    [Fact]
    public void AShorterShaftCanMeetTheHealthReserveAtLessThanNinetyHealth()
    {
        int damage = 3 * DecisionRules.ShaftFallLevels(40, 8, longFall: false);
        Assert.True(DecisionRules.CanAcceptDamage(70, damage, 45));
    }

    [Theory]
    [InlineData(40, 6, 15)]
    [InlineData(90, 6, 10)]
    [InlineData(96, 4, 4)]
    [InlineData(99, 1, 1)]
    [InlineData(100, 6, 15)]
    public void WithoutPredictionTheRouteUsesTypicalDepthAndHealthAllowsForTheLongestFall(
        int depth, int estimated, int maximum)
    {
        Assert.Equal((estimated, maximum), DecisionRules.EstimateShaftFall(depth));
    }

    [Theory]
    [InlineData(6, 5, 7, 4)]
    [InlineData(4, 3, 7, 0)]
    [InlineData(4, 3, 8, 0)]
    public void ExtraDistanceCountsOnlyTilesAddedToTheExitRoute(
        int toPickup, int pickupToExit, int directToExit, int expected)
    {
        Assert.Equal(expected, DecisionRules.ExtraDistance(toPickup, pickupToExit, directToExit));
    }

    [Theory]
    [InlineData(0L, 0, 10, 0, false, true)]
    [InlineData(30L, 3, 10, 3, false, true)]
    [InlineData(29L, 3, 10, 3, false, false)]
    [InlineData(100L, 4, 10, 3, false, false)]
    [InlineData(40L, 4, 10, 3, true, true)]
    [InlineData(39L, 4, 10, 3, true, false)]
    [InlineData(4_294_967_294L, 2, int.MaxValue, 2, false, true)]
    [InlineData(2_147_483_647L, 2, int.MaxValue, 2, false, false)]
    public void DetourRequiresEnoughValueAndObeysTheItemCap(
        long value, int extraDistance, int valuePerTile, int ordinaryCap, bool priority, bool expected)
    {
        Assert.Equal(expected, DecisionRules.AllowsDetour(extraDistance, ordinaryCap, priority)
            && DecisionRules.PickupNet(value, extraDistance, valuePerTile, settleCost: 0) >= 0);
    }

    [Fact]
    public void AStopForLootPaysForBothDetourAndCollectionTime()
    {
        Assert.Equal(-2, DecisionRules.PickupNet(value: 38, extraDistance: 3, valuePerTile: 10, settleCost: 10));
        Assert.Equal(18, DecisionRules.PickupNet(value: 38, extraDistance: 1, valuePerTile: 10, settleCost: 10));
    }

    [Theory]
    [InlineData(60, 900, 2600, true, 120)]
    [InlineData(120, 900, 2600, true, 80)]
    [InlineData(60, 2500, 2600, true, 100)]
    [InlineData(60, 2430, 2500, true, 90)]
    [InlineData(60, 900, 2600, false, 80)]
    public void TheValueOfDescendingFallsWithDepthAndAvailableTime(
        int floor, int time, int closingTime, bool staircases, int expected)
    {
        Assert.Equal(expected, DecisionRules.MiningTimeRate(80, floor, time, closingTime, staircases));
    }

    [Fact]
    public void SpeedCanMakeTheSameWalkWorthwhileWithoutChangingItsTileCap()
    {
        double normal = DecisionRules.AdjustWalkingCost(10, normalSpeed: 5, currentSpeed: 5);
        double faster = DecisionRules.AdjustWalkingCost(10, normalSpeed: 5, currentSpeed: 7);
        double slowed = DecisionRules.AdjustWalkingCost(10, normalSpeed: 5, currentSpeed: 2);

        Assert.True(DecisionRules.PickupNet(22, 3, normal, settleCost: 0) < 0);
        Assert.True(DecisionRules.PickupNet(22, 3, faster, settleCost: 0) > 0);
        Assert.True(DecisionRules.PickupNet(22, 3, slowed, settleCost: 0) < 0);
        Assert.False(DecisionRules.AllowsDetour(3, 2, priority: false));
    }

    [Theory]
    [InlineData(20, 15)]
    [InlineData(50, 45)]
    public void BlastNetUsesTheSuppliedStoneValuation(double mineralValue, double expected)
    {
        var values = new Dictionary<string, double> { ["ore"] = mineralValue, ["stone"] = 10 };
        Assert.Equal(expected, DecisionRules.BlastNet(new[] { "ore", "stone" }, values, 15));
    }

    [Fact]
    public void TwoBlastsReachTheFloorThresholdOnlyWhenTheirValuableTargetsDoNotOverlap()
    {
        var values = new Dictionary<string, double> { ["a"] = 45, ["b"] = 20, ["c"] = 35, ["d"] = 30 };
        var firstBlast = new[] { "a", "b" };
        var overlap = new[] { "a", "c" };
        var separate = new[] { "c", "d" };
        var claimed = new HashSet<string>(firstBlast);
        const int cost = 15;
        const int floorThreshold = 90;

        double firstNet = DecisionRules.BlastNet(firstBlast, values, cost);
        double overlapNet = DecisionRules.BlastNet(overlap, values, cost, claimed);
        double separateNet = DecisionRules.BlastNet(separate, values, cost, claimed);

        Assert.Equal(70, firstNet + overlapNet);
        Assert.Equal(100, firstNet + separateNet);
        Assert.True(firstNet + overlapNet < floorThreshold);
        Assert.True(firstNet + separateNet >= floorThreshold);
    }

    [Fact]
    public void BlastWithNoUnclaimedTargetsStillCostsTheConsumable()
    {
        var values = new Dictionary<string, double> { ["ore"] = 70 };
        Assert.Equal(-20, DecisionRules.BlastNet(new[] { "ore" }, values, 20, new HashSet<string> { "ore" }));
    }

}
