using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using Microsoft.Xna.Framework;
using StardewModdingAPI;
using StardewValley;
using StardewValley.Locations;
using StardewValley.Monsters;
using StardewValley.Objects;
using StardewValley.Projectiles;

namespace AutoStaircase;

internal sealed class MiningController
{
    private const int ActiveIntentHeartbeatTicks = 54;
    private const int PassiveIntentHeartbeatTicks = 24;
    private const int MinReplanIntervalTicks = 8;
    private const int LocalBlastLootGrace = 8;
    private const int MultiplayerBlastLootGrace = 24;
    private const int StandBlacklistTicks = 120;
    private const int VolcanoActionBlacklistTicks = 150;
    private const int BlastPlanFailureLimit = 3;
    private const int ConsecutiveFailureLimit = 12;
    private const int ReflexDisplacementReplanPixels = 48;
    private const int NonCombatIntentWatchdogTicks = 480;
    private const int IntentProgressPixels = 64;

    private readonly IModHelper helper;
    private readonly IMonitor monitor;
    private readonly ToolControls tools;
    private readonly MotionController motion;
    private readonly ReflexGate reflexGate;
    private readonly Loot loot = new();
    private readonly AutomaticInventory automaticInventory = new();
    private readonly HarvestRate harvestRate = new();
    private readonly StrategicMdp strategicMdp = new();
    private readonly SnapshotBuilder snapshotBuilder = new();
    private readonly TimelinePlanner timelinePlanner = new();
    private readonly AtomicActionRunner actionRunner;
    private readonly AtomicExecutionContext reusableExecCtx;

    // Run-level state
    private bool active;
    private bool single;
    private bool pauseOnAutomaticStop;
    private GameLocation? currentLocation;
    private MineShaft? shaftOrigin;
    private FloorTransition? pendingTransition;
    private MenuTiming? lastShaftTime, lastLadderTime;
    private Item? heldUpItem;
    private Mining.ShotRelease? lastBlastShot;
    private ConditionalWeakTable<GameLocation, List<Mining.Pending>>? abandonedExplosions;
    private (MiningGoal Goal, MiningItemPolicy Policy, Dictionary<string, int?> Prices,
        Dictionary<(string Id, int Quality), (int Count, double UnitValue)> Stock, double Seconds, int Ticks)? harvestFloorEntry;
    private int observedHarvestFloors;

    // Floor-level state
    private readonly List<Mining.Pending> activeBlasts = new(6);
    private readonly HashSet<Debris> chestRewards = new();
    private readonly Dictionary<Point, int> rejectedStands = new();
    private readonly Dictionary<(VolcanoTraversal.ActionKind, Point, Point), int> rejectedVolcanoActions = new();
    private readonly HashSet<Point> rejectedPlacements = new();
    private readonly HashSet<Point> skippedForage = new();
    private readonly HashSet<(Point Rock, Point Stand)> rejectedPickaxes = new();
    private readonly HashSet<Monster> attemptedMonsters = new();
    private readonly Dictionary<string, int> stockScratch = new(StringComparer.Ordinal);
    private readonly List<Vector2> volcanoChestTiles = new(4);
    private bool volcanoChestsCached;
    private bool cachedHasBugKiller;
    private int bombsUsed;
    private int profitPickaxeSwings;
    private int exitSearches;
    private int treasureSearches;
    private int blastLootGrace;
    private int failedBlastPlans;
    private int consecutiveFailures;
    private (bool PredictDepth, int Levels, int Damage)? cachedShaftForecast;
    private (Dictionary<string, int?> Prices, MiningItemPolicy Policy, MiningValue Value)? cachedValuation;

    // MPC planning state
    private TimelinePlan? currentPlan;
    private SnapshotBindings? currentBindings;
    private IReadOnlyList<int>? previousPlannedNodeIds;
    private bool needsReplan;
    private bool urgentReplan;
    private int ticksSinceReplan;
    private (bool LadderHasSpawned, int UnopenedChests, bool InventoryFull) lastFloorSignature;
    private bool wasReflexBusy;
    private Point reflexBusyStartPixel;
    private FloorIntent? watchedIntent;
    private Point intentProgressAnchor;
    private int intentNoProgressTicks;

    internal MiningController(IModHelper helper, IMonitor monitor)
    {
        this.helper = helper;
        this.monitor = monitor;
        tools = new ToolControls(helper.Input);
        motion = new MotionController(helper);
        reflexGate = new ReflexGate(tools, automaticInventory);
        actionRunner = new AtomicActionRunner(monitor);
        reusableExecCtx = new AtomicExecutionContext
        {
            Motion = motion,
            Reflex = reflexGate,
            Tools = tools,
            Loot = loot,
            AutomaticInventory = automaticInventory,
            ActiveBlasts = activeBlasts,
            ChestRewards = chestRewards,
            IsPickupSafe = IsPickupSafeCurrent,
            OnBlastStarted = HandleBlastStarted,
            OnTransitionStarted = HandleTransitionStarted,
            OnPickaxeHit = HandlePickaxeHit,
            OnVolcanoRockBroken = HandleVolcanoRockBroken,
            GetBombsUsed = GetBombsUsedCurrent,
            GetLastShot = GetLastShotCurrent,
            SetLastShot = SetLastShotCurrent,
            IsRejectedStand = IsRejectedStand,
            IsRejectedVolcanoAction = IsRejectedVolcanoAction
        };
    }

    internal bool Active => active;
    internal bool ControlsMenu => automaticInventory.HasWork || automaticInventory.Reason != InventoryPauseReason.None
        || tools.OwnsEatingQuestion || pendingTransition is FloorTransition.Mine { OwnsQuestion: true };
    internal bool? MiningActivity
    {
        get
        {
            if (!active)
                return null;
            if (single || pendingTransition is not null)
                return false;
            if (activeBlasts.Count > 0 || blastLootGrace > 0)
                return true;
            return currentPlan?.IsMiningActivity ?? false;
        }
    }

    internal void Start(GameLocation mine, Farmer farmer, bool singleDescent)
    {
        actionRunner.ReleaseSettlingSwing();
        if (actionRunner.HasSettlingSwing)
        {
            Notify(helper.Translation.Get("status.pickaxe-in-progress"));
            return;
        }

        if (HasAbandonedExplosions(mine))
        {
            Notify(helper.Translation.Get("status.explosive-in-progress"));
            return;
        }

        reflexGate.Reset();
        lastShaftTime = lastLadderTime = null;
        single = singleDescent;
        active = true;
        harvestRate.Reset();
        harvestFloorEntry = null;
        observedHarvestFloors = 0;
        BeginFloor(mine, farmer);

        if (single && MineExpedition.IsSkullCavern(mine) && !Stairs.Has(farmer))
            Stop(farmer, helper.Translation.Get("status.no-staircase"));
    }

    internal void Stop(Farmer farmer, string? message = null)
    {
        // Give up ownership before disposing any selections. A handoff must not change
        // the player's active slot, cursor, menu or equipment.
        tools.Reset();
        actionRunner.ResetHard();
        reflexGate.Reset();

        if (currentLocation is not null && activeBlasts.Count > 0)
        {
            (abandonedExplosions ??= new()).GetOrCreateValue(currentLocation).AddRange(activeBlasts);
        }

        ClearRun();
        if (message is not null)
            Notify(message);
    }

