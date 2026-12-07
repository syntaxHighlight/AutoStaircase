using Xunit;

namespace AutoStaircase.Tests;

public sealed class SkullCavernDropsTests
{
    private static readonly SkullCavernDrops Base = new(Floor: 100);

    [Theory]
    [InlineData("32", 0)]
    [InlineData("2", 100)]
    [InlineData("44", 100d / 7)]
    public void ExplosivesCanDropDiamondFromGemNodesButNotOrdinaryRocks(string stoneId, double expected)
    {
        Assert.Equal(expected, Base.ValueOf(stoneId, id => id == "72" ? 100 : 0), 8);
    }

    [Theory]
    [InlineData("32", false, false, 1)]
    [InlineData("40", false, false, 1.5)]
    [InlineData("32", true, true, 2.4)]
    [InlineData("845", true, true, 8)]
    public void OrdinaryRockCoalRollDependsOnTheOreRollAndMinerPerks(
        string stoneId, bool prospector, bool blessing, double expected)
    {
        var drops = Base with { Prospector = prospector, CoalBlessing = blessing };

        Assert.Equal(expected, drops.ValueOf(stoneId, id => id == "382" ? 100 : 0), 8);
    }

    [Fact]
    public void BothOmniGeodeRollsUseLuckExcavatorAndTheStatueAndCanYieldDuplicates()
    {
        var drops = Base with { DailyLuck = 0.1, Luck = 10, Mining = 8, Excavator = true, Geologist = true, GeodeBlessing = true };

        Assert.Equal(11.1375, drops.ValueOf("32", id => id == "749" ? 100 : 0), 8);
    }

    [Theory]
    [InlineData(1, 0.042)]
    [InlineData(100, 0.24)]
    [InlineData(1000, 2.04)]
    public void IridiumChanceOnAnOrdinaryRockDependsOnCavernFloor(int floor, double expected)
    {
        Assert.Equal(expected, (Base with { Floor = floor }).ValueOf("32", id => id == "386" ? 100 : 0), 8);
    }

    [Fact]
    public void MysticStoneAveragesTwoIridiumAndTwoAndAHalfGoldWithAQuarterShardChance()
    {
        Assert.Equal(475, Base.ValueOf("46", id => id switch { "384" => 10, "386" => 100, "74" => 1000, _ => 0 }));
    }

    [Fact]
    public void FestivalSharesAnOreRollAndHasAnIndependentEggDrop()
    {
        Assert.Equal(15.9, (Base with { FestivalRating = 240 }).ValueOf("32", id => id == "CalicoEgg" ? 100 : 0), 8);
    }
}
