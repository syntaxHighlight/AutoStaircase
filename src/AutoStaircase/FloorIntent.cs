using System.Collections.Generic;

namespace AutoStaircase;

internal abstract record FloorIntent
{
    internal abstract bool IsMiningActivity { get; }
}

internal sealed record TakeExitIntent(ExitNode Exit) : FloorIntent
{
    internal override bool IsMiningActivity => false;
}

internal sealed record PlaceStaircaseIntent(GridPoint Tile, GridPoint Stand) : FloorIntent
{
    internal override bool IsMiningActivity => false;
}

internal sealed record PlaceBombIntent(BlastActionNode Blast) : FloorIntent
{
    internal override bool IsMiningActivity => true;
}

internal sealed record ShootExplosiveIntent(BlastActionNode Shot) : FloorIntent
{
    internal override bool IsMiningActivity => true;
}

internal sealed record SwingPickaxeIntent(PickaxeActionNode Node) : FloorIntent
{
    internal override bool IsMiningActivity => true;
}

internal sealed record SweepLootIntent(
    GridPoint TargetTile,
    int[] LootIds,
    bool MoveThroughToExit,
    GridPoint? ExitTile) : FloorIntent
{
    internal override bool IsMiningActivity => true;
}

internal sealed record OpenChestIntent(ChestNode Chest) : FloorIntent
{
    internal override bool IsMiningActivity => true;
}

internal sealed record VolcanoActionIntent(VolcanoNode Action) : FloorIntent
{
    internal override bool IsMiningActivity => Action.Kind == VolcanoActionKind.Forage;
}

internal sealed record FightTargetIntent(CombatTargetNode Target) : FloorIntent
{
    internal override bool IsMiningActivity => true;
}

internal sealed record PrepositionForBlastIntent(GridPoint EdgeTile, double RemainingSeconds) : FloorIntent
{
    internal override bool IsMiningActivity => true;
}

internal sealed record WaitForActiveBlastsIntent(double RemainingSeconds) : FloorIntent
{
    internal override bool IsMiningActivity => true;
}

internal sealed record HandoffIntent(string ReasonKey) : FloorIntent
{
    internal override bool IsMiningActivity => false;
}

internal sealed record TimelinePlan(
    FloorIntent PrimaryIntent,
    IReadOnlyList<int> PlannedNodeIds,
    double ExpectedScore,
    double BaselineExitScore,
    bool IsMiningActivity);
