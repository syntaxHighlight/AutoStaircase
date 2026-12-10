using System.Runtime.CompilerServices;
using Microsoft.Xna.Framework;
using StardewModdingAPI;
using StardewValley;
using StardewValley.Locations;
using StardewValley.Monsters;
using StardewValley.Projectiles;

namespace AutoStaircase;

internal sealed partial class DescentRun
{
    private enum Phase
    {
        Idle, Inspect, FindTreasure, PlanFloor, PerformAction,
        WalkToBlast, AwaitBlast, Collect, WalkToVolcanoForage, ClearInfested, FightFloorMonster,
        WalkToExit, WalkToPlace, AwaitLadder
    }

    private sealed record MiningOpportunity(double Net, Mining.PickaxeTarget? Pickaxe,
        IReadOnlyList<Mining.Candidate> Blasts);

    private const int MapChangeTimeout = 180;
    private const int PickupTimeout = 240;
    private const int LocalBlastLootGrace = 8;
    private const int MultiplayerBlastLootGrace = 24;
    private const int ProfitPickaxeLimit = 12;
    private const int BlastPlanFailureLimit = 3;
    private const int CombatExitScanInterval = 8;
    private const double PickupPauseThresholdMilliseconds = 50;
    private readonly IModHelper helper;
    private readonly IMonitor monitor;
    private readonly Navigation navigation;
    private readonly RouteCache routeCache = new(CombatExitScanInterval);
    private readonly ToolControls tools = new();
    private readonly Loot loot = new();
    private readonly AutomaticInventory automaticInventory = new();
    private RingLoadouts ringLoadouts = new();
    private readonly ArmoredBugEvasion armoredBugEvasion = new();
    private readonly HarvestRate harvestRate = new();
    private OpeningThresholdHistory? openingHistory;
    private Survival survival;
    private FloorState? floor;
    private MineShaft? shaftOrigin;
    private ProjectileDefense? projectileDefense;
    private ProjectileDefense? activeProjectileDefense;
    private bool checkedProjectileDefense;
    private int mayInterruptCheckedTick = int.MinValue;
    private Rectangle mayInterruptCheckedBox;
    private int mayInterruptExplosionsCount;
    private bool mayInterruptResult;
    private Phase phase;
    private bool single;
    private bool pauseOnAutomaticStop;
    private (int Base, OpeningThresholdOptions Options) openingHistoryConfig;
    private (MiningItemPolicy Policy, Dictionary<string, int?> Prices, Dictionary<string, int> Stock, double Seconds)? harvestFloorEntry;
    // A floor can stop updating its projectiles when empty. Keep their tracking only as long as the floor exists.
    private ConditionalWeakTable<GameLocation, List<Mining.Pending>>? abandonedExplosions;
    private Mining.ShotRelease? lastBlastShot;

    internal DescentRun(IModHelper helper, IMonitor monitor)
    {
        this.helper = helper;
        this.monitor = monitor;
        navigation = new(helper);
        survival = new(tools);
    }

    internal bool Active => phase != Phase.Idle;
    internal bool OwnsPickupMenu => automaticInventory.IsPickupPause && automaticInventory.OwnsMenu;
    internal bool? MiningActivity => phase switch
    {
        Phase.Idle => null,
        Phase.WalkToBlast or Phase.AwaitBlast or Phase.Collect or Phase.WalkToVolcanoForage
            or Phase.ClearInfested or Phase.FightFloorMonster => true,
        Phase.PlanFloor when floor is { Explosions.Count: > 0 } or { BlastLootGrace: > 0 } || loot.IsPlanning => true,
        Phase.PerformAction => currentAction!.IsMining,
        _ => false
    };

    private bool CanPlanFloorBlasts => floor!.FailedPlans < BlastPlanFailureLimit;
    private bool CanBePlanningPickup => phase is Phase.PlanFloor or Phase.Collect;

    internal void Start(GameLocation mine, Farmer farmer, bool singleDescent)
    {
        ReleaseCompletedPickaxe();
        if (settlingSwing is not null)
        {
            Notify(helper.Translation.Get("status.pickaxe-in-progress"));
            return;
        }

        if (HasAbandonedExplosions(mine))
        {
            Notify(helper.Translation.Get("status.explosive-in-progress"));
            return;
        }

        single = singleDescent;
        openingHistory?.Reset();
        harvestRate.Reset();
        harvestFloorEntry = null;
        BeginFloor(mine);
        if (single && MineExpedition.IsSkullCavern(mine) && !Stairs.Has(farmer))
            Stop(farmer, helper.Translation.Get("status.no-staircase"));
    }

    internal void Stop(Farmer farmer, string? message = null)
    {
        navigation.Stop();
        ReleaseAction();
        ReleaseCompletedPickaxe();
        survival.Reset(farmer);
        RestoreRings(farmer);
        if (floor is { Explosions.Count: > 0 } currentFloor)
            (abandonedExplosions ??= new()).GetOrCreateValue(currentFloor.Location).AddRange(currentFloor.Explosions);
        ClearRun();
        if (message is not null)
            Notify(message);
    }

    private void RestoreRings(Farmer farmer)
    {
        if (!ringLoadouts.TryRestore(farmer))
            Notify(helper.Translation.Get("status.ring-restore-failed"));
    }

    internal void ResumeManually(Farmer farmer)
    {
        if (automaticInventory.IsPickupPause)
            automaticInventory.Relinquish();
        Stop(farmer, helper.Translation.Get("status.manual-control"));
    }

    private void Handoff(Farmer farmer, string message)
    {
        Stop(farmer, message);
        if (!single && pauseOnAutomaticStop && Context.IsPlayerFree
            && !Game1.isWarping && !Game1.fadeToBlack && farmer.health > 0)
            automaticInventory.OpenForPlayer();
    }

    private void StopForNight(Farmer farmer)
    {
        if (currentAction is VolcanoStep volcano)
            volcano.CancelWater();
        bool inventoryOpen = AutomaticInventory.IsOpen;
        if (!inventoryOpen && (!Context.IsPlayerFree || Game1.isWarping || Game1.fadeToBlack
            || farmer.UsingTool || farmer.isEating || farmer.health <= 0))
        {
            navigation.Stop();
            if (CanBePlanningPickup)
                CancelPickupPlanning();
            return;
        }

        // Leave the already open inventory with the player when the night cutoff returns control.
        automaticInventory.Relinquish();
        Stop(farmer, helper.Translation.Get("status.night-protection"));
        if (!inventoryOpen)
            automaticInventory.OpenForPlayer();
    }

    internal void Reset()
    {
        navigation.Stop();
        ReleaseAction();
        settlingSwing?.Reset();
        settlingSwing = null;
        tools.Reset();
        survival = new(tools);
        ringLoadouts = new();
        abandonedExplosions = null;
        lastBlastShot = null;
        ClearRun();
    }

    private void ClearRun()
    {
        automaticInventory.Close();
        loot.Reset();
        routeCache.InvalidateAll();
        navigation.InvalidateTopologyCache();
        ChangePhase(Phase.Idle);
        floor = null;
        harvestFloorEntry = null;
        shaftOrigin = null;
        projectileDefense = null;
        activeProjectileDefense = null;
        checkedProjectileDefense = false;
        mayInterruptCheckedTick = int.MinValue;
    }

