using Xunit;

namespace AutoStaircase.Tests;

public sealed class NightProtectionTests
{
    [Theory]
    [InlineData("23:40", 2340)]
    [InlineData("00:00", 2400)]
    [InlineData("01:00", 2500)]
    [InlineData("01:50", 2550)]
    public void TimeUsesTheStardewDayAcrossMidnight(string text, int expected)
    {
        Assert.True(NightProtection.TryParse(text, out int? time));
        Assert.Equal(expected, time);
        Assert.Equal(text, NightProtection.Format(time));
    }

    [Theory]
    [InlineData("600", 600)]
    [InlineData("2300", 2300)]
    [InlineData("0100", 2500)]
    [InlineData("2500", 2500)]
    public void CompactInputAcceptsStardewClockValues(string text, int expected)
    {
        Assert.True(NightProtection.TryParse(text, out int? time));
        Assert.Equal(expected, time);
    }

    [Theory]
    [InlineData("02:00")]
    [InlineData("23:55")]
    [InlineData("2360")]
    [InlineData("2600")]
    public void OnlyNativeClockTicksBeforeTheEndOfTheDayAreValid(string text)
    {
        Assert.False(NightProtection.TryParse(text, out _));
    }

    [Fact]
    public void BlankDisablesProtection()
    {
        Assert.True(NightProtection.TryParse("", out int? time));
        Assert.Null(time);
        Assert.False(NightProtection.IsDue(2550, time));
    }

    [Theory]
    [InlineData(2520, false)]
    [InlineData(2530, true)]
    [InlineData(2540, true)]
    public void DefaultProtectionStartsAtOneThirtyAndCatchesClockJumps(int timeOfDay, bool expected)
    {
        Assert.Equal(expected, NightProtection.IsDue(timeOfDay, NightProtection.DefaultTime));
    }
}
