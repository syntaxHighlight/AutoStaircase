using StardewValley;
using StardewValley.Constants;
using StardewValley.Enchantments;
using StardewValley.Menus;
using StardewValley.Tools;

namespace AutoStaircase.QuickTest;

internal static class ExtremeKit
{
    internal const string WeaponId = "(W)58"; // Dragontooth Club
    private const int WeaponSpeedLevel = 12; // The isolated preset exceeds the vanilla roll limit of 3.
    private const int LightweightLevel = 5;
    private const int SkillLevel = 10;
    private const int MasteryCount = 5;
    private const int FullStamina = Farmer.startingStamina + 7 * 34; // All seven Stardrops.

    private static readonly int[] CavernProfessions =
    [
        Farmer.tiller, Farmer.artisan,
        Farmer.fisher, Farmer.pirate,
        Farmer.gatherer, Farmer.botanist,
        Farmer.miner, Farmer.blacksmith,
        Farmer.fighter, Farmer.brute
    ];

    private static readonly string[] MasteryRecipes =
    [
        "Statue Of Blessings", "Challenge Bait", "Mystic Tree Seed", "Treasure Totem",
        "Statue Of The Dwarf King", "Heavy Furnace", "Anvil", "Mini-Forge"
    ];

    internal static readonly (string Id, int Count, int? Quality)[] Supplies =
    [
        ("(BC)71", 3 * 999, null), // Staircase
        ("(O)288", 999, null),     // Mega Bomb
        ("(W)33", 1, null),        // Master Slingshot
        ("(O)441", 2 * 999, null), // Explosive Ammo
        ("(O)424", 200, null),     // Cheese
        ("(O)279", 50, null),      // Magic Rock Candy
        ("(O)903", 50, StardewValley.Object.highQuality) // Gold-quality Ginger Ale
    ];

    internal static bool HasWeaponStats(MeleeWeapon weapon) =>
        weapon.GetEnchantmentLevel<WeaponSpeedEnchantment>() == WeaponSpeedLevel
        && weapon.GetEnchantmentLevel<LightweightEnchantment>() == LightweightLevel;

    internal static void ApplyWeaponStats(MeleeWeapon weapon)
    {
        weapon.AddEnchantment(new WeaponSpeedEnchantment { Level = WeaponSpeedLevel });
        weapon.AddEnchantment(new LightweightEnchantment { Level = LightweightLevel });
    }

    internal static void UnlockAbilities(Farmer farmer)
    {
        farmer.farmingLevel.Value = Math.Max(farmer.farmingLevel.Value, SkillLevel);
        farmer.fishingLevel.Value = Math.Max(farmer.fishingLevel.Value, SkillLevel);
        farmer.foragingLevel.Value = Math.Max(farmer.foragingLevel.Value, SkillLevel);
        farmer.miningLevel.Value = Math.Max(farmer.miningLevel.Value, SkillLevel);
        farmer.combatLevel.Value = Math.Max(farmer.combatLevel.Value, SkillLevel);
        int requiredXp = Farmer.getBaseExperienceForLevel(SkillLevel);
        for (int skill = Farmer.farmingSkill; skill <= Farmer.combatSkill; skill++)
        {
            farmer.experiencePoints[skill] = Math.Max(farmer.experiencePoints[skill], requiredXp);
            string mastery = StatKeys.Mastery(skill);
            farmer.stats.Set(mastery, Math.Max(farmer.stats.Get(mastery), 1u));
        }
        farmer.newLevels.RemoveWhere(level => level.X is >= Farmer.farmingSkill and <= Farmer.combatSkill);
        if (farmer.professions.Remove(Farmer.defender))
            LevelUpMenu.removeImmediateProfessionPerk(Farmer.defender);
        farmer.professions.RemoveWhere(profession => profession is >= Farmer.rancher and <= Farmer.desperado
            && !CavernProfessions.Contains(profession));
        foreach (int profession in CavernProfessions)
            farmer.professions.Add(profession);

        uint masteryXp = (uint)MasteryTrackerMenu.getMasteryExpNeededForLevel(MasteryCount);
        farmer.stats.Set(StatKeys.MasteryExp, Math.Max(farmer.stats.Get(StatKeys.MasteryExp), masteryXp));
        farmer.stats.Set(StatKeys.MasteryLevelsSpent, Math.Max(farmer.stats.Get(StatKeys.MasteryLevelsSpent), MasteryCount));
        farmer.stats.Set(StatKeys.TrinketSlots, Math.Max(farmer.stats.Get(StatKeys.TrinketSlots), 1u));
        farmer.AddMissedMailAndRecipes();
        foreach (string recipe in MasteryRecipes)
            farmer.craftingRecipes.TryAdd(recipe, 0);

        ExtremePowers.Grant(farmer);
        farmer.mailReceived.Add("qiCave"); // The native floor-100 reward increases max health by 25.
        LevelUpMenu.RevalidateHealth(farmer);
        farmer.health = farmer.maxHealth;
        farmer.maxStamina.Value = Math.Max(farmer.maxStamina.Value, FullStamina);
        farmer.Stamina = farmer.MaxStamina;
    }

    internal static void ApplyBlessings(Farmer farmer)
    {
        farmer.team.sharedDailyLuck.Value = 0.1;

        // The statues each grant one all-day buff. Replace any previous choice from either statue.
        string[] previousBlessings = farmer.buffs.AppliedBuffs.Keys.Where(id =>
            id.StartsWith("dwarfStatue_", StringComparison.Ordinal)
            || id.StartsWith("statue_of_blessings_", StringComparison.Ordinal)).ToArray();
        foreach (string blessing in previousBlessings)
            farmer.buffs.Remove(blessing);
        farmer.applyBuff("dwarfStatue_0");
        farmer.applyBuff("statue_of_blessings_1");
        farmer.hasBeenBlessedByStatueToday = true;
    }
}
