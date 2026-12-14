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

    [Fact]
    public void AdjustWalkingCostScalesInverselyWithMovementSpeed()
    {
        double normal = DecisionRules.AdjustWalkingCost(10, normalSpeed: 5, currentSpeed: 5);
        double faster = DecisionRules.AdjustWalkingCost(10, normalSpeed: 5, currentSpeed: 7);
        double slowed = DecisionRules.AdjustWalkingCost(10, normalSpeed: 5, currentSpeed: 2);

        Assert.Equal(10, normal, 6);
        Assert.True(faster < normal);
        Assert.True(slowed > normal);
    }
}
