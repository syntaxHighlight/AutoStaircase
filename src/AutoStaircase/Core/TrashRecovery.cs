namespace AutoStaircase;

internal static class TrashRecovery
{
    internal static bool Enabled(bool multiplayer, bool allowMultiplayer) =>
        !multiplayer || allowMultiplayer;

    internal static bool Profitable(int refund, double detourCost, double menuCost, double opportunityCost) =>
        refund > 0 && refund > detourCost + menuCost + opportunityCost;
}
