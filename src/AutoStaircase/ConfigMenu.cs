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
        var edits = new PerScreen<(bool InOwnMenu, IClickableMenu? Menu, HashSet<string> Fields)?>();
        bool IsOwnConfigMenu() => api.TryGetCurrentMenu(out IManifest mod, out _) && mod?.UniqueID == manifest.UniqueID;

        helper.Events.GameLoop.UpdateTicking += (_, _) =>
        {
            if (edits.Value is not { } edit)
                return;

            IClickableMenu? active = ConfigItemOptions.ActiveMenu();
            if (edit.InOwnMenu)
            {
                if (!IsOwnConfigMenu() && active is not ConfigItemPicker)
                    edits.Value = null;
            }
            else if (!ReferenceEquals(edit.Menu, active))
            {
                edits.Value = null;
            }
        };

        api.Register(manifest, () =>
        {
            edits.Value = null;
            reset();
        }, () =>
        {
            ModConfig config = current();
            config.Validate(helper.Translation);
            helper.WriteConfig(config);
            edits.Value = null;
        });
        api.OnFieldChanged(manifest, (key, value) =>
        {
            if (value is not (bool or int or string or KeybindList) || ConfigItemOptions.ActiveMenu() is not { } menu)
                return;

            bool inOwnMenu = IsOwnConfigMenu();
            if (edits.Value is not { } edit
                || edit.InOwnMenu != inOwnMenu
                || (!inOwnMenu && !ReferenceEquals(edit.Menu, menu)))
            {
                edits.Value = edit = (inOwnMenu, inOwnMenu ? null : menu, new HashSet<string>(StringComparer.Ordinal));
            }
            edit.Fields.Add(key);
        });

        Section("general");
        PageLink("basic");
        PageLink("daily");
        PageLink("strategy");
        PageLink("survival");
        PageLink("loot");
        PageLink("techniques");

        Section("areas");
        PageLink("skull-cavern");
        PageLink("mines");
        PageLink("volcano");

        Page("basic");
        Section("controls");
        Toggle("enabled", c => c.Enabled, (c, v) => c.Enabled = v);
        Keybind("single-descent", c => c.SingleDescent, (c, v) => c.SingleDescent = v);
        Keybind("continuous-descent", c => c.ContinuousDescent, (c, v) => c.ContinuousDescent = v);
        Toggle("pause-on-stop", c => c.PauseOnAutomaticStop, (c, v) => c.PauseOnAutomaticStop = v);
        items.AddText(() => Label("night-protection"), () => Tooltip("night-protection-tip"),
            () => NightProtection.Format(current().NightProtectionTime), SaveNightProtection, limit: 5);

        Page("daily");
        Section("daily");
        Toggle("daily-self-defense", c => c.DailySelfDefense, (c, v) => c.DailySelfDefense = v, "daily-self-defense-tip");
        Toggle("daily-healing", c => c.DailyHealing, (c, v) => c.DailyHealing = v, "daily-healing-tip");
        Toggle("daily-food-buff", c => c.DailyFoodBuff, (c, v) => c.DailyFoodBuff = v, "daily-food-buff-tip");
        Toggle("daily-drink-buff", c => c.DailyDrinkBuff, (c, v) => c.DailyDrinkBuff = v, "daily-drink-buff-tip");
        Toggle("daily-debuff-remedy", c => c.DailyDebuffRemedy, (c, v) => c.DailyDebuffRemedy = v, "daily-debuff-remedy-tip");
        Toggle("daily-projectile-defense", c => c.DailyProjectileDefense, (c, v) => c.DailyProjectileDefense = v, "daily-projectile-defense-tip");

        Page("strategy");
        Section("strategy");
        string[] goalValues = Enum.GetNames<MiningGoal>();
        api.AddTextOption(manifest,
            getValue: () => current().Goal.ToString(),
            setValue: value =>
            {
                if (ChangedHere("goal") && Enum.TryParse(value, out MiningGoal parsed) && Enum.IsDefined(parsed))
                    current().Goal = parsed;
            },
            name: () => Label("goal"),
            tooltip: () => Tooltip("goal-tip"),
            allowedValues: goalValues,
            formatAllowedValue: value => helper.Translation.Get($"config.goal.{value}"),
            fieldId: "goal");
        void Preference(string key, Func<ModConfig, int> get, Action<ModConfig, int> set, int min, int max) =>
            api.AddNumberOption(manifest,
                getValue: () => get(current()),
                setValue: value =>
                {
                    if (ChangedHere(key))
                        set(current(), Math.Clamp(value, min, max));
                },
                name: () => Label(key),
                tooltip: () => Tooltip(key + "-tip"),
                min: min,
                max: max,
                interval: 1,
                formatValue: value => value > 0 ? $"+{value}" : value.ToString(CultureInfo.InvariantCulture),
                fieldId: key);
        Preference("aggressiveness", c => c.Aggressiveness, (c, v) => c.Aggressiveness = v,
            ModConfig.MinimumAggressiveness, ModConfig.MaximumAggressiveness);
        Preference("time-preference", c => c.TimePreference, (c, v) => c.TimePreference = v,
            TimeCost.Minimum, TimeCost.Maximum);
        Toggle("diagonal-movement", c => c.DiagonalMovement, (c, v) => c.DiagonalMovement = v, "diagonal-movement-tip");

        Section("descent");
        Toggle("collect-treasure", c => c.AutoCollectTreasure, (c, v) => c.AutoCollectTreasure = v, "collect-treasure-tip");
        Toggle("prefer-infested-staircase", c => c.PreferInfestedStaircase, (c, v) => c.PreferInfestedStaircase = v,
            "prefer-infested-staircase-tip");
        Number("exit-attempts", c => c.FindExitAttempts, (c, v) => c.FindExitAttempts = v, ModConfig.MaximumActionCount);

        Section("blasting");
        Number("bombs-per-floor", c => c.BombsPerFloor, (c, v) => c.BombsPerFloor = v,
            ModConfig.MaximumActionCount, tooltip: "bombs-per-floor-tip");
        Number("pending-explosions", c => c.MaxPendingExplosions, (c, v) => c.MaxPendingExplosions = v,
            ModConfig.MaximumPendingExplosions, min: ModConfig.MinimumPendingExplosions, tooltip: "pending-explosions-tip");
        Number("minimum-bomb-health", c => c.MinimumBombHealth, (c, v) => c.MinimumBombHealth = v,
            ModConfig.MaximumHealth, min: ModConfig.MinimumHealth);
        Toggle("allow-tank-bombs", c => c.AllowTankBombs, (c, v) => c.AllowTankBombs = v, "allow-tank-bombs-tip");

        Page("survival");
        Section("healing");
        Number("heal-below", c => c.HealBelowHealth, (c, v) => c.HealBelowHealth = v,
            ModConfig.MaximumHealth, min: ModConfig.MinimumHealth);
        Items("healing-items", "healing-items-tip", ConfigItemKind.Healing, c => c.HealingItemIds, (c, v) => c.HealingItemIds = v);
        Toggle("heal-before-risky-actions", c => c.HealBeforeRiskyActions, (c, v) => c.HealBeforeRiskyActions = v,
            "heal-before-risky-actions-tip");

        Section("buffs");
        Items("food-buff", "buff-items-tip", ConfigItemKind.BuffFood, c => c.FoodBuffItemIds, (c, v) => c.FoodBuffItemIds = v);
        Items("drink-buff", "buff-items-tip", ConfigItemKind.BuffDrink, c => c.DrinkBuffItemIds, (c, v) => c.DrinkBuffItemIds = v);
        Number("buff-refresh", c => c.BuffRefreshSeconds, (c, v) => c.BuffRefreshSeconds = v, max: ModConfig.MaximumBuffRefreshSeconds);
        Toggle("restore-buff", c => c.RestoreBuffAfterHealing, (c, v) => c.RestoreBuffAfterHealing = v);

        Section("remedies");
        Toggle("clear-nausea-for-healing", c => c.ClearNauseaForHealing, (c, v) => c.ClearNauseaForHealing = v,
            "clear-nausea-for-healing-tip");
        Toggle("clear-nausea-for-buffs", c => c.ClearNauseaForBuffs, (c, v) => c.ClearNauseaForBuffs = v,
            "clear-nausea-for-buffs-tip");
        Toggle("clear-curable-debuffs", c => c.ClearCurableDebuffs, (c, v) => c.ClearCurableDebuffs = v,
            "clear-curable-debuffs-tip");
        Items("debuff-remedies", "debuff-remedies-tip", ConfigItemKind.DebuffRemedy,
            c => c.DebuffRemedyItemIds, (c, v) => c.DebuffRemedyItemIds = v);

        Section("combat");
        Items("weapon", "weapon-tip", ConfigItemKind.Weapon, c => c.WeaponIds, (c, v) => c.WeaponIds = v);
        Toggle("prioritize-special-slimes", c => c.PrioritizeSpecialSlimes, (c, v) => c.PrioritizeSpecialSlimes = v,
            "prioritize-special-slimes-tip");
        Items("priority-monsters", "priority-monsters-tip", ConfigItemKind.Monster,
            c => c.PriorityMonsterNames, (c, v) => c.PriorityMonsterNames = v);
        Toggle("weapon-special-switch", c => c.SwitchWeaponsForSpecials, (c, v) => c.SwitchWeaponsForSpecials = v,
            "weapon-special-switch-tip");

        Page("loot");
        Section("equipment");
        Toggle("auto-switch-mining-rings", c => c.AutoSwitchMiningRings, (c, v) => c.AutoSwitchMiningRings = v,
            "auto-switch-mining-rings-tip");

        Section("values");
        items.AddItemValues(() => Label("item-values"), () => Tooltip("item-values-tip"),
            () => current().ItemValues, value => current().ItemValues = value);
        Values("bomb-costs", c => c.BombCosts, (c, v) => c.BombCosts = v, ModConfig.BombIds.ToArray());
        Number("staircase-cost", c => c.StaircaseCost, (c, v) => c.StaircaseCost = v,
            ModConfig.MaximumGold, tooltip: "staircase-cost-tip");

        Page("techniques");
        Section("techniques");
        Toggle("cancel-melee-recovery", c => c.CancelMeleeRecovery, (c, v) => c.CancelMeleeRecovery = v,
            "cancel-melee-recovery-tip");
        Toggle("cancel-pickaxe-recovery", c => c.CancelPickaxeRecovery, (c, v) => c.CancelPickaxeRecovery = v,
            "cancel-pickaxe-recovery-tip");
        Toggle("pause-while-pulling-loot", c => c.PauseWhilePullingLoot, (c, v) => c.PauseWhilePullingLoot = v,
            "pause-while-pulling-loot-tip");

        Section("multiplayer");
        Toggle("allow-multiplayer-inventory-pause", c => c.AllowMultiplayerInventoryPause,
            (c, v) => c.AllowMultiplayerInventoryPause = v, "allow-multiplayer-inventory-pause-tip");
        Toggle("multiplayer-trash-recovery", c => c.AllowMultiplayerTrashRecovery,
            (c, v) => c.AllowMultiplayerTrashRecovery = v, "multiplayer-trash-recovery-tip");

        Page("skull-cavern");
        Section("descent");
        Number("skull-cavern-target-floor", c => c.SkullCavernTargetFloor, (c, v) => c.SkullCavernTargetFloor = v,
            ModConfig.MaximumSkullCavernTargetFloor, min: ModConfig.MinimumSkullCavernTargetFloor,
            tooltip: "skull-cavern-target-floor-tip");
        Number("descend-first-depth", c => c.DescendFirstDepth, (c, v) => c.DescendFirstDepth = v,
            ModConfig.MaximumPriorityDepth, tooltip: "descend-first-depth-tip");
        Toggle("auto-shafts", c => c.AutoShafts, (c, v) => c.AutoShafts = v);
        Number("shaft-health", c => c.ShaftMinimumHealth, (c, v) => c.ShaftMinimumHealth = v,
            ModConfig.MaximumHealth, min: ModConfig.MinimumHealth);

        Section("treasure");
        Toggle("skip-treasure-floors", c => c.SkipTreasureFloors, (c, v) => c.SkipTreasureFloors = v,
            "skip-treasure-floors-tip");
        Toggle("search-treasure-shafts", c => c.SearchTreasureShafts, (c, v) => c.SearchTreasureShafts = v, "search-treasure-shafts-tip");
        Number("treasure-shaft-attempts", c => c.TreasureShaftAttempts, (c, v) => c.TreasureShaftAttempts = v,
            ModConfig.MaximumActionCount);

        Section("techniques");
        Toggle("fast-staircases", c => c.FastStaircases, (c, v) => c.FastStaircases = v, "fast-staircases-tip");
        Toggle("predict-shaft-depth", c => c.PredictShaftDepth, (c, v) => c.PredictShaftDepth = v,
            "predict-shaft-depth-tip");
        Toggle("predict-stone-exit", c => c.PredictStoneExit, (c, v) => c.PredictStoneExit = v,
            "predict-stone-exit-tip");

        ItemPolicy(LootCatalogScene.SkullCavern, c => c.SkullCavernItems, (c, v) => c.SkullCavernItems = v);

        Page("mines");
        Number("mines-target-floor", c => c.MinesTargetFloor, (c, v) => c.MinesTargetFloor = v,
            ModConfig.MaximumMinesTargetFloor, min: ModConfig.MinimumMinesTargetFloor, tooltip: "mines-target-floor-tip");

        ItemPolicy(LootCatalogScene.Mines, c => c.MinesItems, (c, v) => c.MinesItems = v);

        Page("volcano");
        Number("volcano-target-floor", c => c.VolcanoTargetFloor, (c, v) => c.VolcanoTargetFloor = v,
            ModConfig.MaximumVolcanoTargetFloor, min: ModConfig.MinimumVolcanoTargetFloor, tooltip: "volcano-target-floor-tip");

        ItemPolicy(LootCatalogScene.Volcano, c => c.VolcanoItems, (c, v) => c.VolcanoItems = v);

        string Label(string key) => helper.Translation.Get($"config.{key}");
        string Tooltip(string key) => helper.Translation.Get($"config.{key}").UsePlaceholder(false).ToString() ?? "";
        void PageLink(string key) => api.AddPageLink(manifest, key, () => helper.Translation.Get($"page.{key}"));
        void Page(string key) => api.AddPage(manifest, key, () => helper.Translation.Get($"page.{key}"));
        // GMCM saves cached controls from all pages, including when saving through its global keybind menu.
        bool ChangedHere(string key)
        {
            if (edits.Value is not { } edit || !edit.Fields.Contains(key))
                return false;

            return edit.InOwnMenu
                ? IsOwnConfigMenu()
                : ReferenceEquals(edit.Menu, ConfigItemOptions.ActiveMenu());
        }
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
                NumberStyles styles = min < 0 ? NumberStyles.AllowLeadingSign : NumberStyles.None;
                if (int.TryParse(text.Trim(), styles, CultureInfo.InvariantCulture, out int value)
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

    internal static void Validate(ModConfig config, ITranslationHelper translation) => config.Validate(translation);
}

