using StardewValley;
using StardewValley.Locations;

namespace AutoStaircase;

internal static class MineExpedition
{
    internal static bool IsOrdinaryMine(GameLocation location) =>
        location is MineShaft { mineLevel: > 0 and <= MineShaft.bottomOfMineLevel };

    internal static bool IsSkullCavern(GameLocation location) =>
        location is MineShaft { mineLevel: > MineShaft.bottomOfMineLevel } mine && mine.getMineArea() == 121;

    internal static bool IsVolcano(GameLocation location) => location is VolcanoDungeon or Caldera;

    internal static bool IsSupported(GameLocation location) => IsOrdinaryMine(location) || IsSkullCavern(location) || IsVolcano(location);

    internal static int Level(GameLocation location) => location switch
    {
        MineShaft mine => mine.mineLevel,
        VolcanoDungeon volcano => volcano.level.Value,
        Caldera => 10,
        _ => throw new ArgumentOutOfRangeException(nameof(location))
    };

    internal static bool ReachedTarget(GameLocation location, ModConfig config) => location switch
    {
        Caldera => true,
        VolcanoDungeon volcano => volcano.level.Value >= config.VolcanoTargetFloor,
        MineShaft mine => IsOrdinaryMine(mine) && mine.mineLevel >= config.MinesTargetFloor,
        _ => false
    };

    internal static bool CanDescend(MineShaft mine) => IsSupported(mine) && mine.shouldCreateLadderOnThisLevel();
}
