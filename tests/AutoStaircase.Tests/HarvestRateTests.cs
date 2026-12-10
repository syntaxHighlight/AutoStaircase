using System;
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

    [Fact]
    public void RemainsStableWithoutFloatDriftOrNegativeValuesOverLongAlternatingRuns()
    {
        var rate = new HarvestRate();
        var window = new Queue<(double Value, double Seconds)>(32);

        for (int i = 0; i < 600; i++)
        {
            (double value, double seconds) = (i % 3) switch
            {
                0 => (1_000_000_000_000.0, 10.0),
                1 => (0.1, 0.3),
                _ => (0.0, 0.0)
            };

            rate.Observe(value, seconds);
            if (window.Count == 32)
                window.Dequeue();
            window.Enqueue((value, seconds));
            double totalValue = 0;
            double totalSeconds = 0;
            foreach (var sample in window)
            {
                totalValue += sample.Value;
                totalSeconds += sample.Seconds;
            }

            double scoreZeroPrior = rate.ScorePerSecond(0);
            double scoreWithPrior = rate.ScorePerSecond(25);
            double expectedZeroPrior = totalValue / (totalSeconds + 30);
            double expectedWithPrior = (totalValue + 25 * 30) / (totalSeconds + 30);
            Assert.True(scoreZeroPrior >= 0 && double.IsFinite(scoreZeroPrior));
            Assert.True(scoreWithPrior >= 0 && double.IsFinite(scoreWithPrior));
            Assert.True(Math.Abs(scoreZeroPrior - expectedZeroPrior) <= expectedZeroPrior * 1e-13 + 1e-12);
            Assert.True(Math.Abs(scoreWithPrior - expectedWithPrior) <= expectedWithPrior * 1e-13 + 1e-12);
        }

        for (int i = 0; i < 32; i++)
            rate.Observe(0, 0);

        Assert.Equal(0, rate.ScorePerSecond(0));
        Assert.Equal(25, rate.ScorePerSecond(25));

        for (int i = 0; i < 32; i++)
            rate.Observe(0, 1);

        Assert.Equal(0, rate.ScorePerSecond(0));
        Assert.Equal(30, rate.ScorePerSecond(62));
    }
}
