namespace AutoStaircase;

internal static class TimeCost
{
    internal const int Minimum = -50;
    internal const int Maximum = 50;

    // Both clocks are in seconds. Only their difference needs reweighting.
    internal static double Seconds(double gameSeconds, double realSeconds, int preference)
    {
        double weight = preference switch
        {
            <= -25 => (preference + 50) * 0.004,
            <= 0 => 0.25 + preference * 0.006,
            <= 25 => 0.25 + preference * 0.014,
            _ => 0.6 + (preference - 25) * 0.016
        };
        return gameSeconds + (realSeconds - gameSeconds) * weight;
    }
}
