using Newtonsoft.Json;
using Newtonsoft.Json.Converters;
using StardewModdingAPI;
using StardewModdingAPI.Utilities;
using StardewValley;
using StardewValley.Locations;

namespace AutoStaircase;

[JsonConverter(typeof(StringEnumConverter))]
public enum ItemHandling { Target, Priority, Discard, TargetAndPriority }

public sealed class ModConfig
{
    internal const int MaximumGold = 1_000_000;
    internal const int MaximumDetourTiles = 256;
    internal const int MaximumActionCount = 999;
    internal const int MinimumHealth = 1;
    internal const int MaximumHealth = 1_000;
    internal const int MaximumPriorityDepth = 10_000;
    internal const int MinimumAdaptiveWindow = 1;
    internal const int MaximumAdaptiveWindow = OpeningThresholdOptions.MaxWindowSize;
    internal const int MaximumAdaptiveIncreasePercent = 1_000;
    internal const int MinimumPendingExplosions = 1;
    internal const int MaximumPendingExplosions = 6;
    internal const int MinimumExplosiveShotRangeTiles = 8;
    internal const int MaximumExplosiveShotRangeTiles = 48;
    internal const int MinimumExitBombStones = 1;
    internal const int MaximumBuffRefreshSeconds = 600;
    internal const int MinimumMinesTargetFloor = 1;
    internal const int MaximumMinesTargetFloor = MineShaft.bottomOfMineLevel;
    internal const int MinimumVolcanoTargetFloor = 1;
    internal const int MaximumVolcanoTargetFloor = 10;
    private (Dictionary<string, ItemHandling> Source, MiningItemPolicy Policy)? skullItemPolicy;
    private (Dictionary<string, ItemHandling> Source, MiningItemPolicy Policy)? minesItemPolicy;
    private (Dictionary<string, ItemHandling> Source, MiningItemPolicy Policy)? volcanoItemPolicy;

    public bool Enabled { get; set; } = true;
    public KeybindList SingleDescent { get; set; } = KeybindList.Parse("U");
    public KeybindList ContinuousDescent { get; set; } = KeybindList.Parse("LeftShift + U, RightShift + U");
    public bool PauseOnAutomaticStop { get; set; } = true;
    public int? NightProtectionTime { get; set; } = NightProtection.DefaultTime;
    public int MinesTargetFloor { get; set; } = MaximumMinesTargetFloor;
    public int VolcanoTargetFloor { get; set; } = MaximumVolcanoTargetFloor;

    [JsonProperty(ObjectCreationHandling = ObjectCreationHandling.Replace)]
    public Dictionary<string, ItemHandling> SkullCavernItems { get; set; } = new()
    {
        ["(O)386"] = ItemHandling.Target,
        ["(O)384"] = ItemHandling.Target,
        ["(O)909"] = ItemHandling.Target,
        ["(O)74"] = ItemHandling.Priority,
        ["(O)72"] = ItemHandling.Priority,
        ["(O)70"] = ItemHandling.Priority,
        ["(O)GoldenMysteryBox"] = ItemHandling.Priority,
        ["(O)858"] = ItemHandling.Priority,
        ["(O)GoldenAnimalCracker"] = ItemHandling.Priority,
        ["(O)896"] = ItemHandling.Priority,
        ["(BC)272"] = ItemHandling.Priority,
        ["(O)279"] = ItemHandling.Priority,
        ["(O)766"] = ItemHandling.Discard,
        ["(O)92"] = ItemHandling.Discard,
        ["(O)96"] = ItemHandling.Discard,
        ["(O)97"] = ItemHandling.Discard,
        ["(O)98"] = ItemHandling.Discard,
        ["(O)99"] = ItemHandling.Discard
    };
    [JsonProperty(ObjectCreationHandling = ObjectCreationHandling.Replace)]
    public Dictionary<string, ItemHandling> MinesItems { get; set; } = new()
    {
        ["(O)909"] = ItemHandling.Target,
        ["(O)384"] = ItemHandling.Target,
        ["(O)380"] = ItemHandling.Target,
        ["(O)378"] = ItemHandling.Target,
        ["(O)382"] = ItemHandling.Target,
        ["(O)74"] = ItemHandling.Priority,
        ["(O)72"] = ItemHandling.Priority,
        ["(O)858"] = ItemHandling.Priority,
        ["(O)GoldenAnimalCracker"] = ItemHandling.Priority,
        ["(O)279"] = ItemHandling.Priority,
        ["(O)GoldenMysteryBox"] = ItemHandling.Priority
    };
    [JsonProperty(ObjectCreationHandling = ObjectCreationHandling.Replace)]
    public Dictionary<string, ItemHandling> VolcanoItems { get; set; } = new()
    {
        [VolcanoDrops.CinderShardId] = ItemHandling.Target,
        [VolcanoDrops.DragonToothId] = ItemHandling.Target,
        ["(O)74"] = ItemHandling.Priority,
        ["(O)72"] = ItemHandling.Priority,
        ["(O)851"] = ItemHandling.Priority,
        ["(O)827"] = ItemHandling.Priority,
        ["(O)857"] = ItemHandling.Priority,
        ["(O)GoldenMysteryBox"] = ItemHandling.Priority,
        ["(O)GoldenAnimalCracker"] = ItemHandling.Priority
    };

