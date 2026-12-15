using System.Globalization;
using StardewModdingAPI;
using StardewModdingAPI.Events;
using StardewValley;
using StardewValley.Enchantments;
using StardewValley.Locations;
using StardewValley.Menus;
using StardewValley.Objects;
using StardewValley.Tools;

namespace AutoStaircase.QuickTest;

public sealed class ModEntry : Mod
{
    // Isolated, single-screen test adapters only. Resolve the controller used by the public API.
    internal static object CurrentController(IModHelper helper)
    {
        object status = helper.ModRegistry.GetApi("unlikely.AutoStaircase")!;
        object mod = helper.Reflection.GetField<Func<bool>>(status, "startContinuous").GetValue().Target!;
        object runs = helper.Reflection.GetField<object>(mod, "runs").GetValue();
        return runs.GetType().GetProperty("Value")!.GetValue(runs)!;
    }

    private enum Preset { Basic, Dangerous, Extreme, FullDay }
    private enum LaunchStep { CreateFarm, PrepareFarm, OpenBackpack, Done }

    private const int FirstSkullCavernLevel = MineShaft.bottomOfMineLevel + 1;
    private const int DeepSkullCavernLevel = MineShaft.bottomOfMineLevel + 101;
    private const int ExtremeSkullCavernLevel = MineShaft.bottomOfMineLevel + 1999;
    // Placing and using a staircase in one update adds no clock time. An in-reach
    // existing ladder adds one 16 ms selection update. Budget that update on every
    // floor plus 10%: 1,998 × 16 × 1.10 / 900 is about 39 in-game minutes.
    private const int ExtremeStartTime = 640;
    private const int SkullCavernArea = 121;
    private const string DangerousCavernRule = "SC_HARD";
    private const string IridiumBandId = "527";
    private const string GalaxySwordId = "(W)4";
    private const string SpeedCommand = "autostaircase_test_speed";

    private static readonly (string Id, int Count, int? Quality)[] Kit =
    [
        ("(BC)71", 120, null), // Staircase
        ("(O)287", 40, null),  // Bomb
        ("(O)288", 15, null),  // Mega Bomb
        ("(W)33", 1, null),    // Master Slingshot
        ("(O)441", 120, null), // Explosive Ammo
        ("(O)390", 80, null),  // Stone
        ("(O)424", 40, null),  // Cheese
        ("(O)226", 12, null),  // Spicy Eel
        ("(O)253", 12, null)   // Triple Shot Espresso
    ];

    private LaunchStep launchStep = LaunchStep.CreateFarm;
    private Preset startupPreset;
    private Preset? pendingCavernEntry;
    private BenchmarkRunner? benchmark;
    private CoopProbe? coopProbe;
    private WateringProbe? wateringProbe;
    private PickaxeProbe? pickaxeProbe;
    private SlingshotProbe? slingshotProbe;
    private StaircaseProbe? staircaseProbe;
    private TrashProbe? trashProbe;
    private HandoffProbe? handoffProbe;
    private GamePadProbe? padProbe;
    private DailyProbe? dailyProbe;

