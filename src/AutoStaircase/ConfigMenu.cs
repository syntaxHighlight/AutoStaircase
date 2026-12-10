using System.Globalization;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using StardewModdingAPI;
using StardewModdingAPI.Utilities;
using StardewValley.Menus;

namespace AutoStaircase;

internal sealed class ConfigMenu(IModHelper helper, IMonitor monitor, IManifest manifest, Func<ModConfig> current, Action reset)
{
    internal void Register()
    {
        var api = helper.ModRegistry.GetApi<IGenericModConfigMenuApi>("spacechase0.GenericModConfigMenu");
        if (api is null)
            return;

        var items = new ConfigItemOptions(helper, manifest, api);
        var edits = new PerScreen<(IClickableMenu Menu, HashSet<string> Fields)?>();
        api.Register(manifest, () =>
        {
            edits.Value = null;
            reset();
        }, () =>
        {
            ModConfig config = current();
            Validate(config, helper.Translation);
            helper.WriteConfig(config);
            edits.Value = null;
        });
        api.OnFieldChanged(manifest, (key, value) =>
        {
            if (value is not (bool or KeybindList) || ConfigItemOptions.ActiveMenu() is not { } menu)
                return;

            if (edits.Value is not { } edit || !ReferenceEquals(edit.Menu, menu))
                edits.Value = edit = (menu, new HashSet<string>(StringComparer.Ordinal));
            edit.Fields.Add(key);
        });

        PageLink("common");
        PageLink("skull-cavern");
        PageLink("mines");
        PageLink("volcano");

        Page("common");
        Section("controls");
        Toggle("enabled", c => c.Enabled, (c, v) => c.Enabled = v);
        Keybind("single-descent", c => c.SingleDescent, (c, v) => c.SingleDescent = v);
        Keybind("continuous-descent", c => c.ContinuousDescent, (c, v) => c.ContinuousDescent = v);
        Toggle("pause-on-stop", c => c.PauseOnAutomaticStop, (c, v) => c.PauseOnAutomaticStop = v);
        items.AddText(() => Label("night-protection"), () => Tooltip("night-protection-tip"),
            () => NightProtection.Format(current().NightProtectionTime), SaveNightProtection, limit: 5);

        Section("survival");
        Items("weapon", "weapon-tip", ConfigItemKind.Weapon, c => c.WeaponIds, (c, v) => c.WeaponIds = v);
        Toggle("prioritize-special-slimes", c => c.PrioritizeSpecialSlimes, (c, v) => c.PrioritizeSpecialSlimes = v,
            "prioritize-special-slimes-tip");
        Items("priority-monsters", "priority-monsters-tip", ConfigItemKind.Monster,
            c => c.PriorityMonsterNames, (c, v) => c.PriorityMonsterNames = v);
        Toggle("weapon-special-switch", c => c.SwitchWeaponsForSpecials, (c, v) => c.SwitchWeaponsForSpecials = v,
            "weapon-special-switch-tip");
        Number("heal-below", c => c.HealBelowHealth, (c, v) => c.HealBelowHealth = v, ModConfig.MaximumHealth, min: 1);
        Items("healing-items", "healing-items-tip", ConfigItemKind.Healing, c => c.HealingItemIds, (c, v) => c.HealingItemIds = v);
        Items("food-buff", "buff-items-tip", ConfigItemKind.BuffFood, c => c.FoodBuffItemIds, (c, v) => c.FoodBuffItemIds = v);
        Items("drink-buff", "buff-items-tip", ConfigItemKind.BuffDrink, c => c.DrinkBuffItemIds, (c, v) => c.DrinkBuffItemIds = v);
        Number("buff-refresh", c => c.BuffRefreshSeconds, (c, v) => c.BuffRefreshSeconds = v, max: 600);
        Toggle("restore-buff", c => c.RestoreBuffAfterHealing, (c, v) => c.RestoreBuffAfterHealing = v);
        Toggle("clear-nausea-for-healing", c => c.ClearNauseaForHealing, (c, v) => c.ClearNauseaForHealing = v,
            "clear-nausea-for-healing-tip");
        Toggle("clear-nausea-for-buffs", c => c.ClearNauseaForBuffs, (c, v) => c.ClearNauseaForBuffs = v,
            "clear-nausea-for-buffs-tip");
        Toggle("clear-curable-debuffs", c => c.ClearCurableDebuffs, (c, v) => c.ClearCurableDebuffs = v,
            "clear-curable-debuffs-tip");
        Items("debuff-remedies", "debuff-remedies-tip", ConfigItemKind.DebuffRemedy,
            c => c.DebuffRemedyItemIds, (c, v) => c.DebuffRemedyItemIds = v);

        Section("loot");
        Toggle("auto-switch-mining-rings", c => c.AutoSwitchMiningRings, (c, v) => c.AutoSwitchMiningRings = v,
            "auto-switch-mining-rings-tip");
        Number("pickup-detour", c => c.PickupDetourLimit, (c, v) => c.PickupDetourLimit = v, ModConfig.MaximumDetourTiles);
        Toggle("pause-while-planning-pickup", c => c.PauseWhilePlanningPickup, (c, v) => c.PauseWhilePlanningPickup = v,
            "pause-while-planning-pickup-tip");

        Section("values");
        items.AddItemValues(() => Label("item-values"), () => Tooltip("item-values-tip"),
            () => current().ItemValues, value => current().ItemValues = value);
        string[] blastItems = Mining.BlastItemIds.ToArray();
        Values("bomb-costs", c => c.BombCosts, (c, v) => c.BombCosts = v, blastItems);

        Section("descent");
        Number("stair-detour", c => c.StairDetourLimit, (c, v) => c.StairDetourLimit = v,
            ModConfig.MaximumDetourTiles, tooltip: "stair-detour-tip");
        Toggle("collect-treasure", c => c.AutoCollectTreasure, (c, v) => c.AutoCollectTreasure = v);
        Toggle("prefer-infested-staircase", c => c.PreferInfestedStaircase, (c, v) => c.PreferInfestedStaircase = v,
            "prefer-infested-staircase-tip");
        Number("exit-attempts", c => c.FindExitAttempts, (c, v) => c.FindExitAttempts = v, ModConfig.MaximumActionCount);
        Number("exit-bomb-stones", c => c.FindExitBombMinimumStones, (c, v) => c.FindExitBombMinimumStones = v,
            ModConfig.MaximumActionCount, min: 1);

        Section("harvest");
        Number("floor-minimum-net", c => c.FloorMinimumNet, (c, v) => c.FloorMinimumNet = v,
            ModConfig.MaximumGold, tooltip: "floor-minimum-net-tip");
        Toggle("adaptive-floor-minimum-net", c => c.AdaptiveFloorMinimumNet, (c, v) => c.AdaptiveFloorMinimumNet = v,
            "adaptive-floor-minimum-net-tip");
        Number("adaptive-floor-window-size", c => c.AdaptiveFloorWindowSize, (c, v) => c.AdaptiveFloorWindowSize = v,
            OpeningThresholdOptions.MaxWindowSize, min: 1, tooltip: "adaptive-floor-window-size-tip");
        Number("adaptive-floor-minimum-samples", c => c.AdaptiveFloorMinimumSamples, (c, v) => c.AdaptiveFloorMinimumSamples = v,
            OpeningThresholdOptions.MaxWindowSize, min: 1, tooltip: "adaptive-floor-minimum-samples-tip");
        Number("adaptive-floor-max-increase", c => c.AdaptiveFloorMaxIncreasePercent, (c, v) => c.AdaptiveFloorMaxIncreasePercent = v,
            ModConfig.MaximumAdaptiveIncreasePercent, tooltip: "adaptive-floor-max-increase-tip");
        Number("mining-time-value", c => c.MiningTimeValuePerSecond, (c, v) => c.MiningTimeValuePerSecond = v,
            ModConfig.MaximumGold, tooltip: "mining-time-value-tip");

        Section("blasting");
        Values("bomb-minimum-net", c => c.BombMinimumNet, (c, v) => c.BombMinimumNet = v, blastItems);
        Number("bombs-per-floor", c => c.BombsPerFloor, (c, v) => c.BombsPerFloor = v, ModConfig.MaximumActionCount);
        Number("pending-explosions", c => c.MaxPendingExplosions, (c, v) => c.MaxPendingExplosions = v,
            ModConfig.MaximumPendingExplosions, min: 1, tooltip: "pending-explosions-tip");
        Number("minimum-bomb-health", c => c.MinimumBombHealth, (c, v) => c.MinimumBombHealth = v,
            ModConfig.MaximumHealth, min: 1);
        Toggle("allow-tank-bombs", c => c.AllowTankBombs, (c, v) => c.AllowTankBombs = v, "allow-tank-bombs-tip");
        Toggle("overlap-explosive-ammo", c => c.OverlapExplosiveAmmo, (c, v) => c.OverlapExplosiveAmmo = v,
            "overlap-explosive-ammo-tip");
        Number("explosive-shot-range", c => c.ExplosiveShotRangeTiles, (c, v) => c.ExplosiveShotRangeTiles = v,
            ModConfig.MaximumExplosiveShotRangeTiles, min: ModConfig.MinimumExplosiveShotRangeTiles, tooltip: "explosive-shot-range-tip");
        Toggle("heal-before-risky-actions", c => c.HealBeforeRiskyActions, (c, v) => c.HealBeforeRiskyActions = v,
            "heal-before-risky-actions-tip");

        Section("glitches");
        Toggle("cancel-melee-recovery", c => c.CancelMeleeRecovery, (c, v) => c.CancelMeleeRecovery = v,
            "cancel-melee-recovery-tip");
        Toggle("cancel-pickaxe-recovery", c => c.CancelPickaxeRecovery, (c, v) => c.CancelPickaxeRecovery = v,
            "cancel-pickaxe-recovery-tip");
        Toggle("pause-while-pulling-loot", c => c.PauseWhilePullingLoot, (c, v) => c.PauseWhilePullingLoot = v,
            "pause-while-pulling-loot-tip");

        Page("skull-cavern");
        ItemPolicy(LootCatalogScene.SkullCavern, c => c.SkullCavernItems, (c, v) => c.SkullCavernItems = v);

        Section("descent");
        Number("descend-first-depth", c => c.DescendFirstDepth, (c, v) => c.DescendFirstDepth = v,
            ModConfig.MaximumPriorityDepth, tooltip: "descend-first-depth-tip");
        Toggle("auto-shafts", c => c.AutoShafts, (c, v) => c.AutoShafts = v);
        Number("shaft-detour-per-floor", c => c.ShaftDetourPerFloor, (c, v) => c.ShaftDetourPerFloor = v,
            ModConfig.MaximumDetourTiles, tooltip: "shaft-detour-per-floor-tip");
        Number("shaft-health", c => c.ShaftMinimumHealth, (c, v) => c.ShaftMinimumHealth = v, ModConfig.MaximumHealth, min: 1);
        Toggle("skip-treasure-floors", c => c.SkipTreasureFloors, (c, v) => c.SkipTreasureFloors = v,
            "skip-treasure-floors-tip");
        Toggle("search-treasure-shafts", c => c.SearchTreasureShafts, (c, v) => c.SearchTreasureShafts = v);
        Number("treasure-shaft-attempts", c => c.TreasureShaftAttempts, (c, v) => c.TreasureShaftAttempts = v,
            ModConfig.MaximumActionCount);

        Section("glitches");
        Toggle("fast-staircases", c => c.FastStaircases, (c, v) => c.FastStaircases = v, "fast-staircases-tip");
        Toggle("predict-shaft-depth", c => c.PredictShaftDepth, (c, v) => c.PredictShaftDepth = v,
            "predict-shaft-depth-tip");
        Toggle("predict-stone-exit", c => c.PredictStoneExit, (c, v) => c.PredictStoneExit = v,
            "predict-stone-exit-tip");

        Page("mines");
        ItemPolicy(LootCatalogScene.Mines, c => c.MinesItems, (c, v) => c.MinesItems = v);

        Section("descent");
        Number("mines-target-floor", c => c.MinesTargetFloor, (c, v) => c.MinesTargetFloor = v,
            StardewValley.Locations.MineShaft.bottomOfMineLevel, min: 1, tooltip: "mines-target-floor-tip");

        Page("volcano");
        ItemPolicy(LootCatalogScene.Volcano, c => c.VolcanoItems, (c, v) => c.VolcanoItems = v);
        Number("volcano-target-floor", c => c.VolcanoTargetFloor, (c, v) => c.VolcanoTargetFloor = v,
            10, min: 1, tooltip: "volcano-target-floor-tip");

        string Label(string key) => helper.Translation.Get($"config.{key}");
        string Tooltip(string key) => helper.Translation.Get($"config.{key}").UsePlaceholder(false).ToString() ?? "";
        void PageLink(string key) => api.AddPageLink(manifest, key, () => helper.Translation.Get($"page.{key}"));
        void Page(string key) => api.AddPage(manifest, key, () => helper.Translation.Get($"page.{key}"));
        // GMCM saves cached controls from all pages, including when saving through its global keybind menu.
        bool ChangedHere(string key) => edits.Value is { } edit
            && ReferenceEquals(edit.Menu, ConfigItemOptions.ActiveMenu()) && edit.Fields.Contains(key);
        void SaveNightProtection(string text)
        {
            if (NightProtection.TryParse(text, out int? time))
                current().NightProtectionTime = time;
            else
                monitor.Log(Label("night-protection-invalid"), LogLevel.Warn);
        }
        void Section(string key) => api.AddSectionTitle(manifest, () => helper.Translation.Get($"group.{key}"));
        void Number(string key, Func<ModConfig, int> get, Action<ModConfig, int> set, int max, int min = 0,
            string? tooltip = null)
        {
            items.AddText(() => Label(key), NumberTooltip, () => get(current()).ToString(CultureInfo.InvariantCulture), SaveNumber);

            string NumberTooltip()
            {
                string range = helper.Translation.Get("config.integer-tip", new { Min = min, Max = max });
                return tooltip is null ? range : $"{Tooltip(tooltip)}\n{range}";
            }

            void SaveNumber(string text)
            {
                if (int.TryParse(text.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out int value)
                    && value >= min && value <= max)
                {
                    set(current(), value);
                    return;
                }

                monitor.Log(helper.Translation.Get("config.integer-invalid",
                    new { Option = Label(key), Min = min, Max = max, Amount = get(current()).ToString(CultureInfo.InvariantCulture) }), LogLevel.Warn);
            }
        }
        void Toggle(string key, Func<ModConfig, bool> get, Action<ModConfig, bool> set, string? tip = null) =>
            api.AddBoolOption(manifest, () => get(current()), value =>
            {
                if (ChangedHere(key))
                    set(current(), value);
            }, () => Label(key),
                tip is null ? null : () => Tooltip(tip), fieldId: key);
        void Keybind(string key, Func<ModConfig, KeybindList> get, Action<ModConfig, KeybindList> set) =>
            api.AddKeybindList(manifest, () => get(current()), value =>
            {
                if (ChangedHere(key))
                    set(current(), value);
            }, () => Label(key), fieldId: key);
        void Items(string key, string tip, ConfigItemKind kind, Func<ModConfig, string[]> get, Action<ModConfig, string[]> set) =>
            items.Add(kind, () => Label(key), () => Tooltip(tip), () => get(current()), value => set(current(), value));
        void ItemPolicy(LootCatalogScene scene, Func<ModConfig, Dictionary<string, ItemHandling>> get,
            Action<ModConfig, Dictionary<string, ItemHandling>> set) =>
            items.AddItemPolicy(scene, () => Label("item-policy"), () => Tooltip("item-policy-tip"),
                () => get(current()), value => set(current(), value));
        void Values(string key, Func<ModConfig, Dictionary<string, int>> get,
            Action<ModConfig, Dictionary<string, int>> set, string[] fixedItems) =>
            items.AddPrices(() => Label(key), () => Tooltip($"{key}-tip"), () => get(current()),
                value => set(current(), value), fixedItems);
    }

