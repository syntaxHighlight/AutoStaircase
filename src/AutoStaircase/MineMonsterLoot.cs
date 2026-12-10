using System.Globalization;
using StardewValley;
using StardewValley.Monsters;

namespace AutoStaircase;

internal static class MineMonsterLoot
{
    // MineShaft.getMonsterForThisLevel and its fog waves, including hard-mode variants.
    private static readonly string[] MinesMonsters =
    [
        "Bat", "Frost Bat", "Lava Bat", "Haunted Skull",
        "Green Slime", "Frost Jelly", "Sludge", "Big Slime", "Prismatic Slime",
        "Bug", "Grub", "Fly", "Duggy", "Stone Golem", "Rock Crab", "Lava Crab", "Stick Bug",
        "Dust Spirit", "Ghost", "Carbon Ghost", "Putrid Ghost", "Skeleton", "Metal Head",
        "Shadow Brute", "Shadow Shaman", "Shadow Sniper", "Squid Kid", "Blue Squid", "Spider"
    ];

    // Includes prehistoric and dark floors, dangerous Cavern, and Desert Festival invasions.
    private static readonly string[] CavernMonsters =
    [
        "Lava Bat", "Iridium Bat", "Haunted Skull", "Sludge", "Big Slime", "Bug", "Fly",
        "Iridium Crab", "Carbon Ghost", "Skeleton", "Squid Kid", "Mummy", "Serpent", "Royal Serpent", "Pepper Rex"
    ];

    // VolcanoDungeon.populateLevel and its flying waves plus Dwarvish Sentries from barrels.
    // Spikers have a data record but their takeDamage override always rejects attacks.
    private static readonly string[] VolcanoMonsters =
    [
        "Lava Lurk", "Hot Head", "Tiger Slime", "Magma Duggy", "False Magma Cap", "Magma Sprite",
        "Magma Sparker", "Dwarvish Sentry"
    ];

    // GameLocation.monsterDrop, Utility.trySpawnRareObject and Monster.InitializeForLocation.
    private static readonly string[] SharedExtraDrops =
    [
        "(O)890", "(O)Book_Void", "(O)MysteryBox", "(O)GoldenMysteryBox", "(O)GoldenAnimalCracker",
        "(O)SkillBook_0", "(O)SkillBook_1", "(O)SkillBook_2", "(O)SkillBook_3", "(O)SkillBook_4"
    ];

    // Haunted Skulls can spawn in the Quarry Mine or infest an ordinary/Cavern level.
    private static readonly string[] HauntedSkullDrops =
    [
        "(O)86", "(O)273", "(O)275", "(O)279", "(O)288", "(O)531", "(O)534", "(O)581", "(O)582",
        "(O)725", "(O)749", "(O)768", "(O)769", "(W)2", "(M)CursedMannequinFemale",
        "(M)CursedMannequinMale", "(P)10", "(P)12", "(S)1004", "(S)1014", "(S)1262", "(S)1263"
    ];

    private static readonly string[] MinesExtraDrops =
    [
        "(O)221", "(O)386", "(O)413", "(O)437", "(O)456", "(O)485", "(O)539", "(O)553", "(O)680",
        "(O)770", "(O)797", "(O)808", "(O)829", "(O)874", "(O)875", "(O)876", "(O)896", "(H)40", "(H)51", "(W)5"
    ];

    private static readonly string[] CavernExtraDrops =
    [
        "(O)107", "(O)386", "(O)439", "(O)485", "(O)580", "(O)581", "(O)582", "(O)583", "(O)584",
        "(O)808", "(O)858", "(O)896", "(W)5"
    ];

    // GreenSlime.getExtraDropItems for Tiger Slimes; Lava Lurk's Dragon Tooth comes from Data/Monsters.
    private static readonly string[] VolcanoExtraDrops =
    [
        "(O)829", "(O)831", "(O)833", "(O)835", "(O)857", "(H)91"
    ];

    internal static Dictionary<string, string> GetMonsterNames(IEnumerable<string> configured)
    {
        var data = DataLoader.Monsters(Game1.content);
        return MinesMonsters.Concat(CavernMonsters).Concat(VolcanoMonsters).Where(data.ContainsKey)
            .Concat(configured).Distinct(StringComparer.Ordinal).ToDictionary(id => id, id =>
            {
                // Data/Monsters in Stardew 1.6 stores the localized display name in field 14.
                if (data.TryGetValue(id, out string? row) && row.Split('/') is { Length: > 14 } fields && fields[14].Length > 0)
                    return fields[14];
                return id;
            }, StringComparer.Ordinal);
    }

    internal static IEnumerable<string> GetItemIds(LootCatalogScene scene)
    {
        (string[] names, string[] extras) = scene switch
        {
            LootCatalogScene.Mines => (MinesMonsters, MinesExtraDrops),
            LootCatalogScene.SkullCavern => (CavernMonsters, CavernExtraDrops),
            LootCatalogScene.Volcano => (VolcanoMonsters, VolcanoExtraDrops),
            _ => throw new ArgumentOutOfRangeException(nameof(scene))
        };

        var monsters = DataLoader.Monsters(Game1.content);
        foreach (string name in names)
        {
            if (!monsters.TryGetValue(name, out string? entry))
                continue;

            string[] fields = entry.Split('/');
            if (fields.Length <= Monster.index_drops)
                continue;

            string[] drops = ArgUtility.SplitBySpace(fields[Monster.index_drops]);
            for (int i = 0; i + 1 < drops.Length; i += 2)
            {
                if (!double.TryParse(drops[i + 1], NumberStyles.Float, CultureInfo.InvariantCulture, out double chance)
                    || !(chance > 0))
                    continue;
                string id = drops[i];
                // A negative ID is a resource debris code, not a negative object ID.
                if (id.StartsWith('-') && int.TryParse(id.AsSpan(1), NumberStyles.None, CultureInfo.InvariantCulture, out int resource))
                    id = "(O)" + (resource switch { 0 => 378, 2 => 380, 4 => 382, 6 => 384, 10 => 386, 12 => 388, 14 => 390, _ => resource });
                if (ItemRegistry.GetData(id) is { IsErrorItem: false } data)
                    yield return data.QualifiedItemId;
            }
        }

        foreach (string id in SharedExtraDrops.Concat(extras))
            yield return id;

        if (scene != LootCatalogScene.Volcano)
        {
            foreach (string id in HauntedSkullDrops)
                yield return id;
        }
    }
}
