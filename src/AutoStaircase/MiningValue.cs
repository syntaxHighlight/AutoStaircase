using StardewValley;
using StardewValley.GameData;
using StardewValley.GameData.Machines;
using StardewValley.GameData.Objects;

namespace AutoStaircase;

internal sealed class MiningValue(Farmer farmer, ModConfig config, MiningItemPolicy policy)
{
    private const string Coal = "(O)382";
    private const string Furnace = "(BC)13";
    private readonly Dictionary<string, double> standardValues = new(StringComparer.Ordinal);
    private readonly Dictionary<(string QualifiedItemId, int Quality), double> itemValues = new();
    private readonly Dictionary<string, double> smeltedValues = new(StringComparer.Ordinal);
    private readonly Dictionary<string, double> geodeValues = new(StringComparer.Ordinal);
    private readonly Dictionary<string, double> geodePrizes = new(StringComparer.Ordinal);
    private readonly Dictionary<string, double?> shopPrices = new(StringComparer.Ordinal);
    private Dictionary<string, double>? harvestPrices;

    public double Get(string qualifiedId)
    {
        if (!standardValues.TryGetValue(qualifiedId, out double value))
            standardValues.Add(qualifiedId, value = policy.HandlingFor(qualifiedId) != ItemHandling.Discard
                ? Get(qualifiedId, quality: 0)
                : 0);
        return value;
    }

    internal double GetObject(string itemId) => Get(MineStoneRolls.QualifyObjectId(itemId));

    internal double Get(string qualifiedItemId, int quality, Item? item = null)
    {
        if (!config.ItemValues.TryGetValue(qualifiedItemId, out int? configured))
            return 0;
        if (configured is int value)
            return value;
        if (GeodeValue.Supports(qualifiedItemId))
            return GetGeodeValue(qualifiedItemId);

        if (item is not null && !CanCacheByIdAndQuality(item))
            return AutomaticValue(item);

        return CachedValue(qualifiedItemId, quality, item);
    }

    public double Get(Item item) => Get(item.QualifiedItemId, item.Quality, item);

    internal IReadOnlyDictionary<string, double> HarvestPrices => harvestPrices ??= policy.Targets
        .ToDictionary(id => id, id => config.ItemValues.GetValueOrDefault(id) is int configured
            ? (double)configured : Math.Max(1, DefaultValueById(id, quality: 0)), StringComparer.Ordinal);

    internal double HarvestScore(string id) => HarvestPrices.GetValueOrDefault(id);

    internal double HarvestScoreObject(string itemId) => HarvestScore(MineStoneRolls.QualifyObjectId(itemId));

    internal double HarvestScore(Item item) => HarvestScore(item.QualifiedItemId);

    internal Dictionary<string, int> TargetStock()
    {
        var stock = new Dictionary<string, int>(StringComparer.Ordinal);
        var prices = HarvestPrices;
        foreach (Item? item in farmer.Items)
        {
            if (item is not null && prices.ContainsKey(item.QualifiedItemId))
                stock[item.QualifiedItemId] = stock.GetValueOrDefault(item.QualifiedItemId) + item.Stack;
        }
        return stock;
    }

    private double DefaultValueById(string qualifiedItemId, int quality) =>
        GeodeValue.Supports(qualifiedItemId)
            ? GetGeodeValue(qualifiedItemId)
            : CachedValue(qualifiedItemId, quality);

    private double GetGeodeValue(string qualifiedItemId)
    {
        if (!geodeValues.TryGetValue(qualifiedItemId, out double value))
            geodeValues.Add(qualifiedItemId, value = ExpectedGeodeValue(qualifiedItemId));
        return value;
    }

    private double CachedValue(string qualifiedItemId, int quality, Item? item = null)
    {
        var key = (qualifiedItemId, quality);
        if (!itemValues.TryGetValue(key, out double cached))
        {
            Item sample = item is not null && item.Quality == quality
                ? item
                : ItemRegistry.Create(qualifiedItemId, 1, quality);
            itemValues.Add(key, cached = AutomaticValue(sample));
        }
        return cached;
    }

    private static bool CanCacheByIdAndQuality(Item item) =>
        item.GetType() == typeof(StardewValley.Object)
        && item is StardewValley.Object { IsRecipe: false } obj
        && !obj.bigCraftable.Value
        && obj.preserve.Value is null
        && string.IsNullOrEmpty(obj.preservedParentSheetIndex.Value)
        && obj.QualifiedItemId.StartsWith(ItemRegistry.type_object, StringComparison.Ordinal)
        && Game1.objectData.TryGetValue(obj.ItemId, out ObjectData? data)
        && obj.Price == data.Price;