    internal void ResumeManually(Farmer farmer, [CallerMemberName] string source = "", [CallerLineNumber] int line = 0)
    {
        monitor.Log($"Control returned at {source}:{line}. Menu={Game1.activeClickableMenu?.GetType().Name}, cursor={farmer.CursorSlotItem?.QualifiedItemId}, inventory={automaticInventory.Reason}.", LogLevel.Trace);
        Stop(farmer, helper.Translation.Get("status.manual-control"));
    }

    internal void Reset()
    {
        motion.Stop();
        motion.InvalidateCache();
        actionRunner.ResetHard();
        tools.Reset();
        reflexGate.Reset();
        abandonedExplosions = null;
        lastBlastShot = null;
        ClearRun();
    }

    internal void Update(Farmer farmer, ModConfig config, bool manualInput)
    {
        UpdateAbandonedExplosions();
        actionRunner.ReleaseSettlingSwing();

        reflexGate.ObserveMeleeSwing(farmer, config.Enabled && config.CancelMeleeRecovery && (active || (!manualInput && config.DailySelfDefense)));
        if (!active && (manualInput || !config.Enabled || !config.DailyPolicy.Enabled
            || tools.PendingMeal is { } purpose && !config.DailyPolicy.Allows(purpose)))
        {
            // Give the question to the player. A later decline isn't a failed recovery.
            if (tools.PendingMeal.HasValue)
                reflexGate.CancelPendingRecovery();
            tools.Reset();
        }
        else if (config.Enabled)
        {
            EatingStatus meal = tools.AdvanceEating(farmer);
            if (meal == EatingStatus.Handoff)
            {
                if (active)
                    ResumeManually(farmer);
                else
                    reflexGate.CancelPendingRecovery();
            }
            if (meal != EatingStatus.Idle)
                return;
        }

        if (!active)
        {
            tools.ReleaseFinished(farmer);
            if (config.Enabled && config.DailyPolicy.Enabled)
                reflexGate.EvaluateDaily(farmer, config, manualInput);
            return;
        }

        pauseOnAutomaticStop = config.PauseOnAutomaticStop;
        if (!config.Enabled)
        {
            Stop(farmer);
            return;
        }

        GameLocation mine = farmer.currentLocation;
        GameLocation floorLocation = currentLocation!;
        // The native hold-up animation captures the original item. Toolbar selection
        // or another pickup can replace mostRecentlyGrabbedItem before the dialogue.
        if (Game1.activeClickableMenu is not StardewValley.Menus.DialogueBox)
        {
            if (Game1.activeClickableMenu is null && farmer.freezePause > 0 && farmer.FarmerSprite.PauseForSingleAnimation)
                heldUpItem ??= farmer.mostRecentlyGrabbedItem;
            else
                heldUpItem = null;
        }
        if (!MineExpedition.IsSupported(mine))
        {
            Stop(farmer, helper.Translation.Get(DepartureStatus(floorLocation)));
            return;
        }

        if (MineExpedition.IsVolcano(mine))
            tools.ReleaseFinished(farmer);

        MiningItemPolicy policy = config.ItemPolicy(mine);
        if (harvestFloorEntry is { } harvest && (harvest.Goal != config.Goal
            || !ReferenceEquals(harvest.Prices, config.ItemValues) || !ReferenceEquals(harvest.Policy, policy)))
        {
            harvestRate.Reset();
            harvestFloorEntry = null;
            observedHarvestFloors = 0;
        }

        bool fastStaircases = !single && config.FastStaircases && MineExpedition.IsSkullCavern(mine);
        if (!fastStaircases && automaticInventory.Reason == InventoryPauseReason.StaircaseFade)
        {
            automaticInventory.Close();
            return;
        }

        FloorTransition? activeTransition = pendingTransition ?? actionRunner.ArmedVolcanoWarp;
        if (activeTransition is FloorTransition.Mine mineTransition)
        {
            mineTransition.ObserveRequest(floorLocation);
            mineTransition.ObserveClock();
        }

        bool awaitingDescent = activeTransition is not null;

        // Floor transition detection (preserves multiplayer origin-map-replacement guard).
        if (mine != floorLocation && (!awaitingDescent
            || MineExpedition.IsVolcano(mine) != MineExpedition.IsVolcano(floorLocation)
            || MineExpedition.Level(mine) != MineExpedition.Level(floorLocation)))
        {
            if (activeTransition?.Matches(floorLocation, mine) != true)
            {
                monitor.Log($"Mine changed from level {MineExpedition.Level(floorLocation)} to {MineExpedition.Level(mine)}. Expected: {activeTransition}.", LogLevel.Trace);
                Stop(farmer, helper.Translation.Get("status.unexpected-floor-change"));
                return;
            }

            if (HasAbandonedExplosions(mine))
            {
                Handoff(farmer, helper.Translation.Get("status.explosive-in-progress"));
                return;
            }

            monitor.Log($"Reached mine level {MineExpedition.Level(mine)} via an original game exit. Tick {Game1.ticks}, fading {Game1.fadeToBlack}.", LogLevel.Trace);
            if (single && !MineExpedition.ReachedTarget(mine, config))
            {
                Stop(farmer);
                return;
            }

            bool viaShaft = activeTransition is FloorTransition.Mine { IsShaft: true };
            if (activeTransition is FloorTransition.Mine completed)
            {
                if (viaShaft)
                {
                    shaftOrigin = floorLocation as MineShaft;
                    lastShaftTime = completed.Elapsed;
                }
                else
                    lastLadderTime = completed.Elapsed;
            }

            if (!single)
                ObserveHarvestFloor(mine, farmer, config, completedFloor: true);

            BeginFloor(mine, farmer);
            if (fastStaircases && !viaShaft)
                automaticInventory.BufferStaircaseFade(farmer, config.AllowMultiplayerInventoryPause);
        }
        else if (!single && harvestFloorEntry is null)
        {
            ObserveHarvestFloor(mine, farmer, config, completedFloor: false);
        }

        if (automaticInventory.Reason == InventoryPauseReason.StaircaseFade
            && Context.IsMultiplayer
            && (!config.AllowMultiplayerInventoryPause
                || farmer.health <= config.HealBelowHealth
                || HasImminentMultiplayerThreat(mine, farmer)))
        {
            automaticInventory.Close();
            return;
        }

        if (automaticInventory.HoldStaircaseFade(farmer, config.AllowMultiplayerInventoryPause))
            return;

        if (shaftOrigin is not null && Stairs.TryDismissShaftLanding(MineExpedition.Level(mine) - shaftOrigin.mineLevel))
            shaftOrigin = null;

        // Pickup pause menu lifecycle (with multiplayer health/threat safety guard via IsPickupSafe).
        if (automaticInventory.IsPickupPause)
        {
            if (!automaticInventory.OwnsMenu)
            {
                ResumeManually(farmer);
                return;
            }

            if (!config.PauseWhilePullingLoot || (Context.IsMultiplayer && !config.AllowMultiplayerInventoryPause)
                || !IsPickupSafe(mine, farmer, config) || Stairs.IsInputLocked(farmer)
                || Game1.currentMinigame is not null || Game1.messagePause || Game1.pauseTime > 0f
                || farmer.health <= 0 || farmer.UsingTool || farmer.isEating || farmer.FarmerSprite.PauseForSingleAnimation)
            {
                automaticInventory.Close();
                urgentReplan = true;
                needsReplan = true;
            }
            else if (!loot.ContinuePullPause(mine, farmer))
            {
                automaticInventory.Close();
                urgentReplan = true;
                needsReplan = true;
            }
            return;
        }

        if (Game1.newDay || Game1.timeOfDay >= 2600 || farmer.passedOut)
        {
            Stop(farmer);
            return;
        }

        // Advance active floor warp transition.
        if (pendingTransition is not null)
        {
            if (!pendingTransition.Advance(mine, out string? timeoutReason))
                Handoff(farmer, helper.Translation.Get(timeoutReason!));
            return;
        }

        // Update active explosions & loot grace window.
        if (blastLootGrace > 0 && Game1.shouldTimePass())
        {
            blastLootGrace--;
            if (blastLootGrace == 0)
                needsReplan = true;
        }

        if (!UpdateExplosions(farmer))
            return;

        // Pre-check death and night protection ahead of locked substates (protects multiplayer chest/volcano locks).
        if (farmer.health <= 0)
        {
            Handoff(farmer, helper.Translation.Get("status.no-health"));
            return;
        }

        if (!single && NightProtection.IsDue(Game1.timeOfDay, config.NightProtectionTime))
        {
            StopForNight(farmer);
            return;
        }

        automaticInventory.RequestsBlocked = Context.IsMultiplayer
            && (farmer.health <= config.HealBelowHealth || HasNearbyThreat(mine, farmer, 224));
        if (automaticInventory.HasWork)
        {
            motion.Stop();
            bool hadMenu = automaticInventory.Reason == InventoryPauseReason.Batch;
            if (automaticInventory.RequestsBlocked)
                automaticInventory.Relinquish();
            else if (automaticInventory.Tick(farmer))
            {
                needsReplan = urgentReplan = true;
                return;
            }
            if (hadMenu || Game1.activeClickableMenu is not null)
            {
                ResumeManually(farmer);
                return;
            }
        }

        // Compute unified untankable blast threat summary once per frame for ReflexGate, TryEvade, and DWA.
        BlastThreatSummary blastThreat = BlastThreatSummary.Compute(activeBlasts, farmer, config);

        // Refresh reusable execution context once for this tick (zero per-frame allocations).
        AtomicExecutionContext execCtx = RefreshExecutionContext(mine, farmer, config, policy, blastThreat);

        // Advance locked substates (active pickaxe swing, chest receipt dismissal, volcano watering charge).
        if (actionRunner.TickLockedSubstate(execCtx, out AtomicActionResult lockedResult))
        {
            HandleActionResult(farmer, mine, lockedResult);
            return;
        }

        // First finds (e.g. the first geode) also raise native receipts outside chests.
        if (Game1.activeClickableMenu is StardewValley.Menus.DialogueBox dialogue && !Game1.eventUp)
        {
            motion.Stop();
            if (farmer.isEating || dialogue.transitioning || dialogue.questionFinishPauseTimer > 0)
                return;
            if (!dialogue.isQuestion && dialogue.characterDialogue is null
                && Treasure.AdvancePickupMessage(heldUpItem, farmer.mostRecentlyGrabbedItem))
                return;
            monitor.Log($"Unrecognized dialogue during automation. Question={mine.lastQuestionKey}, last item={farmer.mostRecentlyGrabbedItem?.QualifiedItemId}.", LogLevel.Trace);
            ResumeManually(farmer);
            return;
        }

        // Hard Reflex Gate (Layer 3): night cutoff, healing/nausea, melee defense, projectile observation, buffs.
        Point? nextWaypoint = motion.CurrentWaypoints.Count > 0 && motion.WaypointIndex < motion.CurrentWaypoints.Count
            ? motion.CurrentWaypoints[motion.WaypointIndex]
            : null;
        if (nextWaypoint is null || nextWaypoint == farmer.TilePoint)
            nextWaypoint = actionRunner.CurrentInteractionTargetTile(farmer) ?? nextWaypoint;
        RouteMap? reflexRoutes = currentBindings?.Routes;
        ReflexResult reflex = reflexGate.Evaluate(
            mine,
            farmer,
            config,
            tools,
            reflexRoutes,
            nextWaypoint,
            allowBuffs: !single && activeBlasts.Count == 0,
            hasActiveBlasts: activeBlasts.Count > 0,
            isSingleDescent: single,
            focusTarget: actionRunner.FocusMonster,
            inBlastDanger: blastThreat.FarmerInUntankableBlast);

        switch (reflex.Outcome)
        {
            case ReflexOutcome.NightCutoff:
                StopForNight(farmer);
                return;
            case ReflexOutcome.Halt:
                Handoff(farmer, helper.Translation.Get(reflex.ReasonKey ?? "status.intervention-needed"));
                return;
            case ReflexOutcome.RouteBlocked:
                motion.InvalidateCache();
                urgentReplan = true;
                needsReplan = true;
                break;
            case ReflexOutcome.Busy:
                if (!wasReflexBusy)
                {
                    wasReflexBusy = true;
                    reflexBusyStartPixel = farmer.StandingPixel;
                }
                TickNonCombatIntentWatchdog(farmer);
                motion.PauseForReflex();
                return;
        }

        if (wasReflexBusy)
        {
            wasReflexBusy = false;
            int dx = farmer.StandingPixel.X - reflexBusyStartPixel.X;
            int dy = farmer.StandingPixel.Y - reflexBusyStartPixel.Y;
            if (dx * dx + dy * dy >= ReflexDisplacementReplanPixels * ReflexDisplacementReplanPixels)
            {
                urgentReplan = true;
                needsReplan = true;
            }
        }

        if (fastStaircases && Stairs.IsInputLocked(farmer))
        {
            motion.Stop();
            return;
        }

        // Single-descent fast path (bypasses continuous MPC/ALNS).
        if (single)
        {
            UpdateSingleDescent(mine, farmer, config, execCtx);
            return;
        }

        // Target floor reached check (ordinary mines / volcano).
        if (activeBlasts.Count == 0 && MineExpedition.ReachedTarget(mine, config))
        {
            IReadOnlyList<TreasureChest> unopened = Treasure.GetUnopened(mine);
            bool needOpenChest = unopened.Count > 0 && config.AutoCollectTreasure;
            bool needCollectReward = HasActiveChestRewards(mine);
            if (!needOpenChest && !needCollectReward)
            {
                string status = TargetStatus(mine, unopened.Count > 0);
                Handoff(farmer, helper.Translation.Get(status, new { Floor = MineExpedition.Level(mine) }));
                return;
            }
        }

        TickNonCombatIntentWatchdog(farmer);

        // Event-driven MPC replanning check (suppressed while awaiting placed ladder or armed volcano warp).
        bool replannedThisTick = false;
        ticksSinceReplan++;
        if (!actionRunner.IsTransitionLocked)
        {
            var signature = CaptureFloorSignature(mine, farmer);
            bool signatureTriggered = (!lastFloorSignature.LadderHasSpawned && signature.LadderHasSpawned)
                || signature.UnopenedChests != lastFloorSignature.UnopenedChests
                || signature.InventoryFull != lastFloorSignature.InventoryFull;
            bool immediateTrigger = currentPlan is null || urgentReplan || signatureTriggered;
            int heartbeatTicks = currentPlan is not null
                ? HeartbeatTicksFor(currentPlan.PrimaryIntent)
                : ActiveIntentHeartbeatTicks;
            bool throttledTrigger = ticksSinceReplan >= MinReplanIntervalTicks
                && (needsReplan || ticksSinceReplan >= heartbeatTicks);

            if (immediateTrigger || throttledTrigger)
            {
                lastFloorSignature = signature;
                if (!ReplanContinuous(mine, farmer, config, policy))
                    return;
                replannedThisTick = true;
            }
        }

        // Hold leaving the floor during brief post-blast debris spawn grace window.
        if (ShouldHoldForBlastLootGrace())
        {
            HoldForBlastLootGrace(mine, farmer, config, execCtx);
            return;
        }

        // Execute current primary intent via AtomicActionRunner.
        AtomicActionResult actionResult = actionRunner.Tick(execCtx);
        HandleActionResult(farmer, mine, actionResult);

        // Allow at most one same-tick replan + first tick of the next intent when an action completes/fails
        // while the player remains free to act, eliminating the fixed 1-tick idle gap between intents.
        if (active
            && !replannedThisTick
            && pendingTransition is null
            && !actionRunner.IsTransitionLocked
            && actionResult.Status is IntentStatus.Succeeded or IntentStatus.Failed
            && CanContinueSameTick(farmer))
        {
            lastFloorSignature = CaptureFloorSignature(mine, farmer);
            if (!ReplanContinuous(mine, farmer, config, policy))
                return;

            if (ShouldHoldForBlastLootGrace())
            {
                HoldForBlastLootGrace(mine, farmer, config, execCtx);
                return;
            }

            execCtx.BlastThreat = BlastThreatSummary.Compute(activeBlasts, farmer, config);
            AtomicActionResult followUp = actionRunner.Tick(execCtx);
            HandleActionResult(farmer, mine, followUp);
        }
    }

