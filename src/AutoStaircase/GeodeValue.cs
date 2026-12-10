using System;
using System.Collections.Generic;

namespace AutoStaircase;

internal static class GeodeValue
{
    internal readonly record struct Drop(double Chance, double Value);

    internal static bool Supports(string id) => id is "(O)535" or "(O)536" or "(O)537" or "(O)749" or "(O)275" or "(O)791";

    internal static double Expected(string id, bool mixWithDefault, IEnumerable<Drop> drops,
        int deepestMineLevel, bool qiBeans, Func<string, double> price)
    {
        double remaining = mixWithDefault ? 0.5 : 1;
        double value = 0;
        foreach (Drop drop in drops)
        {
            double success = remaining * Math.Clamp(drop.Chance, 0, 1);
            value += success * drop.Value;
            remaining -= success;
        }

        double defaultChance = remaining + (mixWithDefault ? 0.5 : 0);
        if (defaultChance > 0)
            value += defaultChance * DefaultValue(id, deepestMineLevel, price);

        // The Qi's Crop order checks this branch before either geode table.
        return qiBeans ? 0.1 * 2 * price("(O)890") + 0.9 * value : value;
    }

    private static double DefaultValue(string id, int deepestMineLevel, Func<string, double> price)
    {
        // Utility.getTreasureFromGeode rolls 1/3/5, replaces it with 10 at 10%, then with 20 at 1%.
        const double resourceStack = 0.99 * (0.9 * 3 + 0.1 * 10) + 0.01 * 20;
        const double iridiumStack = 0.99 * (0.9 * 2 + 0.1 * 6) + 0.01 * 11;

        double caveMineral = id switch
        {
            "(O)535" => price("(O)86"),
            "(O)536" => price("(O)84"),
            "(O)537" => price("(O)82"),
            _ => (price("(O)82") + price("(O)84") + price("(O)86")) / 3
        };
        double common = 0.5 * resourceStack * price("(O)390") + 0.25 * (price("(O)330") + caveMineral);

        double copper = price("(O)378");
        double iron = price("(O)380");
        double gold = price("(O)384");
        double coal = price("(O)382");
        double resources = id switch
        {
            "(O)535" => resourceStack * (copper + (deepestMineLevel > 25 ? iron : copper) + coal) / 3,
            "(O)536" => resourceStack * (copper + iron + coal + (deepestMineLevel > 75 ? gold : iron)) / 4,
            _ => (resourceStack * (copper + iron + coal + gold) + iridiumStack * price("(O)386")) / 5
        };
        return (common + resources) / 2;
    }
}
