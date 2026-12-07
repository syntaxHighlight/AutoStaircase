namespace AutoStaircase.QuickTest;

internal sealed class QuickTestConfig
{
    public bool StartExtreme { get; set; } = true;
    public bool ExtremeOreBlessing { get; set; }
    public double? DescentSpeed { get; set; } = 2;
    public double? MiningSpeed { get; set; } = 1;

    internal static bool IsValidSpeed(double speed) => speed is >= 0.25 and <= 32;
}