    private void UpdateSingleDescent(GameLocation mine, Farmer farmer, ModConfig config, AtomicExecutionContext execCtx)
    {
        if (MineExpedition.ReachedTarget(mine, config))
        {
            IReadOnlyList<TreasureChest> unopened = Treasure.GetUnopened(mine);
            string status = TargetStatus(mine, unopened.Count > 0);
            Handoff(farmer, helper.Translation.Get(status, new { Floor = MineExpedition.Level(mine) }));
            return;
        }

        if ((actionRunner.CurrentIntent is null || needsReplan) && !actionRunner.IsTransitionLocked)
        {
            needsReplan = false;
            RouteMap routes = motion.GetRouteMap(mine, farmer);
            var singleBindings = new SnapshotBindings { Routes = routes };

            if (mine is VolcanoDungeon volcano)
            {
                VolcanoTraversal.Action? action = VolcanoTraversal.Plan(volcano, farmer, routes,
                    IsRejectedStand, allowRock: exitSearches < config.FindExitAttempts, allowCombat: false,
                    rejectAction: a => IsRejectedVolcanoAction((a.Kind, a.Stand, a.Tile)));
                if (action is null)
                {
                    Handoff(farmer, helper.Translation.Get("status.volcano-route-blocked"));
                    return;
                }

                int id = HashCode.Combine((int)action.Kind, action.Stand.X, action.Stand.Y, action.Tile.X, action.Tile.Y);
                VolcanoActionKind kind = action.Kind switch
                {
                    VolcanoTraversal.ActionKind.Exit => VolcanoActionKind.ExitWarp,
                    VolcanoTraversal.ActionKind.CoolLava or VolcanoTraversal.ActionKind.RefillWater => VolcanoActionKind.WaterLava,
                    _ => VolcanoActionKind.PressButton
                };
                var node = new VolcanoNode(id, kind, new GridPoint(action.Tile.X, action.Tile.Y),
                    new GridPoint(action.Stand.X, action.Stand.Y), 0, action.WaterPower, action.EstimatedSeconds, 0, true, true);
                singleBindings.VolcanoActions[id] = new VolcanoBinding(action, null, VolcanoGoalKind.Exit);
                actionRunner.SetIntent(new VolcanoActionIntent(node), singleBindings);
            }
            else if (mine is MineShaft shaft)
            {
                // Ordinary mine: prefer existing reachable exit before placing a staircase.
                if (MineExpedition.IsOrdinaryMine(shaft))
                {
                    IReadOnlyList<MineExit> exits = Stairs.GetExits(shaft);
                    MineExit? bestExit = null;
                    Point bestStand = default;
                    int bestDist = int.MaxValue;
                    for (int i = 0; i < exits.Count; i++)
                    {
                        MineExit exit = exits[i];
                        if (exit.IsShaft)
                            continue;
                        if (Stairs.IsWithinReach(farmer, exit.Tile))
                        {
                            bestExit = exit;
                            bestStand = farmer.TilePoint;
                            bestDist = 0;
                            break;
                        }
                        for (int dx = -1; dx <= 1; dx++)
                        for (int dy = -1; dy <= 1; dy++)
                        {
                            if (dx == 0 && dy == 0)
                                continue;
                            Point cand = new(exit.Tile.X + dx, exit.Tile.Y + dy);
                            if (IsRejectedStand(cand))
                                continue;
                            if (routes.Distance(cand) is int d && d < bestDist)
                            {
                                bestDist = d;
                                bestExit = exit;
                                bestStand = cand;
                            }
                        }
                    }

                    if (bestExit is { } found)
                    {
                        int id = HashCode.Combine(found.Tile.X, found.Tile.Y, bestStand.X, bestStand.Y, found.IsShaft);
                        var exitNode = new ExitNode(id, new GridPoint(found.Tile.X, found.Tile.Y),
                            new GridPoint(bestStand.X, bestStand.Y), false, false, 1.0, true, 0);
                        singleBindings.Exits[id] = new ExitBinding(found, bestStand, 0);
                        actionRunner.SetIntent(new TakeExitIntent(exitNode), singleBindings);
                        goto Execute;
                    }
                }

                if (!Stairs.Has(farmer) || !shaft.shouldCreateLadderOnThisLevel())
                {
                    Stop(farmer, helper.Translation.Get(Stairs.Has(farmer) ? "status.staircase-unavailable" : "status.no-staircase"));
                    return;
                }

                Point? placeTile = null;
                Point placeStand = farmer.TilePoint;
                if (!IsRejectedStand(placeStand)
                    && SnapshotBuilder.FindPlacementBeside(shaft, farmer, placeStand, rejectedPlacements.Contains) is Point localTile)
                {
                    placeTile = localTile;
                }
                else
                {
                    int bestPlaceDist = int.MaxValue;
                    foreach (Point loc in routes.Tiles)
                    {
                        if (routes.Distance(loc) is not int dist)
                            continue;
                        if (placeTile.HasValue && dist >= bestPlaceDist)
                            continue;
                        if (IsRejectedStand(loc))
                            continue;
                        if (SnapshotBuilder.FindPlacementBeside(shaft, farmer, loc, rejectedPlacements.Contains) is Point tile)
                        {
                            placeTile = tile;
                            placeStand = loc;
                            bestPlaceDist = dist;
                            if (dist <= 8)
                                break;
                        }
                    }
                }

                if (placeTile is not Point spot)
                {
                    Handoff(farmer, helper.Translation.Get("status.staircase-spot-unreachable"));
                    return;
                }

                actionRunner.SetIntent(new PlaceStaircaseIntent(
                    new GridPoint(spot.X, spot.Y),
                    new GridPoint(placeStand.X, placeStand.Y)), singleBindings);
            }
        }

        Execute:
        AtomicActionResult res = actionRunner.Tick(execCtx);
        if (res.Status == IntentStatus.Failed)
        {
            if (res.FailedPlacement is Point p)
                rejectedPlacements.Add(p);
            if (res.FailedTile is Point t)
                RejectStand(t);
            if (res.FailedVolcanoAction is { } va)
                RejectVolcanoAction(va);

            motion.InvalidateCache();
            actionRunner.ReleaseAll();

            if (++consecutiveFailures >= 6)
            {
                Handoff(farmer, helper.Translation.Get(mine is VolcanoDungeon
                    ? "status.volcano-route-blocked"
                    : "status.staircase-route-blocked"));
                return;
            }
            needsReplan = true;
            return;
        }

        HandleActionResult(farmer, mine, res);
    }