    internal void Update(Farmer farmer, ModConfig config)
    {
        activeProjectileDefense = null;
        checkedProjectileDefense = false;
        UpdateAbandonedExplosions();
        ReleaseCompletedPickaxe();
        if (!Active)
        {
            survival.Reset(farmer);
            return;
        }

        pauseOnAutomaticStop = config.PauseOnAutomaticStop;
        if (!config.Enabled)
        {
            Stop(farmer);
            return;
        }

        MiningItemPolicy policy = ItemPolicy(config);
        if (harvestFloorEntry is { } harvest && (!policy.HasTargets
            || !ReferenceEquals(harvest.Prices, config.ItemValues) || !ReferenceEquals(harvest.Policy, policy)))
        {
            harvestRate.Reset();
            harvestFloorEntry = null;
        }

        GameLocation mine = farmer.currentLocation;
        FloorState currentFloor = floor!;
        GameLocation floorLocation = currentFloor.Location;
        if (!MineExpedition.IsSupported(mine))
        {
            Stop(farmer, helper.Translation.Get(DepartureStatus(floorLocation)));
            return;
        }
        if (MineExpedition.IsVolcano(mine))
            tools.ReleaseFinished(farmer);

        bool fastStaircases = !single && config.FastStaircases && MineExpedition.IsSkullCavern(mine);
        if (!fastStaircases && automaticInventory.Reason == InventoryPauseReason.StaircaseFade)
            automaticInventory.Close();

        FloorTransition? pendingDescent = PendingDescent;
        if (pendingDescent is FloorTransition.Mine mineTransition)
            mineTransition.ObserveRequest(floorLocation);

        bool awaitingDescent = pendingDescent is not null;

        // Multiplayer can replace the origin map before it synchronizes the destination.
        if (mine != floorLocation && (!awaitingDescent || MineExpedition.IsVolcano(mine) != MineExpedition.IsVolcano(floorLocation)
            || MineExpedition.Level(mine) != MineExpedition.Level(floorLocation)))
        {
            if (pendingDescent?.Matches(floorLocation, mine) != true)
            {
                monitor.Log($"Mine changed from level {MineExpedition.Level(floorLocation)} to {MineExpedition.Level(mine)} during {phase}. "
                    + $"Expected: {pendingDescent}.", LogLevel.Trace);
                Stop(farmer, helper.Translation.Get("status.unexpected-floor-change"));
                return;
            }
            if (HasAbandonedExplosions(mine))
            {
                Handoff(farmer, helper.Translation.Get("status.explosive-in-progress"));
                return;
            }
            monitor.Log($"Reached mine level {MineExpedition.Level(mine)} via an original game exit. Tick {Game1.ticks}, fading {Game1.fadeToBlack}.",
                LogLevel.Trace);
            if (single && !MineExpedition.ReachedTarget(mine, config))
            {
                Stop(farmer);
                return;
            }
            bool viaShaft = pendingDescent is FloorTransition.Mine { IsShaft: true };
            if (viaShaft)
                shaftOrigin = (MineShaft)floorLocation;
            if (!single && policy.HasTargets)
                ObserveHarvestFloor(mine, farmer, config, completedFloor: true);
            BeginFloor(mine);
            currentFloor = floor!;
            if (fastStaircases && !viaShaft)
                automaticInventory.BufferStaircaseFade(farmer);
        }
        else if (!single && policy.HasTargets && harvestFloorEntry is null)
            ObserveHarvestFloor(mine, farmer, config, completedFloor: false);

        if (automaticInventory.HoldStaircaseFade(farmer))
            return;

        if (shaftOrigin is not null && Stairs.TryDismissShaftLanding(MineExpedition.Level(mine) - shaftOrigin.mineLevel))
            shaftOrigin = null;

        if (automaticInventory.IsPickupPause && !automaticInventory.OwnsMenu)
        {
            ResumeManually(farmer);
            return;
        }

        if (CanBePlanningPickup && (Game1.newDay || Game1.timeOfDay >= 2600 || farmer.passedOut))
        {
            Stop(farmer);
            return;
        }

        if (CanBePlanningPickup && (Game1.isWarping || Game1.locationRequest is not null || Game1.fadeToBlack))
        {
            navigation.Stop();
            CancelPickupPlanning();
            return;
        }

        if (!single && currentAction is not (FloorTransition or TreasureAction { Receipt: not null })
            && NightProtection.IsDue(Game1.timeOfDay, config.NightProtectionTime))
        {
            StopForNight(farmer);
            return;
        }

        if (!config.AutoSwitchMiningRings)
            RestoreRings(farmer);

        if (automaticInventory.IsPickupPause)
        {
            bool pulling = automaticInventory.Reason == InventoryPauseReason.PullingLoot;
            bool enabled = pulling ? config.PauseWhilePullingLoot : config.PauseWhilePlanningPickup;
            if (!enabled || !CanPausePickup(mine, farmer) || Stairs.IsInputLocked(farmer)
                || Game1.currentMinigame is not null || Game1.messagePause || Game1.pauseTime > 0f
                || farmer.health <= 0 || farmer.UsingTool || farmer.isEating || farmer.FarmerSprite.PauseForSingleAnimation)
                CancelPickupPlanning();
            else if (pulling ? !loot.ContinuePullPause(mine, farmer)
                : loot.AdvancePlanning())
                automaticInventory.Close();
            return;
        }

        if (currentFloor.BlastLootGrace > 0 && Game1.shouldTimePass())
            currentFloor.BlastLootGrace--;
        if (!UpdateExplosions(farmer, config))
            return;

        if (!single && config.CancelPickaxeRecovery)
        {
            ActionSwing?.TryCancelRecovery();
            survival.TryCancelPickaxeRecovery();
        }

        if (currentFloor.OverlapAttempted && phase != Phase.AwaitBlast && currentFloor.Explosions.Count > 0
            && !DecisionRules.CanAcceptDamage(Mining.OverlapHealth(farmer, currentFloor.Explosions), 0, config.MinimumBombHealth))
        {
            currentFloor.ProfitBlasts.Clear();
            ChangePhase(Phase.AwaitBlast);
        }

        if (phase == Phase.AwaitBlast)
        {
            WaitForBlast(mine, farmer, config);
            return;
        }

        if (currentAction is { WalkTarget: null } awaitingAction)
        {
            awaitingAction.Advance(this, mine, farmer, config);
            return;
        }

        if (phase == Phase.FightFloorMonster && !ContinueFloorFight(mine, farmer, config))
            return;

        if (!Context.IsPlayerFree || Game1.isWarping || Game1.fadeToBlack || farmer.UsingTool || farmer.isEating)
        {
            navigation.Stop();
            if (CanBePlanningPickup)
                CancelPickupPlanning();
            if (!single)
                survival.TryRecoverOrRepeatMelee(mine, farmer, config.HealBelowHealth, config.CancelMeleeRecovery,
                    canRepeat: currentFloor.Explosions.Count == 0 && !armoredBugEvasion.NeedsAttention
                        && !(phase == Phase.FightFloorMonster && FloorCombat.NeedsSeparation(farmer, currentFloor.FloorCombat!.Target)));
            return;
        }

        if ((fastStaircases || CanBePlanningPickup) && Stairs.IsInputLocked(farmer))
        {
            navigation.Stop();
            if (CanBePlanningPickup)
                CancelPickupPlanning();
            return;
        }

        if (config.AutoSwitchMiningRings)
            ringLoadouts.SetScene(farmer, magnetism: currentFloor.Explosions.Count == 0
                && (phase == Phase.Collect || phase == Phase.WalkToExit && currentFloor.LeadingPullsToExit));

        if (phase == Phase.AwaitLadder)
        {
            if (!Stairs.HasExitAt((MineShaft)mine, currentFloor.TargetExit))
            {
                if (++currentFloor.TicksInPhase >= MapChangeTimeout)
                    Handoff(farmer, helper.Translation.Get("status.placed-exit-missing"));
                return;
            }

            PreparePlacedLadderExit(farmer, fastStaircases);
        }

        currentFloor.TicksInPhase++;
        if (phase == Phase.Inspect)
        {
            if (fastStaircases)
                monitor.Log($"Inspecting mine level {MineExpedition.Level(mine)} for fast staircase descent. Tick {Game1.ticks}.", LogLevel.Trace);
            if (single && !MineExpedition.ReachedTarget(mine, config))
            {
                if (mine is VolcanoDungeon volcano)
                    PlanVolcanoExit(volcano, farmer, config);
                else if (MineExpedition.IsOrdinaryMine(mine) && GetDescentPlan(mine, farmer, config, allowPlacement: false) is { } exit)
                    StartDescent(exit);
                else if (Stairs.Has(farmer))
                    PlanSinglePlacement((MineShaft)mine, farmer);
                else
                    Stop(farmer, helper.Translation.Get("status.no-staircase"));
            }
            else
                PlanTreasure(mine, farmer, config);
            if (phase is not (Phase.PlanFloor or Phase.PerformAction))
                return;
        }

        if (!single)
        {
            Point? destination = phase switch
            {
                Phase.WalkToBlast or Phase.WalkToExit or Phase.WalkToPlace or Phase.WalkToVolcanoForage => currentFloor.Stand,
                Phase.PerformAction => currentAction!.WalkTarget,
                Phase.FightFloorMonster when currentFloor.FloorCombat!.HasApproach => currentFloor.Stand,
                Phase.Collect => currentFloor.PickupDestination,
                _ => null
            };
            armoredBugEvasion.Observe(mine, farmer);
            RouteMap? movementMap = destination.HasValue || armoredBugEvasion.NeedsAttention
                ? currentAction is VolcanoStep step ? VolcanoWalkRoutes((VolcanoDungeon)mine, farmer, step)
                    : Routes(mine, farmer)
                : null;
            Point? movementStep = armoredBugEvasion.HasThreats && movementMap is not null
                ? armoredBugEvasion.NextCombatTile(movementMap, farmer, destination)
                : destination is Point goal ? navigation.NextWaypoint(movementMap!, farmer, goal) : null;
            Point? nextTile = phase == Phase.Collect && currentFloor.PickupDirectStep ? destination : movementStep;
            if (currentAction is VolcanoStep { Action: { Kind: VolcanoTraversal.ActionKind.ClearMonster } obstruction }
                && Navigation.IsCentered(farmer.StandingPixel, obstruction.Stand))
                nextTile = obstruction.Tile;
            Point? projectileStep = phase == Phase.Collect ? null : movementStep;
            if (currentFloor.FloorCombat?.Target is RockCrab crab && phase == Phase.FightFloorMonster && nextTile is null)
                nextTile = crab.TilePoint;
            Phase beforeSurvival = phase;
            if (!ContinueAfterSurvival(mine, farmer, config, nextTile, maintainBuffs: currentFloor.Explosions.Count == 0, projectileStep))
            {
                if (CanBePlanningPickup)
                    CancelPickupPlanning();
                if (phase == beforeSurvival && currentFloor.TicksInPhase > 0)
                    currentFloor.TicksInPhase--;
                return;
            }

            if (destination is null && currentFloor.Explosions.Count == 0 && armoredBugEvasion.NeedsAttention
                && FollowArmoredBugPlan(mine, farmer, Routes(mine, farmer), target: null) is MoveStatus.Moving or MoveStatus.Waiting)
            {
                if (CanBePlanningPickup)
                    CancelPickupPlanning();
                if (Active && currentFloor.TicksInPhase > 0)
                    currentFloor.TicksInPhase--;
                return;
            }
        }

        // Fall through only when a completed decision needs no movement or new survival check.
        bool advanceStaircase = fastStaircases && !armoredBugEvasion.NeedsAttention;
        switch (phase)
        {
            case Phase.FindTreasure:
                PlanTreasure(mine, farmer, config);
                break;
            case Phase.PerformAction:
                currentAction!.Advance(this, mine, farmer, config);
                break;
            case Phase.PlanFloor:
                PlanFloor(mine, farmer, config);
                if (advanceStaircase && phase == Phase.Collect)
                    goto case Phase.Collect;
                if (advanceStaircase && phase == Phase.WalkToPlace && currentFloor.Stand == farmer.TilePoint)
                    goto case Phase.WalkToPlace;
                break;
            case Phase.WalkToBlast:
                WalkToBlast(mine, farmer, config);
                break;
            case Phase.Collect:
                Collect(mine, farmer, config);
                break;
            case Phase.WalkToVolcanoForage:
                CollectVolcanoForage((VolcanoDungeon)mine, farmer, config);
                break;
            case Phase.ClearInfested:
                ClearInfested((MineShaft)mine, farmer, config);
                break;
            case Phase.FightFloorMonster:
                if (currentFloor.FloorCombat!.HasApproach && Walk(mine, farmer, currentFloor.Stand) is MoveStatus.Blocked or MoveStatus.TimedOut)
                {
                    currentFloor.FloorCombat.HasApproach = false;
                    routeCache.InvalidateAll();
                }
                break;
            case Phase.WalkToPlace:
                PlaceStaircase((MineShaft)mine, farmer, config);
                if (advanceStaircase && phase == Phase.AwaitLadder && Stairs.HasExitAt((MineShaft)mine, currentFloor.TargetExit))
                {
                    PreparePlacedLadderExit(farmer, fastStaircases);
                    goto case Phase.WalkToExit;
                }
                break;
            case Phase.WalkToExit:
                UseExit((MineShaft)mine, farmer, config);
                break;
        }
    }

    private void BeginFloor(GameLocation mine)
    {
        floor = new FloorState(mine);
        loot.Reset();
        routeCache.InvalidateAll();
        ChangePhase(Phase.Inspect);
    }

    private void PlanTreasure(GameLocation mine, Farmer farmer, ModConfig config)
    {
        if (ShouldDescendFirst(mine, config))
        {
            ChangePhase(Phase.PlanFloor);
            return;
        }

        FloorState currentFloor = floor!;
        var unopened = Treasure.GetUnopened(mine);
        bool reachedTarget = MineExpedition.ReachedTarget(mine, config);
        if (reachedTarget && (unopened.Count == 0 || !config.AutoCollectTreasure))
        {
            if (currentFloor.ChestRewards.Count > 0 && PlanLoot(mine, farmer, config, null, commit: false).Status != LootStatus.Complete)
            {
                StartPickup(farmer, config, null, canLeave: false);
                return;
            }

            string status = TargetStatus(mine, unopened.Count > 0);
            Handoff(farmer, helper.Translation.Get(status, new { Floor = MineExpedition.Level(mine) }));
            return;
        }

        if (config.SkipTreasureFloors && MineExpedition.IsSkullCavern(mine)
            && (unopened.Count > 0 || Treasure.IsRewardFloor(mine)))
        {
            ChangePhase(Phase.PlanFloor);
            return;
        }

        if (unopened.Count == 0 || (MineExpedition.IsVolcano(mine) && !config.AutoCollectTreasure))
        {
            currentFloor.SearchingTreasureShaft = !MustClearMonsters(mine)
                && config.SearchTreasureShafts && config.AutoShafts && Treasure.IsRewardFloor(mine);
            currentFloor.AllowProfitMining = !MustClearMonsters(mine) && !currentFloor.SearchingTreasureShaft;
            ChangePhase(Phase.PlanFloor);
            return;
        }
        if (!config.AutoCollectTreasure)
        {
            Handoff(farmer, helper.Translation.Get("status.treasure-unopened"));
            return;
        }

        if (mine is VolcanoDungeon volcano)
        {
            PlanVolcanoTreasure(volcano, farmer, config, unopened);
            return;
        }

        RouteMap map = Routes(mine, farmer);
        (TreasureChest Reward, Point Stand)? nearest = null;
        int best = int.MaxValue;
        foreach (TreasureChest reward in unopened)
        {
            if (map.NearestAdjacent(reward.Tile) is not Point approach
                || map.Distance(approach) is not int distance || distance >= best)
                continue;
            best = distance;
            nearest = (reward, approach);
        }
        if (nearest is not { } selected)
        {
            Handoff(farmer, helper.Translation.Get("status.treasure-unreachable"));
            return;
        }
        StartAction(new TreasureAction(selected.Reward, selected.Stand));
    }

    private void PlanFloor(GameLocation mine, Farmer farmer, ModConfig config)
    {
        FloorState currentFloor = floor!;
        if (currentFloor.Explosions.Count == 0 && MineExpedition.ReachedTarget(mine, config))
        {
            PlanTreasure(mine, farmer, config);
            return;
        }

        bool descentComputed = false;
        DescentPlanner.Action? cachedDescent = null;
        DescentPlanner.Action? GetDescent()
        {
            if (!descentComputed)
            {
                descentComputed = true;
                cachedDescent = GetDescentPlan(mine, farmer, config);
            }
            return cachedDescent;
        }

        if (ShouldDescendFirst(mine, config))
        {
            if (TryPursuePriorityMonster(mine, farmer, config))
                return;

            if (GetDescent() is { } priorityDescent)
                StartDescent(priorityDescent);
            else
                PlanExitSearch(mine, farmer, config);
            return;
        }

        bool hasDebris = mine.debris.Count > 0;
        DescentPlanner.Action? lootDescent = hasDebris || currentFloor.BlastLootGrace > 0 ? GetDescent() : null;
        RouteMap? lootExit = hasDebris ? ScanPickupExit(mine, farmer, lootDescent) : null;
        LootPlan pickup = hasDebris ? PlanLoot(mine, farmer, config, lootExit,
            PickupSearchOptions(mine, farmer), commit: false, canLeave: lootDescent is not null) : default;
        if (pickup.Status == LootStatus.Planning)
        {
            WaitForPickupPlan(mine, farmer, config);
            return;
        }

        if (pickup.Status == LootStatus.Waiting && mine is MineShaft && !armoredBugEvasion.HasThreats
            && TryLeadPickupsToExit(mine, farmer, config, lootDescent))
            return;

        if (pickup.Required || currentFloor.BlastLootGrace > 0)
        {
            StartPickup(farmer, config, lootExit, lootDescent is not null);
            return;
        }

        if (TryPursuePriorityMonster(mine, farmer, config))
            return;

        if (mine is VolcanoDungeon volcano && currentFloor.Explosions.Count == 0
            && (PlanCinderShardHarvest(volcano, farmer, config)
                || PlanVolcanoForage(volcano, farmer, config)
                || pickup.Status == LootStatus.Complete && TryPursuePriorityMonster(volcano, farmer, config, dragonToothOnly: true)))
            return;

        MiningOpportunity? mining = currentFloor.AllowProfitMining && !MustClearMonsters(mine)
            ? EvaluateMining(mine, farmer, config, GetDescent()) : null;
        if (pickup.Status != LootStatus.Complete && (mining is null || pickup.Net >= mining.Net))
            StartPickup(farmer, config, lootExit, GetDescent() is not null);
        else if (mining is not null)
            StartMining(mining);
        else if (currentFloor.SearchingTreasureShaft && GetDescent() is not { Shaft: true }
            && CanContinueTreasureShaftSearch(mine, farmer, config) && ToolSwing.AvailablePickaxe(farmer) is not null
            && PlanNearbyStone(mine, SafeRoutes(mine, farmer), StonePurpose.TreasureShaft, config.StairDetourLimit))
            return;
        else if (GetDescent() is { } descent)
            StartDescent(descent);
        else
            PlanExitSearch(mine, farmer, config);
    }

