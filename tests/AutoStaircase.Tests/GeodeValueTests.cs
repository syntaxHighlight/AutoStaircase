using System;
using Xunit;

namespace AutoStaircase.Tests;

public sealed class GeodeValueTests
{
    [Fact]
    public void OmniShardOnlyOccupiesItsChanceWithinTheConfiguredHalf()
    {
        GeodeValue.Drop[] drops = { new(0.008, 2000), new(1, 100) };

        Assert.Equal(57.6, GeodeValue.Expected("(O)749", true, drops, 100, false, _ => 0), 8);
    }

    [Fact]
    public void UnsuccessfulConfiguredDropsFallThroughToTheNativeResourceBranch()
    {
        GeodeValue.Drop[] drops = { new(0.5, 10) };

        Assert.Equal(3.25, GeodeValue.Expected("(O)536", true, drops, 100, false, id => id == "(O)84" ? 8 : 0), 8);
    }

    [Theory]
    [InlineData(25, 0)]
    [InlineData(26, 19.315)]
    public void OrdinaryGeodesOnlyYieldFallbackIronAfterReachingLevel25(int deepestLevel, double expected)
    {
        Assert.Equal(expected, GeodeValue.Expected("(O)535", false, Array.Empty<GeodeValue.Drop>(), deepestLevel,
            false, id => id == "(O)380" ? 30 : 0), 8);
    }

    [Fact]
    public void MagmaGeodesRoundTheIridiumStackBeforeAveraging()
    {
        Assert.Equal(24.86, GeodeValue.Expected("(O)537", false, Array.Empty<GeodeValue.Drop>(), 100,
            false, id => id == "(O)386" ? 100 : 0), 8);
    }

    [Fact]
    public void QiBeanRollOccursBeforeTheConfiguredAndFallbackBranches()
    {
        GeodeValue.Drop[] drops = { new(1, 100) };

        Assert.Equal(120, GeodeValue.Expected("(O)535", false, drops, 100, true, id => id == "(O)890" ? 150 : 0), 8);
    }
}