    public override void Entry(IModHelper helper)
    {
        string? profile = Environment.GetEnvironmentVariable("AUTOSTAIRCASE_QUICKTEST_PROFILE");
        if (profile is null || !Path.IsPathFullyQualified(profile)
            || Path.TrimEndingDirectorySeparator(Path.GetFullPath(Constants.SavesPath))
                != Path.GetFullPath(Path.Combine(profile, "config", "StardewValley", "Saves")))
        {
            Monitor.Log(helper.Translation.Get("status.isolated-launch-required"), LogLevel.Info);
            return;
        }

        QuickTestConfig config = helper.ReadConfig<QuickTestConfig>();
        benchmark = BenchmarkRunner.TryCreateFromEnvironment(helper, Monitor);
        string? trashMode = Environment.GetEnvironmentVariable("AUTOSTAIRCASE_TRASH_PROBE");
        string? handoffMode = Environment.GetEnvironmentVariable("AUTOSTAIRCASE_HANDOFF_PROBE");
        string? dailyMode = Environment.GetEnvironmentVariable("AUTOSTAIRCASE_DAILY_PROBE");
        string? coop = Environment.GetEnvironmentVariable("AUTOSTAIRCASE_COOP_PROBE");
        if (benchmark is null && coop is "host" or "guest")
        {
            coopProbe = new CoopProbe(helper, Monitor, coop == "host");
            config.StartExtreme = false;
        }
        else if (benchmark is null && trashMode is "1" or "production" or "missing" or "unexpected" or "pickup" or "hold" or "takeover")
        {
            trashProbe = new TrashProbe(helper, Monitor, trashMode);
            config.StartExtreme = false;
        }
        else if (benchmark is null && handoffMode is "stairs" or "shaft")
        {
            staircaseProbe = new StaircaseProbe(helper, Monitor, handoffMode == "shaft");
            config.StartExtreme = false;
        }
        else if (benchmark is null && handoffMode == "water")
        {
            wateringProbe = new WateringProbe(helper, Monitor);
            config.StartExtreme = false;
        }
        else if (benchmark is null && handoffMode is "shot" or "shot-legacy")
        {
            slingshotProbe = new SlingshotProbe(helper, Monitor, handoffMode == "shot-legacy");
            config.StartExtreme = false;
        }
        else if (benchmark is null && handoffMode == "pickaxe")
        {
            pickaxeProbe = new PickaxeProbe(helper, Monitor);
            config.StartExtreme = false;
        }
        else if (benchmark is null && handoffMode == "pad")
        {
            padProbe = new GamePadProbe(helper, Monitor);
            config.StartExtreme = false;
        }
        else if (benchmark is null && handoffMode is "1" or "input" or "receipt")
        {
            handoffProbe = new HandoffProbe(helper, Monitor, handoffMode == "receipt");
            if (handoffMode == "input")
                handoffProbe.EnableInputProbe();
            config.StartExtreme = false;
        }
        else if (benchmark is null && dailyMode is "1" or "interrupt" or "switch")
        {
            dailyProbe = new DailyProbe(helper, Monitor, dailyMode);
            config.StartExtreme = false;
        }
        TurboCompatibility.BenchmarkActive = coopProbe is not null || wateringProbe is not null || pickaxeProbe is not null || slingshotProbe is not null || staircaseProbe is not null
            || benchmark is not null || trashProbe is not null || handoffProbe is not null || padProbe is not null || dailyProbe is not null;
        TurboCompatibility.BackgroundBenchmarkActive = benchmark is { BackgroundMode: true };
        if (benchmark is not null)
        {
            startupPreset = benchmark.Scenario switch
            {
                BenchmarkScenario.SkullExtreme => Preset.Extreme,
                BenchmarkScenario.SkullFullDay => Preset.FullDay,
                _ => Preset.Basic
            };
            if (benchmark.TurboSpeedOverride is double turboOverride)
            {
                config.StartExtreme = true;
                config.DescentSpeed = turboOverride;
                config.MiningSpeed = turboOverride;
            }
        }
        else
        {
            startupPreset = config.StartExtreme ? Preset.Extreme : Preset.Dangerous;
        }
        if (config.StartExtreme)
        {
            if ((config.DescentSpeed is double descent && !QuickTestConfig.IsValidSpeed(descent))
                || (config.MiningSpeed is double mining && !QuickTestConfig.IsValidSpeed(mining)))
            {
                Monitor.Log(helper.Translation.Get("speed.invalid-config", new { Command = SpeedCommand }), LogLevel.Warn);
                config.DescentSpeed = config.MiningSpeed = null;
            }
            helper.ConsoleCommands.Add(SpeedCommand, helper.Translation.Get("command.speed", new { Command = SpeedCommand }),
                (_, args) => SetPhaseSpeeds(config, args));
        }
        helper.Events.GameLoop.GameLaunched += (_, _) =>
        {
            TurboCompatibility.Apply(helper.ModRegistry, Monitor, helper.Translation, ModManifest.UniqueID, config);
            if (TurboCompatibility.BenchmarkActive && Game1.options is not null)
                Game1.options.pauseWhenOutOfFocus = false;
            benchmark?.OnGameLaunched();
        };
        helper.Events.GameLoop.ReturnedToTitle += (_, _) =>
        {
            launchStep = LaunchStep.Done;
            pendingCavernEntry = null;
        };
        helper.Events.GameLoop.DayStarted += (_, _) =>
        {
            if (TurboCompatibility.BenchmarkActive && Game1.options is not null)
                Game1.options.pauseWhenOutOfFocus = false;
        };
        helper.Events.GameLoop.UpdateTicking += (_, _) =>
        {
            if (launchStep == LaunchStep.PrepareFarm)
                wateringProbe?.Update(CanRunCommands() && !Game1.fadeToBlack);
            if (TurboCompatibility.BenchmarkActive && Game1.options is not null)
                Game1.options.pauseWhenOutOfFocus = false;
        };
        helper.Events.GameLoop.UpdateTicked += OnUpdateTicked;
        RegisterCommand(helper, "autostaircase_test_basic", "command.basic",
            () => ApplyPreset(Preset.Basic));
        RegisterCommand(helper, "autostaircase_test_dangerous", "command.dangerous",
            () => ApplyPreset(Preset.Dangerous));
        RegisterCommand(helper, "autostaircase_test_extreme", "command.extreme",
            () => ApplyPreset(Preset.Extreme));
        RegisterCommand(helper, "autostaircase_test_reward", "command.reward",
            () => Game1.enterMine(MineShaft.bottomOfMineLevel + 200));
        RegisterCommand(helper, "autostaircase_test_mining", "command.mining",
            () => Game1.enterMine(DeepSkullCavernLevel));
    }

