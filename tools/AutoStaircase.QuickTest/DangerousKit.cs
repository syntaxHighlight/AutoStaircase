using StardewValley;
using StardewValley.Constants;
using StardewValley.Enchantments;
using StardewValley.Menus;
using StardewValley.Objects;
using StardewValley.Objects.Trinkets;
using StardewValley.Tools;

namespace AutoStaircase.QuickTest;

internal sealed class DangerousKit
{
    private const string InfinityBladeId = "(W)62";
    private const string IridiumBandId = "(O)527";
    private const string LuckyRingId = "(O)859";
    private const string MagnetRingId = "(O)519";
    private const string FairyBoxId = "FairyBox";
    private const int RubyForgeLevels = 3;
    // This seed yields level 5 with both of Stardew Valley 1.6.15's random modes.
    private const int FairyBoxSeed = 2284;

    private readonly Farmer farmer;
    private readonly bool extreme;
    private readonly Ring? leftRing;
    private readonly Ring? rightRing;
    private readonly Boots? boots;
    private readonly Trinket? fairyBox;

    internal DangerousKit(Farmer farmer, bool extreme)
    {
        this.farmer = farmer;
        this.extreme = extreme;
        var items = new List<Item>();

        string weaponId = extreme ? ExtremeKit.WeaponId : InfinityBladeId;
        MeleeWeapon? existingWeapon = farmer.Items.OfType<MeleeWeapon>().FirstOrDefault(weapon =>
            weapon.QualifiedItemId == weaponId
            && weapon.GetEnchantmentLevel<RubyEnchantment>() == RubyForgeLevels
            && weapon.hasEnchantmentOfType<CrusaderEnchantment>()
            && (!extreme || ExtremeKit.HasWeaponStats(weapon)));
        Weapon = existingWeapon ?? CreateWeapon(weaponId, extreme);
        if (existingWeapon is null)
            items.Add(Weapon);

        leftRing = PrepareRing(farmer.leftRing.Value, items);
        rightRing = PrepareRing(farmer.rightRing.Value, items);
        if (extreme)
        {
            int equippedMagnets = (IsCombinedBand(farmer.leftRing.Value, MagnetRingId) ? 1 : 0)
                + (IsCombinedBand(farmer.rightRing.Value, MagnetRingId) ? 1 : 0);
            int backpackMagnets = farmer.Items.OfType<Ring>().Count(ring => IsCombinedBand(ring, MagnetRingId));
            for (int i = equippedMagnets + backpackMagnets; i < 2; i++)
                items.Add(CreateCombinedBand(MagnetRingId));
        }

        if (extreme && farmer.boots.Value?.QualifiedItemId != "(B)854")
        {
            boots = ItemRegistry.Create<Boots>("(B)854");
            if (farmer.boots.Value is { } equippedBoots)
                items.Add(equippedBoots);
        }

        Trinket? equippedTrinket = farmer.trinketItems.Count == 0 ? null : farmer.trinketItems[0];
        if (equippedTrinket?.ItemId != FairyBoxId
            || equippedTrinket.descriptionSubstitutionTemplates.FirstOrDefault() != "5")
        {
            fairyBox = new Trinket(FairyBoxId, FairyBoxSeed);
            if (equippedTrinket is not null)
                items.Add(equippedTrinket);
        }

        ItemsForBackpack = items;
    }

    internal MeleeWeapon Weapon { get; }

    internal IReadOnlyList<Item> ItemsForBackpack { get; }

    internal void Equip()
    {
        if (!extreme)
            SetCombatProgression();

        if (leftRing is not null)
            farmer.Equip(leftRing, farmer.leftRing);
        if (rightRing is not null)
            farmer.Equip(rightRing, farmer.rightRing);
        if (boots is not null)
            farmer.Equip(boots, farmer.boots);

        if (fairyBox is not null)
        {
            if (farmer.trinketItems.Count == 0)
                farmer.trinketItems.Add(null);
            farmer.trinketItems[0] = fairyBox;
        }
    }

    private void SetCombatProgression()
    {
        const int combatLevel = 10;
        const int combat = Farmer.combatSkill;
        farmer.combatLevel.Value = combatLevel;
        farmer.experiencePoints[combat] = Math.Max(
            farmer.experiencePoints[combat], Farmer.getBaseExperienceForLevel(combatLevel));
        for (int i = farmer.newLevels.Count - 1; i >= 0; i--)
        {
            if (farmer.newLevels[i].X == combat)
                farmer.newLevels.RemoveAt(i);
        }

        if (farmer.professions.Remove(Farmer.defender))
            LevelUpMenu.removeImmediateProfessionPerk(Farmer.defender);
        farmer.professions.Remove(Farmer.scout);
        farmer.professions.Remove(Farmer.acrobat);
        farmer.professions.Remove(Farmer.desperado);
        if (!farmer.professions.Contains(Farmer.fighter))
            farmer.professions.Add(Farmer.fighter);
        if (!farmer.professions.Contains(Farmer.brute))
            farmer.professions.Add(Farmer.brute);
        LevelUpMenu.RevalidateHealth(farmer);
        farmer.health = farmer.maxHealth;

        string mastery = StatKeys.Mastery(combat);
        if (farmer.stats.Get(mastery) == 0)
        {
            uint spent = farmer.stats.Increment(StatKeys.MasteryLevelsSpent);
            uint requiredExp = (uint)MasteryTrackerMenu.getMasteryExpNeededForLevel((int)spent);
            farmer.stats.Set(StatKeys.MasteryExp, Math.Max(farmer.stats.Get(StatKeys.MasteryExp), requiredExp));
            farmer.stats.Set(mastery, 1);
        }

        farmer.stats.Set(StatKeys.TrinketSlots, Math.Max(farmer.stats.Get(StatKeys.TrinketSlots), 1u));
        farmer.craftingRecipes.TryAdd("Anvil", 0);
        farmer.craftingRecipes.TryAdd("Mini-Forge", 0);
    }

    private static MeleeWeapon CreateWeapon(string weaponId, bool extreme)
    {
        MeleeWeapon weapon = ItemRegistry.Create<MeleeWeapon>(weaponId);
        for (int i = 0; i < RubyForgeLevels; i++)
            weapon.AddEnchantment(new RubyEnchantment());
        weapon.AddEnchantment(new CrusaderEnchantment());
        if (extreme)
            ExtremeKit.ApplyWeaponStats(weapon);
        return weapon;
    }

    private static Ring? PrepareRing(Ring? equippedRing, List<Item> items)
    {
        if (IsCombinedBand(equippedRing, LuckyRingId))
            return null;

        if (equippedRing is not null)
            items.Add(equippedRing);
        return CreateCombinedBand(LuckyRingId);
    }

    private static bool IsCombinedBand(Ring? ring, string companionId) =>
        ring is CombinedRing combined && combined.combinedRings.Count == 2
        && combined.combinedRings.Any(part => part.QualifiedItemId == IridiumBandId)
        && combined.combinedRings.Any(part => part.QualifiedItemId == companionId);

    private static Ring CreateCombinedBand(string companionId) =>
        ItemRegistry.Create<Ring>(IridiumBandId).Combine(ItemRegistry.Create<Ring>(companionId));
}