    private bool ReplanContinuous(GameLocation mine, Farmer farmer, ModConfig config, MiningItemPolicy policy)
    {
        DungeonKind dungeon = SnapshotBuilder.ResolveDungeonKind(mine);
        int depth = SnapshotBuilder.ResolveDungeonDepth(mine, dungeon);
        int targetFloor = dungeon switch
        {
            DungeonKind.SkullCavern => config.SkullCavernTargetFloor,
            DungeonKind.Volcano => config.VolcanoTargetFloor,
            _ => config.MinesTargetFloor
        };

        Mining.InventoryStock invStock = Mining.ScanInventoryStock(mine, farmer, stockScratch);
        cachedHasBugKiller = invStock.HasBugKiller;
        reusableExecCtx.HasBugKiller = cachedHasBugKiller;
        int totalBombs = invStock.TotalBombs;
        int totalAmmo = invStock.TotalAmmo;
        int staircases = invStock.Staircases;

        var baseStrategicState = new StrategicState(
            dungeon,
            config.Goal,
            config.Aggressiveness,
            Game1.timeOfDay,
            config.NightProtectionTime ?? 2600,
            depth,
            targetFloor,
            staircases,
            totalBombs,
            totalAmmo,
            config.StaircaseCost,
            ObservedRatePerSecond: 0.0,
            IsMultiplayer: Context.IsMultiplayer);

        ShadowPrices prices;
        if (observedHarvestFloors > 0)
        {
            double priorRate = strategicMdp.Evaluate(baseStrategicState with { Aggressiveness = 0 }).ValuePerSecond;
            double observedRate = harvestRate.ScorePerSecond(priorRate);
            prices = strategicMdp.Evaluate(baseStrategicState with { ObservedRatePerSecond = observedRate });
        }
        else
        {
            prices = strategicMdp.Evaluate(baseStrategicState);
        }

        reusableExecCtx.ValuePerSecond = prices.ValuePerSecond;
        bool descendFirst = MineExpedition.IsSkullCavern(mine)
            && depth < config.DescendFirstDepth;
        bool skipTreasureFloor = config.SkipTreasureFloors
            && MineExpedition.IsSkullCavern(mine)
            && (Treasure.IsRewardFloor(mine) || Treasure.GetUnopened(mine).Count > 0);
        bool reachedTarget = MineExpedition.ReachedTarget(mine, config);
        MiningValue valuation = GetMiningValue(farmer, config, policy);

        var input = new SnapshotInput(
            Mine: mine,
            Farmer: farmer,
            Config: config,
            Motion: motion,
            Reflex: reflexGate,
            Loot: loot,
            Valuation: valuation,
            Policy: policy,
            ActiveBlasts: activeBlasts,
            ChestRewards: chestRewards,
            BombsUsed: bombsUsed,
            ProfitPickaxeSwings: profitPickaxeSwings,
            ExitSearches: exitSearches,
            TreasureSearches: treasureSearches,
            DescendFirst: descendFirst,
            SkipTreasureFloor: skipTreasureFloor,
            ReachedTarget: reachedTarget,
            AllowBlasts: failedBlastPlans < BlastPlanFailureLimit,
            IsRejectedStand: IsRejectedStand,
            IsRejectedPlacement: rejectedPlacements.Contains,
            IsRejectedVolcanoAction: IsRejectedVolcanoAction,
            IsSkippedForage: skippedForage.Contains,
            IsRejectedPickaxe: rejectedPickaxes.Contains,
            AttemptedMonsters: attemptedMonsters,
            GetShaftForecast: shaft => GetShaftForecast(shaft, config.PredictShaftDepth),
            LastShot: lastBlastShot,
            ValuePerSecond: prices.ValuePerSecond,
            PreScannedStock: invStock,
            PreScannedStockMap: stockScratch,
            ChestReceiptTime: actionRunner.ChestReceiptTime,
            ShaftDelay: VanillaActionTiming.ShaftDelay(lastShaftTime, lastLadderTime, Context.IsMultiplayer),
            AllowRecovery: policy.HasDiscards && mine.debris.Count > 0
                && TrashRecovery.Enabled(Context.IsMultiplayer, config.AllowMultiplayerTrashRecovery)
                && IsPickupSafe(mine, farmer, config));

        BuiltSnapshot built = snapshotBuilder.Build(input);
        if (built.HasUnreachableTreasure)
        {
            Handoff(farmer, helper.Translation.Get("status.treasure-unreachable"));
            return false;
        }

        TimelinePlan plan = timelinePlanner.Plan(
            built.Snapshot,
            prices,
            previousPlannedNodeIds,
            TimelinePlanner.DefaultBudgetMilliseconds);

        currentPlan = plan;
        currentBindings = built.Bindings;
        previousPlannedNodeIds = plan.PlannedNodeIds;
        needsReplan = false;
        urgentReplan = false;
        ticksSinceReplan = 0;

        if (plan.PrimaryIntent is HandoffIntent handoff)
            monitor.Log($"Planner handoff on {mine.NameOrUniqueName}: reason={handoff.ReasonKey}, exits={built.Snapshot.Exits.Count}, volcanoActions={built.Snapshot.VolcanoActions.Count}, player={farmer.TilePoint}, failedStands={rejectedStands.Count}, failedVolcano={rejectedVolcanoActions.Count}", LogLevel.Trace);
        actionRunner.SetIntent(plan.PrimaryIntent, built.Bindings);
        return true;
    }