public interface IGenericModConfigMenuApi
{
    void Register(IManifest mod, Action reset, Action save, bool titleScreenOnly = false);
    void AddPage(IManifest mod, string pageId, Func<string>? pageTitle = null);
    void AddPageLink(IManifest mod, string pageId, Func<string> text, Func<string>? tooltip = null);
    void AddSectionTitle(IManifest mod, Func<string> text, Func<string>? tooltip = null);
    void AddBoolOption(IManifest mod, Func<bool> getValue, Action<bool> setValue, Func<string> name,
        Func<string>? tooltip = null, string? fieldId = null);
    void AddNumberOption(IManifest mod, Func<int> getValue, Action<int> setValue, Func<string> name,
        Func<string>? tooltip = null, int? min = null, int? max = null, int? interval = null,
        Func<int, string>? formatValue = null, string? fieldId = null);
    void AddTextOption(IManifest mod, Func<string> getValue, Action<string> setValue, Func<string> name,
        Func<string>? tooltip = null, string[]? allowedValues = null,
        Func<string, string>? formatAllowedValue = null, string? fieldId = null);
    void AddKeybindList(IManifest mod, Func<KeybindList> getValue, Action<KeybindList> setValue, Func<string> name,
        Func<string>? tooltip = null, string? fieldId = null);
    void AddComplexOption(IManifest mod, Func<string> name, Action<SpriteBatch, Vector2> draw, Func<string>? tooltip = null,
        Action? beforeMenuOpened = null, Action? beforeSave = null, Action? afterSave = null, Action? beforeReset = null,
        Action? afterReset = null, Action? beforeMenuClosed = null, Func<int>? height = null, string? fieldId = null);
    void OnFieldChanged(IManifest mod, Action<string, object> onChange);
    bool TryGetCurrentMenu(out IManifest mod, out string page);
}
