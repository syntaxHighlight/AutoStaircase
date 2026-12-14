namespace AutoStaircase;

internal static class VanillaActionTiming
{
    private const int RowSize = 12;

    // 1.6.15, from BeginUsingTool through settlement, inclusive. A measured
    // duration for this tool and recovery setting replaces the initial estimate.
    internal static double InitialPickaxeSeconds(bool swift, bool cancelRecovery) =>
        (swift ? (cancelRecovery ? 10 : 21) : (cancelRecovery ? 14 : 32)) / 60d;

    // Each draw starts at zero. The release consumes one more input update.
    internal const int LegacyDrawUpdates = 5;
    internal static double DrawSeconds(bool legacy, float requiredCharge) =>
        ((legacy ? LegacyDrawUpdates : System.Math.Ceiling(requiredCharge * 60f)) + 1) / 60d;

    internal static bool CanReleaseShot(bool legacy, int dragUpdates, float charge, int armDistance, bool canPlaySound) =>
        !canPlaySound && armDistance > 4 && (legacy ? dragUpdates >= LegacyDrawUpdates : charge >= 1);

    // Mine reward chest, 1.6.15: 233 updates until control returns. The opening
    // and handoff consume 29 running updates in solo play. Do not assume a host pause.
    internal static MenuTiming InitialChestReceipt(bool multiplayer) =>
        new((multiplayer ? 233 : 29) / 60d, 233 / 60d);

    // 1.6.15, interaction to floor change: 91 updates for a shaft vs 38 for
    // a ladder. Only elapsed time was measured in the initial solo sample.
    internal static MenuTiming InitialShaftDelay => new(0, (91 - 38) / 60d);

    internal static MenuTiming ShaftDelay(MenuTiming? shaft, MenuTiming? ladder, bool multiplayer)
    {
        if (shaft is not { } fall || ladder is not { } climb)
            return multiplayer ? default : InitialShaftDelay;
        return new(System.Math.Max(0, fall.Game - climb.Game), System.Math.Max(0, fall.Real - climb.Real));
    }

    // WateringProbe, 1.6.15: the map changes about 30 updates before movement
    // unlocks. Swift shortens the charge, not the base cast or the refill.
    internal static double WateringSeconds(bool refill, int power, double speed, int selectionUpdates)
    {
        // Each charge level takes 39 updates (26 with Swift). The first hold
        // overlaps one update of the basic cast.
        double charge = power > 0 ? power * System.Math.Round(39 * speed) - 1 : 0;
        return (selectionUpdates + (refill ? 42 : 44 + charge)) / 60d;
    }

    internal enum SelectionStep { Ready, ShiftForward, ShiftBackward, Select }

    // Vanilla has at most three rows. Tab brings row two up, Shift+Tab brings
    // the last row up. A shift leaves the selected column in place.
    internal static SelectionStep Next(int slot, int heldColumn, bool stowed) =>
        slot >= 2 * RowSize ? SelectionStep.ShiftBackward :
        slot >= RowSize ? SelectionStep.ShiftForward :
        slot != heldColumn || stowed ? SelectionStep.Select : SelectionStep.Ready;

    internal static int SelectionUpdates(int slot, int heldColumn, bool stowed) =>
        Next(slot, heldColumn, stowed) switch
        {
            SelectionStep.Ready => 0,
            SelectionStep.Select => 1,
            _ => slot % RowSize == heldColumn ? 1 : 2
        };
}
