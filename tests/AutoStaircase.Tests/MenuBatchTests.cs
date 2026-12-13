using System.Collections.Generic;
using Xunit;

namespace AutoStaircase.Tests;

public sealed class MenuBatchTests
{
    [Fact]
    public void ACombinedBatchPreservesOrderAndReleasesRepeatedButtons()
    {
        var batch = new MenuBatch();
        List<string> clicks = [];
        foreach (string click in new[] { "take ring", "equip", "return", "take ammo", "load", "take stack", "trash" })
        {
            batch.Add(() =>
            {
                clicks.Add(click);
                return MenuStep.Confirmed;
            }, right: click == "load");
        }

        int updates = 0;
        while (batch.HasWork && updates < 20)
        {
            updates++;
            batch.Advance();
        }
        Assert.Equal(new[] { "take ring", "equip", "return", "take ammo", "load", "take stack", "trash" }, clicks);
        Assert.Equal(11, updates);
        Assert.Equal((updates + 2) / 60d, MenuBatch.Cost(clicks.Count, false, true, 50, rightClicks: 1), 8);
    }

    [Fact]
    public void ChangedTargetCancelsTheRestWithoutRepeatingPickup()
    {
        var batch = new MenuBatch();
        int taken = 0;
        batch.Add(() => { taken++; return MenuStep.Confirmed; });
        batch.Add(() => MenuStep.Abort);
        batch.Add(() => throw new System.InvalidOperationException());
        Assert.Equal(MenuStep.Confirmed, batch.Advance());
        Assert.Equal(MenuStep.Wait, batch.Advance());
        Assert.Equal(MenuStep.Abort, batch.Advance());
        Assert.False(batch.HasWork);
        Assert.Equal(1, taken);
    }

    [Fact]
    public void WaitingForPickupCanBeInterruptedWithoutResumingStaleClicks()
    {
        var batch = new MenuBatch();
        batch.Add(() => MenuStep.Wait);
        batch.Add(() => throw new System.InvalidOperationException());
        Assert.Equal(MenuStep.Wait, batch.Advance());
        Assert.True(batch.HasWork);
        batch.Clear();
        batch.Add(() => MenuStep.Confirmed);
        Assert.Equal(MenuStep.Confirmed, batch.Advance());
        Assert.False(batch.HasWork);
    }

    [Fact]
    public void SharedOpeningAndClosingAreChargedOnce()
    {
        double discard = MenuBatch.Cost(2, false, true, 0);
        double swap = MenuBatch.Cost(3, true, true, 0);
        Assert.Equal(MenuBatch.Cost(5, false, true, 0), discard + swap, 8);
        Assert.Equal(1d / 60, MenuBatch.Cost(5, false, true, -50), 8);
        Assert.Equal(11d / 60, MenuBatch.Cost(5, false, false, -50), 8);
        Assert.Equal(4d / 60, MenuBatch.Cost(2, false, false, 50, rightClicks: 1), 8);
    }

    [Fact]
    public void MeasuredIntervalsOnlyAccumulateGameTimeWhenTheClockRuns()
    {
        MenuTiming sample = default;
        sample = sample.Observe(0.016, 0.025, false).Observe(0.016, 0.021, true);
        Assert.Equal(0.008, sample.PerUpdate(2).Game, 8);
        Assert.Equal(0.023, sample.PerUpdate(2).Real, 8);
    }
}
