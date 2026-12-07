using Xunit;

namespace AutoStaircase.Tests;

public sealed class OrdinaryMineDropsTests
{
    [Theory]
    [InlineData(1, "378", 4)]
    [InlineData(20, "380", 0.4)]
    [InlineData(40, "380", 3)]
    [InlineData(60, "384", 0.4)]
    [InlineData(80, "384", 3)]
    [InlineData(119, "386", 0)]
    public void OrdinaryRockOreUsesMinesFloorMix(int floor, string id, double expected)
    {
        var drops = new OrdinaryMineDrops(floor, floor / 40 * 40, default);

        Assert.Equal(expected, drops.ValueOf("32", item => item == id ? 100 : 0), 8);
    }

    [Theory]
    [InlineData(20, 0, "535", 2.2)]
    [InlineData(20, 0, "749", 0)]
    [InlineData(21, 10, "749", 0.5)]
    [InlineData(45, 40, "536", 2.2)]
    [InlineData(85, 80, "537", 2.2)]
    public void OrdinaryRockGeodesUseMinesAreaAndOmniThreshold(int floor, int area, string id, double expected)
    {
        var drops = new OrdinaryMineDrops(floor, area, default);

        Assert.Equal(expected, drops.ValueOf("32", item => item == id ? 100 : 0), 8);
    }

    [Fact]
    public void DangerousMinesExplicitRadioactiveNodeUsesSharedNativeRoll()
    {
        var drops = new OrdinaryMineDrops(101, 80, default);

        Assert.Equal(150, drops.ValueOf("95", item => item == "909" ? 100 : 0));
    }

    [Fact]
    public void QuarryThemedOrdinaryFloorStillUsesItsOwnNativeIronRoll()
    {
        var drops = new OrdinaryMineDrops(33, 77377, default);

        Assert.Equal(4, drops.ValueOf("32", item => item == "380" ? 100 : 0), 8);
    }
}