    private MiningOpportunity? EvaluateOverlapMining(GameLocation mine, Farmer farmer, ModConfig config)
    {
        FloorState currentFloor = floor!;
        int remaining = config.BombsPerFloor - currentFloor.BombsUsed;
        if (remaining <= 0)
            return null;

        Rectangle playerBox = farmer.GetBoundingBox();
        var explosions = currentFloor.Explosions;
        for (int i = 0; i < explosions.Count; i++)
        {
            if (Mining.RequiresBlastClearance(explosions[i]) && explosions[i].IntersectsDamage(playerBox))
                return null;
        }

        RouteMap map = OverlapRoutes(SafeRoutes(mine, farmer), farmer);
        if (currentFloor.ProfitBlasts.TryPeek(out Mining.Candidate? planned)
            && Mining.RefreshShotTool(farmer, planned) is { } refreshed && IsViable(refreshed))
        {
            IReadOnlyList<Mining.Candidate> actions = RefillsBlastQueue(config)
                ? [refreshed, .. currentFloor.ProfitBlasts.Skip(1)] : [refreshed];
            return new MiningOpportunity(0, null, actions);
        }

        var plan = Mining.Plan(mine, farmer, map, config, remaining, farmer.health, pending: explosions,
            isRejectedStand: tile => DescentWalkFailed(map, tile), timeValueOverride: HarvestTimeValue(mine, farmer, config),
            lastShot: lastBlastShot, valuation: GetMiningValue(farmer, config));
        return plan.Actions.Count > 0 && IsViable(plan.Actions[0]) ? new MiningOpportunity(plan.Net, null, plan.Actions) : null;

        bool IsViable(Mining.Candidate action) => !DescentWalkFailed(map, action.Stand)
            && map.Distance(action.Stand) is int distance
            && Mining.CanOverlap(farmer, action, config, explosions, lastBlastShot, distance);
    }

    private RouteMap OverlapRoutes(RouteMap map, Farmer farmer) =>
        routeCache.GetOverlapRoutes(map, farmer, floor!.Explosions);

    private MiningOpportunity? EvaluateMining(GameLocation mine, Farmer farmer, ModConfig config, DescentPlanner.Action? descent)
    {
        SetLuckRings(farmer, config);
        FloorState currentFloor = floor!;
        int remaining = config.BombsPerFloor - currentFloor.BombsUsed;
        RouteMap map = SafeRoutes(mine, farmer);
        MiningItemPolicy policy = ItemPolicy(config);
        bool opening = !policy.HasTargets && currentFloor.BombsUsed == 0 && currentFloor.ProfitPickaxeSwings == 0;
        double? timeValue = HarvestTimeValue(mine, farmer, config);
        var exitDistances = descent is { Place: false } ? map.DistancesTo(descent.Stand) : null;
        Func<Point, int?>? toExit = exitDistances is null ? null
            : tile => exitDistances.TryGetValue(tile, out int distance) ? distance : null;
        int health = survival.HealthAfterAvailableRiskHealing(farmer, config);
        MiningValue valuation = GetMiningValue(farmer, config);
        Dictionary<Point, double> stones = Mining.ScanStoneValues(mine, farmer, config, valuation: valuation);
        var plan = CanPlanFloorBlasts
            ? Mining.Plan(mine, farmer, map, config, remaining, health, requireFloorThreshold: opening,
                toExit: toExit, isRejectedStand: tile => DescentWalkFailed(map, tile), timeValueOverride: timeValue,
                valuation: valuation, precomputedStones: stones)
            : new BlastPlanner.Plan<Mining.Candidate>([], 0);
        MiningOpportunity? opportunity;
        if (Mining.PlanPickaxe(mine, farmer, map, config, ProfitPickaxeLimit - currentFloor.ProfitPickaxeSwings,
                requireFloorThreshold: opening, toExit: toExit, isRejectedStand: tile => DescentWalkFailed(map, tile),
                timeValueOverride: timeValue, valuation: valuation, precomputedStones: stones) is { } ore
            && ore.Net >= plan.Net)
            opportunity = new MiningOpportunity(ore.Net, ore, []);
        else
            opportunity = plan.Actions.Count > 0 && !DescentWalkFailed(map, plan.Actions[0].Stand)
                ? new MiningOpportunity(plan.Net, null, plan.Actions) : null;

        if (!opening || !config.AdaptiveFloorMinimumNet || config.FloorMinimumNet == 0 || config.AdaptiveFloorMaxIncreasePercent == 0
            || descent is null || Treasure.IsRewardFloor(mine))
            return opportunity;

        var settings = (Base: config.FloorMinimumNet, Options: new OpeningThresholdOptions(config.AdaptiveFloorWindowSize,
            config.AdaptiveFloorMinimumSamples, config.AdaptiveFloorMaxIncreasePercent));
        if (openingHistory is null || openingHistoryConfig != settings)
        {
            openingHistoryConfig = settings;
            openingHistory = new OpeningThresholdHistory(settings.Options);
            currentFloor.FloorOpeningThreshold = null;
        }

        if (currentFloor.FloorOpeningThreshold is null)
        {
            currentFloor.FloorOpeningThreshold = openingHistory.Threshold(settings.Base);
            if (currentFloor.Searches == 0 && (opportunity is not null
                || CanPlanFloorBlasts && Mining.HasUsableExplosive(mine, farmer, config, remaining, health)
                || farmer.Stamina > 2 && ToolSwing.AvailablePickaxe(farmer) is not null))
            {
                // All scores below the base gate are equivalent for an upward-only percentile.
                openingHistory.Observe(opportunity?.Net ?? 0);
            }
        }

        return opportunity is { } qualified && qualified.Net >= currentFloor.FloorOpeningThreshold.Value ? qualified : null;
    }

    private double? HarvestTimeValue(GameLocation mine, Farmer farmer, ModConfig config) => ItemPolicy(config).HasTargets
        ? harvestRate.ScorePerSecond(Mining.TimeValuePerSecond(mine, farmer, config))
        : null;

    private void ObserveHarvestFloor(GameLocation mine, Farmer farmer, ModConfig config, bool completedFloor)
    {
        int minutes = Game1.timeOfDay / 100 * 60 + Game1.timeOfDay % 100;
        int millisecondsPerTenMinutes = Game1.realMilliSecondsPerGameTenMinutes + mine.ExtraMillisecondsPerInGameMinute * 10;
        double seconds = (minutes / 10 * (double)millisecondsPerTenMinutes + Game1.gameTimeInterval) / 1000;
        var valuation = GetMiningValue(farmer, config);
        var stock = valuation.TargetStock();
        if (completedFloor && harvestFloorEntry is { } entry && seconds >= entry.Seconds)
            harvestRate.Observe(HarvestRate.CollectedValue(entry.Stock, stock, valuation.HarvestPrices), seconds - entry.Seconds);

        harvestFloorEntry = (ItemPolicy(config), config.ItemValues, stock, seconds);
    }

    private void StartMining(MiningOpportunity opportunity)
    {
        FloorState currentFloor = floor!;
        currentFloor.ProfitBlasts.Clear();
        if (opportunity.Pickaxe is { } ore)
        {
            HeadToStone(ore.Rock, ore.Stand, StonePurpose.Profit);
            return;
        }

        foreach (Mining.Candidate action in opportunity.Blasts)
            currentFloor.ProfitBlasts.Enqueue(action);
        currentFloor.Blast = currentFloor.ProfitBlasts.Peek();
        currentFloor.FindingExitWithBlast = false;
        currentFloor.Stand = currentFloor.Blast.Stand;
        ChangePhase(Phase.WalkToBlast);
    }

    private void WalkToBlast(GameLocation mine, Farmer farmer, ModConfig config)
    {
        FloorState currentFloor = floor!;
        Mining.Candidate plan = currentFloor.Blast!;
        var explosions = currentFloor.Explosions;
        bool waitForNewLoot = RefillsBlastQueue(config) && currentFloor.BlastLootGrace > 0;
        if (currentFloor.OverlapAttempted && (waitForNewLoot || !Mining.CanPlanOverlap(config, explosions)))
        {
            if (waitForNewLoot)
                currentFloor.OverlapAttempted = false;
            ChangePhase(Phase.AwaitBlast);
            return;
        }

        RouteMap? safeApproach = null;
        Func<Rectangle, bool>? permitsSweep = null;
        bool hasClearanceBlast = false;
        for (int i = 0; i < explosions.Count; i++)
        {
            if (Mining.RequiresBlastClearance(explosions[i]))
            {
                hasClearanceBlast = true;
                break;
            }
        }
        if (hasClearanceBlast)
        {
            Rectangle playerBox = farmer.GetBoundingBox();
            if (!KeepsBlastClearance(playerBox))
            {
                RecheckBlastPlan(mine, farmer, config, "The follow-up route left the safe area of the previous bomb.");
                return;
            }
            safeApproach = OverlapRoutes(Routes(mine, farmer), farmer);
            permitsSweep = KeepsBlastClearance;
        }

        bool finishingMummy = plan.DownedMummy is not null;
        if (currentFloor.FindingExitWithBlast || finishingMummy)
        {
            bool rescan = --currentFloor.UpdatesUntilCombatExitScan <= 0;
            if (rescan)
                currentFloor.UpdatesUntilCombatExitScan = CombatExitScanInterval;
            if (TryLeaveDuringFloorFight(mine, farmer, config, nearbyOnly: !rescan))
                return;
        }
        if (explosions.Count > 0 && ItemPolicy(config).HasTargets
            && !KeepsBlastPulls(mine, farmer, config, safeApproach ?? Routes(mine, farmer), currentFloor.Stand))
        {
            currentFloor.HoldForBlastLoot = true;
            ChangePhase(Phase.AwaitBlast);
            return;
        }
        MoveStatus move = Walk(mine, farmer, currentFloor.Stand, safeApproach, permitsSweep);
        if (MovementPending(move))
            return;
        if (move is MoveStatus.Blocked or MoveStatus.TimedOut)
        {
            RecordFailedWalk(mine, farmer, currentFloor.Stand);
            RecheckBlastPlan(mine, farmer, config, "The planned standing tile could not be reached.");
            return;
        }

        routeCache.InvalidateAll();
        if ((currentFloor.FindingExitWithBlast || finishingMummy) && TryLeaveDuringFloorFight(mine, farmer, config))
            return;

        // Native monster damage ignores even blast hits during the melee invincibility window.
        if (finishingMummy && Mining.WaitForMummyShot(plan))
            return;

        if (currentFloor.BombsUsed >= config.BombsPerFloor)
        {
            RecheckBlastPlan(mine, farmer, config, "The explosive limit for this floor was reached.");
            return;
        }

        RouteMap retreatRoutes = Routes(mine, farmer);
        MiningValue? valuation = currentFloor.FindingExitWithBlast || finishingMummy ? null : GetMiningValue(farmer, config);
        Mining.BlastStart result = Mining.TryStart(tools, mine, farmer, plan, config,
            retreatRoutes.Distance, currentFloor.FindingExitWithBlast, explosions, lastBlastShot,
            valuation: valuation, retreatRoutes: retreatRoutes);
        if (result.Explosion is not { } explosion)
        {
            if (result.AwaitingShotCharge)
                return;
            if (result.DamageRequiringHealing > 0 && config.HealBeforeRiskyActions
                && survival.TryHealBeforeRisk(farmer, config, result.DamageRequiringHealing, config.MinimumBombHealth))
                navigation.Stop();
            else
                RecheckBlastPlan(mine, farmer, config, result.Failure);
            return;
        }
        currentFloor.FailedPlans = 0;
        currentFloor.BombsUsed++;
        if (!currentFloor.FindingExitWithBlast && !finishingMummy)
            currentFloor.ProfitBlasts.Dequeue();
        if (!explosion.IsPlacedBomb)
            lastBlastShot = new Mining.ShotRelease(Game1.ticks, Game1.currentGameTime.TotalGameTime.TotalSeconds);
        bool wasOverlapping = explosions.Count > 0;
        explosions.Add(explosion);
        routeCache.InvalidateOverlap();
        currentFloor.OverlapAttempted = explosions.Count >= config.MaxPendingExplosions;
        currentFloor.BlastRetreat = result.Retreat ?? plan.Retreat;
        monitor.Log($"Used {plan.ItemId} on mine level {MineExpedition.Level(mine)} for "
            + (finishingMummy ? "finishing a downed Mummy" : plan.RouteRock.HasValue ? "opening a route"
                : currentFloor.FindingExitWithBlast ? "finding an exit" : "mining for profit")
            + (wasOverlapping ? " while the previous blast was pending." : "."), LogLevel.Trace);
        if (currentFloor.FindingExitWithBlast)
            currentFloor.Searches++;
        ChangePhase(Phase.AwaitBlast);

        bool KeepsBlastClearance(Rectangle box)
        {
            for (int i = 0; i < explosions.Count; i++)
            {
                if (Mining.RequiresBlastClearance(explosions[i]) && explosions[i].IntersectsDamage(box))
                    return false;
            }
            return true;
        }
    }