    internal MiningItemPolicy ItemPolicy(GameLocation location)
    {
        if (MineExpedition.IsVolcano(location))
            return ResolvePolicy(VolcanoItems, ref volcanoItemPolicy);

        return MineExpedition.IsSkullCavern(location)
            ? ResolvePolicy(SkullCavernItems, ref skullItemPolicy)
            : ResolvePolicy(MinesItems, ref minesItemPolicy);
    }

    private static MiningItemPolicy ResolvePolicy(Dictionary<string, ItemHandling> items,
        ref (Dictionary<string, ItemHandling> Source, MiningItemPolicy Policy)? cache)
    {
        if (cache is not { } entry || !ReferenceEquals(entry.Source, items))
            cache = entry = (items, new MiningItemPolicy(items));
        return entry.Policy;
    }

    public int DescendFirstDepth { get; set; }
    public int StairDetourLimit { get; set; } = 20;
    public bool FastStaircases { get; set; } = true;
    public bool AutoShafts { get; set; } = true;
    public int ShaftDetourPerFloor { get; set; } = 2;
    public int ShaftMinimumHealth { get; set; } = 45;
    public bool SkipTreasureFloors { get; set; }
    public bool AutoCollectTreasure { get; set; } = true;
    public bool SearchTreasureShafts { get; set; } = true;
    public int TreasureShaftAttempts { get; set; } = 6;
    public bool PreferInfestedStaircase { get; set; } = true;

    [JsonProperty(ObjectCreationHandling = ObjectCreationHandling.Replace)]
    public Dictionary<string, int?> ItemValues { get; set; } = new()
    {
        ["(O)378"] = null, // Ores and coal
        ["(O)380"] = null,
        ["(O)384"] = null,
        ["(O)386"] = null,
        ["(O)909"] = null,
        ["(O)382"] = null,
        ["(O)848"] = null, // Cinder shard
        ["(O)334"] = null, // Bars
        ["(O)335"] = null,
        ["(O)336"] = null,
        ["(O)337"] = null,
        ["(O)910"] = null,
        ["(O)60"] = null, // Gems and cave minerals
        ["(O)62"] = null,
        ["(O)64"] = null,
        ["(O)66"] = null,
        ["(O)68"] = null,
        ["(O)70"] = null,
        ["(O)72"] = null,
        ["(O)74"] = null,
        ["(O)80"] = null,
        ["(O)82"] = null,
        ["(O)84"] = null,
        ["(O)86"] = null,
        ["(O)535"] = null, // Geodes
        ["(O)536"] = null,
        ["(O)537"] = null,
        ["(O)749"] = null,
        ["(O)78"] = null, // Other common loot
        ["(O)330"] = null,
        ["(O)684"] = null,
        ["(O)766"] = null,
        ["(O)767"] = null,
        ["(O)768"] = null,
        ["(O)769"] = null,
        ["(O)881"] = null
    };

    // Stardew Valley 1.6.15 Data/Shops: Dwarf bombs and Adventurer's Guild ammo.
    private static readonly Dictionary<string, int> DefaultBombCosts = new()
    {
        ["(O)286"] = 450,
        ["(O)287"] = 1000,
        ["(O)288"] = 1600,
        ["(O)441"] = 300
    };
    private static readonly Dictionary<string, int> DefaultBombMinimumNet = new()
    {
        ["(O)286"] = 100,
        ["(O)287"] = 200,
        ["(O)288"] = 300,
        ["(O)441"] = 60
    };