    private void HandleActionResult(Farmer farmer, GameLocation mine, AtomicActionResult result)
    {
        switch (result.Status)
        {
            case IntentStatus.Running:
                return;

            case IntentStatus.Succeeded:
                consecutiveFailures = 0;
                actionRunner.ReleaseAll();
                urgentReplan = true;
                needsReplan = true;
                return;

            case IntentStatus.Failed:
                monitor.Log($"Intent failed on {mine.NameOrUniqueName}: intent={actionRunner.CurrentIntent?.GetType().Name}, player={farmer.TilePoint}, failedTile={result.FailedTile}, failedVolcano={result.FailedVolcanoAction}, failedPickaxe={result.FailedPickaxe}", LogLevel.Trace);
                if (actionRunner.CurrentIntent is PlaceBombIntent or ShootExplosiveIntent)
                {
                    if (++failedBlastPlans == BlastPlanFailureLimit)
                    {
                        monitor.Log($"Skipping further explosives on level {MineExpedition.Level(mine)} after {failedBlastPlans} failed attempts.", LogLevel.Info);
                        Game1.chatBox.addInfoMessage(helper.Translation.Get("status.blast-plan-skipped"));
                    }
                }

                if (result.FailedTile is Point tile)
                    RejectStand(tile);
                if (result.FailedPlacement is Point placement)
                    rejectedPlacements.Add(placement);
                if (result.FailedPickaxe is { } pickFail)
                    rejectedPickaxes.Add(pickFail);
                if (result.FailedVolcanoAction is { } volFail)
                    RejectVolcanoAction(volFail);
                if (result.SkippedForage is Point forage)
                    skippedForage.Add(forage);
                if (result.FailedMonster is { } monster)
                    attemptedMonsters.Add(monster);

                motion.InvalidateCache();
                actionRunner.ReleaseAll();
                urgentReplan = true;
                needsReplan = true;

                if (++consecutiveFailures >= ConsecutiveFailureLimit)
                    Handoff(farmer, helper.Translation.Get("status.intervention-needed"));
                return;

            case IntentStatus.Handoff:
                bool isChestScenario = currentBindings?.Chests.Count > 0;
                string key = ResolveStatusKey(mine, result.ReasonKey, isChestScenario);
                object? tokens = result.ReasonTokens;
                if (tokens is null && key == "status.pickup-inventory-full")
                    tokens = new { Item = ResolveBlockedLootName(farmer) };
                string message = tokens is not null
                    ? helper.Translation.Get(key, tokens)
                    : helper.Translation.Get(key);
                Handoff(farmer, message);
                return;
        }
    }

