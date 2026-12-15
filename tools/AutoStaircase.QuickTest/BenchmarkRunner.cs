using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using Microsoft.Xna.Framework;
using StardewModdingAPI;
using StardewValley;
using StardewValley.Locations;
using StardewValley.Tools;

namespace AutoStaircase.QuickTest;

internal enum BenchmarkScenario { SkullBasic, SkullExtreme, SkullFullDay, Mines, Volcano }

internal sealed class BenchmarkRunner
{
    private readonly IModHelper helper;
    private readonly IMonitor monitor;
    private readonly BenchmarkScenario scenario;
    private readonly string outputPath;
    private readonly double maxWallSeconds;
    private readonly int maxGameMinutes;
    private readonly double? turboSpeed;
    private readonly bool backgroundMode;
    private readonly string label;

    private IAutomationStatus? api;
    private bool started;
    private bool finished;
    private Stopwatch? wallClock;
    private int startTimeOfDay;
    private int startFloor;
    private int maxFloor;
    private int currentFloor;
    private int floorsVisited;
    private string? lastLocationName;
    private Dictionary<string, int>? startInventory;
    private int startMoney;
    private double leftBehindLootValue;
    private int leftBehindLootPiles;
    private int floorsWithLeftBehindLoot;
    private int startGen0;
    private int startGen1;
    private int startGen2;

    private readonly List<double> modTickMs = new(4096);
    private int totalTicks;
    private int miningTicks;
    private int descentTicks;
    private int idleTicks;
    private int consecutiveIdleTicks;
    private int stalledTicks;
    private readonly Dictionary<string, int> stallsByScreen = new();
    private readonly Dictionary<string, int> freeStallsByState = new();
    private int consecutiveReadyStalls;
    private int longestReadyStall;
    private Func<string>? readIntent;
    private readonly Dictionary<string, int> readyStallsByIntent = new();
    private readonly List<ReadyInterval> readyIntervals = [];
    private double readyStartSeconds;
    private string? readyStartLocation;
    private Point readyStartTile;
    private string? readyStartIntent;
    private string? lastReadyIntent;
    private int readyIntentChanges;
    private int readyUnfocusedTicks;

    private sealed record ReadyInterval(int StartTick, int Updates, double Seconds, string? Location,
        int X, int Y, string? FirstIntent, string? LastIntent, int IntentChanges, int UnfocusedTicks, string End);

    private int consecutiveFreeStalls;
    private int longestFreeStall;
    private int freeStallsAtLeast60Ticks;
    private readonly List<(VolcanoDungeon Floor, Point[] Initial)> volcanoFloors = [];
    private int? benchmarkSeed;
    private int unfocusedTicks;
    private Item? previousLeft, previousRight;
    private int ringChanges;
    private int autoStops;
    private bool wasActive;
    private int lastHealth;
    private int lowestHealth = int.MaxValue;
    private int damageTaken;
    private Vector2 lastPosition;
    private int startWaitTicks;

    internal BenchmarkScenario Scenario => scenario;
    internal double? TurboSpeedOverride => turboSpeed;
    internal bool BackgroundMode => backgroundMode;

    private BenchmarkRunner(IModHelper helper, IMonitor monitor, BenchmarkScenario scenario, string outputPath,
        double maxWallSeconds, int maxGameMinutes, double? turboSpeed, bool backgroundMode, string label)
    {
        this.helper = helper;
        this.monitor = monitor;
        this.scenario = scenario;
        this.outputPath = outputPath;
        this.maxWallSeconds = maxWallSeconds;
        this.maxGameMinutes = maxGameMinutes;
        this.turboSpeed = turboSpeed;
        this.backgroundMode = backgroundMode;
        this.label = label;
    }