    [JsonProperty(ObjectCreationHandling = ObjectCreationHandling.Replace)]
    public Dictionary<string, int> BombCosts { get; set; } = new(DefaultBombCosts);
    [JsonProperty(ObjectCreationHandling = ObjectCreationHandling.Replace)]
    public Dictionary<string, int> BombMinimumNet { get; set; } = new(DefaultBombMinimumNet);
    public int FloorMinimumNet { get; set; } = 750;
    public bool AdaptiveFloorMinimumNet { get; set; } = true;
    public int AdaptiveFloorWindowSize { get; set; } = OpeningThresholdOptions.DefaultWindowSize;
    public int AdaptiveFloorMinimumSamples { get; set; } = OpeningThresholdOptions.DefaultMinimumSamples;
    public int AdaptiveFloorMaxIncreasePercent { get; set; } = OpeningThresholdOptions.DefaultMaxIncreasePercent;
    public int MiningTimeValuePerSecond { get; set; } = 100;
    public int BombsPerFloor { get; set; } = 24;
    public int MaxPendingExplosions { get; set; } = MaximumPendingExplosions;
    public int MinimumBombHealth { get; set; } = 45;
    public bool AllowTankBombs { get; set; } = true;
    public bool OverlapExplosiveAmmo { get; set; } = true;
    public int ExplosiveShotRangeTiles { get; set; } = 32;
    public int FindExitAttempts { get; set; } = 12;
    public int FindExitBombMinimumStones { get; set; } = 5;

    public int PickupDetourLimit { get; set; } = 16;
    public bool AutoSwitchMiningRings { get; set; } = true;
    public bool PauseWhilePlanningPickup { get; set; } = true;

    public string[] WeaponIds { get; set; } = ["(W)58", "(W)63", "(W)62", "(W)57", "(W)4"];
    public bool PrioritizeSpecialSlimes { get; set; } = true;
    public string[] PriorityMonsterNames { get; set; } = [];
    public bool SwitchWeaponsForSpecials { get; set; } = true;
    public bool CancelMeleeRecovery { get; set; } = true;
    public bool CancelPickaxeRecovery { get; set; } = true;
    public bool PredictShaftDepth { get; set; }
    public bool PredictStoneExit { get; set; }
    public bool PauseWhilePullingLoot { get; set; } = true;
    public int HealBelowHealth { get; set; } = 40;
    public bool HealBeforeRiskyActions { get; set; } = true;
    public string[] HealingItemIds { get; set; } = ["(O)424", "(O)78", "(O)196", "(O)832"];
    public bool ClearNauseaForHealing { get; set; } = true;
    public bool ClearNauseaForBuffs { get; set; }
    public bool ClearCurableDebuffs { get; set; }
    public string[] DebuffRemedyItemIds { get; set; } = ["(O)829", "(O)903"];
    public string[] FoodBuffItemIds { get; set; } = ["(O)279", "(O)236", "(O)226", "(O)243"];
    public string[] DrinkBuffItemIds { get; set; } = ["(O)903", "(O)253"];
    public int BuffRefreshSeconds { get; set; } = 2;
    public bool RestoreBuffAfterHealing { get; set; }

    internal static bool ItemMatches(string configured, string qualifiedId)
    {
        ReadOnlySpan<char> id = configured.AsSpan().Trim();
        if (id.Equals(qualifiedId.AsSpan(), StringComparison.Ordinal))
            return true;

        int prefixEnd = qualifiedId.IndexOf(')');
        return prefixEnd >= 0 && id.Equals(qualifiedId.AsSpan(prefixEnd + 1), StringComparison.Ordinal);
    }

    internal int BombCost(string id) => BombCosts.TryGetValue(id, out int cost) ? cost : DefaultBombCosts[id];

    internal int MinimumBlastNet(string id) => BombMinimumNet.TryGetValue(id, out int net) ? net : DefaultBombMinimumNet[id];

