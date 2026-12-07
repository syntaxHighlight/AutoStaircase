using System.Collections.Generic;
using Xunit;

namespace AutoStaircase;

public sealed class HarvestRateTests
{
    [Fact]
    public void UsesHarvestValuePerPaidSecondRatherThanPerFloorOrPerWallSecond()
    {
        var rate = new HarvestRate();
        Assert.Equal(100, rate.ScorePerSecond(100));

        rate.Observe(300, 0); // Ore drawn in while the game clock is paused.
        rate.Observe(0, 30);  // A skipped floor still costs time.
        Assert.Equal(55, rate.ScorePerSecond(100));
    }

    [Fact]
    public void ForgetsFloorsOutsideTheWindowAndClearsOnRestart()
    {
        var rate = new HarvestRate();
        rate.Observe(2000, 30);
        for (int floor = 0; floor < 32; floor++)
            rate.Observe(2, 1);

        Assert.Equal(64d / 62, rate.ScorePerSecond(0));
        rate.Reset();
        Assert.Equal(100, rate.ScorePerSecond(100));
    }

    [Fact]
    public void ValuesSeveralTargetsWithoutSubtractingAnotherTargetSpentOnTheFloor()
    {
        var previous = new Dictionary<string, int> { ["(O)382"] = 5, ["(O)386"] = 10 };
        var current = new Dictionary<string, int> { ["(O)382"] = 8, ["(O)386"] = 9, ["(O)74"] = 1 };
        var prices = new Dictionary<string, double> { ["(O)382"] = 150, ["(O)386"] = 282, ["(O)74"] = 2000 };
        Assert.Equal(2450, HarvestRate.CollectedValue(previous, current, prices));
    }
}
