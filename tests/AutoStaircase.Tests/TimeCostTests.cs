using Xunit;

namespace AutoStaircase.Tests;

public sealed class TimeCostTests
{
    [Theory]
    [InlineData(-50, 0)]
    [InlineData(-25, 2)]
    [InlineData(0, 5)]
    [InlineData(25, 12)]
    [InlineData(50, 20)]
    public void OnlyPausedTimeIsDiscounted(int preference, double pausedCost)
    {
        Assert.Equal(20, 200 * TimeCost.Seconds(0.1, 0.1, preference), 8);
        Assert.Equal(pausedCost, 200 * TimeCost.Seconds(0, 0.1, preference), 8);
        Assert.Equal(20 + pausedCost, 200 * TimeCost.Seconds(0.1, 0.2, preference), 8);
    }

    [Fact]
    public void IncreasingPreferenceNeverMakesARealWaitCheaper()
    {
        for (int i = -50; i < 50; i++)
            Assert.True(TimeCost.Seconds(0, 1, i) < TimeCost.Seconds(0, 1, i + 1));
    }
}