    private void RecheckBlastPlan(GameLocation mine, Farmer farmer, ModConfig config, string reason)
    {
        FloorState currentFloor = floor!;
        Mining.Candidate plan = currentFloor.Blast!;
        monitor.Log($"Could not start {plan.ItemId} on mine level {MineExpedition.Level(mine)} from {plan.Stand} toward {plan.Center}. {reason}",
            LogLevel.Trace);
        if (plan.DownedMummy is { } mummy)
        {
            if (!currentFloor.ReplannedMummyBlast && currentFloor.BombsUsed < config.BombsPerFloor)
            {
                currentFloor.ReplannedMummyBlast = true;
                routeCache.InvalidateAll();
                if (Mining.PlanMummyBlast(mine, farmer, Routes(mine, farmer), config, mummy,
                    survival.HealthAfterAvailableRiskHealing(farmer, config)) is { } replacement)
                {
                    monitor.Log($"Rescanned a bomb placement for a downed Mummy on mine level {MineExpedition.Level(mine)}.", LogLevel.Trace);
                    HeadToMummyBlast(replacement);
                    return;
                }
            }
            FinishFloorFight();
            return;
        }

        if (!currentFloor.FindingExitWithBlast)
            currentFloor.ProfitBlasts.Clear();

        if (currentFloor.OverlapAttempted)
        {
            ChangePhase(Phase.AwaitBlast);
            return;
        }

        if (++currentFloor.FailedPlans == BlastPlanFailureLimit)
        {
            monitor.Log($"Skipping further explosives on mine level {MineExpedition.Level(mine)} after {currentFloor.FailedPlans} attempts. "
                + $"Last plan used {plan.ItemId} from {plan.Stand} toward {plan.Center}. {reason}", LogLevel.Info);
            Game1.chatBox.addInfoMessage(helper.Translation.Get("status.blast-plan-skipped"));
        }
        routeCache.InvalidateAll();
        ChangePhase(Phase.PlanFloor);
    }

    private bool UpdateExplosions(Farmer farmer, ModConfig config)
    {
        FloorState currentFloor = floor!;
        var explosions = currentFloor.Explosions;
        int priorCount = explosions.Count;
        for (int i = explosions.Count - 1; i >= 0; i--)
        {
            Mining.ActionState result = explosions[i].Update();
            if (result == Mining.ActionState.Working)
                continue;

            explosions.RemoveAt(i);
            if (result == Mining.ActionState.Failed)
            {
                Handoff(farmer, helper.Translation.Get("status.blast-unconfirmed"));
                return false;
            }

            currentFloor.BlastLootGrace = Context.IsMultiplayer ? MultiplayerBlastLootGrace : LocalBlastLootGrace;
            currentFloor.BlastLootNeedsReview = true;
            routeCache.InvalidateAll();
        }

        // A confirmed detonation frees one slot. A failed plan leaves the slot idle until
        // another detonation or floor change, rather than scanning the whole map every update.
        if (RefillsBlastQueue(config) && phase == Phase.AwaitBlast && explosions.Count < priorCount)
            currentFloor.OverlapAttempted = false;
        return true;
    }

    private void WaitForBlast(GameLocation mine, Farmer farmer, ModConfig config)
    {
        FloorState currentFloor = floor!;
        var explosions = currentFloor.Explosions;
        if (explosions.Count == 0)
        {
            currentFloor.OverlapAttempted = false;
            currentFloor.HoldForBlastLoot = false;
            currentFloor.BlastRetreat = null;
            routeCache.InvalidateOverlap();
            currentFloor.ProfitBlasts.Clear();
            if (currentFloor.FloorCombat is not null)
                FinishFloorFight();
            else
                ChangePhase(Phase.PlanFloor);
            return;
        }

        if (!Context.CanPlayerMove || Game1.isWarping || Game1.fadeToBlack || farmer.UsingTool || farmer.isEating)
        {
            navigation.Stop();
            survival.TryRecoverOrRepeatMelee(mine, farmer, config.HealBelowHealth, config.CancelMeleeRecovery, canRepeat: false);
            return;
        }

        RouteMap route = Routes(mine, farmer);
        armoredBugEvasion.Observe(mine, farmer);
        Func<Rectangle, Rectangle, Rectangle, bool>? permitsMove = armoredBugEvasion.NeedsAttention
            ? armoredBugEvasion.AllowsCrossing : null;
        if (currentFloor.BlastRetreat is Point retreat)
        {
            if (permitsMove is not null && armoredBugEvasion.BlocksMove(farmer, navigation.NextWaypoint(route, farmer, retreat)))
            {
                if (BlastEvasion.Find(mine, farmer, route, explosions, permitsMove, requireDamageAvoided: true) is Point alternate)
                {
                    armoredBugEvasion.Reset();
                    currentFloor.BlastRetreat = retreat = alternate;
                }
                else
                {
                    MoveStatus? evasion = FollowArmoredBugPlan(mine, farmer, route, retreat,
                        PreserveBlastClearance, allowDetour: false, allowProjectileWait: false);
                    if (evasion == MoveStatus.TimedOut)
                        Handoff(farmer, helper.Translation.Get("status.blast-retreat-bug"));
                    if (evasion == MoveStatus.WaitingForBug)
                        ContinueAfterSurvival(mine, farmer, config, nextTile: null, maintainBuffs: false);
                    if (evasion.HasValue)
                        return;
                }
            }

            MoveStatus move = SubmitMovement(mine, farmer, route, retreat, allowProjectileWait: false);
            if (MovementPending(move))
                return;
            if (move == MoveStatus.Blocked)
            {
                Handoff(farmer, helper.Translation.Get("status.blast-retreat-blocked"));
                return;
            }
            currentFloor.BlastRetreat = null;
        }

        MiningItemPolicy policy = ItemPolicy(config);
        bool refillsQueue = policy.HasTargets || config.MaxPendingExplosions > 2;
        if (refillsQueue && currentFloor.BlastLootGrace == 0 && currentFloor.BlastLootNeedsReview)
        {
            currentFloor.HoldForBlastLoot = mine.debris.Count > 0 && PlanLoot(mine, farmer, config, destination: null, commit: false).Required;
            currentFloor.BlastLootNeedsReview = false;
        }
        else if (policy.HasTargets && currentFloor.HoldForBlastLoot)
        {
            MiningValue valuation = GetMiningValue(farmer, config);
            if (!loot.HasPullToProtect(mine, farmer, (id, _, _) => valuation.HarvestScore(id)))
            {
                currentFloor.HoldForBlastLoot = false;
                currentFloor.OverlapAttempted = false;
            }
        }

        if (!currentFloor.OverlapAttempted && currentFloor.AllowProfitMining && CanPlanFloorBlasts
            && !currentFloor.FindingExitWithBlast && currentFloor.FloorCombat is null
            && (!refillsQueue || (currentFloor.BlastLootGrace == 0 && !currentFloor.HoldForBlastLoot))
            && DecisionRules.CanScheduleBlast(explosions.Count, config.MaxPendingExplosions, currentFloor.BombsUsed, config.BombsPerFloor)
            && !armoredBugEvasion.NeedsAttention
            && Mining.CanPlanOverlap(config, explosions))
        {
            navigation.Stop();
            if (ContinueAfterSurvival(mine, farmer, config, nextTile: null, maintainBuffs: false))
            {
                currentFloor.OverlapAttempted = true;
                if (EvaluateOverlapMining(mine, farmer, config) is { } overlap)
                    StartMining(overlap);
            }
            return;
        }

        bool anyRequiresRetreat = false;
        for (int i = 0; i < explosions.Count; i++)
        {
            if (explosions[i].RequiresRetreat)
            {
                anyRequiresRetreat = true;
                break;
            }
        }
        bool avoidBlastDamage = !config.AllowTankBombs || !CanTankPendingBlasts(farmer, config) || anyRequiresRetreat;
        if (BlastEvasion.Find(mine, farmer, route, explosions, permitsMove, avoidBlastDamage: avoidBlastDamage) is Point destination
            && MovementPending(SubmitMovement(mine, farmer, route, destination, allowProjectileWait: !avoidBlastDamage)))
            return;

        if (policy.HasTargets && !avoidBlastDamage && !currentFloor.HoldForBlastLoot && currentFloor.BlastLootGrace == 0
            && TryPrepositionForHarvest(mine, farmer, config))
            return;

        navigation.Stop();
        ContinueAfterSurvival(mine, farmer, config, nextTile: null, maintainBuffs: false);

        bool PreserveBlastClearance(Rectangle sweep)
        {
            Rectangle current = farmer.GetBoundingBox();
            for (int i = 0; i < explosions.Count; i++)
            {
                Mining.Pending pendingBlast = explosions[i];
                if (!pendingBlast.HasDetonated && pendingBlast.IntersectsDamage(sweep) && !pendingBlast.IntersectsDamage(current))
                    return false;
            }
            return true;
        }
    }

    private bool CanTankPendingBlasts(Farmer farmer, ModConfig config)
    {
        var explosions = floor!.Explosions;
        int totalDamage = 0;
        for (int i = 0; i < explosions.Count; i++)
        {
            if (!explosions[i].HasDetonated)
                totalDamage += explosions[i].PotentialDamage(farmer);
        }
        return DecisionRules.CanAcceptDamage(farmer.health, totalDamage, config.MinimumBombHealth);
    }

    private bool RefillsBlastQueue(ModConfig config) => ItemPolicy(config).HasTargets || config.MaxPendingExplosions > 2;

    private bool TryPrepositionForHarvest(GameLocation mine, Farmer farmer, ModConfig config)
    {
        FloorState currentFloor = floor!;
        Mining.Pending? pending = null;
        double fuse = double.PositiveInfinity;
        var explosions = currentFloor.Explosions;
        for (int i = 0; i < explosions.Count; i++)
        {
            Mining.Pending activeBlast = explosions[i];
            if (activeBlast.HasDetonated)
                continue;
            if (!activeBlast.IsPlacedBomb)
                return false;
            if (!activeBlast.RequiresRetreat && activeBlast.FuseRemainingMilliseconds is double remaining && remaining < fuse)
            {
                pending = activeBlast;
                fuse = remaining;
            }
        }
        if (pending is null)
            return false;

        RouteMap map = SafeRoutes(mine, farmer);
        double availableSeconds = fuse / 1000 - 0.15;
        double walkSeconds = Navigation.SecondsPerTile(farmer);
        if (currentFloor.HarvestBomb != pending)
        {
            currentFloor.HarvestBomb = pending;
            currentFloor.HarvestStand = FindHarvestStand();
        }

        if (currentFloor.HarvestStand is Point destination && map.Distance(destination) is int distance
            && distance * walkSeconds <= availableSeconds)
        {
            if (!KeepsBlastPulls(mine, farmer, config, map, destination))
                return false;
            if (MovementPending(Walk(mine, farmer, destination)))
                return true;
        }

        currentFloor.HarvestStand = null;
        return false;

        Point? FindHarvestStand()
        {
            int steps = Math.Min(3, (int)(availableSeconds / walkSeconds));
            if (steps <= 0)
                return null;
            var harvestStones = Mining.HarvestCoverage(mine, farmer, GetMiningValue(farmer, config), pending.CoveredStones);
            if (harvestStones.Count == 0)
                return null;

            var departure = GetDescentPlan(mine, farmer, config);
            var toExit = departure is { Place: false } ? map.DistancesTo(departure.Stand) : null;
            int radius = config.AutoSwitchMiningRings ? ringLoadouts.PickupRadius(farmer) : farmer.GetAppliedMagneticRadius();
            int range = radius - Navigation.CenterTolerance;
            Point origin = map.Origin;
            var best = Rank(origin, 0);
            Point? candidate = null;
            for (int y = origin.Y - steps; y <= origin.Y + steps; y++)
            for (int x = origin.X - steps; x <= origin.X + steps; x++)
            {
                Point tile = new(x, y);
                if (map.Distance(tile) is not int walk || walk == 0 || walk > steps)
                    continue;

                var rank = Rank(tile, walk);
                if (rank.CompareTo(best) > 0)
                {
                    best = rank;
                    candidate = tile;
                }
            }
            return candidate;

            (double InRange, int NearExit, int NearPlayer) Rank(Point tile, int walk)
            {
                Point center = Navigation.TileCenter(tile);
                double withinMagnet = 0;
                foreach (var (rock, value) in harvestStones)
                {
                    Point offset = Navigation.TileCenter(rock) - center;
                    if (Math.Abs(offset.X) <= range && Math.Abs(offset.Y) <= range)
                        withinMagnet += value;
                }
                int exitWalk = toExit?.GetValueOrDefault(tile, int.MaxValue) ?? 0;
                return (withinMagnet, -exitWalk, -walk);
            }
        }
    }

    private bool KeepsBlastPulls(GameLocation mine, Farmer farmer, ModConfig config, RouteMap map, Point destination)
    {
        if (mine.debris.Count == 0 || navigation.NextWaypoint(map, farmer, destination) is not Point next)
            return true;

        MiningValue valuation = GetMiningValue(farmer, config);
        Func<string, int, Item?, double> score = (id, _, _) => valuation.HarvestScore(id);
        return !loot.HasPullToProtect(mine, farmer, score)
            || loot.CanLeadPullsTowards(mine, farmer, next, score);
    }

