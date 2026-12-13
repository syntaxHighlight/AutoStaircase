using Xunit;
using static AutoStaircase.VanillaActionTiming;

namespace AutoStaircase.Tests;

public class VanillaActionTimingTests
{
    [Theory]
    [InlineData(false, 0, 1, 0, 44)]
    [InlineData(false, 0, 1, 13, 46)]
    [InlineData(false, 1, 1, 0, 82)]
    [InlineData(false, 2, 1, 0, 121)]
    [InlineData(false, 3, 1, 0, 160)]
    [InlineData(false, 4, 1, 0, 199)]
    [InlineData(false, 5, 1, 0, 238)]
    [InlineData(false, 0, 0.66, 0, 44)]
    [InlineData(false, 1, 0.66, 0, 69)]
    [InlineData(false, 2, 0.66, 0, 95)]
    [InlineData(false, 3, 0.66, 0, 121)]
    [InlineData(false, 4, 0.66, 0, 147)]
    [InlineData(true, 0, 1, 24, 43)]
    [InlineData(true, 0, 0.66, 0, 42)]
    public void WateringPricesSelectionAndOnlyScalesCharging(
        bool refill, int power, double speed, int slot, int expectedUpdates)
    {
        int selection = SelectionUpdates(slot, 0, false);
        Assert.Equal(expectedUpdates, 60 * WateringSeconds(refill, power, speed, selection), 6);
    }

    [Fact]
    public void ShaftCalibrationRequiresBothExitsAndKeepsTheClocksSeparate()
    {
        var ladder = new MenuTiming(0.25, 0.75);
        var shaft = new MenuTiming(0.5, 1.75);
        Assert.Equal(InitialShaftDelay, ShaftDelay(null, ladder, false));
        Assert.Equal(default(MenuTiming), ShaftDelay(shaft, null, true));
        Assert.Equal(default(MenuTiming), ShaftDelay(null, ladder, true));
        Assert.Equal(new MenuTiming(0.25, 1), ShaftDelay(shaft, ladder, true));
        Assert.Equal(new MenuTiming(0, 1), ShaftDelay(shaft with { Game = 0 }, ladder, false));
        Assert.Equal(default(MenuTiming), ShaftDelay(ladder, shaft, true));
    }

    [Fact]
    public void AllVanillaSlotsReachTheExpectedItemAfterThePricedNumberOfUpdates()
    {
        foreach (int capacity in new[] { 12, 24, 36 })
        for (int held = 0; held < 12; held++)
        for (int target = 0; target < capacity; target++)
        foreach (bool stowed in new[] { false, true })
        {
            int[] items = System.Linq.Enumerable.ToArray(System.Linq.Enumerable.Range(0, capacity));
            int column = held;
            bool hidden = stowed;
            int updates = SelectionUpdates(target, held, stowed);
            Assert.InRange(updates, 0, 2);
            for (int tick = 0; tick < updates; tick++)
            {
                int slot = System.Array.IndexOf(items, target);
                switch (Next(slot, column, hidden))
                {
                    case SelectionStep.Select:
                        Assert.InRange(slot, 0, 11);
                        column = slot;
                        break;
                    case SelectionStep.ShiftForward:
                        items = [..items[12..], ..items[..12]];
                        break;
                    case SelectionStep.ShiftBackward:
                        items = [..items[^12..], ..items[..^12]];
                        break;
                    default:
                        Assert.Fail("Selection finished earlier than priced.");
                        break;
                }
                hidden = false;
            }
            Assert.False(hidden);
            Assert.Equal(target, items[column]);
            Assert.Equal(SelectionStep.Ready, Next(System.Array.IndexOf(items, target), column, hidden));
        }
    }
}