    internal static BenchmarkRunner? TryCreateFromEnvironment(IModHelper helper, IMonitor monitor)
    {
        string? raw = Environment.GetEnvironmentVariable("AUTOSTAIRCASE_BENCHMARK");
        if (string.IsNullOrWhiteSpace(raw))
            return null;

        BenchmarkScenario? scenario = raw.Trim().ToLowerInvariant() switch
        {
            "skull_basic" or "skull-basic" or "basic" => BenchmarkScenario.SkullBasic,
            "skull_extreme" or "skull-extreme" or "extreme" => BenchmarkScenario.SkullExtreme,
            "skull_fullday" or "skull-fullday" or "fullday" => BenchmarkScenario.SkullFullDay,
            "mines" or "mine" => BenchmarkScenario.Mines,
            "volcano" => BenchmarkScenario.Volcano,
            _ => null
        };
        if (scenario is null)
        {
            monitor.Log($"Unknown AUTOSTAIRCASE_BENCHMARK scenario '{raw}'.", LogLevel.Warn);
            return null;
        }

        string outPath = Environment.GetEnvironmentVariable("AUTOSTAIRCASE_BENCHMARK_OUT")
            ?? Path.Combine(helper.DirectoryPath, $"benchmark-{raw.Trim().ToLowerInvariant()}.json");
        bool isFullDay = scenario == BenchmarkScenario.SkullFullDay;
        double maxWall = ParseDoubleEnv("AUTOSTAIRCASE_BENCHMARK_SECONDS", isFullDay ? 1800 : 45);
        int maxGameMins = ParseIntEnv("AUTOSTAIRCASE_BENCHMARK_GAME_MINUTES", isFullDay ? 1200 : 240);
        double? turbo = double.TryParse(Environment.GetEnvironmentVariable("AUTOSTAIRCASE_BENCHMARK_TURBO"),
            NumberStyles.Float, CultureInfo.InvariantCulture, out double parsedTurbo) && QuickTestConfig.IsValidSpeed(parsedTurbo)
            ? parsedTurbo : null;
        bool background = Environment.GetEnvironmentVariable("AUTOSTAIRCASE_BENCHMARK_BACKGROUND") == "1";
        string label = Environment.GetEnvironmentVariable("AUTOSTAIRCASE_BENCHMARK_LABEL") ?? "run";

        return new BenchmarkRunner(helper, monitor, scenario.Value, outPath, maxWall, maxGameMins, turbo, background, label);
    }

    internal void OnGameLaunched()
    {
        api = helper.ModRegistry.GetApi<IAutomationStatus>("unlikely.AutoStaircase");
        helper.Events.Player.Warped += (_, e) => OnPlayerWarped(e.OldLocation);
    }

    private void OnPlayerWarped(GameLocation? oldLocation)
    {
        if (!started || finished || api is null || oldLocation is not MineShaft)
            return;

        double floorLeftValue = 0.0;
        int floorLeftPiles = 0;
        foreach (Debris debris in oldLocation.debris)
        {
            if (debris.Chunks.Count == 0)
                continue;
            Item? sample = debris.item;
            if (sample is null && debris.itemId.Value is { Length: > 0 } rawId)
                sample = ItemRegistry.Create(rawId, debris.Chunks.Count);
            if (sample is null)
                continue;

            double unit = api.EstimateItemValue(sample);
            if (unit <= 0.0)
                continue;

            int count = debris.item?.Stack ?? debris.Chunks.Count;
            floorLeftValue += unit * count;
            floorLeftPiles++;
        }

        if (floorLeftPiles > 0)
        {
            leftBehindLootValue += floorLeftValue;
            leftBehindLootPiles += floorLeftPiles;
            floorsWithLeftBehindLoot++;
        }
    }

    internal void PrepareExtraEquipment(Farmer farmer)
    {
        if (scenario == BenchmarkScenario.Volcano && !farmer.Items.OfType<WateringCan>().Any())
        {
            var can = ItemRegistry.Create<WateringCan>("(T)IridiumWateringCan");
            can.WaterLeft = can.waterCanMax;
            farmer.addItemToInventory(can);
        }
    }

    // Seed the isolated farm once immediately before entering the first measured level.
    internal void SeedWorld()
    {
        string? raw = Environment.GetEnvironmentVariable("AUTOSTAIRCASE_BENCHMARK_SEED");
        if (raw is null && scenario == BenchmarkScenario.Volcano)
            raw = Environment.GetEnvironmentVariable("AUTOSTAIRCASE_VOLCANO_SEED");
        if (raw is null)
            return;
        int seed = int.Parse(raw, NumberStyles.None, CultureInfo.InvariantCulture);
        benchmarkSeed = seed;
        Game1.uniqueIDForThisGame = (ulong)seed;
        Game1.random = new Random(seed);
        Game1.player.team.sharedDailyLuck.Value = 0;
    }