    private bool ContinueAfterSurvival(GameLocation mine, Farmer farmer, ModConfig config, Point? nextTile, bool maintainBuffs,
        Point? projectileStep = null)
    {
        FloorState currentFloor = floor!;
        Rectangle playerBox = farmer.GetBoundingBox();
        ProjectileDefense? defense = MayInterruptMovement(mine, playerBox) ? PredictProjectiles(mine, farmer) : null;
        Monster? focus = phase == Phase.FightFloorMonster && currentFloor.FloorCombat is { } pursuit
            && (pursuit.PriorityPursuit || pursuit.Target is Duggy)
            ? pursuit.Target : null;
        var support = survival.Tick(mine, farmer, nextTile, projectileStep, config, maintainBuffs,
            allowWeaponSpecials: currentFloor.Explosions.Count == 0, defense, TryProjectileStep, focus);
        if (support.Status == SurvivalStatus.Ready)
            return true;
        if (support.Status == SurvivalStatus.Evading)
            return false;

        navigation.Stop();
        if (support.Status == SurvivalStatus.RouteBlocked
            && currentAction is VolcanoStep { Action.Kind: VolcanoTraversal.ActionKind.ClearMonster } step
            && Navigation.IsCentered(farmer.StandingPixel, step.Action.Stand))
            FailVolcanoAction(step);
        else if (support.Status is SurvivalStatus.Halt or SurvivalStatus.RouteBlocked)
            Handoff(farmer, helper.Translation.Get(support.ReasonKey ?? "status.intervention-needed"));
        return false;

        bool TryProjectileStep(Point neighbor)
        {
            RouteMap map = Routes(mine, farmer);
            int direction = Array.IndexOf(Navigation.Directions, neighbor - map.Origin);
            bool canReach = neighbor == map.Origin ? !map.OriginCenterBlockedByCharacter && Navigation.CanCenter(mine, farmer)
                : direction >= 0 && map.HasStep(map.Origin, direction) && Navigation.CanLeaveOffCenter(mine, farmer, neighbor);
            if (!canReach || !armoredBugEvasion.AllowsTileCrossing(map, farmer, map.Origin, neighbor))
                return false;

            Rectangle end = playerBox;
            end.Offset(Navigation.TileCenter(neighbor) - farmer.StandingPixel);
            end.Inflate(Navigation.CenterTolerance, Navigation.CenterTolerance);
            Rectangle sweep = Rectangle.Union(playerBox, end);
            if (CrossesArmedBlast(sweep))
                return false;

            var characters = mine.characters;
            for (int i = 0; i < characters.Count; i++)
            {
                if (characters[i] is not Monster { Health: > 0, IsInvisible: false, DamageToFarmer: > 0 } monster
                    || monster is Mummy { reviveTimer.Value: > 0 })
                    continue;

                Rectangle threat = monster.GetBoundingBox();
                if (threat.Intersects(end) || (!threat.Intersects(playerBox) && threat.Intersects(sweep)))
                    return false;
            }

            return SubmitMovement(mine, farmer, map, neighbor, steer: true, allowProjectileWait: false) == MoveStatus.Moving;
        }
    }

    private bool CrossesArmedBlast(Rectangle box)
    {
        var explosions = floor!.Explosions;
        for (int i = 0; i < explosions.Count; i++)
        {
            Mining.Pending pendingBlast = explosions[i];
            if (!pendingBlast.HasDetonated && pendingBlast.IntersectsDamage(box))
                return true;
        }
        return false;
    }

    private bool HasAbandonedExplosions(GameLocation mine) => abandonedExplosions?.TryGetValue(mine, out _) == true;

    private void UpdateAbandonedExplosions()
    {
        if (abandonedExplosions is not { } floors)
            return;

        bool anyPending = false;
        foreach (var (location, pending) in floors)
        {
            pending.RemoveAll(blast => blast.Update() != Mining.ActionState.Working);
            if (pending.Count == 0)
                floors.Remove(location);
            else
                anyPending = true;
        }
        if (!anyPending)
            abandonedExplosions = null;
    }

    private bool MayInterruptMovement(GameLocation mine, Rectangle playerBox)
    {
        var explosions = floor!.Explosions;
        int tick = Game1.ticks;
        if (mayInterruptCheckedTick == tick && mayInterruptCheckedBox == playerBox
            && mayInterruptExplosionsCount == explosions.Count)
            return mayInterruptResult;

        bool result = !single && !HasAbandonedExplosions(mine) && !CrossesArmedBlast(playerBox);
        if (result)
        {
            var sprites = mine.temporarySprites;
            for (int i = 0; i < sprites.Count; i++)
            {
                TemporaryAnimatedSprite sprite = sprites[i];
                if (sprite.bombRadius <= 0)
                    continue;

                bool tracked = false;
                for (int j = 0; j < explosions.Count; j++)
                {
                    if (explosions[j].TracksFuse(sprite))
                    {
                        tracked = true;
                        break;
                    }
                }
                if (!tracked)
                {
                    result = false;
                    break;
                }
            }
        }

        mayInterruptCheckedTick = tick;
        mayInterruptCheckedBox = playerBox;
        mayInterruptExplosionsCount = explosions.Count;
        mayInterruptResult = result;
        return result;
    }

    private void StartPickup(Farmer farmer, ModConfig config, RouteMap? plannedExit, bool canLeave)
    {
        SetPickupRings(farmer, config);
        routeCache.SetPickupExit(plannedExit, canLeave);
        ChangePhase(Phase.Collect);
    }

    private void Collect(GameLocation mine, Farmer farmer, ModConfig config)
    {
        FloorState currentFloor = floor!;
        RouteMap? exitRoutes = routeCache.EnsureExitRoutes(mine, farmer, navigation, () => GetDescentPlan(mine, farmer, config));
        LootPlan plan = PlanLoot(mine, farmer, config, exitRoutes, PickupSearchOptions(mine, farmer), canLeave: routeCache.PickupCanLeave);
        currentFloor.PickupDestination = plan.Status == LootStatus.Move ? plan.StandingTile : null;
        currentFloor.PickupDirectStep = plan.DirectStep;
        if (plan.Status != LootStatus.Planning)
        {
            currentFloor.PickupPauseUsed = false;
            currentFloor.PickupPlanningPosition = null;
        }

        switch (plan.Status)
        {
            case LootStatus.Planning:
                WaitForPickupPlan(mine, farmer, config);
                break;
            case LootStatus.Complete:
                if (currentFloor.BlastLootGrace == 0)
                    ChangePhase(Phase.PlanFloor);
                break;
            case LootStatus.Move:
                if (plan.DirectStep)
                    SteerPickup(mine, farmer, plan.StandingTile);
                else if (Walk(mine, farmer, plan.StandingTile) is MoveStatus.Blocked or MoveStatus.TimedOut)
                    RejectPickupStop(farmer, plan.StandingTile);
                else
                    currentFloor.TicksInPhase = 0;
                break;
            case LootStatus.Waiting:
                if (mine is MineShaft shaft && !armoredBugEvasion.HasThreats
                    && ItemPolicy(config).HasTargets && routeCache.PickupCanLeave && currentFloor.BlastLootGrace == 0
                    && TryLeadPickupsToExit(shaft, farmer, config, PlanMineDescent(shaft, farmer, config, allowPlacement: false)))
                    break;
                navigation.Stop();
                if (config.PauseWhilePullingLoot && !armoredBugEvasion.NeedsAttention
                    && !survival.IsHandlingObstruction && CanPausePickup(mine, farmer)
                    && loot.CanBeginPullPause(mine, farmer) && automaticInventory.TryPausePickup(farmer, InventoryPauseReason.PullingLoot))
                    loot.BeginPullPause();
                else
                    SkipUnsettledPickups(mine, "did not reach the inventory", PickupTimeout);
                break;
            case LootStatus.InventoryFull:
                HandlePickupCapacity(mine, farmer, config, plan);
                break;
            case LootStatus.Unreachable:
                SkipUnsettledPickups(mine, "had no reachable pickup position");
                break;
        }
    }

    private void HandlePickupCapacity(GameLocation mine, Farmer farmer, ModConfig config, LootPlan plan)
    {
        FloorState currentFloor = floor!;
        LootInventoryBlock blocked = plan.InventoryBlock!;
        MiningItemPolicy policy = ItemPolicy(config);
        if (policy.ShouldMakeRoom(blocked.Item.QualifiedItemId) || currentFloor.ChestRewards.Contains(blocked.Drop))
        {
            if (blocked.InMagnetRange)
            {
                if (InventoryCleanup.TryFreeSlot(farmer, config, policy, blocked.ProtectedIds))
                    return;
            }
            else if (InventoryCleanup.CanFreeSlot(farmer, config, policy, blocked.ProtectedIds))
            {
                currentFloor.PickupDestination = plan.StandingTile;
                if (plan.DirectStep)
                    SteerPickup(mine, farmer, plan.StandingTile);
                else if (MovementPending(Walk(mine, farmer, plan.StandingTile)))
                    currentFloor.TicksInPhase = 0;
                else
                    RejectPickupStop(farmer, plan.StandingTile);
                return;
            }

            Handoff(farmer, helper.Translation.Get("status.pickup-inventory-full", new { Item = blocked.Item.DisplayName }));
            return;
        }

        loot.SkipDrop(blocked.Drop);
        navigation.Stop();
        monitor.Log($"Skipped a pickup with no available inventory space on mine level {MineExpedition.Level(mine)}.", LogLevel.Trace);
        ReplanFloor();
    }

    private void SkipUnsettledPickups(GameLocation mine, string reason, int? waitLimit = null)
    {
        int count = loot.SkipUnsettled(waitLimit);
        if (count == 0)
            return;

        navigation.Stop();
        monitor.Log($"Skipped {count} pickups that {reason} on mine level {MineExpedition.Level(mine)}.", LogLevel.Trace);
        ReplanFloor();
    }

    private void RejectPickupStop(Farmer farmer, Point destination)
    {
        loot.RejectStop(farmer.TilePoint, destination);
        RefreshPickupRoutes();
    }

    private void SteerPickup(GameLocation mine, Farmer farmer, Point destination)
    {
        RouteMap route = Routes(mine, farmer);
        Point origin = route.Origin;
        int direction = Array.IndexOf(Navigation.Directions, destination - origin);
        bool canFollow = destination == origin ? !route.OriginCenterBlockedByCharacter && Navigation.CanCenter(mine, farmer)
            : direction >= 0 && route.HasStep(origin, direction) && Navigation.CanLeaveOffCenter(mine, farmer, destination);
        if (canFollow && armoredBugEvasion.AllowsTileCrossing(route, farmer, origin, destination)
            && SubmitMovement(mine, farmer, route, destination, steer: true) != MoveStatus.Blocked)
        {
            floor!.TicksInPhase = 0;
            return;
        }

        loot.RejectRouteStep();
        RefreshPickupRoutes();
    }

    private void RefreshPickupRoutes()
    {
        navigation.Stop();
        routeCache.InvalidateAll();
        FloorState currentFloor = floor!;
        currentFloor.PickupDestination = null;
        currentFloor.PickupDirectStep = false;
        currentFloor.TicksInPhase = 0;
    }

    private bool CanPausePickup(GameLocation mine, Farmer farmer)
    {
        if (floor!.Explosions.Count > 0 || HasAbandonedExplosions(mine))
            return false;

        var sprites = mine.temporarySprites;
        for (int i = 0; i < sprites.Count; i++)
        {
            if (sprites[i].bombRadius > 0)
                return false;
        }

        Rectangle nearby = farmer.GetBoundingBox();
        nearby.Inflate(128, 128);
        var characters = mine.characters;
        for (int i = 0; i < characters.Count; i++)
        {
            if (characters[i] is Monster { Health: > 0, IsInvisible: false, DamageToFarmer: > 0 } monster
                && monster is not Mummy { reviveTimer.Value: > 0 } && nearby.Intersects(monster.GetBoundingBox()))
                return false;
        }

        foreach (Projectile shot in mine.projectiles)
        {
            if (!shot.destroyMe
                && (shot is BasicProjectile basic && basic.collisionBehavior == BasicProjectile.explodeOnImpact
                    || !shot.damagesMonsters.Value && nearby.Intersects(shot.getBoundingBox())))
                return false;
        }

        return true;
    }

    private LootSearchOptions PickupSearchOptions(GameLocation mine, Farmer farmer) =>
        new(() => SafeRoutes(mine, farmer), (float)(64 / (60 * Navigation.SecondsPerTile(farmer))));

    private void WaitForPickupPlan(GameLocation mine, Farmer farmer, ModConfig config)
    {
        FloorState currentFloor = floor!;
        navigation.Stop();
        if (currentFloor.TicksInPhase > 0)
            currentFloor.TicksInPhase--;
        Point position = farmer.StandingPixel;
        if (config.PauseWhilePlanningPickup && !currentFloor.PickupPauseUsed && currentFloor.PickupPlanningPosition == position
            && loot.PlanningElapsedMilliseconds >= PickupPauseThresholdMilliseconds
            && !armoredBugEvasion.NeedsAttention && !survival.IsHandlingObstruction && CanPausePickup(mine, farmer)
            && automaticInventory.TryPausePickup(farmer, InventoryPauseReason.PickupPlanning))
            currentFloor.PickupPauseUsed = true;
        currentFloor.PickupPlanningPosition = position;
    }

    private void CancelPickupPlanning()
    {
        if (automaticInventory.IsPickupPause)
            automaticInventory.Close();
        if (floor is { } currentFloor)
        {
            currentFloor.PickupPauseUsed = false;
            currentFloor.PickupPlanningPosition = null;
            if (currentFloor.PickupDirectStep)
                currentFloor.PickupDestination = null;
            currentFloor.PickupDirectStep = false;
        }
        loot.CancelRoutePlanning();
    }

