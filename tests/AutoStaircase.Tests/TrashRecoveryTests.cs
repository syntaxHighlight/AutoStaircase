using Xunit;

namespace AutoStaircase.Tests;

public class TrashRecoveryTests
{
    [Fact]
    public void MultiplayerRequiresExplicitOptIn()
    {
        Assert.True(TrashRecovery.Enabled(false, false));
        Assert.False(TrashRecovery.Enabled(true, false));
        Assert.True(TrashRecovery.Enabled(true, true));
        Assert.True(TrashRecovery.Enabled(false, true));
    }

    [Theory]
    [InlineData(0, 0, 0, 0, false)]
    [InlineData(15, 5, 5, 5, false)]
    [InlineData(15, 6, 5, 5, false)]
    [InlineData(15, 4, 5, 5, true)]
    public void PricesOnlyOneRefund(int refund, double detour, double menu, double opportunity, bool recover)
    {
        Assert.Equal(recover, TrashRecovery.Profitable(refund, detour, menu, opportunity));
    }
}
