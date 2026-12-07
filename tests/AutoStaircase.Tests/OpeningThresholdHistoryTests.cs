using Xunit;

namespace AutoStaircase.Tests;

public sealed class OpeningThresholdHistoryTests
{
    [Fact]
    public void RaisesOnlyAfterTwelveObservations()
    {
        var history = CreateDefaultHistory();
        Observe(history, 1050, 11);
        Assert.Equal(750, history.Threshold(750));

        history.Observe(1050);
        Assert.Equal(900, history.Threshold(750));
    }

    [Fact]
    public void UsesSixtiethPercentileNearestRank()
    {
        var history = CreateDefaultHistory();
        Observe(history, 800, 7);
        Observe(history, 1300, 5);

        Assert.Equal(1150, history.Threshold(1000));
    }

    [Fact]
    public void SparseOpportunitiesCannotRaiseOrLowerTheBase()
    {
        var history = CreateDefaultHistory();
        Observe(history, 4000, 4);
        Observe(history, 0, 8);

        Assert.Equal(750, history.Threshold(750));
    }

    [Fact]
    public void ReturnsToBaseAsOldRichScoresLeaveTheWindow()
    {
        var history = CreateDefaultHistory();
        Observe(history, 1300, 32);
        Assert.Equal(1150, history.Threshold(1000));

        Observe(history, 0, 19);
        Assert.Equal(1150, history.Threshold(1000));

        history.Observe(0);
        Assert.Equal(1000, history.Threshold(1000));
    }

    [Fact]
    public void HighOutlierDoesNotPullThePercentileUp()
    {
        var history = CreateDefaultHistory();
        Observe(history, 900, 11);
        history.Observe(100000);

        Assert.Equal(825, history.Threshold(750));
    }

    [Theory]
    [InlineData(750, 1125)]
    [InlineData(0, 0)]
    public void RaiseCannotExceedHalfOfTheBaseThreshold(int baseThreshold, double expected)
    {
        var history = CreateDefaultHistory();
        Observe(history, 5000, 12);

        Assert.Equal(expected, history.Threshold(baseThreshold));
    }

    [Fact]
    public void ResetStartsASeparateWindow()
    {
        var history = CreateDefaultHistory();
        Observe(history, 5000, 32);
        Assert.Equal(1125, history.Threshold(750));

        history.Reset();
        Observe(history, 1000, 11);
        Assert.Equal(750, history.Threshold(750));

        history.Observe(1000);
        Assert.Equal(875, history.Threshold(750));
    }

    [Fact]
    public void CustomWarmupAndWindowDetermineWhichSamplesCount()
    {
        var history = new OpeningThresholdHistory(new OpeningThresholdOptions(4, 2, 100));
        history.Observe(1300);
        Assert.Equal(1000, history.Threshold(1000));

        history.Observe(1300);
        Assert.Equal(1150, history.Threshold(1000));

        Observe(history, 0, 2);
        Assert.Equal(1150, history.Threshold(1000));

        history.Observe(0);
        Assert.Equal(1000, history.Threshold(1000));
    }

    [Fact]
    public void WarmupLongerThanTheWindowEndsWhenTheWindowFills()
    {
        var history = new OpeningThresholdHistory(new OpeningThresholdOptions(3, 9, 50));
        Observe(history, 1500, 2);
        Assert.Equal(1000, history.Threshold(1000));

        history.Observe(1500);
        Assert.Equal(1250, history.Threshold(1000));
    }

    [Theory]
    [InlineData(0, 750)]
    [InlineData(25, 937.5)]
    [InlineData(100, 1500)]
    public void CustomCapLimitsTheIncrease(int maxIncreasePercent, double expected)
    {
        var history = new OpeningThresholdHistory(new OpeningThresholdOptions(1, 1, maxIncreasePercent));
        history.Observe(5000);

        Assert.Equal(expected, history.Threshold(750));
    }

    private static OpeningThresholdHistory CreateDefaultHistory() =>
        new(new OpeningThresholdOptions(
            OpeningThresholdOptions.DefaultWindowSize,
            OpeningThresholdOptions.DefaultMinimumSamples,
            OpeningThresholdOptions.DefaultMaxIncreasePercent));

    private static void Observe(OpeningThresholdHistory history, double score, int count)
    {
        for (int i = 0; i < count; i++)
            history.Observe(score);
    }
}