    private AtomicExecutionContext RefreshExecutionContext(
        GameLocation mine,
        Farmer farmer,
        ModConfig config,
        MiningItemPolicy policy,
        BlastThreatSummary blastThreat)
    {
        reusableExecCtx.Mine = mine;
        reusableExecCtx.Farmer = farmer;
        reusableExecCtx.Config = config;
        reusableExecCtx.Valuation = GetMiningValue(farmer, config, policy);
        reusableExecCtx.Policy = policy;
        reusableExecCtx.BlastThreat = blastThreat;
        reusableExecCtx.SingleDescent = single;
        reusableExecCtx.HasBugKiller = cachedHasBugKiller;
        return reusableExecCtx;
    }

    private bool IsPickupSafeCurrent() =>
        IsPickupSafe(reusableExecCtx.Mine, reusableExecCtx.Farmer, reusableExecCtx.Config);

    private void HandleBlastStarted(Mining.Pending explosion, bool isFindExit)
    {
        failedBlastPlans = 0;
        bombsUsed++;
        if (isFindExit)
            exitSearches++;
        activeBlasts.Add(explosion);
    }

    private void HandleTransitionStarted(FloorTransition transition)
    {
        pendingTransition = transition;
        motion.Stop();
    }

    private void HandlePickaxeHit(PickaxePurpose purpose)
    {
        switch (purpose)
        {
            case PickaxePurpose.TreasureShaft: treasureSearches++; break;
            case PickaxePurpose.Exit: exitSearches++; break;
            case PickaxePurpose.Profit or PickaxePurpose.VolcanoShard or PickaxePurpose.ObstacleClear:
                profitPickaxeSwings++; break;
        }
    }

    private void HandleVolcanoRockBroken() => exitSearches++;
    private int GetBombsUsedCurrent() => bombsUsed;
    private Mining.ShotRelease? GetLastShotCurrent() => lastBlastShot;
    private void SetLastShotCurrent(Mining.ShotRelease shot) => lastBlastShot = shot;

    private void BeginFloor(GameLocation mine, Farmer farmer)
    {
        heldUpItem = null;
        currentLocation = mine;
        pendingTransition = null;
        activeBlasts.Clear();
        chestRewards.Clear();
        rejectedStands.Clear();
        rejectedVolcanoActions.Clear();
        rejectedPlacements.Clear();
        skippedForage.Clear();
        rejectedPickaxes.Clear();
        attemptedMonsters.Clear();
        volcanoChestTiles.Clear();
        volcanoChestsCached = false;
        cachedHasBugKiller = AtomicActionRunner.HasBugKiller(farmer);
        bombsUsed = 0;
        profitPickaxeSwings = 0;
        exitSearches = 0;
        treasureSearches = 0;
        blastLootGrace = 0;
        failedBlastPlans = 0;
        consecutiveFailures = 0;
        cachedShaftForecast = null;
        cachedValuation = null;
        currentPlan = null;
        currentBindings = null;
        previousPlannedNodeIds = null;
        needsReplan = true;
        urgentReplan = true;
        ticksSinceReplan = 0;
        lastFloorSignature = default;
        wasReflexBusy = false;
        reflexBusyStartPixel = default;
        watchedIntent = null;
        intentProgressAnchor = default;
        intentNoProgressTicks = 0;

        actionRunner.ReleaseAll();
        loot.Reset();
        motion.Stop();
        motion.InvalidateCache();
    }

    private void ClearRun()
    {
        heldUpItem = null;
        active = false;
        single = false;
        automaticInventory.Relinquish();
        loot.Reset();
        motion.Stop();
        motion.InvalidateCache();
        actionRunner.ReleaseAll();
        snapshotBuilder.Reset();
        currentLocation = null;
        pendingTransition = null;
        shaftOrigin = null;
        harvestFloorEntry = null;
        activeBlasts.Clear();
        chestRewards.Clear();
        rejectedStands.Clear();
        rejectedVolcanoActions.Clear();
        rejectedPlacements.Clear();
        skippedForage.Clear();
        rejectedPickaxes.Clear();
        attemptedMonsters.Clear();
        volcanoChestTiles.Clear();
        volcanoChestsCached = false;
        cachedHasBugKiller = false;
        cachedShaftForecast = null;
        cachedValuation = null;
        currentPlan = null;
        currentBindings = null;
        previousPlannedNodeIds = null;
        needsReplan = false;
        urgentReplan = false;
        ticksSinceReplan = 0;
        lastFloorSignature = default;
        wasReflexBusy = false;
        reflexBusyStartPixel = default;
        watchedIntent = null;
        intentProgressAnchor = default;
        intentNoProgressTicks = 0;
    }

    private bool ShouldHoldForBlastLootGrace() =>
        blastLootGrace > 0
        && !actionRunner.IsTransitionLocked
        && currentPlan is not null
        && IsDepartureIntent(currentPlan.PrimaryIntent);

    private void HoldForBlastLootGrace(GameLocation mine, Farmer farmer, ModConfig config, AtomicExecutionContext execCtx)
    {
        DwaContext dwa = actionRunner.BuildDwaContext(execCtx, includeLootHints: true);
        if (LocalDwa.IsPositionThreatened(farmer, in dwa))
            motion.Evade(mine, farmer, in dwa, config.DiagonalMovement);
        else
            motion.Stop();
    }

    private bool CanContinueSameTick(Farmer farmer) =>
        Context.IsPlayerFree
        && !Game1.isWarping
        && !Game1.fadeToBlack
        && !farmer.UsingTool
        && !farmer.isEating
        && farmer.CanMove
        && !farmer.FarmerSprite.PauseForSingleAnimation
        && !automaticInventory.IsPickupPause
        && Game1.activeClickableMenu is null
        && farmer.health > 0;