    private double AutomaticValue(Item item)
    {
        double raw = Math.Max(0, item.sellToStorePrice(farmer.UniqueMultiplayerID));
        string? barId = item.QualifiedItemId switch
        {
            "(O)378" => "(O)334",
            "(O)380" => "(O)335",
            "(O)384" => "(O)336",
            "(O)386" => "(O)337",
            "(O)909" => "(O)910",
            _ => null
        };
        if ((barId is not null || item.QualifiedItemId == Coal) && BlacksmithPrice(item.QualifiedItemId) is double price)
            return price;
        if (barId is null)
            return raw;

        string id = item.QualifiedItemId;
        if (!smeltedValues.TryGetValue(id, out double processed))
            smeltedValues.Add(id, processed = SmeltedValue(id, barId));
        return Math.Max(raw, processed);
    }

    private double ExpectedGeodeValue(string qualifiedItemId)
    {
        string itemId = qualifiedItemId.StartsWith(ItemRegistry.type_object, StringComparison.Ordinal)
            ? qualifiedItemId[ItemRegistry.type_object.Length..] : qualifiedItemId;
        Game1.objectData.TryGetValue(itemId, out var data);
        bool canFindArtifacts = farmer.hasOrWillReceiveMail("artifactFound");
        return GeodeValue.Expected(qualifiedItemId, data?.GeodeDropsDefaultItems == true,
            GeodeDrops(data?.GeodeDrops, canFindArtifacts), farmer.deepestMineLevel,
            farmer.team.SpecialOrderRuleActive("DROP_QI_BEANS"), GeodePrizeValue);
    }

    private IEnumerable<GeodeValue.Drop> GeodeDrops(List<ObjectGeodeDropData>? entries, bool canFindArtifacts)
    {
        if (entries is null)
            yield break;

        foreach (ObjectGeodeDropData entry in entries.OrderBy(entry => entry.Precedence))
        {
            if (!CanOpenGeodeDrop(entry.Condition) || entry.IsRecipe || entry.Quality > 0
                || entry.StackModifiers is { Count: > 0 } || entry.QualityModifiers is { Count: > 0 })
                continue;

            int min = Math.Max(1, entry.MinStack);
            double quantity = (min + (double)Math.Max(min, entry.MaxStack)) / 2;
            IEnumerable<string?> choices = entry.RandomItemId is { Count: > 0 } randomIds ? randomIds : [entry.ItemId];
            double total = 0;
            int choiceCount = 0;
            int resolvedCount = 0;
            foreach (string? choice in choices)
            {
                choiceCount++;
                if (choice is null || !ItemRegistry.Exists(choice))
                    continue;

                resolvedCount++;
                string id = ItemRegistry.QualifyItemId(choice);
                // Until the first artifact is found, GeodeMenu substitutes five stone for an artifact.
                total += !canFindArtifacts && id.StartsWith("(O)", StringComparison.Ordinal)
                    && Game1.objectData.TryGetValue(id[3..], out var itemData) && itemData.Type == "Arch"
                    ? 5 * GeodePrizeValue("(O)390") : quantity * GeodePrizeValue(id);
            }

            if (resolvedCount > 0)
                yield return new GeodeValue.Drop(entry.Chance * resolvedCount / choiceCount, total / resolvedCount);
        }
    }

    private static bool CanOpenGeodeDrop(string? condition)
    {
        if (condition is null)
            return true;

        // Clint increments this stat before selecting the prize. Don't invoke arbitrary asset queries.
        const string statPrefix = "PLAYER_STAT Current GeodesCracked ";
        return condition.StartsWith(statPrefix, StringComparison.Ordinal)
            && uint.TryParse(condition.AsSpan(statPrefix.Length), out uint threshold)
            && (ulong)Game1.stats.GeodesCracked + 1 >= threshold;
    }

    private double GeodePrizeValue(string id)
    {
        if (!geodePrizes.TryGetValue(id, out double value))
            geodePrizes.Add(id, value = config.ItemValues.GetValueOrDefault(id) ?? CachedValue(id, quality: 0));
        return value;
    }