    internal static void Validate(ModConfig config, ITranslationHelper translation)
    {
        if (!NightProtection.IsValid(config.NightProtectionTime))
            throw new InvalidDataException(translation.Get("validation.night-protection"));

        if (config.AdaptiveFloorWindowSize is < 1 or > OpeningThresholdOptions.MaxWindowSize
            || config.AdaptiveFloorMinimumSamples is < 1 or > OpeningThresholdOptions.MaxWindowSize
            || config.AdaptiveFloorMaxIncreasePercent < 0)
            throw new InvalidDataException(translation.Get("validation.adaptive-threshold", new { Max = OpeningThresholdOptions.MaxWindowSize }));

        if (config.MaxPendingExplosions is < 1 or > ModConfig.MaximumPendingExplosions)
            throw new InvalidDataException(translation.Get("validation.pending-explosions", new { Max = ModConfig.MaximumPendingExplosions }));

        if (config.ExplosiveShotRangeTiles is < ModConfig.MinimumExplosiveShotRangeTiles or > ModConfig.MaximumExplosiveShotRangeTiles)
            throw new InvalidDataException(translation.Get("validation.shot-range", new
            {
                Min = ModConfig.MinimumExplosiveShotRangeTiles, Max = ModConfig.MaximumExplosiveShotRangeTiles
            }));

        if (config.SingleDescent is null || config.ContinuousDescent is null
            || config.ItemValues is null || config.BombCosts is null || config.BombMinimumNet is null
            || config.SkullCavernItems is null || config.MinesItems is null || config.VolcanoItems is null || config.HealingItemIds is null
            || config.WeaponIds is null || config.FoodBuffItemIds is null || config.DrinkBuffItemIds is null
            || config.DebuffRemedyItemIds is null || config.PriorityMonsterNames is null)
            throw new InvalidDataException(translation.Get("validation.missing-values"));

        if (config.SkullCavernItems.Concat(config.MinesItems).Concat(config.VolcanoItems).Any(entry =>
            !IsQualifiedId(entry.Key) || !Enum.IsDefined(entry.Value)
            || entry.Value != ItemHandling.Priority && !ConfigItemPicker.CanTrackHarvest(entry.Key)))
            throw new InvalidDataException(translation.Get("validation.item-policy"));

        if (config.PriorityMonsterNames.Any(string.IsNullOrWhiteSpace)
            || config.PriorityMonsterNames.Distinct(StringComparer.Ordinal).Count() != config.PriorityMonsterNames.Length)
            throw new InvalidDataException(translation.Get("validation.priority-monsters"));

        if (config.MinesTargetFloor is < 1 or > StardewValley.Locations.MineShaft.bottomOfMineLevel)
            throw new InvalidDataException(translation.Get("validation.mines-target-floor"));

        if (config.VolcanoTargetFloor is < 1 or > 10)
            throw new InvalidDataException(translation.Get("validation.volcano-target-floor"));

        if (config.DescendFirstDepth < 0 || config.StairDetourLimit < 0 || config.ShaftDetourPerFloor < 0 || config.ShaftMinimumHealth < 1
            || config.TreasureShaftAttempts < 0 || config.FloorMinimumNet < 0
            || config.MiningTimeValuePerSecond < 0
            || config.BombsPerFloor < 0 || config.MinimumBombHealth < 1 || config.FindExitAttempts < 0
            || config.FindExitBombMinimumStones < 1 || config.PickupDetourLimit < 0
            || config.HealBelowHealth < 1 || config.BuffRefreshSeconds is < 0 or > 600
            || config.ItemValues.Values.Any(value => value is < 0)
            || config.BombCosts.Values.Concat(config.BombMinimumNet.Values).Any(value => value < 0))
            throw new InvalidDataException(translation.Get("validation.numeric-values"));

        // Older config files could contain any positive Int32 for these settings.
        config.DescendFirstDepth = Math.Min(config.DescendFirstDepth, ModConfig.MaximumPriorityDepth);
        config.StairDetourLimit = Math.Min(config.StairDetourLimit, ModConfig.MaximumDetourTiles);
        config.ShaftDetourPerFloor = Math.Min(config.ShaftDetourPerFloor, ModConfig.MaximumDetourTiles);
        config.PickupDetourLimit = Math.Min(config.PickupDetourLimit, ModConfig.MaximumDetourTiles);
        config.ShaftMinimumHealth = Math.Min(config.ShaftMinimumHealth, ModConfig.MaximumHealth);
        config.MinimumBombHealth = Math.Min(config.MinimumBombHealth, ModConfig.MaximumHealth);
        config.HealBelowHealth = Math.Min(config.HealBelowHealth, ModConfig.MaximumHealth);
        config.TreasureShaftAttempts = Math.Min(config.TreasureShaftAttempts, ModConfig.MaximumActionCount);
        config.BombsPerFloor = Math.Min(config.BombsPerFloor, ModConfig.MaximumActionCount);
        config.FindExitAttempts = Math.Min(config.FindExitAttempts, ModConfig.MaximumActionCount);
        config.FindExitBombMinimumStones = Math.Min(config.FindExitBombMinimumStones, ModConfig.MaximumActionCount);
        config.AdaptiveFloorMaxIncreasePercent = Math.Min(config.AdaptiveFloorMaxIncreasePercent, ModConfig.MaximumAdaptiveIncreasePercent);
        config.FloorMinimumNet = Math.Min(config.FloorMinimumNet, ModConfig.MaximumGold);
        config.MiningTimeValuePerSecond = Math.Min(config.MiningTimeValuePerSecond, ModConfig.MaximumGold);

        foreach (var (id, _) in config.ItemValues.Where(entry => entry.Value > ModConfig.MaximumGold).ToArray())
            config.ItemValues[id] = ModConfig.MaximumGold;
        LimitBlastValues(config.BombCosts);
        LimitBlastValues(config.BombMinimumNet);

        static void LimitBlastValues(Dictionary<string, int> values)
        {
            foreach (var (id, _) in values.Where(entry => entry.Value > ModConfig.MaximumGold).ToArray())
                values[id] = ModConfig.MaximumGold;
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

public interface IGenericModConfigMenuApi
{
    void Register(IManifest mod, Action reset, Action save, bool titleScreenOnly = false);
    void AddPage(IManifest mod, string pageId, Func<string>? pageTitle = null);
    void AddPageLink(IManifest mod, string pageId, Func<string> text, Func<string>? tooltip = null);
    void AddSectionTitle(IManifest mod, Func<string> text, Func<string>? tooltip = null);
    void AddBoolOption(IManifest mod, Func<bool> getValue, Action<bool> setValue, Func<string> name,
        Func<string>? tooltip = null, string? fieldId = null);
    void AddKeybindList(IManifest mod, Func<KeybindList> getValue, Action<KeybindList> setValue, Func<string> name,
        Func<string>? tooltip = null, string? fieldId = null);
    void AddComplexOption(IManifest mod, Func<string> name, Action<SpriteBatch, Vector2> draw, Func<string>? tooltip = null,
        Action? beforeMenuOpened = null, Action? beforeSave = null, Action? afterSave = null, Action? beforeReset = null,
        Action? afterReset = null, Action? beforeMenuClosed = null, Func<int>? height = null, string? fieldId = null);
    void OnFieldChanged(IManifest mod, Action<string, object> onChange);
    bool TryGetCurrentMenu(out IManifest mod, out string page);
}