    private void TickNonCombatIntentWatchdog(Farmer farmer)
    {
        FloorIntent? intent = actionRunner.CurrentIntent;
        if (intent is null
            || actionRunner.IsTransitionLocked
            || intent is FightTargetIntent or WaitForActiveBlastsIntent or PrepositionForBlastIntent
                or SweepLootIntent or HandoffIntent)
        {
            watchedIntent = null;
            intentNoProgressTicks = 0;
            return;
        }

        Point standing = farmer.StandingPixel;
        if (!AtomicActionRunner.IsSameOngoingIntent(watchedIntent, intent))
        {
            watchedIntent = intent;
            intentProgressAnchor = standing;
            intentNoProgressTicks = 0;
            return;
        }

        int dx = standing.X - intentProgressAnchor.X;
        int dy = standing.Y - intentProgressAnchor.Y;
        if (dx * dx + dy * dy >= IntentProgressPixels * IntentProgressPixels)
        {
            intentProgressAnchor = standing;
            intentNoProgressTicks = 0;
            return;
        }

        if (++intentNoProgressTicks >= NonCombatIntentWatchdogTicks)
        {
            intentProgressAnchor = standing;
            intentNoProgressTicks = 0;
            urgentReplan = true;
            needsReplan = true;
        }
    }

    private void Handoff(Farmer farmer, string message)
    {
        bool wasSingle = single;
        Stop(farmer, message);
        if (!wasSingle && pauseOnAutomaticStop && Game1.activeClickableMenu is null && Context.IsPlayerFree
            && !Game1.isWarping && !Game1.fadeToBlack && farmer.health > 0)
            automaticInventory.OpenForPlayer();
    }

    private void StopForNight(Farmer farmer)
    {
        actionRunner.CancelWatering();
        actionRunner.TryDismissActiveReceipt();
        bool inventoryOpen = AutomaticInventory.IsOpen;
        if (!inventoryOpen && (!Context.IsPlayerFree || Game1.isWarping || Game1.fadeToBlack
            || farmer.UsingTool || farmer.isEating || farmer.health <= 0))
        {
            motion.Stop();
            return;
        }

        automaticInventory.Relinquish();
        Stop(farmer, helper.Translation.Get("status.night-protection"));
        if (!inventoryOpen)
            automaticInventory.OpenForPlayer();
    }

    private bool UpdateExplosions(Farmer farmer)
    {
        for (int i = activeBlasts.Count - 1; i >= 0; i--)
        {
            Mining.ActionState state = activeBlasts[i].Update();
            if (state == Mining.ActionState.Working)
                continue;

            activeBlasts.RemoveAt(i);
            if (state == Mining.ActionState.Failed)
            {
                Handoff(farmer, helper.Translation.Get("status.blast-unconfirmed"));
                return false;
            }

            blastLootGrace = Context.IsMultiplayer ? MultiplayerBlastLootGrace : LocalBlastLootGrace;
            motion.InvalidateCache();
            urgentReplan = true;
            needsReplan = true;
        }

        return true;
    }

    private void UpdateAbandonedExplosions()
    {
        if (abandonedExplosions is null || Game1.player?.currentLocation is not { } loc
            || !abandonedExplosions.TryGetValue(loc, out List<Mining.Pending>? list))
            return;

        for (int i = list.Count - 1; i >= 0; i--)
        {
            if (list[i].Update() != Mining.ActionState.Working)
                list.RemoveAt(i);
        }

        if (list.Count == 0)
            abandonedExplosions.Remove(loc);
    }

    private bool HasAbandonedExplosions(GameLocation mine) =>
        abandonedExplosions is not null
        && abandonedExplosions.TryGetValue(mine, out List<Mining.Pending>? list)
        && list.Count > 0;

    private bool IsPickupSafe(GameLocation mine, Farmer farmer, ModConfig config)
    {
        if (Context.IsMultiplayer && farmer.health <= config.HealBelowHealth)
            return false;

        int threatMargin = Context.IsMultiplayer ? 224 : 128;
        return !HasNearbyThreat(mine, farmer, threatMargin);
    }

    private bool HasImminentMultiplayerThreat(GameLocation mine, Farmer farmer) =>
        HasNearbyThreat(mine, farmer, marginPixels: 224);

    private bool HasNearbyThreat(GameLocation mine, Farmer farmer, int marginPixels)
    {
        if (activeBlasts.Count > 0 || HasAbandonedExplosions(mine))
            return true;

        var sprites = mine.temporarySprites;
        for (int i = 0; i < sprites.Count; i++)
        {
            if (sprites[i].bombRadius > 0)
                return true;
        }

        Rectangle nearby = farmer.GetBoundingBox();
        nearby.Inflate(marginPixels, marginPixels);
        var characters = mine.characters;
        for (int i = 0; i < characters.Count; i++)
        {
            if (characters[i] is Monster { Health: > 0, IsInvisible: false, DamageToFarmer: > 0 } monster
                && monster is not Mummy { reviveTimer.Value: > 0 } && nearby.Intersects(monster.GetBoundingBox()))
                return true;
        }

        foreach (Projectile shot in mine.projectiles)
        {
            if (!shot.destroyMe
                && (shot is BasicProjectile basic && basic.collisionBehavior == BasicProjectile.explodeOnImpact
                    || !shot.damagesMonsters.Value && nearby.Intersects(shot.getBoundingBox())))
                return true;
        }

        return false;
    }

    private void ObserveHarvestFloor(GameLocation mine, Farmer farmer, ModConfig config, bool completedFloor)
    {
        int minutes = Game1.timeOfDay / 100 * 60 + Game1.timeOfDay % 100;
        int millisecondsPerTenMinutes = Game1.realMilliSecondsPerGameTenMinutes + mine.ExtraMillisecondsPerInGameMinute * 10;
        double seconds = (minutes / 10 * (double)millisecondsPerTenMinutes + Game1.gameTimeInterval) / 1000.0;
        int ticks = Game1.ticks;

        MiningItemPolicy policy = config.ItemPolicy(mine);
        MiningValue valuation = GetMiningValue(farmer, config, policy);
        bool targetItemsMode = config.Goal == MiningGoal.TargetItems && policy.HasTargets;
        var stock = CaptureHarvestStock(farmer, policy, valuation, targetItemsMode);

        if (completedFloor && harvestFloorEntry is { } entry && seconds >= entry.Seconds)
        {
            double collected = ComputeCollectedValue(entry.Stock, stock);
            double elapsed = seconds - entry.Seconds;
            if (elapsed <= 0.001 && ticks > entry.Ticks)
                elapsed = (ticks - entry.Ticks) / 60.0;

            if (elapsed > 0.0 || collected > 0.0)
            {
                harvestRate.Observe(collected, Math.Max(0.05, elapsed));
                observedHarvestFloors++;
            }
        }

        harvestFloorEntry = (config.Goal, policy, config.ItemValues, stock, seconds, ticks);
    }

    private static Dictionary<(string Id, int Quality), (int Count, double UnitValue)> CaptureHarvestStock(
        Farmer farmer, MiningItemPolicy policy, MiningValue valuation, bool targetItemsMode)
    {
        var stock = new Dictionary<(string Id, int Quality), (int Count, double UnitValue)>();
        var items = farmer.Items;

        if (targetItemsMode)
        {
            var prices = valuation.HarvestPrices;
            for (int i = 0; i < items.Count; i++)
            {
                Item? item = items[i];
                if (item is null || item.Stack <= 0)
                    continue;
                if (!prices.TryGetValue(item.QualifiedItemId, out double unitPrice) || unitPrice <= 0.0)
                    continue;

                var key = (item.QualifiedItemId, 0);
                if (stock.TryGetValue(key, out var existing))
                    stock[key] = (existing.Count + item.Stack, unitPrice);
                else
                    stock[key] = (item.Stack, unitPrice);
            }
            return stock;
        }

        for (int i = 0; i < items.Count; i++)
        {
            Item? item = items[i];
            if (item is null || item.Stack <= 0)
                continue;

            string id = item.QualifiedItemId;
            if (policy.HandlingFor(id) == ItemHandling.Discard)
                continue;

            double unitValue = valuation.Get(item);
            if (unitValue <= 0.0)
                continue;

            var key = (id, item.Quality);
            if (stock.TryGetValue(key, out var existing))
                stock[key] = (existing.Count + item.Stack, Math.Max(existing.UnitValue, unitValue));
            else
                stock[key] = (item.Stack, unitValue);
        }

        return stock;
    }

