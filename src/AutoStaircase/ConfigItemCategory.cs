using StardewValley;
using StardewValley.GameData.Objects;
using StardewValley.ItemTypeDefinitions;
using StardewObject = StardewValley.Object;

namespace AutoStaircase;

internal enum ConfigItemCategory { All, Minerals, Materials, Food, Crops, Supplies, Equipment, Artifacts, Other }

internal static class ConfigItemCategories
{
    internal static ConfigItemCategory Get(ParsedItemData data)
    {
        if (data.ItemType.Identifier is ItemRegistry.type_boots or ItemRegistry.type_hat or ItemRegistry.type_pants
            or ItemRegistry.type_shirt or ItemRegistry.type_tool or ItemRegistry.type_trinket or ItemRegistry.type_weapon)
            return ConfigItemCategory.Equipment;

        if (data.QualifiedItemId is "(BC)71" or "(O)688" or "(O)689" or "(O)690" or "(O)261" or "(O)886"
            || Mining.BlastItemIds.Contains(data.QualifiedItemId))
            return ConfigItemCategory.Supplies;

        if (data.RawData is not ObjectData item)
            return ConfigItemCategory.Other;

        if (item.GeodeDropsDefaultItems || item.GeodeDrops is { Count: > 0 }
            || data.ItemId.Contains("MysteryBox", StringComparison.Ordinal))
            return ConfigItemCategory.Minerals;

        if (item.Type == "Arch")
            return ConfigItemCategory.Artifacts;

        return item.Category switch
        {
            StardewObject.GemCategory or StardewObject.mineralsCategory or StardewObject.metalResources => ConfigItemCategory.Minerals,
            StardewObject.buildingResources or StardewObject.monsterLootCategory or StardewObject.CraftingCategory => ConfigItemCategory.Materials,
            StardewObject.CookingCategory or StardewObject.EggCategory or StardewObject.MilkCategory => ConfigItemCategory.Food,
            StardewObject.SeedsCategory or StardewObject.VegetableCategory or StardewObject.FruitsCategory
                or StardewObject.GreensCategory or StardewObject.flowersCategory => ConfigItemCategory.Crops,
            StardewObject.fertilizerCategory or StardewObject.baitCategory or StardewObject.tackleCategory => ConfigItemCategory.Supplies,
            StardewObject.ringCategory or StardewObject.equipmentCategory => ConfigItemCategory.Equipment,
            StardewObject.booksCategory or StardewObject.skillBooksCategory => ConfigItemCategory.Artifacts,
            _ => item.Edibility >= 0 ? ConfigItemCategory.Food : ConfigItemCategory.Other
        };
    }
}
