using System;

namespace AutoStaircase;

// VolcanoDungeon.breakStone adds a bat roll before the shared GameLocation.breakStone node drops.
internal readonly record struct VolcanoDrops(MineStoneRolls Rolls, bool QiBeans = false)
{
    internal const string CinderShardId = "(O)848";
    internal const string DragonToothId = "(O)852";

    internal static bool IsCinderShardNode(string stoneId) => stoneId is "843" or "844";

    internal double ValueOf(string stoneId, Func<string, double> price)
    {
        double value = Rolls.NodeValue(stoneId, price).GetValueOrDefault();
        if (stoneId is "845" or "846" or "847")
            value += 0.005 * price("827");

        // Golden walnuts are capped expedition progress, outside ordinary inventory yield.
        return QiBeans ? value + 0.02 * price("890") : value;
    }
}
