using System.Globalization;
using StardewValley;

namespace AutoStaircase;

internal enum LootCatalogScene { Mines, SkullCavern, Volcano }

internal static class MineNaturalLoot
{
    // Stardew Valley 1.6.15: common node drops and the Qi Bean roll in GameLocation.OnStoneDestroyed.
    private static readonly string[] SharedNodeItems =
    [
        "(O)60", "(O)62", "(O)64", "(O)66", "(O)68", "(O)70", "(O)72", "(O)74",
        "(O)378", "(O)380", "(O)382", "(O)384", "(O)386", "(O)390", "(O)749", "(O)890"
    ];

    // MineShaft.checkForBuriedItem, getRandomItemForThisLevel, and shared hard-mode barrel/monster drops.
    private static readonly string[] MinesAndCavernItems =
    [
        "(O)78", "(O)79", "(O)80", "(O)82", "(O)84", "(O)86", "(O)92", "(O)96", "(O)110", "(O)112",
        "(O)126", "(O)127", "(O)286", "(O)287", "(O)330", "(O)388", "(O)420", "(O)422",
        "(O)527", "(O)585", "(O)709", "(O)770", "(O)858", "(O)909", "(O)910", "(O)913", "(O)915",
        "(O)918", "(O)919", "(O)920", "(BC)71", "(W)61"
    ];

    // Including dangerous floor forage, normal special-item drops and fixed/remixed chest rewards.
    private static readonly string[] MinesItems =
    [
        "(O)97", "(O)99", "(O)121", "(O)122", "(O)152", "(O)259", "(O)336", "(O)338",
        "(O)370", "(O)371", "(O)372", "(O)392", "(O)393", "(O)394", "(O)397", "(O)404",
        "(O)516", "(O)517", "(O)518", "(O)519", "(O)535", "(O)536", "(O)537",
        "(O)771", "(O)797", "(O)828", "(O)831", "(O)881", "(O)887", "(O)MixedFlowerSeeds",
        "(B)504", "(B)505", "(B)506", "(B)507", "(B)508", "(B)509", "(B)510", "(B)511",
        "(B)512", "(B)513", "(B)514",
        "(W)1", "(W)3", "(W)5", "(W)6", "(W)7", "(W)8", "(W)10", "(W)11", "(W)12", "(W)15",
        "(W)16", "(W)17", "(W)18", "(W)19", "(W)20", "(W)21", "(W)22", "(W)24", "(W)26",
        "(W)27", "(W)28", "(W)31", "(W)32", "(W)33", "(W)43", "(W)44", "(W)46", "(W)48",
        "(W)50", "(W)52", "(W)60"
    ];

    // MineShaft.getSpecialItemForThisMineLevel for normal Cavern floors, plus prehistoric floors
    // and the Desert Festival. Dangerous Mines also draw from the chest pool below.
    private static readonly string[] CavernItems =
    [
        "(O)107", "(O)259", "(O)787", "(O)856", "(O)859", "(O)887", "(O)CalicoEgg",
        "(B)511", "(B)513", "(B)878", "(W)18", "(W)28", "(W)45", "(W)50", "(W)52"
    ];

    private static readonly string[] CavernChestItems =
    [
        "(O)226", "(O)265", "(O)275", "(O)288", "(O)337", "(O)349", "(O)437", "(O)439",
        "(O)621", "(O)645", "(O)681", "(O)688", "(O)732", "(O)773", "(O)802", "(O)848",
        "(BC)21", "(BC)25", "(BC)165", "(BC)272", "(H)37", "(H)38", "(H)65", "(H)83"
    ];

    // VolcanoDungeon.generateLevel/ApplySetPieces (851/852), breakStone (827), PopulateChest
    // and BreakableContainer.releaseContents for Volcano barrels. Rings use object IDs.
    private static readonly string[] VolcanoItems =
    [
        "(O)78", "(O)289", "(O)688", "(O)709", "(O)791", "(O)827", "(O)831", "(O)833", "(O)842",
        "(O)848", "(O)851", "(O)852", "(O)856", "(O)860", "(O)861", "(O)862", "(O)863", "(O)886",
        "(B)854", "(B)855", "(H)76", "(W)54", "(W)55", "(W)56", "(W)57", "(W)58", "(W)59"
    ];

    internal static IEnumerable<string> GetItemIds(LootCatalogScene scene)
    {
        IEnumerable<string> sceneItems = scene switch
        {
            LootCatalogScene.Mines => MinesItems,
            LootCatalogScene.SkullCavern => CavernItems,
            LootCatalogScene.Volcano => VolcanoItems,
            _ => throw new ArgumentOutOfRangeException(nameof(scene))
        };

        foreach (string id in SharedNodeItems.Concat(sceneItems))
            yield return id;

        if (scene != LootCatalogScene.Volcano)
        {
            foreach (string id in MinesAndCavernItems.Concat(CavernChestItems))
                yield return id;

            // Dangerous barrels roll food. The chest pool can roll crop and fruit tree seeds.
            foreach (int id in Enumerable.Range(218, 27).Concat(Enumerable.Range(472, 27)).Concat(Enumerable.Range(628, 6)))
                yield return "(O)" + id.ToString(CultureInfo.InvariantCulture);
        }

        // Generic monster drops below and some barrels/chests can roll registry-provided trinkets.
        foreach (var (id, trinket) in DataLoader.Trinkets(Game1.content))
        {
            if (trinket.DropsNaturally)
                yield return "(TR)" + id;
        }
    }
}