    private double SmeltedValue(string oreId, string barId)
    {
        // Only price deterministic metal-to-bar recipes from the ordinary Furnace.
        if (!DataLoader.Machines(Game1.content).TryGetValue(Furnace, out var furnace)
            || furnace.OutputRules is null || furnace.AdditionalConsumedItems is not { Count: 1 }
            || !ModConfig.ItemMatches(furnace.AdditionalConsumedItems[0].ItemId, Coal)
            || (config.ItemValues.GetValueOrDefault(Coal) ?? BlacksmithPrice(Coal)) is not double fuel)
            return 0;

        foreach (var rule in furnace.OutputRules)
        {
            if (rule.Triggers is null || rule.OutputItem is not { Count: 1 })
                continue;

            var output = rule.OutputItem[0];
            if (output.ItemId is null || !ModConfig.ItemMatches(output.ItemId, barId) || output.Condition is not null
                || output.OutputMethod is not null || output.CopyPrice || output.CopyQuality || output.Quality > 0
                || output.PriceModifiers is { Count: > 0 } || output.QualityModifiers is { Count: > 0 }
                || output.RandomItemId is { Count: > 0 } || output.StackModifiers is { Count: > 0 }
                || output.MaxStack > Math.Max(1, output.MinStack))
                continue;

            foreach (var trigger in rule.Triggers)
            {
                if (trigger.Trigger == MachineOutputTrigger.ItemPlacedInMachine && trigger.RequiredItemId is not null
                    && ModConfig.ItemMatches(trigger.RequiredItemId, oreId) && trigger.RequiredCount > 0
                    && trigger.Condition is null && trigger.RequiredTags is not { Count: > 0 })
                {
                    double barValue = (config.ItemValues.GetValueOrDefault(barId) ?? CachedValue(barId, quality: 0))
                        * Math.Max(1, output.MinStack);
                    return (barValue - fuel * furnace.AdditionalConsumedItems[0].RequiredCount) / trigger.RequiredCount;
                }
            }
        }

        return 0;
    }

    private double? BlacksmithPrice(string id)
    {
        if (!shopPrices.TryGetValue(id, out double? price))
            shopPrices.Add(id, price = ReadBlacksmithPrice(id));
        return price;
    }

    private static double? ReadBlacksmithPrice(string id)
    {
        if (!DataLoader.Shops(Game1.content).TryGetValue("Blacksmith", out var shop) || shop.Currency != 0)
            return null;

        double? cheapest = null;
        foreach (var listing in shop.Items)
        {
            if (listing.ItemId is null || !ModConfig.ItemMatches(listing.ItemId, id) || listing.Price < 0
                || listing.IsRecipe || listing.TradeItemId is not null || listing.AvailableStock == 0
                || listing.AvailableStockModifiers is { Count: > 0 } || listing.RandomItemId is { Count: > 0 }
                || listing.MinStack > 1 || listing.MaxStack > 1 || listing.StackModifiers is { Count: > 0 }
                || !IsCurrentYear(listing.Condition) || !CanReadModifiers(listing.PriceModifiers)
                || (!listing.IgnoreShopPriceModifiers && !CanReadModifiers(shop.PriceModifiers)))
                continue;

            // The same order as ShopBuilder, without building or synchronizing any shop stock.
            Item item = ItemRegistry.Create(id);
            float price = (listing.ApplyProfitMargins ?? shop.ApplyProfitMargins ?? item.appliesProfitMargins())
                ? (int)(listing.Price * Game1.MasterPlayer.difficultyModifier) : listing.Price;
            if (!listing.IgnoreShopPriceModifiers)
                price = Utility.ApplyQuantityModifiers(price, shop.PriceModifiers, shop.PriceModifierMode, targetItem: item);
            price = Utility.ApplyQuantityModifiers(price, listing.PriceModifiers, listing.PriceModifierMode, targetItem: item);

            int gold = (int)price;
            if (gold >= 0 && (cheapest is null || gold < cheapest))
                cheapest = gold;
        }

        return cheapest;
    }

    private static bool IsSupportedCondition(string? condition) => condition is null or "YEAR 2" or "!YEAR 2";

    private static bool IsCurrentYear(string? condition) => IsSupportedCondition(condition)
        && GameStateQuery.CheckConditions(condition);

    private static bool CanReadModifiers(List<QuantityModifier>? modifiers) => modifiers is null
        || modifiers.All(modifier => IsSupportedCondition(modifier.Condition) && modifier.RandomAmount is not { Count: > 0 });
}