    internal void Validate(ITranslationHelper translation)
    {
        if (!NightProtection.IsValid(NightProtectionTime))
            throw new InvalidDataException(translation.Get("validation.night-protection"));

        if (AdaptiveFloorWindowSize is < MinimumAdaptiveWindow or > MaximumAdaptiveWindow
            || AdaptiveFloorMinimumSamples is < MinimumAdaptiveWindow or > MaximumAdaptiveWindow
            || AdaptiveFloorMaxIncreasePercent < 0)
            throw new InvalidDataException(translation.Get("validation.adaptive-threshold", new { Max = MaximumAdaptiveWindow }));

        if (MaxPendingExplosions is < MinimumPendingExplosions or > MaximumPendingExplosions)
            throw new InvalidDataException(translation.Get("validation.pending-explosions", new { Max = MaximumPendingExplosions }));

        if (ExplosiveShotRangeTiles is < MinimumExplosiveShotRangeTiles or > MaximumExplosiveShotRangeTiles)
            throw new InvalidDataException(translation.Get("validation.shot-range", new
            {
                Min = MinimumExplosiveShotRangeTiles,
                Max = MaximumExplosiveShotRangeTiles
            }));

        if (SingleDescent is null || ContinuousDescent is null
            || ItemValues is null || BombCosts is null || BombMinimumNet is null
            || SkullCavernItems is null || MinesItems is null || VolcanoItems is null || HealingItemIds is null
            || WeaponIds is null || FoodBuffItemIds is null || DrinkBuffItemIds is null
            || DebuffRemedyItemIds is null || PriorityMonsterNames is null)
            throw new InvalidDataException(translation.Get("validation.missing-values"));

        if (SkullCavernItems.Concat(MinesItems).Concat(VolcanoItems).Any(entry =>
            !IsQualifiedId(entry.Key) || !Enum.IsDefined(entry.Value)
            || entry.Value != ItemHandling.Priority && !ConfigItemCatalog.CanTrackHarvest(entry.Key)))
            throw new InvalidDataException(translation.Get("validation.item-policy"));

        if (PriorityMonsterNames.Any(string.IsNullOrWhiteSpace)
            || PriorityMonsterNames.Distinct(StringComparer.Ordinal).Count() != PriorityMonsterNames.Length)
            throw new InvalidDataException(translation.Get("validation.priority-monsters"));

        if (MinesTargetFloor is < MinimumMinesTargetFloor or > MaximumMinesTargetFloor)
            throw new InvalidDataException(translation.Get("validation.mines-target-floor"));

        if (VolcanoTargetFloor is < MinimumVolcanoTargetFloor or > MaximumVolcanoTargetFloor)
            throw new InvalidDataException(translation.Get("validation.volcano-target-floor"));

        if (DescendFirstDepth < 0 || StairDetourLimit < 0 || ShaftDetourPerFloor < 0 || ShaftMinimumHealth < MinimumHealth
            || TreasureShaftAttempts < 0 || FloorMinimumNet < 0
            || MiningTimeValuePerSecond < 0
            || BombsPerFloor < 0 || MinimumBombHealth < MinimumHealth || FindExitAttempts < 0
            || FindExitBombMinimumStones < MinimumExitBombStones || PickupDetourLimit < 0
            || HealBelowHealth < MinimumHealth || BuffRefreshSeconds is < 0 or > MaximumBuffRefreshSeconds
            || ItemValues.Values.Any(value => value is < 0)
            || BombCosts.Values.Concat(BombMinimumNet.Values).Any(value => value < 0))
            throw new InvalidDataException(translation.Get("validation.numeric-values"));

        // Older config files could contain any positive Int32 for these settings.
        DescendFirstDepth = Math.Min(DescendFirstDepth, MaximumPriorityDepth);
        StairDetourLimit = Math.Min(StairDetourLimit, MaximumDetourTiles);
        ShaftDetourPerFloor = Math.Min(ShaftDetourPerFloor, MaximumDetourTiles);
        PickupDetourLimit = Math.Min(PickupDetourLimit, MaximumDetourTiles);
        ShaftMinimumHealth = Math.Min(ShaftMinimumHealth, MaximumHealth);
        MinimumBombHealth = Math.Min(MinimumBombHealth, MaximumHealth);
        HealBelowHealth = Math.Min(HealBelowHealth, MaximumHealth);
        TreasureShaftAttempts = Math.Min(TreasureShaftAttempts, MaximumActionCount);
        BombsPerFloor = Math.Min(BombsPerFloor, MaximumActionCount);
        FindExitAttempts = Math.Min(FindExitAttempts, MaximumActionCount);
        FindExitBombMinimumStones = Math.Min(FindExitBombMinimumStones, MaximumActionCount);
        AdaptiveFloorMaxIncreasePercent = Math.Min(AdaptiveFloorMaxIncreasePercent, MaximumAdaptiveIncreasePercent);
        FloorMinimumNet = Math.Min(FloorMinimumNet, MaximumGold);
        MiningTimeValuePerSecond = Math.Min(MiningTimeValuePerSecond, MaximumGold);

        foreach (var (id, _) in ItemValues.Where(entry => entry.Value > MaximumGold).ToArray())
            ItemValues[id] = MaximumGold;
        LimitBlastValues(BombCosts);
        LimitBlastValues(BombMinimumNet);

        static void LimitBlastValues(Dictionary<string, int> values)
        {
            foreach (var (id, _) in values.Where(entry => entry.Value > MaximumGold).ToArray())
                values[id] = MaximumGold;
        }
    }

    private static bool IsQualifiedId(string? id)
    {
        if (string.IsNullOrWhiteSpace(id) || !id.StartsWith('('))
            return false;

        int end = id.IndexOf(')');
        return end >= 2 && end < id.Length - 1;
    }
}
