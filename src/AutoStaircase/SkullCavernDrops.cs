using System;

namespace AutoStaircase;

// Expected market value of vanilla 1.6.15 Skull Cavern stone drops. The probabilities used
// here are from GameLocation.OnStoneDestroyed, GameLocation.breakStone and MineShaft.checkStoneForItems.
internal readonly record struct SkullCavernDrops(
    int Floor,
    int Luck = 0,
    double DailyLuck = 0,
    int Mining = 0,
    int ExtraOre = 0,
    bool Geologist = false,
    bool MiningMastery = false,
    bool Prospector = false,
    bool Excavator = false,
    bool CoalBlessing = false,
    bool GeodeBlessing = false,
    int? FestivalRating = null,
    bool QiBeans = false)
{
    internal double ValueOf(string stoneId, Func<string, double> price)
    {
        var rolls = new MineStoneRolls(Luck, DailyLuck, Mining, ExtraOre, Geologist, MiningMastery,
            Prospector, Excavator, CoalBlessing, GeodeBlessing);
        double stoneValue = rolls.NodeValue(stoneId, price) ?? (stoneId is "CalicoEggStone_0" or "CalicoEggStone_1" or "CalicoEggStone_2"
            ? (rolls.OreQuantity - ExtraOre) * price("CalicoEgg")
            : OrdinaryRockValue(stoneId, price, rolls));

        if (FestivalRating is not null)
            stoneValue += Math.Min(0.5, 0.01 + (Floor - 1) * 0.0005) * 2 * price("CalicoEgg");
        if (QiBeans)
            stoneValue += 0.02 * price("890");
        return stoneValue;
    }

    private double OrdinaryRockValue(string stoneId, Func<string, double> price, MineStoneRolls rolls)
    {
        double iridiumChance = MineStoneRolls.Chance(0.01 + Floor / 2000d);
        double mixedOreValue = 0.75 * price("384") + 0.1875 * price("380") + 0.0625 * price("378");
        double oreValue = iridiumChance * price("386") + (1 - iridiumChance) * mixedOreValue;
        if (FestivalRating is int rating)
        {
            double eggChance = MineStoneRolls.Chance(0.13 + rating * 0.005);
            oreValue = eggChance * price("CalicoEgg") + (1 - eggChance) * oreValue;
        }

        return rolls.OrdinaryRockValue(stoneId, price, oreValue, "749", omniGeode: true);
    }
}

// Native ordinary mine levels use copper, iron and gold mixtures and the area's geode.
// The model values stone drops, with unpriced incidental effects excluded.
internal readonly record struct OrdinaryMineDrops(int Floor, int Area, MineStoneRolls Rolls, bool QiBeans = false)
{
    internal double ValueOf(string stoneId, Func<string, double> price)
    {
        double value = Rolls.NodeValue(stoneId, price) ?? Rolls.OrdinaryRockValue(stoneId, price,
            OreValue(price), Area switch { 40 => "536", 80 => "537", _ => "535" }, omniGeode: Floor > 20);
        return QiBeans ? value + 0.02 * price("890") : value;
    }

    private double OreValue(Func<string, double> price)
    {
        if (Area == 77377)
            return price("380");

        if (Floor < 40)
            return Floor >= 20 ? 0.9 * price("378") + 0.1 * price("380") : price("378");

        if (Floor < 80)
        {
            double ironMix = 0.75 * price("380") + 0.25 * price("378");
            return Floor >= 60 ? 0.9 * ironMix + 0.1 * price("384") : ironMix;
        }

        return 0.75 * price("384") + 0.1875 * price("380") + 0.0625 * price("378");
    }
}

// GameLocation.breakStone is shared across both expeditions. MineShaft.checkStoneForItems
// runs the ordinary-rock rolls only when it did not handle an explicit node.
internal readonly record struct MineStoneRolls(int Luck, double DailyLuck, int Mining, int ExtraOre,
    bool Geologist, bool MiningMastery, bool Prospector, bool Excavator, bool CoalBlessing, bool GeodeBlessing)
{
    internal double OreQuantity => 2 + ExtraOre + Chance(Luck / 100d) + Chance(Mining / 100d);

    internal double? NodeValue(string stoneId, Func<string, double> price)
    {
        double oreQuantity = OreQuantity;
        double rareOreQuantity = 1.5 + ExtraOre + Chance(Luck / 100d) + Chance(Mining / 200d);
        double gemQuantity = (MiningMastery ? 2 : 1) * (Geologist ? 1.5 : 1);

        return stoneId switch
        {
            "2" => gemQuantity * price("72"),
            "4" => gemQuantity * price("64"),
            "6" => gemQuantity * price("70"),
            "8" => gemQuantity * price("66"),
            "10" => gemQuantity * price("68"),
            "12" => gemQuantity * price("60"),
            "14" => gemQuantity * price("62"),
            "44" => gemQuantity * (price("72") + price("64") + price("70") + price("66")
                + price("68") + price("60") + price("62")) / 7,
            "46" => 2 * price("386") + 2.5 * price("384") + 0.25 * price("74"),
            "75" => price("535"),
            "76" => price("536"),
            "77" => price("537"),
            "95" => rareOreQuantity * price("909"),
            "25" => 3 * price("719"),
            "290" or "850" => oreQuantity * price("380"),
            "751" or "849" => oreQuantity * price("378"),
            "764" or "VolcanoGoldNode" => oreQuantity * price("384"),
            "765" => oreQuantity * price("386") + 0.035 * price("74"),
            "816" or "817" => (oreQuantity - 0.5) * price("881") + FossilValue(price),
            "818" => (oreQuantity - 0.5) * price("330"),
            "819" => price("749"),
            "843" or "844" => rareOreQuantity * price("848"),
            "845" or "846" or "847" or "668" or "670" => (oreQuantity - 0.5) * price("390")
                + 0.08 * (1 + ExtraOre) * price("382"),
            "BasicCoalNode0" or "BasicCoalNode1" or "VolcanoCoalNode0" or "VolcanoCoalNode1" => oreQuantity * price("382"),
            _ => null
        };
    }

    internal double OrdinaryRockValue(string stoneId, Func<string, double> price, double oreValue,
        string geodeId, bool omniGeode)
    {
        double luckMultiplier = 1 + DailyLuck / 2 + Mining * 0.005 + Luck * 0.001;
        double geodeMultiplier = luckMultiplier * (Excavator ? 2 : 1) * (GeodeBlessing ? 1.25 : 1);
        double geodeCopies = Geologist ? 1.5 : 1;
        double geodes = Chance(0.022 * geodeMultiplier) * geodeCopies * price(geodeId);
        if (omniGeode)
            geodes += Chance(0.005 * geodeMultiplier) * geodeCopies * price("749");

        double oreChance = Chance(0.05 * luckMultiplier * (stoneId is "40" or "42" ? 1.2 : 0.8));
        double coalChance = (Prospector ? 0.5 : 0.25) + (CoalBlessing ? 0.1 : 0);

        return geodes + oreChance * (oreValue + coalChance * price("382"))
            + (1 - oreChance) * 0.5 * price("390");
    }

    private static double FossilValue(Func<string, double> price)
    {
        double artifactValue = 0;
        for (int id = 579; id <= 589; id++)
            artifactValue += price(id.ToString());
        return 0.1 * price("823") + 0.9 * 0.015 * price("824") + 0.9 * 0.985 * 0.1 * artifactValue / 11;
    }

    internal static double Chance(double value) => Math.Clamp(value, 0, 1);
}