    internal void EnterTargetLocation()
    {
        SeedWorld();
        switch (scenario)
        {
            case BenchmarkScenario.Mines:
                Game1.enterMine(1);
                break;
            case BenchmarkScenario.Volcano:
            {
                VolcanoDungeon floor1 = VolcanoDungeon.GetLevel("VolcanoDungeon1");
                Point start = floor1.startPosition ?? Point.Zero;
                Game1.warpFarmer("VolcanoDungeon1", start.X, start.Y, 0);
                break;
            }
        }
    }

    internal bool IsAtStartLocation(GameLocation? location) => scenario switch
    {
        BenchmarkScenario.SkullBasic or BenchmarkScenario.SkullFullDay => location is MineShaft m && m.mineLevel == MineShaft.bottomOfMineLevel + 1,
        BenchmarkScenario.SkullExtreme => location is MineShaft m && m.mineLevel == MineShaft.bottomOfMineLevel + 1999,
        BenchmarkScenario.Mines => location is MineShaft m && m.mineLevel == 1,
        BenchmarkScenario.Volcano => location is VolcanoDungeon v && v.level.Value == 1,
        _ => false
    };

    internal void Update()
    {
        if (finished || !Context.IsWorldReady)
            return;

        if (Game1.options is not null)
            Game1.options.pauseWhenOutOfFocus = false;

        if (!started)
        {
            if (Game1.fadeToBlack || Game1.isWarping || !IsAtStartLocation(Game1.currentLocation))
                return;

            if (Game1.activeClickableMenu is not null)
            {
                Game1.exitActiveMenu();
                return;
            }

            if (!Context.IsPlayerFree)
                return;

            if (++startWaitTicks < 10)
                return;

            if (startWaitTicks == 10 && Environment.GetEnvironmentVariable("AUTOSTAIRCASE_TRACE_INTENT") == "1")
            {
                try
                {
                    readIntent = CreateIntentReader();
                }
                catch (Exception ex)
                {
                    monitor.Log($"[Benchmark] Cannot initialize intent trace: {ex}", LogLevel.Error);
                    finished = true;
                    Game1.quit = true;
                    return;
                }
            }
            if (api is null || !api.StartContinuous())
            {
                if (startWaitTicks > 120)
                    Finish("failed-to-start");
                return;
            }

            BeginRecording();
            return;
        }

        Farmer farmer = Game1.player;
        totalTicks++;
        bool unfocused = !Game1.game1.IsActive;
        if (unfocused)
            unfocusedTicks++;
        modTickMs.Add(api?.GetLastUpdateMilliseconds() ?? 0);

        bool? miningActivity = api?.GetMiningActivity();
        bool active = miningActivity.HasValue;
        if (active)
        {
            consecutiveIdleTicks = 0;
            if (miningActivity!.Value)
                miningTicks++;
            else
                descentTicks++;
        }
        else
        {
            idleTicks++;
            consecutiveIdleTicks++;
            if (wasActive)
            {
                autoStops++;
                if (Game1.activeClickableMenu is StardewValley.Menus.DialogueBox dialogue)
                    monitor.Log($"[Benchmark] Dialogue at stop: question={dialogue.isQuestion} npc={dialogue.characterDialogue is not null} pages={string.Join(" / ", dialogue.dialogues)}", LogLevel.Trace);
            }
        }
        wasActive = active;

        if (farmer.health < lastHealth)
            damageTaken += lastHealth - farmer.health;
        lastHealth = farmer.health;
        if (farmer.health < lowestHealth)
            lowestHealth = farmer.health;

        Vector2 pos = farmer.Position;
        string? freeState = null;
        if (active && !Game1.isWarping && !Game1.fadeToBlack && !farmer.UsingTool && !farmer.isEating
            && Vector2.DistanceSquared(pos, lastPosition) < 1f)
        {
            stalledTicks++;
            string screen = Game1.activeClickableMenu?.GetType().Name
                ?? (Game1.dialogueUp ? "dialogue" : Context.IsPlayerFree ? "free" : "busy");
            stallsByScreen[screen] = stallsByScreen.GetValueOrDefault(screen) + 1;
            if (screen == "free")
            {
                bool running = Game1.shouldTimePass();
                freeState = farmer.FarmerSprite.PauseForSingleAnimation
                    ? (running ? "animation" : "pausedAnimation")
                    : farmer.freezePause > 0 || !farmer.CanMove || !Context.CanPlayerMove
                        ? (running ? "locked" : "pausedLocked")
                        : running ? "ready" : "paused";
                freeStallsByState[freeState] = freeStallsByState.GetValueOrDefault(freeState) + 1;
            }
            if (stalledTicks % 480 == 240)
            {
                monitor.Log(
                    $"[Benchmark] Stall sample tick={totalTicks} stalled={stalledTicks} loc={Game1.currentLocation?.NameOrUniqueName} tile={farmer.TilePoint} free={Context.IsPlayerFree} timePass={Game1.shouldTimePass()} menu={Game1.activeClickableMenu?.GetType().Name ?? "none"} dialogue={Game1.dialogueUp} question={Game1.currentLocation?.lastQuestionKey} item={farmer.mostRecentlyGrabbedItem?.QualifiedItemId} mining={miningActivity}",
                    LogLevel.Trace);
            }
        }
        if (freeState == "ready")
        {
            string? intent = readIntent?.Invoke();
            if (consecutiveReadyStalls++ == 0)
            {
                readyStartSeconds = wallClock!.Elapsed.TotalSeconds;
                readyStartLocation = Game1.currentLocation?.NameOrUniqueName;
                readyStartTile = farmer.TilePoint;
                readyStartIntent = intent;
                readyIntentChanges = 0;
                readyUnfocusedTicks = 0;
            }
            else if (intent != lastReadyIntent)
                readyIntentChanges++;
            if (unfocused)
                readyUnfocusedTicks++;
            lastReadyIntent = intent;
            if (intent is not null)
                readyStallsByIntent[intent] = readyStallsByIntent.GetValueOrDefault(intent) + 1;
            if (consecutiveReadyStalls == 60 && intent is not null)
                monitor.Log($"[Benchmark] Ready stall tick={totalTicks} intent={intent}", LogLevel.Trace);
        }
        else if (consecutiveReadyStalls > 0)
        {
            EndReadyInterval(totalTicks - 1, !active ? "inactive"
                : Game1.isWarping || Game1.fadeToBlack ? "transition"
                : farmer.UsingTool ? "tool" : farmer.isEating ? "eating"
                : Vector2.DistanceSquared(pos, lastPosition) >= 1f ? "movement"
                : freeState ?? "busy");
        }
        longestReadyStall = Math.Max(longestReadyStall, consecutiveReadyStalls);
        consecutiveFreeStalls = freeState is not null ? consecutiveFreeStalls + 1 : 0;
        longestFreeStall = Math.Max(longestFreeStall, consecutiveFreeStalls);
        if (consecutiveFreeStalls == 60)
            freeStallsAtLeast60Ticks++;
        if (consecutiveFreeStalls == 60 || consecutiveReadyStalls == 60)
            monitor.Log($"[Benchmark] Long stall tick={totalTicks} loc={Game1.currentLocation?.NameOrUniqueName} tile={farmer.TilePoint} drops={Game1.currentLocation?.debris.Count} mining={miningActivity} state={freeState} free={consecutiveFreeStalls} ready={consecutiveReadyStalls} freeze={farmer.freezePause} item={farmer.mostRecentlyGrabbedItem?.QualifiedItemId}", LogLevel.Trace);
        lastPosition = pos;
        if (previousLeft != farmer.leftRing.Value || previousRight != farmer.rightRing.Value)
        {
            ringChanges++;
            previousLeft = farmer.leftRing.Value;
            previousRight = farmer.rightRing.Value;
        }

        if (Game1.currentLocation is { } loc && loc.NameOrUniqueName != lastLocationName)
        {
            lastLocationName = loc.NameOrUniqueName;
            TrackVolcano(loc);
            int floor = ReadFloor(loc);
            if (floor > 0)
            {
                currentFloor = floor;
                if (floor > maxFloor)
                    maxFloor = floor;
                floorsVisited++;
            }
        }

        int gameMinutesElapsed = ElapsedGameMinutes(startTimeOfDay, Game1.timeOfDay);
        double wallElapsed = wallClock!.Elapsed.TotalSeconds;

        if (farmer.passedOut || farmer.health <= 0)
            Finish("passed-out");
        else if (scenario == BenchmarkScenario.SkullFullDay && Game1.timeOfDay >= 2550 && (!active || Game1.timeOfDay >= 2600))
            Finish("night-protection");
        else if (scenario != BenchmarkScenario.SkullFullDay && Game1.timeOfDay >= 2530)
            Finish("night-cutoff");
        else if (scenario == BenchmarkScenario.Volcano && Game1.currentLocation is Caldera)
            Finish("reached-caldera");
        else if (consecutiveIdleTicks >= 180)
            Finish("automation-stopped");
        else if (gameMinutesElapsed >= maxGameMinutes)
            Finish("game-time-limit");
        else if (wallElapsed >= maxWallSeconds)
            Finish("wall-time-limit");
    }

