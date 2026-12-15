using StardewValley;
using StardewValley.Enchantments;
using StardewValley.Objects;
using StardewValley.Objects.Trinkets;
using StardewValley.Tools;
using SObject = StardewValley.Object;

namespace AutoStaircase.QuickTest;

internal static class FullDayKit
{
    private const string DragontoothClubId = "(W)58";
    private const string IridiumBandId = "(O)527";
    private const string LuckyRingId = "(O)859";
    private const string MermaidBootsId = "(B)854";
    private const string FairyBoxId = "FairyBox";
    private const int FairyBoxSeed = 2284; // Level 5 Fairy Box

    internal static readonly (string Id, int Count, int Quality)[] Supplies =
    [
        ("(BC)71", 500, 0),                      // 500 Staircases
        ("(O)286", 200, 0),                      // 200 Cherry Bombs
        ("(O)287", 200, 0),                      // 200 Bombs
        ("(O)288", 200, 0),                      // 200 Mega Bombs
        ("(O)279", 4, 0),                        // 4 Magic Rock Candy (covers full day)
        ("(O)253", 8, SObject.highQuality),      // 8 Gold-quality Triple Shot Espresso (covers full day)
        ("(O)424", 40, SObject.highQuality)      // 40 Gold-quality Cheese
    ];

    internal static void Apply(Farmer farmer)
    {
        int capacity = Math.Max(farmer.MaxItems, Farmer.maxInventorySpace);
        farmer.increaseBackpackSize(capacity - farmer.MaxItems);
        for (int i = 0; i < farmer.Items.Count; i++)
            farmer.Items[i] = null;

        ExtremeKit.UnlockAbilities(farmer);

        // Unlock all Secret Notes and Journal Scraps so none interrupt the run.
        foreach (int noteId in DataLoader.SecretNotes(Game1.content).Keys)
        {
            if (!farmer.secretNotesSeen.Contains(noteId))
                farmer.secretNotesSeen.Add(noteId);
        }
        farmer.mailReceived.Add("artifactFound");
        if (Game1.stats.GeodesCracked < 10)
            Game1.stats.GeodesCracked = 10;

        // Iridium Trash Can (60% reclamation).
        farmer.trashCanLevel = Tool.iridium;

        // Two Iridium Band + Lucky Ring combinations.
        farmer.Equip(CreateCombinedBand(LuckyRingId), farmer.leftRing);
        farmer.Equip(CreateCombinedBand(LuckyRingId), farmer.rightRing);

        // Mermaid Boots + Level 5 Fairy Box.
        farmer.Equip(ItemRegistry.Create<Boots>(MermaidBootsId), farmer.boots);
        if (farmer.trinketItems.Count == 0)
            farmer.trinketItems.Add(null);
        farmer.trinketItems[0] = new Trinket(FairyBoxId, FairyBoxSeed);

        // Maxed Dragontooth Club (3x Ruby + Crusader + Speed 3 + Lightweight 3).
        MeleeWeapon club = ItemRegistry.Create<MeleeWeapon>(DragontoothClubId);
        for (int i = 0; i < 3; i++)
            club.AddEnchantment(new RubyEnchantment());
        club.AddEnchantment(new CrusaderEnchantment());
        club.AddEnchantment(new WeaponSpeedEnchantment { Level = 3 });
        club.AddEnchantment(new LightweightEnchantment { Level = 3 });
        farmer.addItemToInventory(club);

        // Swift Iridium Pickaxe.
        Pickaxe pickaxe = ItemRegistry.Create<Pickaxe>("(T)IridiumPickaxe");
        pickaxe.AddEnchantment(new SwiftToolEnchantment());
        farmer.addItemToInventory(pickaxe);

        // Master Slingshot pre-loaded with 600 Explosive Ammo.
        Slingshot slingshot = ItemRegistry.Create<Slingshot>("(W)33");
        SObject ammo = ItemRegistry.Create<SObject>("(O)441", 600);
        slingshot.attachments[0] = ammo;
        farmer.addItemToInventory(slingshot);

        foreach (var (id, count, quality) in Supplies)
        {
            Item stack = ItemRegistry.Create(id, count, quality);
            farmer.addItemToInventory(stack);
        }

        ExtremeKit.ApplyBlessings(farmer);
        farmer.CurrentToolIndex = farmer.Items.IndexOf(club);
        farmer.netItemStowed.Value = false;
        farmer.UpdateItemStow();
    }

    private static Ring CreateCombinedBand(string companionId) =>
        ItemRegistry.Create<Ring>(IridiumBandId).Combine(ItemRegistry.Create<Ring>(companionId));
}