    private static double ComputeCollectedValue(
        Dictionary<(string Id, int Quality), (int Count, double UnitValue)> previous,
        Dictionary<(string Id, int Quality), (int Count, double UnitValue)> current)
    {
        double collected = 0.0;
        foreach (var (key, entry) in current)
        {
            int prevCount = previous.TryGetValue(key, out var prev) ? prev.Count : 0;
            int gained = entry.Count - prevCount;
            if (gained > 0)
                collected += gained * entry.UnitValue;
        }
        return collected;
    }

    private MiningValue GetMiningValue(Farmer farmer, ModConfig config, MiningItemPolicy policy)
    {
        if (cachedValuation is not { } entry || !ReferenceEquals(entry.Prices, config.ItemValues)
            || !ReferenceEquals(entry.Policy, policy))
        {
            cachedValuation = entry = (config.ItemValues, policy, new MiningValue(farmer, config, policy));
        }
        return entry.Value;
    }

    private (int Levels, int Damage) GetShaftForecast(MineShaft mine, bool predictDepth)
    {
        if (cachedShaftForecast is not { } forecast || forecast.PredictDepth != predictDepth)
        {
            var (levels, damage) = Stairs.ForecastShaft(mine, predictDepth);
            cachedShaftForecast = forecast = (predictDepth, levels, damage);
        }
        return (forecast.Levels, forecast.Damage);
    }

    private bool HasActiveChestRewards(GameLocation mine)
    {
        if (chestRewards.Count == 0)
            return false;

        foreach (Debris d in chestRewards)
        {
            if (d.Chunks.Count > 0 && mine.debris.Contains(d) && !loot.IsSkipped(d))
                return true;
        }
        return false;
    }

    private string ResolveBlockedLootName(Farmer farmer)
    {
        if (currentBindings is not null)
        {
            foreach (LootBinding lb in currentBindings.Loot.Values)
            {
                if (!lb.Required)
                    continue;
                for (int i = 0; i < lb.Drops.Length; i++)
                {
                    Debris drop = lb.Drops[i];
                    if (drop.Chunks.Count > 0 && loot.TryGetDropInfo(drop, out DropItemInfo info)
                        && !Loot.CanAccept(farmer, drop, in info))
                        return info.Materialize().DisplayName;
                }
            }

            foreach (LootBinding lb in currentBindings.Loot.Values)
            {
                if (lb.Required && lb.ItemIds.Length > 0
                    && ItemRegistry.GetData(lb.ItemIds[0])?.DisplayName is { Length: > 0 } name)
                    return name;
            }
        }

        return "loot";
    }

    private (bool LadderHasSpawned, int UnopenedChests, bool InventoryFull) CaptureFloorSignature(
        GameLocation mine, Farmer farmer)
    {
        bool ladderSpawned = mine is MineShaft shaft && shaft.ladderHasSpawned;
        int unopenedChests = CountUnopenedChests(mine);
        bool inventoryFull = farmer.freeSpotsInInventory() == 0;
        return (ladderSpawned, unopenedChests, inventoryFull);
    }

    private int CountUnopenedChests(GameLocation mine)
    {
        int count = 0;
        if (mine is VolcanoDungeon)
        {
            if (!volcanoChestsCached)
            {
                volcanoChestTiles.Clear();
                foreach (var pair in mine.Objects.Pairs)
                {
                    if (pair.Value is Chest chest && !chest.playerChest.Value && !chest.giftbox.Value && chest.Items.HasAny())
                        volcanoChestTiles.Add(pair.Key);
                }
                volcanoChestsCached = true;
                return volcanoChestTiles.Count;
            }

            for (int i = volcanoChestTiles.Count - 1; i >= 0; i--)
            {
                if (mine.Objects.TryGetValue(volcanoChestTiles[i], out StardewValley.Object? obj)
                    && obj is Chest chest && !chest.playerChest.Value && !chest.giftbox.Value && chest.Items.HasAny())
                {
                    count++;
                }
                else
                {
                    volcanoChestTiles.RemoveAt(i);
                }
            }
            return count;
        }
        else
        {
            foreach (var pair in mine.overlayObjects)
            {
                if (pair.Value is Chest chest && !chest.playerChest.Value && !chest.giftbox.Value && chest.Items.HasAny())
                    count++;
            }
        }
        return count;
    }

    private static int HeartbeatTicksFor(FloorIntent intent) => intent switch
    {
        SweepLootIntent or WaitForActiveBlastsIntent => PassiveIntentHeartbeatTicks,
        _ => ActiveIntentHeartbeatTicks
    };

    private void RejectStand(Point tile) => rejectedStands[tile] = Game1.ticks + StandBlacklistTicks;

    private bool IsRejectedStand(Point tile) =>
        rejectedStands.TryGetValue(tile, out int expiry) && Game1.ticks < expiry;

    private void RejectVolcanoAction((VolcanoTraversal.ActionKind Kind, Point Stand, Point Tile) action) =>
        rejectedVolcanoActions[action] = Game1.ticks + VolcanoActionBlacklistTicks;

    private bool IsRejectedVolcanoAction((VolcanoTraversal.ActionKind Kind, Point Stand, Point Tile) action) =>
        rejectedVolcanoActions.TryGetValue(action, out int expiry) && Game1.ticks < expiry;

    private static bool IsDepartureIntent(FloorIntent intent) => intent switch
    {
        TakeExitIntent or PlaceStaircaseIntent => true,
        VolcanoActionIntent v => v.Action.Kind == VolcanoActionKind.ExitWarp,
        _ => false
    };

    private static string ResolveStatusKey(GameLocation mine, string? reasonKey, bool isChestScenario) => reasonKey switch
    {
        "status.no-exit-found" => mine is VolcanoDungeon ? "status.volcano-route-blocked" : "status.exit-no-targets",
        "status.inventory-full" => isChestScenario ? "status.treasure-inventory-full" : "status.pickup-inventory-full",
        null or "" => "status.intervention-needed",
        _ => reasonKey
    };

    private static string DepartureStatus(GameLocation location) => MineExpedition.IsVolcano(location) ? "status.left-volcano"
        : MineExpedition.IsOrdinaryMine(location) ? "status.left-mines" : "status.left-cavern";

    private static string TargetStatus(GameLocation location, bool hasChest)
    {
        if (MineExpedition.IsVolcano(location))
            return hasChest ? "status.volcano-target-chest" : "status.volcano-target";
        return hasChest ? "status.mines-target-treasure" : "status.mines-target";
    }

    private void Notify(string message)
    {
        Game1.chatBox.addInfoMessage(message);
        monitor.Log(message, LogLevel.Trace);
    }
}