    private static Point[] ShardNodes(VolcanoDungeon floor) =>
        floor.objects.Pairs.Where(pair => pair.Value.ItemId is "843" or "844")
            .Select(pair => pair.Key.ToPoint()).OrderBy(p => p.Y).ThenBy(p => p.X).ToArray();

    private void TrackVolcano(GameLocation? location)
    {
        if (location is VolcanoDungeon floor)
            volcanoFloors.Add((floor, ShardNodes(floor)));
    }

    // Optional, isolated single-screen diagnostic. Cache the handles outside the timed loop.
    private Func<string> CreateIntentReader()
    {
        var reflection = helper.Reflection;
        object controller = ModEntry.CurrentController(helper);
        object runner = reflection.GetField<object>(controller, "actionRunner").GetValue();
        var intent = reflection.GetField<object>(runner, "activeIntent");
        var busy = reflection.GetField<bool>(controller, "wasReflexBusy");
        var transition = reflection.GetField<object>(controller, "pendingTransition");
        return () => transition.GetValue() is not null ? "Transition"
            : busy.GetValue() ? "ReflexBusy" : intent.GetValue()?.GetType().Name ?? "None";
    }

    private void BeginRecording()
    {
        Farmer farmer = Game1.player;
        started = true;
        wasActive = true;
        wallClock = Stopwatch.StartNew();
        startTimeOfDay = Game1.timeOfDay;
        lastLocationName = Game1.currentLocation?.NameOrUniqueName;
        startFloor = ReadFloor(Game1.currentLocation);
        currentFloor = startFloor;
        maxFloor = startFloor;
        floorsVisited = 1;
        lastHealth = farmer.health;
        lowestHealth = farmer.health;
        lastPosition = farmer.Position;
        previousLeft = farmer.leftRing.Value;
        previousRight = farmer.rightRing.Value;
        TrackVolcano(Game1.currentLocation);
        startInventory = SnapshotInventory(farmer);
        startMoney = farmer.Money;
        startGen0 = GC.CollectionCount(0);
        startGen1 = GC.CollectionCount(1);
        startGen2 = GC.CollectionCount(2);
        TurboCompatibility.BackgroundDrawThrottleActive = backgroundMode;
        monitor.Log($"[Benchmark] Started '{scenario}' ({label}, background={backgroundMode}, turbo={turboSpeed?.ToString("g", CultureInfo.InvariantCulture) ?? "default"}) at floor {startFloor}, time {startTimeOfDay}.", LogLevel.Info);
    }

