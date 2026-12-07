using Xunit;

namespace AutoStaircase.Tests;

public sealed class VolcanoDropsTests
{
    [Theory]
    [InlineData("843")]
    [InlineData("844")]
    public void CinderShardNodesUseTheNativeRareOreQuantity(string stoneId)
    {
        var rolls = new MineStoneRolls { Luck = 20, Mining = 10, ExtraOre = 2 };
        var drops = new VolcanoDrops(rolls);

        Assert.Equal(375, drops.ValueOf(stoneId, id => id == "848" ? 100 : 0), 8);
    }

    [Theory]
    [InlineData("845")]
    [InlineData("846")]
    [InlineData("847")]
    public void VolcanicRocksHaveTheirOwnStoneCoalAndRareBatDrops(string stoneId)
    {
        var rolls = new MineStoneRolls { Luck = 10, Mining = 10, ExtraOre = 2, Prospector = true, CoalBlessing = true };
        var drops = new VolcanoDrops(rolls);

        Assert.Equal(66, drops.ValueOf(stoneId, id => id switch { "390" => 10, "382" => 100, "827" => 1000, _ => 0 }), 8);
    }

    [Theory]
    [InlineData("VolcanoCoalNode0")]
    [InlineData("VolcanoCoalNode1")]
    public void NamedCoalNodesUseTheSharedOreQuantity(string stoneId)
    {
        var rolls = new MineStoneRolls { Luck = 5, Mining = 10, ExtraOre = 1 };
        var drops = new VolcanoDrops(rolls);

        Assert.Equal(315, drops.ValueOf(stoneId, id => id == "382" ? 100 : 0), 8);
    }

    [Theory]
    [InlineData("819", 100)]
    [InlineData("32", 0)]
    public void OnlyExplicitGeodeNodesYieldGeodes(string stoneId, double expected) =>
        Assert.Equal(expected, new VolcanoDrops(default).ValueOf(stoneId, id => id == "749" ? 100 : 0));

    [Theory]
    [InlineData("843")]
    [InlineData("845")]
    public void QiBeansAreIndependentOfTheStoneType(string stoneId) =>
        Assert.Equal(2, new VolcanoDrops(default, QiBeans: true).ValueOf(stoneId, id => id == "890" ? 100 : 0), 8);
}