    private RouteMap? ScanPickupExit(GameLocation mine, Farmer farmer, DescentPlanner.Action? descent) =>
        routeCache.ScanPickupExit(mine, farmer, navigation, descent);

    private LootPlan PlanLoot(GameLocation mine, Farmer farmer, ModConfig config, RouteMap? destination,
        LootSearchOptions? searchOptions = null, bool commit = true, bool canLeave = false)
    {
        FloorState currentFloor = floor!;
        MiningItemPolicy policy = ItemPolicy(config);
        MiningValue valuation = GetMiningValue(farmer, config);
        double timeValue = HarvestTimeValue(mine, farmer, config) ?? Mining.TimeValuePerSecond(mine, farmer, config);
        RouteMap map = Routes(mine, farmer);
        bool throughput = policy.HasTargets;
        int? magneticRadius = !commit && config.AutoSwitchMiningRings && currentFloor.Explosions.Count == 0
            ? ringLoadouts.PickupRadius(farmer) : null;
        Func<string, int, Item?, double> value = throughput
            ? (id, _, _) => valuation.HarvestScore(id)
            : valuation.Get;
        Func<string, bool>? canFreeSlotFor = policy.DiscardOrder.Length > 0
            ? id => InventoryCleanup.CanFreeSlot(farmer, config, policy, [id])
            : null;
        return loot.Plan(mine, farmer, map, destination, value,
            timeValue * Navigation.SecondsPerTile(farmer), timeValue * Mining.PickupSettleSeconds,
            config.PickupDetourLimit, policy, currentFloor.ChestRewards, nextWaypoint: tile => armoredBugEvasion.HasThreats
                ? armoredBugEvasion.NextCombatTile(map, farmer, tile) : navigation.NextWaypoint(map, farmer, tile),
            searchOptions: searchOptions, commit: commit, preferExitProgress: throughput && canLeave && mine is not VolcanoDungeon,
            magneticRadius: magneticRadius, chestRewardsOnly: MineExpedition.ReachedTarget(mine, config),
            canFreeSlotFor: canFreeSlotFor);
    }

    private MiningItemPolicy ItemPolicy(ModConfig config) => config.ItemPolicy(floor!.Location);

    private MiningValue GetMiningValue(Farmer farmer, ModConfig config)
    {
        FloorState currentFloor = floor!;
        MiningItemPolicy policy = ItemPolicy(config);
        if (currentFloor.MiningValuation is not { } valuation || !ReferenceEquals(valuation.Prices, config.ItemValues)
            || !ReferenceEquals(valuation.Policy, policy))
            currentFloor.MiningValuation = valuation = (config.ItemValues, policy, new MiningValue(farmer, config, policy));
        return valuation.Value;
    }

    private bool TryLeadPickupsToExit(GameLocation mine, Farmer farmer, ModConfig config, DescentPlanner.Action? descent)
    {
        if (!ItemPolicy(config).HasTargets || floor!.BlastLootGrace > 0 || armoredBugEvasion.HasThreats
            || descent is not { Place: false, Volcano: null } || Stairs.IsWithinReach(farmer, descent.Tile)
            || !CanContinueLeadingPulls(mine, farmer, config, descent.Stand))
            return false;

        StartDescent(descent);
        floor.LeadingPullsToExit = true;
        SetPickupRings(farmer, config);
        return true;
    }

    private bool CanContinueLeadingPulls(GameLocation mine, Farmer farmer, ModConfig config, Point destination)
    {
        if (armoredBugEvasion.HasThreats || navigation.NextWaypoint(Routes(mine, farmer), farmer, destination) is not Point step)
            return false;

        MiningValue valuation = GetMiningValue(farmer, config);
        return loot.CanLeadPullsTowards(mine, farmer, step, (id, _, _) => valuation.HarvestScore(id));
    }

    private bool PrepareToLeave(GameLocation mine, Farmer farmer, ModConfig config, bool atExit)
    {
        if (single || ShouldDescendFirst(mine, config) || mine.debris.Count == 0
            || PlanLoot(mine, farmer, config, atExit ? Routes(mine, farmer) : null,
                commit: false, canLeave: true).Status == LootStatus.Complete)
            return !TryPursuePriorityMonster(mine, farmer, config);

        ChangePhase(Phase.PlanFloor);
        return false;
    }

    private void SetLuckRings(Farmer farmer, ModConfig config)
    {
        if (config.AutoSwitchMiningRings)
            ringLoadouts.SetScene(farmer, magnetism: false);
    }

    private void SetPickupRings(Farmer farmer, ModConfig config)
    {
        if (config.AutoSwitchMiningRings && floor!.Explosions.Count == 0)
            ringLoadouts.SetScene(farmer, magnetism: true);
    }

    private static bool MustClearMonsters(GameLocation mine) => mine is MineShaft shaft && shaft.mustKillAllMonstersToAdvance();

    private static bool ShouldDescendFirst(GameLocation mine, ModConfig config) =>
        MineExpedition.IsSkullCavern(mine) && MineExpedition.Level(mine) - MineShaft.bottomOfMineLevel < config.DescendFirstDepth;

    private DescentPlanner.Action? GetDescentPlan(GameLocation mine, Farmer farmer, ModConfig config,
        bool allowPlacement = true, Point? avoidStanding = null)
    {
        if (mine is VolcanoDungeon volcano)
            return GetVolcanoDescentPlan(volcano, farmer, config, avoidStanding);
        if (mine is not MineShaft shaft)
            return null;

        return PlanMineDescent(shaft, farmer, config, allowPlacement, avoidStanding);
    }

    private DescentPlanner.Action? PlanMineDescent(MineShaft shaft, Farmer farmer, ModConfig config,
        bool allowPlacement, Point? avoidStanding = null, IReadOnlyList<MineExit>? knownExits = null) =>
        DescentPlanner.Plan(shaft, farmer, () => SafeRoutes(shaft, farmer), config, () => PlanShaft(shaft, farmer, config).Levels,
            allowPlacement && CanPlaceStaircase(shaft, farmer)
                && (!CanClearInfested(shaft) || config.PreferInfestedStaircase || ShouldDescendFirst(shaft, config)),
            floor!.TestedPlacements.Contains, DescentWalkFailed, avoidStanding, knownExits);

    private bool TryRefreshMineExit(MineShaft mine, Farmer farmer, ModConfig config, bool requireShaft = false)
    {
        FloorState currentFloor = floor!;
        if ((single && !MineExpedition.IsOrdinaryMine(mine)) || currentFloor.Explosions.Count != 0)
            return false;

        // Check interaction range every update. Rank the whole floor periodically while walking.
        bool nearbyOnly = Game1.ticks % CombatExitScanInterval != 0;
        var exits = Stairs.GetExits(mine, nearbyOnly ? farmer.TilePoint : null);
        if (exits.Count == 0)
            return false;
        if (requireShaft)
        {
            List<MineExit>? shafts = null;
            for (int i = 0; i < exits.Count; i++)
            {
                if (exits[i].IsShaft)
                    (shafts ??= []).Add(exits[i]);
            }
            if (shafts is null)
                return false;
            exits = shafts;
        }
        if (phase == Phase.WalkToExit && exits.Count == 1
            && exits[0].Tile == currentFloor.TargetExit.Tile && exits[0].IsShaft == currentFloor.TargetExit.IsShaft)
            return false;
        if (PlanMineDescent(mine, farmer, config, allowPlacement: false, knownExits: exits) is not { } better)
            return false;

        if (phase is Phase.WalkToExit or Phase.WalkToPlace)
        {
            bool placing = phase == Phase.WalkToPlace;
            if (!placing && better.Tile == currentFloor.TargetExit.Tile && better.Shaft == currentFloor.TargetExit.IsShaft
                && better.Stand == currentFloor.Stand)
                return false;

            var currentTile = placing ? currentFloor.Target : currentFloor.TargetExit.Tile;
            if ((placing || Stairs.HasExitAt(mine, currentFloor.TargetExit))
                && (Stairs.IsWithinReach(farmer, currentTile) ? 0 : SafeRoutes(mine, farmer).Distance(currentFloor.Stand)) is int distance)
            {
                int fall = better.Shaft || !placing && currentFloor.TargetExit.IsShaft ? PlanShaft(mine, farmer, config).Levels : 0;
                var currentRank = DescentChoice.Rank(placing, !placing && currentFloor.TargetExit.IsShaft ? fall : 0, distance,
                    config.StairDetourLimit, config.ShaftDetourPerFloor);
                if (DescentChoice.Rank(false, better.Shaft ? fall : 0, better.WalkTiles,
                    config.StairDetourLimit, config.ShaftDetourPerFloor).CompareTo(currentRank) >= 0)
                    return false;
            }
        }

        StartDescent(better);
        return true;
    }

    private static bool CanPlaceStaircase(MineShaft mine, Farmer farmer) =>
        Stairs.Has(farmer) && mine.shouldCreateLadderOnThisLevel();

    private bool CanClearInfested(MineShaft mine) =>
        !floor!.InfestedClearFinished && MustClearMonsters(mine) && mine.shouldCreateLadderOnThisLevel();

    private (int Levels, int Damage) PlanShaft(MineShaft mine, Farmer farmer, ModConfig config)
    {
        if (!config.AutoShafts || !MineExpedition.IsSkullCavern(mine))
            return default;

        FloorState currentFloor = floor!;
        var (levels, damage) = currentFloor.GetShaftForecast(mine, config.PredictShaftDepth);
        bool safe = DecisionRules.CanAcceptDamage(farmer.health, damage, config.ShaftMinimumHealth)
            || (config.HealBeforeRiskyActions && currentFloor.Explosions.Count == 0
                && DecisionRules.CanAcceptDamage(survival.HealthAfterAvailableRiskHealing(farmer, config),
                    damage, config.ShaftMinimumHealth));
        return safe ? (levels, damage) : default;
    }

    private void StartDescent(DescentPlanner.Action plan)
    {
        FloorState currentFloor = floor!;
        currentFloor.LeadingPullsToExit = false;
        if (plan.Volcano is { } action)
        {
            StartVolcanoAction(VolcanoGoal.Exit, action);
            return;
        }
        currentFloor.Stand = plan.Stand;
        if (plan.Place)
            currentFloor.Target = plan.Tile;
        else
            currentFloor.TargetExit = new MineExit(plan.Tile, plan.Shaft);
        ChangePhase(plan.Place ? Phase.WalkToPlace : Phase.WalkToExit);
    }

    private void PreparePlacedLadderExit(Farmer farmer, bool fastStaircases)
    {
        FloorState currentFloor = floor!;
        if (!fastStaircases || Stairs.IsWithinReach(farmer, currentFloor.TargetExit.Tile))
            currentFloor.Stand = farmer.TilePoint;
        ChangePhase(Phase.WalkToExit);
    }

    private void UseExit(MineShaft mine, Farmer farmer, ModConfig config)
    {
        if (MineExpedition.ReachedTarget(mine, config))
        {
            PlanTreasure(mine, farmer, config);
            return;
        }

        if (TryRefreshMineExit(mine, farmer, config))
            return;

        FloorState currentFloor = floor!;
        MineExit targetExit = currentFloor.TargetExit;
        var (levels, damage) = targetExit.IsShaft ? PlanShaft(mine, farmer, config) : default;
        if (!Stairs.HasExitAt(mine, targetExit) || (targetExit.IsShaft && levels == 0))
        {
            if (single)
                Handoff(farmer, helper.Translation.Get("status.placed-staircase-missing"));
            else
                ReplanFloor();
            return;
        }

        bool inReach = Stairs.IsWithinReach(farmer, targetExit.Tile);
        if (currentFloor.LeadingPullsToExit && !inReach && !CanContinueLeadingPulls(mine, farmer, config, currentFloor.Stand))
        {
            currentFloor.LeadingPullsToExit = false;
            if (!PrepareToLeave(mine, farmer, config, atExit: false))
                return;
        }
        MoveStatus move = inReach ? MoveStatus.Arrived : Walk(mine, farmer, currentFloor.Stand);
        if (DescentWalkPending(mine, farmer, config, move))
            return;
        if (move == MoveStatus.Blocked)
        {
            if (!single)
            {
                RecordFailedWalk(mine, farmer, currentFloor.Stand);
                ReplanFloor();
            }
            else
                Handoff(farmer, helper.Translation.Get("status.exit-unreachable"));
            return;
        }
        routeCache.InvalidateAll();
        if (!single && !targetExit.IsShaft && config.AutoShafts
            && PlanMineDescent(mine, farmer, config, allowPlacement: false) is { Shaft: true })
        {
            ChangePhase(Phase.PlanFloor);
            return;
        }
        if (!PrepareToLeave(mine, farmer, config, atExit: true))
            return;

        if (targetExit.IsShaft && !DecisionRules.CanAcceptDamage(farmer.health, damage, config.ShaftMinimumHealth))
        {
            if (survival.TryHealBeforeRisk(farmer, config, damage, config.ShaftMinimumHealth))
                navigation.Stop();
            else
                ChangePhase(Phase.PlanFloor);
            return;
        }

        SetLuckRings(farmer, config);
        if (!Stairs.TryUse(mine, farmer, targetExit))
        {
            Handoff(farmer, helper.Translation.Get("status.exit-use-failed"));
            return;
        }
        monitor.Log($"Used a {(targetExit.IsShaft ? "shaft" : "ladder")} at {targetExit.Tile.X},{targetExit.Tile.Y} on mine level {MineExpedition.Level(mine)}. Tick {Game1.ticks}, skipped centering {inReach}.",
            LogLevel.Trace);
        var transition = new FloorTransition.Mine(targetExit.IsShaft,
            targetExit.IsShaft ? null : MineExpedition.Level(mine) + 1);
        transition.ObserveRequest(mine);
        StartAction(transition);
    }