    private void SetPhaseSpeeds(QuickTestConfig config, string[] args)
    {
        if (args.Length == 1 && string.Equals(args[0], "off", StringComparison.OrdinalIgnoreCase))
            config.DescentSpeed = config.MiningSpeed = null;
        else if (args.Length == 2 && TryParseSpeed(args[0], out double descent) && TryParseSpeed(args[1], out double mining))
        {
            config.DescentSpeed = descent;
            config.MiningSpeed = mining;
        }
        else
        {
            Monitor.Log(Helper.Translation.Get("speed.usage", new { Command = SpeedCommand }), LogLevel.Warn);
            return;
        }

        Helper.WriteConfig(config);
        Monitor.Log(config.DescentSpeed is double activeDescent
            ? Helper.Translation.Get("speed.enabled", new
            {
                Descent = activeDescent.ToString("g", CultureInfo.InvariantCulture),
                Mining = config.MiningSpeed?.ToString("g", CultureInfo.InvariantCulture)
            })
            : Helper.Translation.Get("speed.disabled"), LogLevel.Info);

        static bool TryParseSpeed(string text, out double speed) =>
            double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out speed)
            && QuickTestConfig.IsValidSpeed(speed);
    }

    private void RegisterCommand(IModHelper helper, string command, string helpKey, Action run)
    {
        helper.ConsoleCommands.Add(command, helper.Translation.Get(helpKey), (_, _) =>
        {
            if (launchStep != LaunchStep.Done || !CanRunCommands() || pendingCavernEntry is not null)
            {
                Monitor.Log(helper.Translation.Get("status.commands-unavailable"), LogLevel.Warn);
                return;
            }
            run();
        });
    }

    private static bool CanRunCommands() => Context.IsWorldReady && !Context.IsMultiplayer && Context.CanPlayerMove
        && !Game1.isWarping && !Game1.eventUp;

    private void OnUpdateTicked(object? sender, UpdateTickedEventArgs e)
    {
        if (TurboCompatibility.BenchmarkActive && Game1.options is not null)
            Game1.options.pauseWhenOutOfFocus = false;

        if (coopProbe is not null)
        {
            coopProbe.Update();
            return;
        }

        if (launchStep == LaunchStep.CreateFarm && Game1.activeClickableMenu is TitleMenu title && TitleMenu.subMenu is null)
        {
            launchStep = LaunchStep.PrepareFarm;
            if (slingshotProbe is { Legacy: true })
            {
                slingshotProbe.LoadFixture();
                return;
            }
            Game1.whichFarm = 0;
            Game1.player.Name = "QuickTest";
            Game1.player.farmName.Value = "Cavern Test";
            Game1.player.favoriteThing.Value = "Mining";
            title.createdNewCharacter(skipIntro: true);
            return;
        }

        if (staircaseProbe is not null)
        {
            staircaseProbe.Update(launchStep == LaunchStep.PrepareFarm && CanRunCommands() && !Game1.fadeToBlack);
            return;
        }
        if (wateringProbe is not null)
            return;
        if (slingshotProbe is not null)
        {
            slingshotProbe.Update(launchStep == LaunchStep.PrepareFarm && CanRunCommands() && !Game1.fadeToBlack);
            return;
        }
        if (pickaxeProbe is not null)
        {
            pickaxeProbe.Update(launchStep == LaunchStep.PrepareFarm && CanRunCommands() && !Game1.fadeToBlack);
            return;
        }
        if (dailyProbe is not null)
        {
            dailyProbe.Update(launchStep == LaunchStep.PrepareFarm && CanRunCommands() && !Game1.fadeToBlack);
            return;
        }
        if (padProbe is not null)
        {
            padProbe.Update(launchStep == LaunchStep.PrepareFarm && CanRunCommands() && !Game1.fadeToBlack);
            return;
        }
        if (handoffProbe is not null)
        {
            handoffProbe.Update(launchStep == LaunchStep.PrepareFarm && CanRunCommands() && !Game1.fadeToBlack);
            return;
        }
        if (trashProbe is not null)
        {
            trashProbe.Update(launchStep == LaunchStep.PrepareFarm && CanRunCommands() && !Game1.fadeToBlack);
            return;
        }

        if (launchStep == LaunchStep.Done)
            benchmark?.Update();

        if (!CanRunCommands())
            return;

        if (pendingCavernEntry is Preset preset)
        {
            pendingCavernEntry = null;
            EnterPresetCavern(preset);
        }
        else if (launchStep == LaunchStep.PrepareFarm)
        {
            LocalizedContentManager.CurrentLanguageCode = LocalizedContentManager.LanguageCode.zh;
            Farmer farmer = Game1.player;
            Item[] startingTools = farmer.Items.Where(item =>
                item?.QualifiedItemId is "(T)Axe" or "(T)Hoe" or "(T)WateringCan" or "(W)47").ToArray();
            foreach (Item tool in startingTools)
                farmer.removeItemFromInventory(tool);

            bool enterCavern = benchmark is null || benchmark.Scenario is BenchmarkScenario.SkullBasic or BenchmarkScenario.SkullExtreme or BenchmarkScenario.SkullFullDay;
            bool applied = ApplyPreset(startupPreset, enterCavern);
            if (applied && benchmark is not null)
            {
                benchmark.PrepareExtraEquipment(farmer);
                if (!enterCavern)
                    benchmark.EnterTargetLocation();
                launchStep = LaunchStep.Done;
            }
            else
            {
                launchStep = applied ? LaunchStep.OpenBackpack : LaunchStep.Done;
            }
        }
        else if (launchStep == LaunchStep.OpenBackpack && !Game1.fadeToBlack
            && Game1.currentLocation is MineShaft mine && mine.mineLevel == GetPresetLevel(startupPreset))
        {
            launchStep = LaunchStep.Done;
            Game1.activeClickableMenu = new GameMenu(GameMenu.inventoryTab);
        }
    }

    private bool ApplyPreset(Preset preset, bool enterCavern = true)
    {
        Farmer farmer = Game1.player;
        if (preset == Preset.FullDay)
        {
            FullDayKit.Apply(farmer);
            if (enterCavern)
                EnterPresetCavern(preset);
            return true;
        }

        bool extreme = preset == Preset.Extreme;
        if (preset == Preset.Basic && farmer.team.SpecialOrderRuleActive(DangerousCavernRule))
        {
            Monitor.Log(Helper.Translation.Get("status.basic-blocked-by-qi"), LogLevel.Warn);
            return false;
        }

        int capacity = Math.Max(farmer.MaxItems, Farmer.maxInventorySpace);
        Pickaxe? pickaxe = farmer.Items.Take(capacity).OfType<Pickaxe>()
            .OrderByDescending(tool => tool.UpgradeLevel).FirstOrDefault();
        Pickaxe? iridiumPickaxe = null;
        if (pickaxe is null || pickaxe.UpgradeLevel < Tool.iridium)
        {
            iridiumPickaxe = ItemRegistry.Create<Pickaxe>("(T)IridiumPickaxe");
        }

        var items = new List<Item>();
        foreach (var (id, count, quality) in extreme ? ExtremeKit.Supplies : Kit)
        {
            int countOwned = farmer.Items.GetById(id)
                .Where(item => quality is null || item.Quality == quality)
                .Sum(item => item.Stack);
            if (id == "(O)441")
            {
                countOwned += farmer.Items.OfType<Slingshot>()
                    .SelectMany(slingshot => slingshot.attachments)
                    .Where(ammo => ammo?.QualifiedItemId == id)
                    .Sum(ammo => ammo.Stack);
            }
            int missing = count - countOwned;
            while (missing > 0)
            {
                Item stack = ItemRegistry.Create(id, quality: quality ?? 0);
                stack.Stack = Math.Min(missing, stack.maximumStackSize());
                items.Add(stack);
                missing -= stack.Stack;
            }
        }
        if (pickaxe is null)
            items.Add(iridiumPickaxe!);

        var ringSlot = farmer.leftRing.Value is null ? farmer.leftRing : farmer.rightRing;
        Ring? bandToEquip = null;
        bool equipFromInventory = false;
        DangerousKit? advanced = preset == Preset.Basic ? null : new DangerousKit(farmer, extreme);
        MeleeWeapon weapon;
        if (advanced is not null)
        {
            weapon = advanced.Weapon;
            items.AddRange(advanced.ItemsForBackpack);
        }
        else if (farmer.Items.GetById(GalaxySwordId).OfType<MeleeWeapon>().FirstOrDefault() is { } existing)
        {
            weapon = existing;
        }
        else
        {
            weapon = ItemRegistry.Create<MeleeWeapon>(GalaxySwordId);
            items.Add(weapon);
        }

        if (advanced is null && !farmer.isWearingRing(IridiumBandId))
        {
            Ring? inventoryBand = farmer.Items.Take(capacity).OfType<Ring>()
                .FirstOrDefault(ring => ring.ItemId == IridiumBandId);
            Ring band = inventoryBand ?? ItemRegistry.Create<Ring>($"(O){IridiumBandId}");
            if (ringSlot.Value is null)
            {
                bandToEquip = band;
                equipFromInventory = inventoryBand is not null;
            }
            else if (inventoryBand is null)
                items.Add(band);
        }

        int freeSlots = capacity - farmer.Items.Take(capacity).Count(item => item is not null);
        if (equipFromInventory)
            freeSlots++;
        if (!CanFitKit(farmer, items, freeSlots))
        {
            string message = Helper.Translation.Get("status.kit-inventory-full");
            Monitor.Log(message, LogLevel.Warn);
            Game1.showRedMessage(message);
            return false;
        }

        farmer.increaseBackpackSize(capacity - farmer.MaxItems);
        if (bandToEquip is not null)
        {
            if (equipFromInventory)
                farmer.removeItemFromInventory(bandToEquip);
            farmer.Equip(bandToEquip, ringSlot);
        }
        if (pickaxe is not null && iridiumPickaxe is not null)
        {
            pickaxe.ItemId = iridiumPickaxe.ItemId;
            pickaxe.Name = iridiumPickaxe.Name;
            pickaxe.SetSpriteIndex(iridiumPickaxe.InitialParentTileIndex);
            pickaxe.IndexOfMenuItemView = iridiumPickaxe.IndexOfMenuItemView;
            pickaxe.UpgradeLevel = iridiumPickaxe.UpgradeLevel;
        }
        if (extreme)
        {
            Pickaxe extremePickaxe = pickaxe ?? iridiumPickaxe!;
            if (!extremePickaxe.hasEnchantmentOfType<SwiftToolEnchantment>())
                extremePickaxe.AddEnchantment(new SwiftToolEnchantment());
            ExtremeKit.UnlockAbilities(farmer);
        }
        else
            PrepareMiningProfession(farmer);

        advanced?.Equip();
        foreach (Item item in items)
        {
            if (farmer.addItemToInventory(item) is not null)
                throw new InvalidOperationException($"QuickTest could not add {item.QualifiedItemId} after checking inventory space.");
        }

        if (extreme)
            ExtremeKit.ApplyBlessings(farmer);
        farmer.CurrentToolIndex = farmer.Items.IndexOf(weapon);
        farmer.netItemStowed.Value = false;
        farmer.UpdateItemStow();
        if (enterCavern)
            EnterPresetCavern(preset);
        return true;
    }

    private void EnterPresetCavern(Preset preset)
    {
        bool dangerous = preset is Preset.Dangerous or Preset.Extreme;
        var team = Game1.player.team;
        // Vanilla applies the shrine and Qi challenge as separate difficulty levels.
        int difficulty = (dangerous ? 1 : 0) + (team.SpecialOrderRuleActive(DangerousCavernRule) ? 1 : 0);
        var world = Game1.netWorldState.Value;
        if (world.SkullCavesDifficulty != difficulty)
        {
            // Leave the live mine before disposing its cached map. Reenter on a later update.
            if (Game1.currentLocation is MineShaft current && current.getMineArea() == SkullCavernArea)
            {
                pendingCavernEntry = preset;
                Game1.warpFarmer("SkullCave", 3, 4, 2);
                return;
            }

            world.SkullCavesDifficulty = difficulty;
            MineShaft.activeMines.RemoveAll(mine =>
            {
                if (mine.getMineArea() != SkullCavernArea)
                    return false;
                mine.OnRemoved();
                return true;
            });
        }

        team.skullShrineActivated.Value = dangerous;
        team.toggleSkullShrineOvernight.Value = false;
        if (preset == Preset.Extreme && launchStep == LaunchStep.PrepareFarm)
        {
            Game1.timeOfDay = ExtremeStartTime;
            Game1.gameTimeInterval = 0;
        }
        int level = GetPresetLevel(preset);
        int displayFloor = level - MineShaft.bottomOfMineLevel;
        if (launchStep == LaunchStep.PrepareFarm)
            benchmark?.SeedWorld();
        Game1.enterMine(level);
        string presetName = Helper.Translation.Get(preset switch
        {
            Preset.Dangerous => "preset.dangerous",
            Preset.Extreme => "preset.extreme",
            _ => "preset.basic"
        });
        Game1.addHUDMessage(new HUDMessage(Helper.Translation.Get("status.preset-ready",
            new { Preset = presetName, Floor = displayFloor })));
        Monitor.Log(Helper.Translation.Get("status.preset-requested",
            new { Preset = presetName, Difficulty = difficulty, Floor = displayFloor }));
    }

    private static int GetPresetLevel(Preset preset) =>
        preset == Preset.Extreme ? ExtremeSkullCavernLevel : FirstSkullCavernLevel;

    private static void PrepareMiningProfession(Farmer farmer)
    {
        const int blacksmithLevel = 10;
        // The native XP and skill setters queue level-up menus, so set the completed skill directly.
        farmer.miningLevel.Value = Math.Max(farmer.miningLevel.Value, blacksmithLevel);
        farmer.experiencePoints[Farmer.miningSkill] = Math.Max(farmer.experiencePoints[Farmer.miningSkill],
            Farmer.getBaseExperienceForLevel(blacksmithLevel));
        farmer.newLevels.RemoveWhere(level => level.X == Farmer.miningSkill);
        farmer.professions.Remove(Farmer.geologist);
        farmer.professions.Remove(Farmer.burrower); // Prospector
        farmer.professions.Remove(Farmer.excavator);
        farmer.professions.Remove(Farmer.gemologist);
        farmer.professions.Add(Farmer.miner);
        farmer.professions.Add(Farmer.blacksmith);
    }

    private static bool CanFitKit(Farmer farmer, List<Item> kit, int freeSlots)
    {
        // Simulate the game's merge order without modifying inventory or applying equipment.
        List<(Item Item, int Space)> stacks = farmer.Items.Where(item => item is not null)
            .Select(item => (item, item.maximumStackSize() - item.Stack))
            .Where(stack => stack.Item2 > 0)
            .ToList();
        foreach (Item item in kit)
        {
            int remaining = item.Stack;
            for (int i = 0; i < stacks.Count && remaining > 0; i++)
            {
                var (existing, space) = stacks[i];
                if (space == 0 || !item.canStackWith(existing))
                    continue;
                int merged = Math.Min(remaining, space);
                stacks[i] = (existing, space - merged);
                remaining -= merged;
            }

            if (remaining == 0)
                continue;
            if (freeSlots == 0)
                return false;
            freeSlots--;
            int spaceInNewStack = item.maximumStackSize() - remaining;
            if (spaceInNewStack > 0)
                stacks.Add((item, spaceInNewStack));
        }

        return true;
    }
}
