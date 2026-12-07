using System;
using Microsoft.Xna.Framework;
using StardewValley;
using StardewValley.Locations;

namespace AutoStaircase;

internal static class StoneExitPrediction
{
    // Call on the current floor and evaluate only stones that could be broken next.
    internal static Func<Point, bool>? OnNextBreak(MineShaft mine, Farmer farmer)
    {
        if (mine.ladderHasSpawned || mine.mustKillAllMonstersToAdvance() || !mine.shouldCreateLadderOnThisLevel())
            return null;

        int stonesAfterBreak = mine.stonesLeftOnThisLevel - 1;
        if (stonesAfterBreak == 0)
            return static _ => true;

        double chance = 0.02 + 1.0 / Math.Max(1, stonesAfterBreak) + farmer.LuckLevel / 100.0
            + Game1.player.DailyLuck / 5.0;
        if (mine.EnemyCount == 0)
            chance += 0.04;
        if (farmer.hasBuff("dwarfStatue_1"))
            chance *= 1.25;

        int mineLevel = mine.mineLevel;
        return tile =>
        {
            Random roll = Utility.CreateDaySaveRandom(tile.X * 1000, tile.Y, mineLevel);
            // The game discards the first value before testing for an exit.
            roll.NextDouble();
            return roll.NextDouble() < chance;
        };
    }
}