    private void PlanSinglePlacement(MineShaft mine, Farmer farmer)
    {
        if (!CanPlaceStaircase(mine, farmer))
        {
            Handoff(farmer, helper.Translation.Get("status.staircase-unavailable"));
            return;
        }

        RouteMap map = Routes(mine, farmer);
        var tested = floor!.TestedPlacements;
        foreach (Point location in map.Tiles)
        {
            if (map.Distance(location) is not int distance || distance > 8)
                break;
            if (DescentPlanner.FindPlacementBeside(mine, farmer, location, tested.Contains) is not Point tile)
                continue;

            StartDescent(new DescentPlanner.Action(location, tile, Place: true, Shaft: false, distance));
            return;
        }
        Handoff(farmer, helper.Translation.Get("status.staircase-spot-unreachable"));
    }

    private void PlaceStaircase(MineShaft mine, Farmer farmer, ModConfig config)
    {
        if (MineExpedition.ReachedTarget(mine, config))
        {
            PlanTreasure(mine, farmer, config);
            return;
        }

        if (TryRefreshMineExit(mine, farmer, config))
            return;

        FloorState currentFloor = floor!;
        bool inReach = !single && Stairs.CanPlace(mine, farmer, currentFloor.Target);
        MoveStatus move = inReach ? MoveStatus.Arrived : Walk(mine, farmer, currentFloor.Stand);
        if (DescentWalkPending(mine, farmer, config, move))
            return;
        if (move == MoveStatus.Blocked)
        {
            if (!single)
            {
                RecordFailedWalk(mine, farmer, currentFloor.Stand);
                ReplanFloor();
            }
            else if (MummyCutsOff(mine, farmer, currentFloor.Stand))
                PlanSinglePlacement(mine, farmer);
            else
                Handoff(farmer, helper.Translation.Get("status.staircase-route-blocked"));
            return;
        }
        routeCache.InvalidateAll();
        if (!PrepareToLeave(mine, farmer, config, atExit: false))
            return;
        if (!single && GetDescentPlan(mine, farmer, config) is { Place: false })
        {
            ChangePhase(Phase.PlanFloor);
            return;
        }
        SetLuckRings(farmer, config);
        if (!Stairs.TryPlace(mine, farmer, currentFloor.Target))
        {
            currentFloor.TestedPlacements.Add(currentFloor.Target);
            if (single)
                PlanSinglePlacement(mine, farmer);
            else
                ReplanFloor();
            return;
        }
        monitor.Log($"Placed a staircase at {currentFloor.Target.X},{currentFloor.Target.Y} on mine level {MineExpedition.Level(mine)}. Tick {Game1.ticks}, skipped centering {inReach}.",
            LogLevel.Trace);
        currentFloor.Stand = farmer.TilePoint;
        currentFloor.TargetExit = new MineExit(currentFloor.Target, IsShaft: false);
        ChangePhase(Phase.AwaitLadder);
    }

    private void PlanExitSearch(GameLocation mine, Farmer farmer, ModConfig config)
    {
        if (mine is VolcanoDungeon volcano)
            PlanVolcanoExit(volcano, farmer, config);
        else
            PlanMineExitSearch((MineShaft)mine, farmer, config);
    }

    private void PlanMineExitSearch(MineShaft mine, Farmer farmer, ModConfig config)
    {
        FloorState currentFloor = floor!;
        SetLuckRings(farmer, config);
        if (CanClearInfested(mine))
        {
            ChangePhase(Phase.ClearInfested);
            return;
        }
        if (currentFloor.Searches >= config.FindExitAttempts)
        {
            Handoff(farmer, helper.Translation.Get("status.exit-search-limit"));
            return;
        }

        RouteMap map = SafeRoutes(mine, farmer);
        bool canPickaxe = farmer.Stamina > 2 && ToolSwing.AvailablePickaxe(farmer) is not null;
        if (TryOpenDescentRoute(mine, farmer, config, map, CanPlaceStaircase(mine, farmer)))
            return;
        if (MustClearMonsters(mine) || !mine.shouldCreateLadderOnThisLevel())
        {
            Handoff(farmer, helper.Translation.Get("status.exit-manual"));
            return;
        }

        if (canPickaxe && config.PredictStoneExit && MineExpedition.IsSkullCavern(mine) && !Context.IsMultiplayer
            && StoneExitPrediction.OnNextBreak(mine, farmer) is { } predictsExit
            && PlanNearbyStone(mine, map, StonePurpose.Exit, filter: predictsExit))
            return;

        currentFloor.Blast = CanPlanFloorBlasts
            ? Mining.Plan(mine, farmer, map, config, config.BombsPerFloor - currentFloor.BombsUsed,
                survival.HealthAfterAvailableRiskHealing(farmer, config), findExit: true,
                isRejectedStand: tile => DescentWalkFailed(map, tile)).Actions.FirstOrDefault()
            : null;
        if (currentFloor.Blast is not null)
        {
            currentFloor.FindingExitWithBlast = true;
            currentFloor.UpdatesUntilCombatExitScan = 0;
            currentFloor.Stand = currentFloor.Blast.Stand;
            ChangePhase(Phase.WalkToBlast);
            return;
        }

        if (currentFloor.PreferExitMonster && PlanFloorFight(mine, farmer, config, infested: false))
            return;

        if (canPickaxe && PlanNearbyStone(mine, map, StonePurpose.Exit))
        {
            currentFloor.PreferExitMonster = true;
            return;
        }

        if (currentFloor.PreferExitMonster || !PlanFloorFight(mine, farmer, config, infested: false))
            Handoff(farmer, helper.Translation.Get("status.exit-no-targets"));
    }

    private void RecordFailedWalk(GameLocation mine, Farmer farmer, Point failedStand, Point? failedWaypoint = null)
    {
        RouteMap previous = SafeRoutes(mine, farmer);
        var failedWalk = (previous.Origin, failedStand);
        var failedWalks = floor!.FailedDescentWalks;
        if (!failedWalks.TryGetValue(failedWalk, out HashSet<Point?>? firstSteps))
            failedWalks.Add(failedWalk, firstSteps = []);
        if (firstSteps.Add(failedWaypoint ?? previous.NextStep(failedStand)))
            monitor.Log($"Could not walk from {previous.Origin} to descent stand {failedStand} on mine level {MineExpedition.Level(mine)}. Replanning.",
                LogLevel.Trace);
    }

    private void ReplanFloor()
    {
        routeCache.InvalidateAll();
        ChangePhase(single && floor!.Location is VolcanoDungeon ? Phase.Inspect : Phase.PlanFloor);
    }

    private bool DescentWalkFailed(RouteMap map, Point stand) =>
        floor!.FailedDescentWalks.TryGetValue((map.Origin, stand), out HashSet<Point?>? firstSteps)
        && (firstSteps.Contains(map.Origin) || firstSteps.Contains(map.NextStep(stand)));

    private bool TryOpenDescentRoute(MineShaft mine, Farmer farmer, ModConfig config, RouteMap map, bool canPlace)
    {
        FloorState currentFloor = floor!;
        if (currentFloor.Searches >= config.FindExitAttempts || currentFloor.Explosions.Count > 0)
            return false;

        int remaining = config.BombsPerFloor - currentFloor.BombsUsed;
        var obstacles = MineObstacle.Find(mine, farmer, allowBlast: CanPlanFloorBlasts && remaining > 0);
        if (obstacles.Count == 0)
            return false;

        var approaches = new HashSet<Point>();
        bool? shaftAllowed = null;
        foreach (MineExit exit in Stairs.GetExits(mine))
        {
            if (exit.IsShaft && !(shaftAllowed ??= PlanShaft(mine, farmer, config).Levels > 0))
                continue;
            foreach (Point offset in DescentPlanner.Adjacent)
            {
                Point candidate = exit.Tile + offset;
                if (!DescentWalkFailed(map, candidate))
                    approaches.Add(candidate);
            }
        }
        Func<Point, Point, bool>? crossing = armoredBugEvasion.HasThreats
            ? (from, to) => armoredBugEvasion.AllowsTileCrossing(map, farmer, from, to)
            : null;
        bool RejectedStand(Point tile) => DescentWalkFailed(map, tile);
        bool RejectedUse(MineObstacle.Approach path) => currentFloor.FailedMineObstacleHits.Contains((path.Tile, path.Stand));

        var goalPriorities = new List<Func<Point, bool>>(3);
        if (approaches.Count > 0)
            goalPriorities.Add(approaches.Contains);
        if (canPlace)
            goalPriorities.Add(tile => !RejectedStand(tile)
                && DescentPlanner.FindPlacementBeside(mine, farmer, tile, currentFloor.TestedPlacements.Contains).HasValue);
        if (approaches.Count == 0 && !mine.ladderHasSpawned && MineExpedition.IsOrdinaryMine(mine)
            && !MustClearMonsters(mine) && MineExpedition.CanDescend(mine))
        {
            var stoneStands = new HashSet<Point>();
            foreach (var (tile, obstacle) in obstacles)
            {
                if (obstacle.Tool is not StardewValley.Tools.Pickaxe
                    || obstacle.Source is not StardewValley.Object stone || !stone.IsBreakableStone())
                    continue;
                foreach (Point offset in Navigation.Directions)
                {
                    Point candidate = tile + offset;
                    if (!RejectedStand(candidate))
                        stoneStands.Add(candidate);
                }
            }

            if (stoneStands.Count > 0)
                goalPriorities.Add(stoneStands.Contains);
        }

        if (goalPriorities.Count == 0)
            return false;

        MineObstacle.Approach? blocked = navigation.FindBlockingObstacle(mine, farmer, map, obstacles,
            goalPriorities, RejectedStand, RejectedUse, crossing);
        if (blocked is not { } route)
            return false;

        if (route.Obstacle.Tool is { } tool)
        {
            monitor.Log($"Clearing the route on mine level {mine.mineLevel} with {tool.QualifiedItemId} at {route.Tile}.", LogLevel.Trace);
            StartAction(new MineObstacleAction(route, tool));
            return true;
        }

        currentFloor.Blast = Mining.Plan(mine, farmer, map, config, remaining,
            survival.HealthAfterAvailableRiskHealing(farmer, config), findExit: true, routeRock: route.Tile,
            isRejectedStand: tile => DescentWalkFailed(map, tile)).Actions.FirstOrDefault();
        if (currentFloor.Blast is null)
            return false;

        currentFloor.FindingExitWithBlast = true;
        currentFloor.UpdatesUntilCombatExitScan = 0;
        currentFloor.Stand = currentFloor.Blast.Stand;
        ChangePhase(Phase.WalkToBlast);
        return true;
    }

    private void ClearInfested(MineShaft mine, Farmer farmer, ModConfig config)
    {
        FloorState currentFloor = floor!;
        if (currentFloor.TicksInPhase > 1 && currentFloor.TicksInPhase % CombatExitScanInterval != 0
            && currentFloor.TicksInPhase < MapChangeTimeout)
            return;

        if (GetDescentPlan(mine, farmer, config) is not null)
        {
            ReplanFloor();
            return;
        }
        int remaining = mine.EnemyCount;
        if (remaining > 0 && PlanFloorFight(mine, farmer, config, infested: true))
            return;

        // Native multiplayer ladder events can arrive after the last monster is removed.
        bool hasHiddenOrDyingMonster = false;
        if (remaining > 0)
        {
            var characters = mine.characters;
            for (int i = 0; i < characters.Count; i++)
            {
                if (characters[i] is Monster monster && (monster.IsInvisible || monster.Health <= 0))
                {
                    hasHiddenOrDyingMonster = true;
                    break;
                }
            }
        }
        if (currentFloor.TicksInPhase >= MapChangeTimeout || (remaining > 0 && !hasHiddenOrDyingMonster))
        {
            currentFloor.InfestedClearFinished = true;
            ChangePhase(Phase.PlanFloor);
        }
    }

    private bool TryPursuePriorityMonster(GameLocation mine, Farmer farmer, ModConfig config, bool dragonToothOnly = false)
    {
        FloorState currentFloor = floor!;
        if (single || currentFloor.Explosions.Count != 0 || (dragonToothOnly ? !ItemPolicy(config).IsHarvestTarget(DragonToothId)
            : !config.PrioritizeSpecialSlimes && config.PriorityMonsterNames.Length == 0))
            return false;

        RouteMap? safeMap = null;
        if (FloorCombat.FindPursuit(mine, farmer, () => safeMap ??= SafeRoutes(mine, farmer), config, currentFloor.AttemptedFloorMonsters,
            () => CanBombMummy(mine, farmer, config, survival.HealthAfterAvailableRiskHealing(farmer, config)),
            dragonToothOnly) is not { } target)
            return false;

        BeginFloorFight(target.Monster, usesExitAttempt: false, farmer.StandingPixel, priorityPursuit: true);
        currentFloor.Stand = target.Stand;
        ChangePhase(Phase.FightFloorMonster);
        if (mine is VolcanoDungeon volcano && target.LurkApproach is { } approach)
            ApproachLavaLurk(volcano, farmer, currentFloor.FloorCombat!, safeMap!, approach);
        return true;
    }

