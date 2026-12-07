namespace AutoStaircase.QuickTest;

internal sealed class QuickTestConfig
{
    public bool StartExtreme { get; set; }
    public bool ExtremeOreBlessing { get; set; }
    public double? DescentSpeed { get; set; }
    public double? MiningSpeed { get; set; }

    internal static bool IsValidSpeed(double speed) => speed is >= 0.25 and <= 32;
}
