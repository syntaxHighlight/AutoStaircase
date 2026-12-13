using Xunit;

namespace AutoStaircase.Tests;

public class SlotValueTests
{
    [Theory]
    [InlineData(4, 4, 0, 0, false)]
    [InlineData(4, 3, 1, 1, true)]
    [InlineData(4, 0, 4, 4, true)]
    [InlineData(4, 0, 2, 2, false)]
    [InlineData(4, 0, 5, 4, false)]
    [InlineData(4, 0, 4, 3, false)]
    public void RejectsUnexplainedInventoryChangesBetweenClicks(int quantity, int remaining,
        int gain, int received, bool confirmed)
    {
        Assert.Equal(confirmed, SlotValue.MatchesChunkPickup(quantity, remaining, gain, received));
    }

    [Fact]
    public void NoDiscardWhenProtectedOrEnoughSpaceAcrossStacks()
    {
        SlotValue bag = new(4);
        Assert.Null(bag.Choose(500, true, 0, 0, 0, 0, 0));
        bag.AddDiscard(4, 1, 10, 0);
        bag.AddSpace(1);
        Assert.NotNull(bag.Choose(500, false, 0, 0, 0, 0, 0));
        bag.AddSpace(3);
        Assert.Null(bag.Choose(500, true, 0, 0, 0, 0, 0));
    }

    [Theory]
    [InlineData(0, 0, 2, 90)]
    [InlineData(60, 40, 3, 40)]
    public void ChoosesLowestWholeStackLossAfterVanillaRefund(int qualityRefund, int standardRefund, int winner, double loss)
    {
        SlotValue bag = new(1);
        bag.AddDiscard(0, 100, 2, 0);
        bag.AddDiscard(2, 2, 45, standardRefund);
        bag.AddDiscard(3, 1, 100, qualityRefund);
        var result = bag.Choose(250, false, 0, 0, 0, 0, 0)!.Value;
        Assert.Equal(winner, result.Slot);
        Assert.Equal(loss, result.Cost);
    }

    [Theory]
    [InlineData(49, true)]
    [InlineData(50, false)]
    [InlineData(51, false)]
    public void OrdinaryItemRequiresStrictlyPositiveSurplus(double extraCost, bool accepted)
    {
        SlotValue bag = new(1);
        bag.AddDiscard(3, 10, 25, 50);
        Assert.Equal(accepted, bag.Choose(250, false, extraCost, 0, 0, 0, 0).HasValue);
        Assert.NotNull(bag.Choose(0, true, extraCost, 0, 0, 0, 0));
    }

    [Fact]
    public void FutureDemandChargesOnlyTheMarginalSlot()
    {
        SlotValue bag = new(1);
        bag.AddDiscard(3, 2, 100, 0);
        Assert.NotNull(bag.Choose(250, false, 10, 0, 10, 1, 100));
        Assert.NotNull(bag.Choose(250, false, 10, 120, 10, 0, 0));
        Assert.Null(bag.Choose(250, false, 10, 120, 10, 1, 100));
        bag.AddDiscard(4, 3, 100, 0);
        Assert.NotNull(bag.Choose(250, false, 10, 120, 10, 1, 100));
    }
}