    private bool CanPursue(GameLocation mine, Monster monster, ModConfig config) => FloorCombat.Priority(monster, config) > 0
        || mine is VolcanoDungeon && monster is LavaLurk && ItemPolicy(config).IsHarvestTarget(DragonToothId);

    private bool CanBombMummy(GameLocation mine, Farmer farmer, ModConfig config, int planningHealth) => CanPlanFloorBlasts
        && Mining.HasUsableExplosive(mine, farmer, config, config.BombsPerFloor - floor!.BombsUsed, planningHealth);

    private bool PlanFloorFight(GameLocation mine, Farmer farmer, ModConfig config, bool infested)
    {
        FloorState currentFloor = floor!;
        int planningHealth = survival.HealthAfterAvailableRiskHealing(farmer, config);
        bool canBombMummy = CanBombMummy(mine, farmer, config, planningHealth);
        RouteMap map = SafeRoutes(mine, farmer);
        if (canBombMummy)
        {
            var characters = mine.characters;
            for (int i = 0; i < characters.Count; i++)
            {
                if (characters[i] is not Mummy mummy || mummy.reviveTimer.Value <= 0
                    || currentFloor.AttemptedFloorMonsters.Contains(mummy)
                    || Mining.PlanMummyBlast(mine, farmer, map, config, mummy, planningHealth) is not { } finish)
                    continue;

                BeginFloorFight(mummy, usesExitAttempt: !infested, farmer.StandingPixel);
                HeadToMummyBlast(finish);
                return true;
            }
        }

        if (FloorCombat.FindTarget(mine, farmer, map, config, currentFloor.AttemptedFloorMonsters, infested, canBombMummy) is not { } target)
            return false;

        BeginFloorFight(target.Monster, usesExitAttempt: !infested, farmer.StandingPixel);
        currentFloor.Stand = target.Stand;
        ChangePhase(Phase.FightFloorMonster);
        return true;
    }

    private void BeginFloorFight(Monster monster, bool usesExitAttempt, Point standingPixel, bool priorityPursuit = false)
    {
        FloorState currentFloor = floor!;
        currentFloor.AttemptedFloorMonsters.Add(monster);
        currentFloor.FloorCombat = new FloorCombat(monster, standingPixel, priorityPursuit);
        currentFloor.ReplannedMummyBlast = false;
        currentFloor.UpdatesUntilCombatExitScan = 0;
        if (usesExitAttempt)
        {
            currentFloor.Searches++;
            currentFloor.PreferExitMonster = false;
        }
    }

    private bool ContinueFloorFight(GameLocation mine, Farmer farmer, ModConfig config)
    {
        FloorState currentFloor = floor!;
        FloorCombat fight = currentFloor.FloorCombat!;
        Monster monster = fight.Target;
        bool defeated = monster.Health <= 0 || !mine.characters.Contains(monster);
        bool rescan = --currentFloor.UpdatesUntilCombatExitScan <= 0;
        if (rescan)
            currentFloor.UpdatesUntilCombatExitScan = CombatExitScanInterval;
        if (TryLeaveDuringFloorFight(mine, farmer, config, nearbyOnly: !defeated && !rescan))
            return false;

        if (defeated || !fight.CanContinue(farmer.StandingPixel)
            || fight.PriorityPursuit && !CanPursue(mine, monster, config))
        {
            FinishFloorFight();
            return false;
        }

        if (monster is Mummy { reviveTimer.Value: > 0 } mummy)
        {
            if (CanPlanFloorBlasts && currentFloor.BombsUsed < config.BombsPerFloor
                && Mining.PlanMummyBlast(mine, farmer, Routes(mine, farmer), config, mummy,
                    survival.HealthAfterAvailableRiskHealing(farmer, config)) is { } finish)
                HeadToMummyBlast(finish);
            else
                FinishFloorFight();
            return false;
        }

        if (mine is VolcanoDungeon volcano && monster is LavaLurk lurk)
        {
            if (rescan || fight.HasApproach && !FloorCombat.CanStandClear(farmer, currentFloor.Stand, lurk))
                RefreshLavaLurkApproach(volcano, farmer, config, fight, lurk);
            return phase == Phase.FightFloorMonster;
        }
        if (fight.TargetChanged || (!fight.HasApproach && rescan))
        {
            fight.ObserveTargetPosition();
            RouteMap map = SafeRoutes(mine, farmer);
            Point? approach = fight.PriorityPursuit ? FloorCombat.FindPursuitApproach(mine, farmer, monster, map, config)
                : FloorCombat.FindApproach(mine, farmer, monster, map);
            fight.HasApproach = approach.HasValue;
            if (approach is Point tile)
                currentFloor.Stand = tile;
            else
                navigation.Stop();
        }

        return true;
    }

    private bool TryLeaveDuringFloorFight(GameLocation mine, Farmer farmer, ModConfig config, bool nearbyOnly = false)
    {
        FloorState currentFloor = floor!;
        if (currentFloor.FloorCombat is { PriorityPursuit: true } pursuit && CanPursue(mine, pursuit.Target, config))
            return false;

        var exit = nearbyOnly
            ? mine is MineShaft shaft ? PlanMineDescent(shaft, farmer, config, allowPlacement: false,
                knownExits: Stairs.GetExits(shaft, farmer.TilePoint)) : null
            : GetDescentPlan(mine, farmer, config);
        if (exit is null)
            return false;

        currentFloor.FloorCombat = null;
        ReplanFloor();
        return true;
    }

    private void HeadToMummyBlast(Mining.Candidate finish)
    {
        FloorState currentFloor = floor!;
        currentFloor.Blast = finish;
        currentFloor.Stand = finish.Stand;
        currentFloor.FindingExitWithBlast = false;
        currentFloor.UpdatesUntilCombatExitScan = 0;
        ChangePhase(Phase.WalkToBlast);
    }

    private void FinishFloorFight()
    {
        floor!.FloorCombat = null;
        ReplanFloor();
    }

    private bool CanContinueTreasureShaftSearch(GameLocation mine, Farmer farmer, ModConfig config) =>
        mine is MineShaft shaft && config.SearchTreasureShafts && floor!.TreasureSearches < config.TreasureShaftAttempts && farmer.Stamina > 2
        && !shaft.ladderHasSpawned && !MustClearMonsters(shaft) && shaft.shouldCreateLadderOnThisLevel()
        && PlanShaft(shaft, farmer, config).Levels > 0;

    private bool PlanNearbyStone(GameLocation mine, RouteMap map, StonePurpose purpose, int distanceLimit = int.MaxValue,
        Func<Point, bool>? filter = null)
    {
        FloorState currentFloor = floor!;
        int best = int.MaxValue;
        foreach (var (tile, stone) in mine.Objects.Pairs)
        {
            if (!stone.IsBreakableStone())
                continue;
            var rock = new Point((int)tile.X, (int)tile.Y);
            bool? included = null;
            foreach (Point offset in Navigation.Directions)
            {
                Point approach = rock + offset;
                if (map.Distance(approach) is not int distance || distance > distanceLimit || distance >= best
                    || DescentWalkFailed(map, approach) || !(included ??= filter?.Invoke(rock) != false))
                    continue;
                best = distance;
                currentFloor.Stand = approach;
                currentFloor.Target = rock;
            }
        }
        if (best == int.MaxValue)
            return false;
        HeadToStone(currentFloor.Target, currentFloor.Stand, purpose);
        return true;
    }

    private static bool HasStone(GameLocation mine, Point point) =>
        mine.Objects.TryGetValue(point.ToVector2(), out var stone) && stone.IsBreakableStone();

    private MoveStatus Walk(GameLocation mine, Farmer farmer, Point destination,
        RouteMap? safeApproach = null, Func<Rectangle, bool>? permitsSweep = null)
    {
        RouteMap route = safeApproach ?? Routes(mine, farmer);
        MoveStatus move;
        if (!single && armoredBugEvasion.HasThreats
            && FollowArmoredBugPlan(mine, farmer, route, destination, permitsSweep) is MoveStatus evasion)
        {
            if (MovementPending(evasion) && floor!.TicksInPhase > 0)
                floor.TicksInPhase--;
            move = evasion;
        }
        else
            move = SubmitMovement(mine, farmer, route, destination);

        if (move == MoveStatus.Blocked && !single && survival.IsHandlingObstruction)
        {
            // Give combat its full retry window before declaring a route blocked.
            routeCache.InvalidateAll();
            navigation.InvalidateTopologyCache();
            return MoveStatus.Waiting;
        }

        return move;
    }

    private bool DescentWalkPending(GameLocation mine, Farmer farmer, ModConfig config, MoveStatus move)
    {
        FloorState currentFloor = floor!;
        if (move == MoveStatus.TimedOut)
        {
            RecordFailedWalk(mine, farmer, currentFloor.Stand);
            ReplanFloor();
            return true;
        }

        if (move == MoveStatus.WaitingForBug && currentFloor.LastBugReplanOrigin != farmer.TilePoint)
        {
            if (GetDescentPlan(mine, farmer, config, allowPlacement: false, avoidStanding: currentFloor.Stand) is { } alternate)
                StartDescent(alternate);
            currentFloor.LastBugReplanOrigin = farmer.TilePoint;
        }

        return MovementPending(move);
    }

    private MoveStatus? FollowArmoredBugPlan(GameLocation mine, Farmer farmer, RouteMap route, Point? target,
        Func<Rectangle, bool>? permitsSweep = null, bool allowDetour = true, bool allowProjectileWait = true)
    {
        Point? next = target is Point goal ? navigation.NextWaypoint(route, farmer, goal) : null;
        if (armoredBugEvasion.PlanMove(route, farmer, target, next, permitsSweep, allowDetour) is not { } plan)
            return null;
        if (plan.Step is Point step)
            return armoredBugEvasion.RecordStep(SubmitMovement(mine, farmer, route, step, steer: true, allowProjectileWait));

        navigation.Stop();
        return plan.Status;
    }

    private MoveStatus SubmitMovement(GameLocation mine, Farmer farmer, RouteMap route, Point destination,
        bool steer = false, bool allowProjectileWait = true)
    {
        ProjectileDefense? defense = allowProjectileWait && MayInterruptMovement(mine, farmer.GetBoundingBox())
            ? PredictProjectiles(mine, farmer) : null;
        return navigation.Move(route, farmer, destination, steer,
            defense is { } forecast ? motion => !forecast.Hits(Point.Zero) && forecast.Hits(motion) : null);
    }

    private ProjectileDefense? PredictProjectiles(GameLocation mine, Farmer farmer)
    {
        if (!checkedProjectileDefense)
        {
            checkedProjectileDefense = true;
            if (survival.HasProjectileSidestep || HasActiveProjectiles(mine))
            {
                projectileDefense ??= new ProjectileDefense();
                projectileDefense.Observe(mine, farmer);
                activeProjectileDefense = projectileDefense;
            }
            else
                activeProjectileDefense = null;
        }

        return activeProjectileDefense;
    }

    private static bool HasActiveProjectiles(GameLocation mine)
    {
        if (mine.projectiles.Count > 0)
        {
            foreach (Projectile shot in mine.projectiles)
            {
                if (!shot.destroyMe && !shot.damagesMonsters.Value && !shot.ignoreCharacterCollisions.Value)
                    return true;
            }
        }

        var characters = mine.characters;
        for (int i = 0; i < characters.Count; i++)
        {
            if (characters[i] is not DinoMonster dino)
                continue;

            foreach (DinoMonster.BreathProjectile breath in dino.projectiles)
            {
                if (breath.active.Value)
                    return true;
            }
        }

        return false;
    }

    private static bool MovementPending(MoveStatus move) =>
        move is MoveStatus.Moving or MoveStatus.Waiting or MoveStatus.WaitingForBug;

    private RouteMap SafeRoutes(GameLocation mine, Farmer farmer)
    {
        RouteMap map = Routes(mine, farmer);
        return !single && armoredBugEvasion.HasThreats ? armoredBugEvasion.SafeRoutes(map, farmer) : map;
    }

    private RouteMap Routes(GameLocation mine, Farmer farmer) =>
        routeCache.GetRoutes(mine, farmer, navigation);

    private bool MummyCutsOff(GameLocation mine, Farmer farmer, Point destination)
    {
        RouteMap map = Routes(mine, farmer);
        return map.HasCharacterObstacles && map.Distance(destination) is null;
    }

    private void ResetMovement()
    {
        navigation.Stop();
        survival.CancelProjectileSidestep();
        armoredBugEvasion.Reset();
        if (floor is not null)
            floor.LastBugReplanOrigin = null;
    }

    private void ChangePhase(Phase next)
    {
        ReleaseAction();
        ResetMovement();
        if (phase == Phase.Collect || (phase == Phase.PlanFloor && next != Phase.Collect))
            CancelPickupPlanning();
        if (floor is not null)
        {
            floor.TicksInPhase = 0;
            floor.PickupDestination = null;
        }
        phase = next;
    }

    private void Notify(string message)
    {
        Game1.chatBox.addInfoMessage(message);
        monitor.Log(message, LogLevel.Trace);
    }
}
