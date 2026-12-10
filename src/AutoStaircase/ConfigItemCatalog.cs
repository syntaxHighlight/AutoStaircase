using System.Globalization;
using StardewModdingAPI;
using StardewValley;
using StardewValley.GameData.Objects;
using StardewValley.GameData.Weapons;
using StardewValley.ItemTypeDefinitions;
using StardewObject = StardewValley.Object;

namespace AutoStaircase;

internal enum ConfigItemKind { Loot, Healing, BuffFood, BuffDrink, Weapon, DebuffRemedy, Monster }

internal sealed record ConfigCatalogItem(string Id, string Name, ConfigItemCategory Category, ParsedItemData? Data = null,
    bool CanTarget = false, bool CanDiscard = false);

internal sealed class ConfigItemCatalog
{
    private readonly Dictionary<ConfigItemKind, ConfigCatalogItem[]> kindCatalogs = new();
    private readonly Dictionary<LootCatalogScene, (ConfigCatalogItem[] Entries, HashSet<string> Ids)> sceneCatalogs = new();
    private readonly Dictionary<(ConfigItemKind Kind, string Id), ParsedItemData?> resolvedItems = new();
    private (Dictionary<string, string> Names, ConfigCatalogItem[] Entries)? monsterCatalog;
    private (LocalizedContentManager.LanguageCode Code, string Locale)? cachedLanguage;

    internal ConfigItemCatalog(IModHelper helper)
    {
        helper.Events.Content.AssetsInvalidated += (_, e) =>
        {
            foreach (IAssetName name in e.NamesWithoutLocale)
            {
                if (name.StartsWith("Data/") || name.StartsWith("Strings/"))
                {
                    Invalidate();
                    return;
                }
            }
        };
    }

    internal void Invalidate()
    {
        kindCatalogs.Clear();
        sceneCatalogs.Clear();
        resolvedItems.Clear();
        monsterCatalog = null;
        cachedLanguage = null;
    }

    internal ConfigCatalogItem[] GetKindCatalog(ConfigItemKind kind)
    {
        EnsureLanguageCurrent();
        if (!kindCatalogs.TryGetValue(kind, out ConfigCatalogItem[]? entries))
        {
            CultureInfo culture = CurrentCulture();
            entries = SortCatalog(
                CandidateIds(kind)
                    .Select(id => ItemRegistry.GetData(id))
                    .OfType<ParsedItemData>()
                    .Where(data => !data.IsErrorItem && IsEligible(kind, data))
                    .Select(data => new ConfigCatalogItem(data.QualifiedItemId, data.DisplayName, ConfigItemCategories.Get(data), data)),
                culture);
            kindCatalogs.Add(kind, entries);
        }
        return entries;
    }

    internal ConfigCatalogItem[] GetPolicyCatalog(LootCatalogScene scene, IEnumerable<string> configuredIds)
    {
        EnsureLanguageCurrent();
        if (!sceneCatalogs.TryGetValue(scene, out var baseCatalog))
        {
            CultureInfo culture = CurrentCulture();
            ConfigCatalogItem[] baseEntries = SortCatalog(
                MineNaturalLoot.GetItemIds(scene)
                    .Concat(MineMonsterLoot.GetItemIds(scene))
                    .Distinct(StringComparer.Ordinal)
                    .Select(id => ItemRegistry.GetData(id))
                    .OfType<ParsedItemData>()
                    .Where(data => !data.IsErrorItem)
                    .Select(CreatePolicyEntry),
                culture);
            var baseIds = new HashSet<string>(baseEntries.Length, StringComparer.Ordinal);
            foreach (ConfigCatalogItem entry in baseEntries)
                baseIds.Add(entry.Id);
            baseCatalog = (baseEntries, baseIds);
            sceneCatalogs.Add(scene, baseCatalog);
        }

        List<ConfigCatalogItem>? extras = null;
        HashSet<string>? seenExtras = null;
        foreach (string id in configuredIds)
        {
            if (baseCatalog.Ids.Contains(id))
                continue;
            seenExtras ??= new HashSet<string>(StringComparer.Ordinal);
            if (!seenExtras.Add(id))
                continue;
            if (ItemRegistry.GetData(id) is { IsErrorItem: false } data
                && !baseCatalog.Ids.Contains(data.QualifiedItemId)
                && (data.QualifiedItemId == id || seenExtras.Add(data.QualifiedItemId)))
            {
                extras ??= [];
                extras.Add(CreatePolicyEntry(data));
            }
        }

        if (extras is null)
            return baseCatalog.Entries;

        return SortCatalog(baseCatalog.Entries.Concat(extras), CurrentCulture());
    }

    internal (Dictionary<string, string> Names, ConfigCatalogItem[] Entries) GetMonsterCatalog(IEnumerable<string> configured)
    {
        EnsureLanguageCurrent();
        CultureInfo culture = CurrentCulture();
        if (monsterCatalog is not { } baseMonsters)
        {
            Dictionary<string, string> baseNames = MineMonsterLoot.GetMonsterNames([]);
            ConfigCatalogItem[] baseEntries = SortCatalog(
                baseNames.Select(entry => new ConfigCatalogItem(entry.Key, entry.Value, ConfigItemCategory.All)),
                culture);
            monsterCatalog = baseMonsters = (baseNames, baseEntries);
        }

        bool hasExtra = false;
        foreach (string id in configured)
        {
            if (!baseMonsters.Names.ContainsKey(id))
            {
                hasExtra = true;
                break;
            }
        }

        if (!hasExtra)
            return baseMonsters;

        Dictionary<string, string> names = MineMonsterLoot.GetMonsterNames(configured);
        ConfigCatalogItem[] entries = SortCatalog(
            names.Select(entry => new ConfigCatalogItem(entry.Key, entry.Value, ConfigItemCategory.All)),
            culture);
        return (names, entries);
    }