    private void EndReadyInterval(int lastTick, string end)
    {
        if (consecutiveReadyStalls >= 60)
            readyIntervals.Add(new ReadyInterval(lastTick - consecutiveReadyStalls + 1, consecutiveReadyStalls,
                Math.Round(wallClock!.Elapsed.TotalSeconds - readyStartSeconds, 3),
                readyStartLocation, readyStartTile.X, readyStartTile.Y, readyStartIntent, lastReadyIntent,
                readyIntentChanges, readyUnfocusedTicks, end));
        consecutiveReadyStalls = 0;
    }

    private void Finish(string reason)
    {
        if (finished)
            return;
        EndReadyInterval(totalTicks, "sample-end");
        finished = true;
        TurboCompatibility.BackgroundDrawThrottleActive = false;

        api?.StopAutomation();
        double wallSeconds = wallClock?.Elapsed.TotalSeconds ?? 0;
        int gameMinutes = started ? ElapsedGameMinutes(startTimeOfDay, Game1.timeOfDay) : 0;
        double gameHours = gameMinutes / 60.0;

        Farmer farmer = Game1.player;
        var samples = new Dictionary<string, Item>(StringComparer.Ordinal);
        var endInventory = SnapshotInventory(farmer, samples);
        var itemsGained = BenchmarkInventory.Gains(startInventory, endInventory);
        long estimatedGold = 0;
        double configuredBackpackGold = 0.0;
        foreach (var (id, count) in itemsGained)
        {
            Item sample = samples[id];
            estimatedGold += (long)Math.Max(0, sample.sellToStorePrice()) * count;
            if (api is not null)
                configuredBackpackGold += Math.Max(0.0, api.EstimateItemValue(sample)) * count;
        }
        long trashReclaimedGold = Math.Max(0, (long)farmer.Money - startMoney);
        long totalConfiguredGold = (long)Math.Round(configuredBackpackGold) + trashReclaimedGold;

        int Consumed(string id) => Math.Max(0, (startInventory?.GetValueOrDefault(id) ?? 0) - endInventory.GetValueOrDefault(id));
        int Gained(string id) => itemsGained.GetValueOrDefault(id);

        modTickMs.Sort();
        double avgMs = modTickMs.Count > 0 ? modTickMs.Average() : 0;
        double p95Ms = Percentile(modTickMs, 0.95);
        double p99Ms = Percentile(modTickMs, 0.99);
        double maxMs = modTickMs.Count > 0 ? modTickMs[^1] : 0;

        var report = new
        {
            label,
            gameVersion = Game1.version,
            smapiVersion = Constants.ApiVersion.ToString(),
            inventoryScope = "backpack-cursor-rings-attachments",
            scenario = scenario.ToString(),
            backgroundMode,
            turboSpeed,
            stopReason = reason,
            wallSeconds = Math.Round(wallSeconds, 2),
            unfocusedTicks,
            goldPerRealMinute = wallSeconds > 0 ? Math.Round(estimatedGold * 60 / wallSeconds, 1) : 0,
            configuredGoldPerRealMinute = wallSeconds > 0 ? Math.Round(totalConfiguredGold * 60 / wallSeconds, 1) : 0,
            floorsPerRealMinute = wallSeconds > 0 ? Math.Round(Math.Max(0, maxFloor - startFloor) * 60 / wallSeconds, 1) : 0,
            startTimeOfDay,
            endTimeOfDay = Game1.timeOfDay,
            gameMinutesElapsed = gameMinutes,
            startFloor,
            endFloor = currentFloor,
            maxFloor,
            floorsDescended = Math.Max(0, maxFloor - startFloor),
            floorsVisited,
            floorsPerGameHour = gameHours > 0 ? Math.Round(Math.Max(0, maxFloor - startFloor) / gameHours, 1) : 0,
            estimatedGoldGained = estimatedGold,
            configuredBackpackGold = (long)Math.Round(configuredBackpackGold),
            trashReclaimedGold,
            totalConfiguredGold,
            goldPerGameHour = gameHours > 0 ? Math.Round(estimatedGold / gameHours, 1) : 0,
            configuredGoldPerGameHour = gameHours > 0 ? Math.Round(totalConfiguredGold / gameHours, 1) : 0,
            leftBehindLootValue = Math.Round(leftBehindLootValue, 1),
            leftBehindLootPiles,
            floorsWithLeftBehindLoot,
            iridiumOreGained = Gained("(O)386"),
            iridiumPerGameHour = gameHours > 0 ? Math.Round(Gained("(O)386") / gameHours, 1) : 0,
            prismaticShardsGained = Gained("(O)74"),
            cinderShardsGained = Gained("(O)848"),
            coalGained = Gained("(O)382"),
            diamondsGained = Gained("(O)72"),
            staircasesUsed = Consumed("(BC)71"),
            cherryBombsUsed = Consumed("(O)286"),
            bombsUsed = Consumed("(O)287"),
            megaBombsUsed = Consumed("(O)288"),
            explosiveAmmoUsed = Consumed("(O)441"),
            magicRockCandyUsed = Consumed("(O)279"),
            espressoUsed = Consumed("(O)253"),
            cheeseUsed = Consumed("(O)424"),
            damageTaken,
            lowestHealth = lowestHealth == int.MaxValue ? farmer.health : lowestHealth,
            totalTicks,
            miningTicks,
            descentTicks,
            idleTicks,
            stalledTicks,
            stallsByScreen,
            freeStallsByState,
            longestReadyStall,
            readyIntervals,
            readyStallsByIntent,
            longestFreeStall,
            freeStallsAtLeast60Ticks,
            ringChanges,
            benchmarkSeed,
            volcanoSeed = scenario == BenchmarkScenario.Volcano ? benchmarkSeed : null,
            dailyLuck = farmer.DailyLuck,
            cinderNodes = volcanoFloors.Select(f => new
            {
                floor = f.Floor.level.Value, initial = f.Initial.Length, remaining = ShardNodes(f.Floor).Length,
                tiles = f.Initial.Select(p => new { p.X, p.Y })
            }),
            autoStops,
            avgModTickMs = Math.Round(avgMs, 4),
            p95ModTickMs = Math.Round(p95Ms, 4),
            p99ModTickMs = Math.Round(p99Ms, 4),
            maxModTickMs = Math.Round(maxMs, 4),
            gcGen0 = GC.CollectionCount(0) - startGen0,
            gcGen1 = GC.CollectionCount(1) - startGen1,
            gcGen2 = GC.CollectionCount(2) - startGen2,
            itemsGained
        };

        try
        {
            string? dir = Path.GetDirectoryName(outputPath);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);
            File.WriteAllText(outputPath, JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true }));
            monitor.Log($"[Benchmark] Finished '{scenario}' ({reason}): floors +{Math.Max(0, maxFloor - startFloor)} ({floorsVisited} visited), gold {estimatedGold}g, iridium {Gained("(O)386")}, cinder {Gained("(O)848")}, avgTick {avgMs:F3}ms (p99 {p99Ms:F3}ms). Report: {outputPath}", LogLevel.Alert);
        }
        catch (Exception ex)
        {
            monitor.Log($"[Benchmark] Failed to write report to {outputPath}: {ex}", LogLevel.Error);
        }

        Game1.quit = true;
    }

    private static Dictionary<string, int> SnapshotInventory(Farmer farmer, Dictionary<string, Item>? samples = null)
    {
        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var item in BenchmarkInventory.OwnedItems(farmer.Items, farmer.CursorSlotItem,
                     farmer.leftRing.Value, farmer.rightRing.Value))
        {
            Count(item);
            if (item is Slingshot slingshot)
                foreach (var ammo in slingshot.attachments)
                    if (ammo is not null)
                        Count(ammo);
        }
        return counts;

        void Count(Item item)
        {
            string id = item.QualifiedItemId;
            counts[id] = counts.GetValueOrDefault(id) + item.Stack;
            samples?.TryAdd(id, item);
        }
    }

    private static int ReadFloor(GameLocation? location) => location switch
    {
        MineShaft shaft => shaft.mineLevel > MineShaft.bottomOfMineLevel
            ? shaft.mineLevel - MineShaft.bottomOfMineLevel
            : shaft.mineLevel,
        VolcanoDungeon volcano => volcano.level.Value,
        Caldera => 10,
        _ => 0
    };

    private static int ElapsedGameMinutes(int start, int end)
    {
        int startMins = start / 100 * 60 + start % 100;
        int endMins = end / 100 * 60 + end % 100;
        return Math.Max(0, endMins - startMins);
    }

    private static double Percentile(List<double> sorted, double p)
    {
        if (sorted.Count == 0)
            return 0;
        int idx = Math.Clamp((int)Math.Ceiling(p * sorted.Count) - 1, 0, sorted.Count - 1);
        return sorted[idx];
    }

    private static double ParseDoubleEnv(string name, double fallback) =>
        double.TryParse(Environment.GetEnvironmentVariable(name), NumberStyles.Float, CultureInfo.InvariantCulture, out double value) && value > 0
            ? value : fallback;

    private static int ParseIntEnv(string name, int fallback) =>
        int.TryParse(Environment.GetEnvironmentVariable(name), NumberStyles.Integer, CultureInfo.InvariantCulture, out int value) && value > 0
            ? value : fallback;
}