    internal ParsedItemData? Resolve(ConfigItemKind kind, string? id)
    {
        if (string.IsNullOrWhiteSpace(id))
            return null;

        EnsureLanguageCurrent();
        string trimmed = id.Trim();
        var key = (kind, trimmed);
        if (!resolvedItems.TryGetValue(key, out ParsedItemData? data))
            resolvedItems.Add(key, data = ResolveUncached(kind, trimmed));
        return data;
    }

    internal static ParsedItemData? ResolveUncached(ConfigItemKind kind, string? id)
    {
        if (string.IsNullOrWhiteSpace(id))
            return null;

        id = id.Trim();
        if (!ItemRegistry.IsQualifiedItemId(id) && kind != ConfigItemKind.Loot)
            id = TypePrefix(kind) + id;
        ParsedItemData? data = ItemRegistry.GetData(id);
        return data is { IsErrorItem: false } ? data : null;
    }

    internal static bool CanTrackHarvest(string id) =>
        id is not ("(O)73" or "(O)102" or "(O)434" or "(O)858" or "(O)930" or "(O)GoldCoin");

    internal static string TypePrefix(ConfigItemKind kind) =>
        kind == ConfigItemKind.Weapon ? ItemRegistry.type_weapon : ItemRegistry.type_object;

    internal static CultureInfo CurrentCulture() =>
        LocalizedContentManager.CurrentLanguageCode == LocalizedContentManager.LanguageCode.mod
            ? Game1.content.CurrentCulture
            : CultureInfo.GetCultureInfo(LocalizedContentManager.CurrentLanguageString);

    private void EnsureLanguageCurrent()
    {
        var current = (LocalizedContentManager.CurrentLanguageCode, LocalizedContentManager.CurrentLanguageString);
        if (cachedLanguage != current)
        {
            Invalidate();
            cachedLanguage = current;
        }
    }

    private static ConfigCatalogItem CreatePolicyEntry(ParsedItemData data) =>
        new(data.QualifiedItemId, data.DisplayName, ConfigItemCategories.Get(data), data,
            CanTrackHarvest(data.QualifiedItemId), IsCleanupCandidate(data));

    private static ConfigCatalogItem[] SortCatalog(IEnumerable<ConfigCatalogItem> entries, CultureInfo culture) =>
        entries
            .OrderBy(entry => entry.Category)
            .ThenBy(entry => entry.Name, StringComparer.Create(culture, ignoreCase: true))
            .ThenBy(entry => entry.Id, StringComparer.Ordinal)
            .ToArray();

    private static IEnumerable<string> CandidateIds(ConfigItemKind kind) =>
        ItemRegistry.ItemTypes.Where(type => kind == ConfigItemKind.Loot || type.Identifier == TypePrefix(kind))
            .SelectMany(type => type.GetAllIds().Select(id => type.Identifier + id));

    private static bool IsEligible(ConfigItemKind kind, ParsedItemData data)
    {
        if (kind == ConfigItemKind.Loot)
            return true;
        if (kind == ConfigItemKind.Weapon)
            return data.ItemId is "32" or "33" or "34" || data.RawData is WeaponData { MaxDamage: > 0 };
        if (data.RawData is not ObjectData { Edibility: >= 0 } obj)
            return false;

        if (kind == ConfigItemKind.Healing)
            return IsHealingItem(data, obj);
        if (kind == ConfigItemKind.DebuffRemedy)
            return ItemContextTagManager.GetBaseContextTags(data.QualifiedItemId).Contains(Survival.NauseaRemedyTag);

        bool drink = kind == ConfigItemKind.BuffDrink;
        return obj.IsDrink == drink && obj.Buffs is { Count: > 0 }
            && StardewObject.TryCreateBuffsFromData(obj, data.InternalName, data.DisplayName)
                .Any(buff => buff.id == (drink ? "drink" : "food") && buff.millisecondsDuration is > 0 or Buff.ENDLESS);
    }

    private static bool IsHealingItem(ParsedItemData data, ObjectData obj)
    {
        if (obj.Edibility <= 0 && data.QualifiedItemId != "(O)773")
            return false;
        if (obj.Category is StardewObject.litterCategory
            or StardewObject.SeedsCategory or StardewObject.fertilizerCategory
            or StardewObject.baitCategory or StardewObject.tackleCategory
            or StardewObject.ringCategory or StardewObject.equipmentCategory
            or StardewObject.booksCategory or StardewObject.skillBooksCategory)
            return false;

        return ItemRegistry.Create(data.QualifiedItemId).healthRecoveredOnConsumption() > 0;
    }

    private static bool IsCleanupCandidate(ParsedItemData data)
    {
        if (!data.QualifiedItemId.StartsWith(ItemRegistry.type_object, StringComparison.Ordinal)
            || data.RawData is not ObjectData { CanBeTrashed: true, Type: not ("Quest" or "Litter"), Category: not StardewObject.litterCategory }
            || Mining.BlastItemIds.Contains(data.QualifiedItemId))
            return false;

        // Exclude tokens consumed on pickup, plus map markers and fixtures.
        if (!CanTrackHarvest(data.QualifiedItemId) || data.ItemId is "449" or "590" or "SeedSpot")
            return false;

        // The registry creates subclasses for these IDs or tags, which inventory cleanup doesn't handle.
        if (data.ItemId is "801" or "812")
            return false;

        var tags = ItemContextTagManager.GetBaseContextTags(data.QualifiedItemId);
        return !tags.Contains("item_type_ring") && !tags.Contains("torch_item");
    }
}
