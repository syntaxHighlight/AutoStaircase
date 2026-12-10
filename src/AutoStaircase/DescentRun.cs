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
    private readonly ToolControls tools = new();
    private readonly Loot loot = new();
    private readonly AutomaticInventory automaticInventory = new();
    private RingLoadouts ringLoadouts = new();
    private readonly ArmoredBugEvasion armoredBugEvasion = new();
    private readonly HarvestRate harvestRate = new();
    private OpeningThresholdHistory? openingHistory;
    private Survival survival;
    private readonly HashSet<Point> testedPlacements = [];
    private readonly HashSet<Debris> chestRewards = [];
    private readonly Dictionary<(Point From, Point Stand), HashSet<Point?>> failedDescentWalks = [];
    private readonly HashSet<Monster> attemptedFloorMonsters = [];
    private GameLocation? floor;
    private MineShaft? shaftOrigin;
    private RouteMap? routes;
    private RouteMap? exitRoutes;
    private ProjectileDefense? projectileDefense;
    private bool checkedProjectileDefense;
    private Phase phase;
    private bool single;
    private bool pauseOnAutomaticStop;
    private bool allowProfitMining;
    private bool searchingTreasureShaft;
    private bool findingExitWithBlast;
    private bool overlapAttempted;
    private bool blastLootNeedsReview;
    private bool holdForBlastLoot;
    private bool preferExitMonster;
    private bool infestedClearFinished;
    private bool replannedMummyBlast;
    private bool pickupExitScanned;
    private bool pickupCanLeave;
    private bool leadingPullsToExit;
    private bool pickupDirectStep;
    private bool pickupPauseUsed;
    private Point? pickupPlanningPosition;
    private (Dictionary<string, int?> Prices, MiningItemPolicy Policy, MiningValue Value)? miningValuation;
    private (int Base, OpeningThresholdOptions Options) openingHistoryConfig;
    private double? floorOpeningThreshold;
    private (MiningItemPolicy Policy, Dictionary<string, int?> Prices, Dictionary<string, int> Stock, double Seconds)? harvestFloorEntry;
    private int bombsUsed;
    private int searches;
    private int treasureSearches;
    private int profitPickaxeSwings;
    private int failedPlans;
    private int ticksInPhase;
    private int blastLootGrace;
    private int updatesUntilCombatExitScan;
    private Point stand;
    private Point target;
    private Point? lastBugReplanOrigin;
    private Point? pickupDestination;
    private MineExit targetExit;
    private FloorCombat? floorCombat;
    private Mining.Candidate? blast;
    private readonly Queue<Mining.Candidate> profitBlasts = [];
    private Point? blastRetreat;
    private Mining.Pending? harvestBomb;
    private Point? harvestStand;
    private readonly List<Mining.Pending> explosions = [];
    // A floor can stop updating its projectiles when empty. Keep their tracking only as long as the floor exists.
    private ConditionalWeakTable<GameLocation, List<Mining.Pending>>? abandonedExplosions;
    private (RouteMap Source, RouteMap Safe)? overlapRoutes;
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
        Phase.WalkToBlast or Phase.AwaitBlast or Phase.Collect or Phase.ClearInfested or Phase.FightFloorMonster => true,
        Phase.PlanFloor when explosions.Count > 0 || blastLootGrace > 0 || loot.IsPlanning => true,
        Phase.PerformAction => currentAction!.IsMining,
        _ => false
    };

    private bool CanPlanFloorBlasts => failedPlans < BlastPlanFailureLimit;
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
        ringLoadouts.Restore(farmer);
        if (explosions.Count > 0)
            (abandonedExplosions ??= new()).GetOrCreateValue(floor!).AddRange(explosions);
        ClearRun();
        if (message is not null)
            Notify(message);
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
        chestRewards.Clear();
        miningValuation = null;
        harvestFloorEntry = null;
        floor = null;
        shaftOrigin = null;
        explosions.Clear();
        overlapRoutes = null;
        profitBlasts.Clear();
        attemptedFloorMonsters.Clear();
        floorCombat = null;
        ChangePhase(Phase.Idle);
    }

    internal void Update(Farmer farmer, ModConfig config)
    {
        projectileDefense = null;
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

        if (harvestFloorEntry is { } harvest && (!ItemPolicy(config).HasTargets
            || !ReferenceEquals(harvest.Prices, config.ItemValues) || !ReferenceEquals(harvest.Policy, ItemPolicy(config))))
        {
            harvestRate.Reset();
            harvestFloorEntry = null;
        }

        GameLocation mine = farmer.currentLocation;
        if (!MineExpedition.IsSupported(mine))
        {
            Stop(farmer, helper.Translation.Get(DepartureStatus(floor!)));
            return;
        }
        if (MineExpedition.IsVolcano(mine))
            tools.ReleaseFinished(farmer);

        bool fastStaircases = !single && config.FastStaircases && MineExpedition.IsSkullCavern(mine);
        if (!fastStaircases && automaticInventory.Reason == InventoryPauseReason.StaircaseFade)
            automaticInventory.Close();

        FloorTransition? pendingDescent = PendingDescent;
        if (pendingDescent is FloorTransition.Mine mineTransition)
            mineTransition.ObserveRequest(floor!);

        bool awaitingDescent = pendingDescent is not null;

        // Multiplayer can replace the origin map before it synchronizes the destination.
        if (mine != floor && (!awaitingDescent || MineExpedition.IsVolcano(mine) != MineExpedition.IsVolcano(floor!)
            || MineExpedition.Level(mine) != MineExpedition.Level(floor!)))
        {
            if (pendingDescent?.Matches(floor!, mine) != true)
            {
                monitor.Log($"Mine changed from level {MineExpedition.Level(floor!)} to {MineExpedition.Level(mine)} during {phase}. "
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
                shaftOrigin = (MineShaft)floor!;
            if (!single && ItemPolicy(config).HasTargets)
                ObserveHarvestFloor(mine, farmer, config, completedFloor: true);
            BeginFloor(mine);
            if (fastStaircases && !viaShaft)
                automaticInventory.BufferStaircaseFade(farmer);
        }
        else if (!single && ItemPolicy(config).HasTargets && harvestFloorEntry is null)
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
            ringLoadouts.Restore(farmer);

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

        if (blastLootGrace > 0 && Game1.shouldTimePass())
            blastLootGrace--;
        if (!UpdateExplosions(farmer, config))
            return;

        if (!single && config.CancelPickaxeRecovery)
        {
            ActionSwing?.TryCancelRecovery();
            survival.TryCancelPickaxeRecovery();
        }

        if (overlapAttempted && phase != Phase.AwaitBlast && explosions.Count > 0
            && !DecisionRules.CanAcceptDamage(Mining.OverlapHealth(farmer, explosions), 0, config.MinimumBombHealth))
        {
            profitBlasts.Clear();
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
                    canRepeat: explosions.Count == 0 && !armoredBugEvasion.NeedsAttention
                        && !(phase == Phase.FightFloorMonster && FloorCombat.NeedsSeparation(farmer, floorCombat!.Target)));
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
            ringLoadouts.SetScene(farmer, magnetism: explosions.Count == 0
                && (phase == Phase.Collect || phase == Phase.WalkToExit && leadingPullsToExit));

        if (phase == Phase.AwaitLadder)
        {
            if (!Stairs.HasExitAt((MineShaft)mine, targetExit))
            {
                if (++ticksInPhase >= MapChangeTimeout)
                    Handoff(farmer, helper.Translation.Get("status.placed-exit-missing"));
                return;
            }

            PreparePlacedLadderExit(farmer, fastStaircases);
        }

        ticksInPhase++;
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
            if (!fastStaircases || phase != Phase.PlanFloor)
                return;
        }

        if (!single)
        {
            Point? destination = phase switch
            {
                Phase.WalkToBlast or Phase.WalkToExit or Phase.WalkToPlace or Phase.WalkToVolcanoForage => stand,
                Phase.PerformAction => currentAction!.WalkTarget,
                Phase.FightFloorMonster when floorCombat!.HasApproach => stand,
                Phase.Collect => pickupDestination,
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
            Point? nextTile = phase == Phase.Collect && pickupDirectStep ? destination : movementStep;
            if (currentAction is VolcanoStep { Action: { Kind: VolcanoTraversal.ActionKind.ClearMonster } obstruction }
                && Navigation.IsCentered(farmer.StandingPixel, obstruction.Stand))
                nextTile = obstruction.Tile;
            Point? projectileStep = phase == Phase.Collect ? null : movementStep;
            if (floorCombat?.Target is RockCrab crab && phase == Phase.FightFloorMonster && nextTile is null)
                nextTile = crab.TilePoint;
            Phase beforeSurvival = phase;
            if (!ContinueAfterSurvival(mine, farmer, config, nextTile, maintainBuffs: explosions.Count == 0, projectileStep))
            {
                if (CanBePlanningPickup)
                    CancelPickupPlanning();
                if (phase == beforeSurvival)
                    ticksInPhase--;
                return;
            }

            if (destination is null && explosions.Count == 0 && armoredBugEvasion.NeedsAttention
                && FollowArmoredBugPlan(mine, farmer, Routes(mine, farmer), target: null) is MoveStatus.Moving or MoveStatus.Waiting)
            {
                if (CanBePlanningPickup)
                    CancelPickupPlanning();
                if (Active)
                    ticksInPhase--;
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
                if (advanceStaircase && phase == Phase.WalkToPlace && stand == farmer.TilePoint)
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
                if (floorCombat!.HasApproach && Walk(mine, farmer, stand) is MoveStatus.Blocked or MoveStatus.TimedOut)
                {
                    floorCombat.HasApproach = false;
                    routes = null;
                }
                break;
            case Phase.WalkToPlace:
                PlaceStaircase((MineShaft)mine, farmer, config);
                if (advanceStaircase && phase == Phase.AwaitLadder && Stairs.HasExitAt((MineShaft)mine, targetExit))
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
        floor = mine;
        chestRewards.Clear();
        floorOpeningThreshold = null;
        leadingPullsToExit = pickupCanLeave = false;
        bombsUsed = searches = treasureSearches = profitPickaxeSwings = failedPlans = 0;
        allowProfitMining = searchingTreasureShaft = false;
        profitBlasts.Clear();
        overlapAttempted = false;
        blastLootNeedsReview = true;
        holdForBlastLoot = false;
        blastRetreat = null;
        harvestBomb = null;
        harvestStand = null;
        blastLootGrace = 0;
        preferExitMonster = true;
        infestedClearFinished = false;
        attemptedFloorMonsters.Clear();
        skippedVolcanoForage.Clear();
        failedCinderShardSwings.Clear();
        failedVolcanoActions.Clear();
        floorCombat = null;
        testedPlacements.Clear();
        failedDescentWalks.Clear();
        failedMineObstacleHits.Clear();
        loot.Reset();
        miningValuation = null;
        routes = exitRoutes = null;
        ChangePhase(Phase.Inspect);
    }

    private void PlanTreasure(GameLocation mine, Farmer farmer, ModConfig config)
    {
        if (ShouldDescendFirst(mine, config))
        {
            ChangePhase(Phase.PlanFloor);
            return;
        }

        var unopened = Treasure.GetUnopened(mine);
        bool reachedTarget = MineExpedition.ReachedTarget(mine, config);
        if (reachedTarget && (unopened.Count == 0 || !config.AutoCollectTreasure))
        {
            if (chestRewards.Count > 0 && PlanLoot(mine, farmer, config, null, commit: false).Status != LootStatus.Complete)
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
            searchingTreasureShaft = !MustClearMonsters(mine)
                && config.SearchTreasureShafts && config.AutoShafts && Treasure.IsRewardFloor(mine);
            allowProfitMining = !MustClearMonsters(mine) && !searchingTreasureShaft;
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
        if (explosions.Count == 0 && MineExpedition.ReachedTarget(mine, config))
        {
            PlanTreasure(mine, farmer, config);
            return;
        }

        if (overlapAttempted)
        {
            if (Mining.CanPlanOverlap(config, explosions) && (!RefillsBlastQueue(config) || blastLootGrace == 0)
                && !armoredBugEvasion.NeedsAttention
                && EvaluateOverlapMining(mine, farmer, config) is { } overlap)
                StartMining(overlap);
            else
            {
                if (RefillsBlastQueue(config) && blastLootGrace > 0)
                    overlapAttempted = false;
                ChangePhase(Phase.AwaitBlast);
            }
            return;
        }

        DescentPlanner.Action? descent = GetDescentPlan(mine, farmer, config);
        if (ShouldDescendFirst(mine, config))
        {
            if (TryPursuePriorityMonster(mine, farmer, config))
                return;

            if (descent is not null)
                StartDescent(descent);
            else
                PlanExitSearch(mine, farmer, config);
            return;
        }

        bool hasDebris = mine.debris.Count > 0;
        RouteMap? lootExit = hasDebris ? ScanPickupExit(mine, farmer, descent) : null;
        LootPlan pickup = hasDebris ? PlanLoot(mine, farmer, config, lootExit,
            PickupSearchOptions(mine, farmer), commit: false, canLeave: descent is not null) : default;
        if (pickup.Status == LootStatus.Planning)
        {
            WaitForPickupPlan(mine, farmer, config);
            return;
        }

        if (pickup.Status == LootStatus.Waiting && TryLeadPickupsToExit(mine, farmer, config, descent))
            return;

        if (pickup.Required || blastLootGrace > 0)
        {
            StartPickup(farmer, config, lootExit, descent is not null);
            return;
        }

        if (TryPursuePriorityMonster(mine, farmer, config))
            return;

        if (mine is VolcanoDungeon volcano && explosions.Count == 0
            && (PlanCinderShardHarvest(volcano, farmer, config)
                || PlanVolcanoForage(volcano, farmer, config)
                || pickup.Status == LootStatus.Complete && TryPursuePriorityMonster(volcano, farmer, config, dragonToothOnly: true)))
            return;

        MiningOpportunity? mining = allowProfitMining && !MustClearMonsters(mine)
            ? EvaluateMining(mine, farmer, config, descent) : null;
        if (pickup.Status != LootStatus.Complete && (mining is null || pickup.Net >= mining.Net))
            StartPickup(farmer, config, lootExit, descent is not null);
        else if (mining is not null)
            StartMining(mining);
        else if (searchingTreasureShaft && descent is not { Shaft: true }
            && CanContinueTreasureShaftSearch(mine, farmer, config) && ToolSwing.AvailablePickaxe(farmer) is not null
            && PlanNearbyStone(mine, SafeRoutes(mine, farmer), StonePurpose.TreasureShaft, config.StairDetourLimit))
            return;
        else if (descent is not null)
            StartDescent(descent);
        else
            PlanExitSearch(mine, farmer, config);
    }

    private MiningOpportunity? EvaluateOverlapMining(GameLocation mine, Farmer farmer, ModConfig config)
    {
        int remaining = config.BombsPerFloor - bombsUsed;
        Rectangle playerBox = farmer.GetBoundingBox();
        if (remaining <= 0 || explosions.Any(blast => Mining.RequiresBlastClearance(blast) && blast.IntersectsDamage(playerBox)))
            return null;

        RouteMap map = OverlapRoutes(SafeRoutes(mine, farmer), farmer);
        if (profitBlasts.TryPeek(out Mining.Candidate? planned)
            && Mining.RefreshShotTool(farmer, planned) is { } refreshed && IsViable(refreshed))
        {
            IReadOnlyList<Mining.Candidate> actions = RefillsBlastQueue(config)
                ? [refreshed, .. profitBlasts.Skip(1)] : [refreshed];
            return new MiningOpportunity(0, null, actions);
        }

        var plan = Mining.Plan(mine, farmer, map, config, remaining, farmer.health, pending: explosions,
            isRejectedStand: tile => DescentWalkFailed(map, tile), timeValueOverride: HarvestTimeValue(mine, farmer, config),
            lastShot: lastBlastShot);
        return plan.Actions.Count > 0 && IsViable(plan.Actions[0]) ? new MiningOpportunity(plan.Net, null, plan.Actions) : null;

        bool IsViable(Mining.Candidate action) => !DescentWalkFailed(map, action.Stand)
            && map.Distance(action.Stand) is int distance
            && Mining.CanOverlap(farmer, action, config, explosions, lastBlastShot, distance);
    }

    private RouteMap OverlapRoutes(RouteMap map, Farmer farmer)
    {
        if (!explosions.Any(Mining.RequiresBlastClearance))
            return map;
        if (overlapRoutes is { } routes && routes.Source == map)
            return routes.Safe;

        RouteMap safe = Mining.KeepOutsideBlast(map, farmer, explosions);
        overlapRoutes = (map, safe);
        return safe;
    }

    private MiningOpportunity? EvaluateMining(GameLocation mine, Farmer farmer, ModConfig config, DescentPlanner.Action? descent)
    {
        SetLuckRings(farmer, config);
        int remaining = config.BombsPerFloor - bombsUsed;
        RouteMap map = SafeRoutes(mine, farmer);
        bool opening = !ItemPolicy(config).HasTargets && bombsUsed == 0 && profitPickaxeSwings == 0;
        double? timeValue = HarvestTimeValue(mine, farmer, config);
        var exitDistances = descent is { Place: false } ? map.DistancesTo(descent.Stand) : null;
        Func<Point, int?>? toExit = exitDistances is null ? null
            : tile => exitDistances.TryGetValue(tile, out int distance) ? distance : null;
        int health = survival.HealthAfterAvailableRiskHealing(farmer, config);
        var plan = CanPlanFloorBlasts
            ? Mining.Plan(mine, farmer, map, config, remaining, health, requireFloorThreshold: opening,
                toExit: toExit, isRejectedStand: tile => DescentWalkFailed(map, tile), timeValueOverride: timeValue)
            : new BlastPlanner.Plan<Mining.Candidate>([], 0);
        MiningOpportunity? opportunity;
        if (Mining.PlanPickaxe(mine, farmer, map, config, ProfitPickaxeLimit - profitPickaxeSwings,
                requireFloorThreshold: opening, toExit: toExit, isRejectedStand: tile => DescentWalkFailed(map, tile),
                timeValueOverride: timeValue) is { } ore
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
            floorOpeningThreshold = null;
        }

        if (floorOpeningThreshold is null)
        {
            floorOpeningThreshold = openingHistory.Threshold(settings.Base);
            if (searches == 0 && (opportunity is not null
                || CanPlanFloorBlasts && Mining.HasUsableExplosive(mine, farmer, config, remaining, health)
                || farmer.Stamina > 2 && ToolSwing.AvailablePickaxe(farmer) is not null))
            {
                // All scores below the base gate are equivalent for an upward-only percentile.
                openingHistory.Observe(opportunity?.Net ?? 0);
            }
        }

        return opportunity is { } qualified && qualified.Net >= floorOpeningThreshold.Value ? qualified : null;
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
        profitBlasts.Clear();
        if (opportunity.Pickaxe is { } ore)
        {
            HeadToStone(ore.Rock, ore.Stand, StonePurpose.Profit);
            return;
        }

        foreach (Mining.Candidate action in opportunity.Blasts)
            profitBlasts.Enqueue(action);
        blast = profitBlasts.Peek();
        findingExitWithBlast = false;
        stand = blast.Stand;
        ChangePhase(Phase.WalkToBlast);
    }

    private void WalkToBlast(GameLocation mine, Farmer farmer, ModConfig config)
    {
        Mining.Candidate plan = blast!;
        bool waitForNewLoot = RefillsBlastQueue(config) && blastLootGrace > 0;
        if (overlapAttempted && (waitForNewLoot || !Mining.CanPlanOverlap(config, explosions)))
        {
            if (waitForNewLoot)
                overlapAttempted = false;
            ChangePhase(Phase.AwaitBlast);
            return;
        }

        RouteMap? safeApproach = null;
        Func<Rectangle, bool>? permitsSweep = null;
        if (explosions.Any(Mining.RequiresBlastClearance))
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
        if (findingExitWithBlast || finishingMummy)
        {
            bool rescan = --updatesUntilCombatExitScan <= 0;
            if (rescan)
                updatesUntilCombatExitScan = CombatExitScanInterval;
            if (TryLeaveDuringFloorFight(mine, farmer, config, nearbyOnly: !rescan))
                return;
        }
        if (explosions.Count > 0 && ItemPolicy(config).HasTargets
            && !KeepsBlastPulls(mine, farmer, config, safeApproach ?? Routes(mine, farmer), stand))
        {
            holdForBlastLoot = true;
            ChangePhase(Phase.AwaitBlast);
            return;
        }
        MoveStatus move = Walk(mine, farmer, stand, safeApproach, permitsSweep);
        if (MovementPending(move))
            return;
        if (move is MoveStatus.Blocked or MoveStatus.TimedOut)
        {
            RecordFailedWalk(mine, farmer, stand);
            RecheckBlastPlan(mine, farmer, config, "The planned standing tile could not be reached.");
            return;
        }

        routes = null;
        if ((findingExitWithBlast || finishingMummy) && TryLeaveDuringFloorFight(mine, farmer, config))
            return;

        // Native monster damage ignores even blast hits during the melee invincibility window.
        if (finishingMummy && Mining.WaitForMummyShot(plan))
            return;

        if (bombsUsed >= config.BombsPerFloor)
        {
            RecheckBlastPlan(mine, farmer, config, "The explosive limit for this floor was reached.");
            return;
        }

        Mining.BlastStart result = Mining.TryStart(tools, mine, farmer, plan, config,
            point => Routes(mine, farmer).Distance(point), findingExitWithBlast, explosions, lastBlastShot);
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
        failedPlans = 0;
        bombsUsed++;
        if (!findingExitWithBlast && !finishingMummy)
            profitBlasts.Dequeue();
        if (!explosion.IsPlacedBomb)
            lastBlastShot = new Mining.ShotRelease(Game1.ticks, Game1.currentGameTime.TotalGameTime.TotalSeconds);
        bool wasOverlapping = explosions.Count > 0;
        explosions.Add(explosion);
        overlapRoutes = null;
        overlapAttempted = explosions.Count >= config.MaxPendingExplosions;
        blastRetreat = plan.Retreat;
        monitor.Log($"Used {plan.ItemId} on mine level {MineExpedition.Level(mine)} for "
            + (finishingMummy ? "finishing a downed Mummy" : plan.RouteRock.HasValue ? "opening a route"
                : findingExitWithBlast ? "finding an exit" : "mining for profit")
            + (wasOverlapping ? " while the previous blast was pending." : "."), LogLevel.Trace);
        if (findingExitWithBlast)
            searches++;
        ChangePhase(Phase.AwaitBlast);

        bool KeepsBlastClearance(Rectangle box) =>
            explosions.All(blast => !Mining.RequiresBlastClearance(blast) || !blast.IntersectsDamage(box));
    }

    private void RecheckBlastPlan(GameLocation mine, Farmer farmer, ModConfig config, string reason)
    {
        Mining.Candidate plan = blast!;
        monitor.Log($"Could not start {plan.ItemId} on mine level {MineExpedition.Level(mine)} from {plan.Stand} toward {plan.Center}. {reason}",
            LogLevel.Trace);
        if (plan.DownedMummy is { } mummy)
        {
            if (!replannedMummyBlast && bombsUsed < config.BombsPerFloor)
            {
                replannedMummyBlast = true;
                routes = null;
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

        if (!findingExitWithBlast)
            profitBlasts.Clear();

        if (overlapAttempted)
        {
            ChangePhase(Phase.AwaitBlast);
            return;
        }

        if (++failedPlans == BlastPlanFailureLimit)
        {
            monitor.Log($"Skipping further explosives on mine level {MineExpedition.Level(mine)} after {failedPlans} attempts. "
                + $"Last plan used {plan.ItemId} from {plan.Stand} toward {plan.Center}. {reason}", LogLevel.Info);
            Game1.chatBox.addInfoMessage(helper.Translation.Get("status.blast-plan-skipped"));
        }
        routes = null;
        ChangePhase(Phase.PlanFloor);
    }

    private bool UpdateExplosions(Farmer farmer, ModConfig config)
    {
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

            blastLootGrace = Context.IsMultiplayer ? MultiplayerBlastLootGrace : LocalBlastLootGrace;
            blastLootNeedsReview = true;
            overlapRoutes = null;
            routes = exitRoutes = null;
        }

        // A confirmed detonation frees one slot. A failed plan leaves the slot idle until
        // another detonation or floor change, rather than scanning the whole map every update.
        if (RefillsBlastQueue(config) && phase == Phase.AwaitBlast && explosions.Count < priorCount)
            overlapAttempted = false;
        return true;
    }

    private void WaitForBlast(GameLocation mine, Farmer farmer, ModConfig config)
    {
        if (explosions.Count == 0)
        {
            overlapAttempted = false;
            holdForBlastLoot = false;
            blastRetreat = null;
            overlapRoutes = null;
            profitBlasts.Clear();
            if (floorCombat is not null)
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
        if (blastRetreat is Point retreat)
        {
            if (permitsMove is not null && armoredBugEvasion.BlocksMove(farmer, navigation.NextWaypoint(route, farmer, retreat)))
            {
                if (BlastEvasion.Find(mine, farmer, route, explosions, permitsMove, requireDamageAvoided: true) is Point alternate)
                {
                    armoredBugEvasion.Reset();
                    blastRetreat = retreat = alternate;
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
            blastRetreat = null;
        }

        if (RefillsBlastQueue(config) && blastLootGrace == 0 && blastLootNeedsReview)
        {
            holdForBlastLoot = mine.debris.Count > 0 && PlanLoot(mine, farmer, config, destination: null, commit: false).Required;
            blastLootNeedsReview = false;
        }
        else if (ItemPolicy(config).HasTargets && holdForBlastLoot
            && !loot.HasPullToProtect(mine, farmer, GetMiningValue(farmer, config).HarvestScore))
        {
            holdForBlastLoot = false;
            overlapAttempted = false;
        }

        if (!overlapAttempted && allowProfitMining && CanPlanFloorBlasts && !findingExitWithBlast && floorCombat is null
            && (!RefillsBlastQueue(config) || (blastLootGrace == 0 && !holdForBlastLoot))
            && DecisionRules.CanScheduleBlast(explosions.Count, config.MaxPendingExplosions, bombsUsed, config.BombsPerFloor)
            && !armoredBugEvasion.NeedsAttention
            && Mining.CanPlanOverlap(config, explosions))
        {
            navigation.Stop();
            if (ContinueAfterSurvival(mine, farmer, config, nextTile: null, maintainBuffs: false))
            {
                overlapAttempted = true;
                ChangePhase(Phase.PlanFloor);
            }
            return;
        }

        bool avoidBlastDamage = !config.AllowTankBombs || !CanTankPendingBlasts(farmer, config)
            || explosions.Any(blast => blast.RequiresRetreat);
        if (BlastEvasion.Find(mine, farmer, route, explosions, permitsMove, avoidBlastDamage: avoidBlastDamage) is Point destination
            && MovementPending(SubmitMovement(mine, farmer, route, destination, allowProjectileWait: !avoidBlastDamage)))
            return;

        if (ItemPolicy(config).HasTargets && !avoidBlastDamage && !holdForBlastLoot && blastLootGrace == 0
            && TryPrepositionForHarvest(mine, farmer, config))
            return;

        navigation.Stop();
        ContinueAfterSurvival(mine, farmer, config, nextTile: null, maintainBuffs: false);

        bool PreserveBlastClearance(Rectangle sweep)
        {
            Rectangle current = farmer.GetBoundingBox();
            return explosions.All(blast => blast.HasDetonated || !blast.IntersectsDamage(sweep) || blast.IntersectsDamage(current));
        }
    }

    private bool CanTankPendingBlasts(Farmer farmer, ModConfig config) =>
        DecisionRules.CanAcceptDamage(farmer.health,
            explosions.Sum(blast => blast.HasDetonated ? 0 : blast.PotentialDamage(farmer)), config.MinimumBombHealth);

    private bool RefillsBlastQueue(ModConfig config) => ItemPolicy(config).HasTargets || config.MaxPendingExplosions > 2;

    private bool TryPrepositionForHarvest(GameLocation mine, Farmer farmer, ModConfig config)
    {
        Mining.Pending? pending = null;
        double fuse = double.PositiveInfinity;
        foreach (Mining.Pending blast in explosions)
        {
            if (blast.HasDetonated)
                continue;
            if (!blast.IsPlacedBomb)
                return false;
            if (!blast.RequiresRetreat && blast.FuseRemainingMilliseconds is double remaining && remaining < fuse)
            {
                pending = blast;
                fuse = remaining;
            }
        }
        if (pending is null)
            return false;

        RouteMap map = SafeRoutes(mine, farmer);
        double availableSeconds = fuse / 1000 - 0.15;
        double walkSeconds = Navigation.SecondsPerTile(farmer);
        if (harvestBomb != pending)
        {
            harvestBomb = pending;
            harvestStand = FindHarvestStand();
        }

        if (harvestStand is Point destination && map.Distance(destination) is int distance
            && distance * walkSeconds <= availableSeconds)
        {
            if (!KeepsBlastPulls(mine, farmer, config, map, destination))
                return false;
            if (MovementPending(Walk(mine, farmer, destination)))
                return true;
        }

        harvestStand = null;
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

        var valuation = GetMiningValue(farmer, config);
        return !loot.HasPullToProtect(mine, farmer, valuation.HarvestScore)
            || loot.CanLeadPullsTowards(mine, farmer, next, valuation.HarvestScore);
    }

    private bool ContinueAfterSurvival(GameLocation mine, Farmer farmer, ModConfig config, Point? nextTile, bool maintainBuffs,
        Point? projectileStep = null)
    {
        Rectangle playerBox = farmer.GetBoundingBox();
        ProjectileDefense? defense = MayInterruptMovement(mine, playerBox) ? PredictProjectiles(mine, farmer) : null;
        Monster? focus = phase == Phase.FightFloorMonster && floorCombat is { } pursuit
            && (pursuit.PriorityPursuit || pursuit.Target is Duggy)
            ? pursuit.Target : null;
        var support = survival.Tick(mine, farmer, nextTile, projectileStep, config, maintainBuffs,
            allowWeaponSpecials: explosions.Count == 0, defense, TryProjectileStep, focus);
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

            foreach (NPC npc in mine.characters)
            {
                if (npc is not Monster { Health: > 0, IsInvisible: false, DamageToFarmer: > 0 } monster
                    || monster is Mummy { reviveTimer.Value: > 0 })
                    continue;

                Rectangle threat = monster.GetBoundingBox();
                if (threat.Intersects(end) || (!threat.Intersects(playerBox) && threat.Intersects(sweep)))
                    return false;
            }

            return SubmitMovement(mine, farmer, map, neighbor, steer: true, allowProjectileWait: false) == MoveStatus.Moving;
        }
    }

    private bool CrossesArmedBlast(Rectangle box) =>
        explosions.Any(blast => !blast.HasDetonated && blast.IntersectsDamage(box));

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

    private bool MayInterruptMovement(GameLocation mine, Rectangle playerBox) =>
        !single && !HasAbandonedExplosions(mine) && !CrossesArmedBlast(playerBox)
        && !mine.temporarySprites.Any(sprite => sprite.bombRadius > 0 && !explosions.Any(blast => blast.TracksFuse(sprite)));

    private void StartPickup(Farmer farmer, ModConfig config, RouteMap? plannedExit, bool canLeave)
    {
        SetPickupRings(farmer, config);
        exitRoutes = plannedExit;
        pickupCanLeave = canLeave;
        pickupExitScanned = true;
        ChangePhase(Phase.Collect);
    }

    private void Collect(GameLocation mine, Farmer farmer, ModConfig config)
    {
        if (exitRoutes is { } previousExitRoutes && !previousExitRoutes.MatchesCharacterObstacles(mine, farmer))
        {
            exitRoutes = null;
            pickupExitScanned = false;
        }

        if (!pickupExitScanned)
        {
            pickupExitScanned = true;
            DescentPlanner.Action? departure = GetDescentPlan(mine, farmer, config);
            exitRoutes = ScanPickupExit(mine, farmer, departure);
            pickupCanLeave = departure is not null;
        }

        LootPlan plan = PlanLoot(mine, farmer, config, exitRoutes, PickupSearchOptions(mine, farmer), canLeave: pickupCanLeave);
        pickupDestination = plan.Status == LootStatus.Move ? plan.StandingTile : null;
        pickupDirectStep = plan.DirectStep;
        if (plan.Status != LootStatus.Planning)
        {
            pickupPauseUsed = false;
            pickupPlanningPosition = null;
        }

        switch (plan.Status)
        {
            case LootStatus.Planning:
                WaitForPickupPlan(mine, farmer, config);
                break;
            case LootStatus.Complete:
                if (blastLootGrace == 0)
                    ChangePhase(Phase.PlanFloor);
                break;
            case LootStatus.Move:
                if (plan.DirectStep)
                    SteerPickup(mine, farmer, plan.StandingTile);
                else if (Walk(mine, farmer, plan.StandingTile) is MoveStatus.Blocked or MoveStatus.TimedOut)
                    RejectPickupStop(farmer, plan.StandingTile);
                else
                    ticksInPhase = 0;
                break;
            case LootStatus.Waiting:
                if (ItemPolicy(config).HasTargets && pickupCanLeave && blastLootGrace == 0
                    && TryLeadPickupsToExit(mine, farmer, config, GetDescentPlan(mine, farmer, config)))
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
        LootInventoryBlock blocked = plan.InventoryBlock!;
        MiningItemPolicy policy = ItemPolicy(config);
        if (policy.ShouldMakeRoom(blocked.Item.QualifiedItemId) || chestRewards.Contains(blocked.Drop))
        {
            if (blocked.InMagnetRange)
            {
                if (InventoryCleanup.TryFreeSlot(farmer, config, policy, blocked.ProtectedIds))
                    return;
            }
            else if (InventoryCleanup.CanFreeSlot(farmer, config, policy, blocked.ProtectedIds))
            {
                pickupDestination = plan.StandingTile;
                if (plan.DirectStep)
                    SteerPickup(mine, farmer, plan.StandingTile);
                else if (MovementPending(Walk(mine, farmer, plan.StandingTile)))
                    ticksInPhase = 0;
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
            ticksInPhase = 0;
            return;
        }

        loot.RejectRouteStep();
        RefreshPickupRoutes();
    }

    private void RefreshPickupRoutes()
    {
        navigation.Stop();
        routes = exitRoutes = null;
        pickupExitScanned = false;
        pickupDestination = null;
        pickupDirectStep = false;
        ticksInPhase = 0;
    }

    private bool CanPausePickup(GameLocation mine, Farmer farmer)
    {
        if (explosions.Count > 0 || HasAbandonedExplosions(mine)
            || mine.temporarySprites.Any(sprite => sprite.bombRadius > 0))
            return false;

        Rectangle nearby = farmer.GetBoundingBox();
        nearby.Inflate(128, 128);
        return !mine.characters.Any(npc => npc is Monster { Health: > 0, IsInvisible: false, DamageToFarmer: > 0 } monster
                && monster is not Mummy { reviveTimer.Value: > 0 } && nearby.Intersects(monster.GetBoundingBox()))
            && !mine.projectiles.Any(shot => !shot.destroyMe
                && (shot is BasicProjectile basic && basic.collisionBehavior == BasicProjectile.explodeOnImpact
                    || !shot.damagesMonsters.Value && nearby.Intersects(shot.getBoundingBox())));
    }

    private LootSearchOptions PickupSearchOptions(GameLocation mine, Farmer farmer) =>
        new(() => SafeRoutes(mine, farmer), (float)(64 / (60 * Navigation.SecondsPerTile(farmer))));

    private void WaitForPickupPlan(GameLocation mine, Farmer farmer, ModConfig config)
    {
        navigation.Stop();
        if (ticksInPhase > 0)
            ticksInPhase--;
        Point position = farmer.StandingPixel;
        if (config.PauseWhilePlanningPickup && !pickupPauseUsed && pickupPlanningPosition == position
            && loot.PlanningElapsedMilliseconds >= PickupPauseThresholdMilliseconds
            && !armoredBugEvasion.NeedsAttention && !survival.IsHandlingObstruction && CanPausePickup(mine, farmer)
            && automaticInventory.TryPausePickup(farmer, InventoryPauseReason.PickupPlanning))
            pickupPauseUsed = true;
        pickupPlanningPosition = position;
    }

    private void CancelPickupPlanning()
    {
        if (automaticInventory.IsPickupPause)
            automaticInventory.Close();
        pickupPauseUsed = false;
        pickupPlanningPosition = null;
        if (pickupDirectStep)
            pickupDestination = null;
        pickupDirectStep = false;
        loot.CancelRoutePlanning();
    }

    private RouteMap? ScanPickupExit(GameLocation mine, Farmer farmer, DescentPlanner.Action? descent)
    {
        if (descent is not { Place: false })
            return null;
        if (exitRoutes is { } cached && cached.Origin == descent.Stand && (mine is not MineShaft || cached.MatchesCharacterObstacles(mine, farmer)))
            return cached;

        return exitRoutes = navigation.Scan(mine, farmer, descent.Stand);
    }

    private LootPlan PlanLoot(GameLocation mine, Farmer farmer, ModConfig config, RouteMap? destination,
        LootSearchOptions? searchOptions = null, bool commit = true, bool canLeave = false)
    {
        MiningItemPolicy policy = ItemPolicy(config);
        var valuation = GetMiningValue(farmer, config);
        double timeValue = HarvestTimeValue(mine, farmer, config) ?? Mining.TimeValuePerSecond(mine, farmer, config);
        RouteMap map = Routes(mine, farmer);
        bool throughput = policy.HasTargets;
        int? magneticRadius = !commit && config.AutoSwitchMiningRings && explosions.Count == 0
            ? ringLoadouts.PickupRadius(farmer) : null;
        return loot.Plan(mine, farmer, map, destination, throughput ? valuation.HarvestScore : valuation.Get,
            timeValue * Navigation.SecondsPerTile(farmer), timeValue * Mining.PickupSettleSeconds,
            config.PickupDetourLimit, policy, chestRewards, nextWaypoint: tile => armoredBugEvasion.HasThreats
                ? armoredBugEvasion.NextCombatTile(map, farmer, tile) : navigation.NextWaypoint(map, farmer, tile),
            searchOptions: searchOptions, commit: commit, preferExitProgress: throughput && canLeave && mine is not VolcanoDungeon,
            magneticRadius: magneticRadius, chestRewardsOnly: MineExpedition.ReachedTarget(mine, config));
    }

    private MiningItemPolicy ItemPolicy(ModConfig config) => config.ItemPolicy(floor!);

    private MiningValue GetMiningValue(Farmer farmer, ModConfig config)
    {
        MiningItemPolicy policy = ItemPolicy(config);
        if (miningValuation is not { } valuation || !ReferenceEquals(valuation.Prices, config.ItemValues)
            || !ReferenceEquals(valuation.Policy, policy))
            miningValuation = valuation = (config.ItemValues, policy, new MiningValue(farmer, config, policy));
        return valuation.Value;
    }

    private bool TryLeadPickupsToExit(GameLocation mine, Farmer farmer, ModConfig config, DescentPlanner.Action? descent)
    {
        if (!ItemPolicy(config).HasTargets || blastLootGrace > 0 || armoredBugEvasion.HasThreats
            || descent is not { Place: false, Volcano: null } || Stairs.IsWithinReach(farmer, descent.Tile)
            || !CanContinueLeadingPulls(mine, farmer, config, descent.Stand))
            return false;

        StartDescent(descent);
        leadingPullsToExit = true;
        SetPickupRings(farmer, config);
        return true;
    }

    private bool CanContinueLeadingPulls(GameLocation mine, Farmer farmer, ModConfig config, Point destination) =>
        !armoredBugEvasion.HasThreats && navigation.NextWaypoint(Routes(mine, farmer), farmer, destination) is Point step
        && loot.CanLeadPullsTowards(mine, farmer, step, GetMiningValue(farmer, config).HarvestScore);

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
        if (config.AutoSwitchMiningRings && explosions.Count == 0)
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
            testedPlacements.Contains, DescentWalkFailed, avoidStanding, knownExits);

    private bool TryRefreshMineExit(MineShaft mine, Farmer farmer, ModConfig config, bool requireShaft = false)
    {
        if ((single && !MineExpedition.IsOrdinaryMine(mine)) || explosions.Count != 0)
            return false;

        // Check interaction range every update. Rank the whole floor periodically while walking.
        bool nearbyOnly = Game1.ticks % CombatExitScanInterval != 0;
        var exits = Stairs.GetExits(mine, nearbyOnly ? farmer.TilePoint : null);
        if (exits.Count == 0)
            return false;
        if (requireShaft)
            exits = exits.Where(exit => exit.IsShaft).ToArray();
        if (PlanMineDescent(mine, farmer, config, allowPlacement: false, knownExits: exits) is not { } better)
            return false;

        if (phase is Phase.WalkToExit or Phase.WalkToPlace)
        {
            bool placing = phase == Phase.WalkToPlace;
            if (!placing && better.Tile == targetExit.Tile && better.Shaft == targetExit.IsShaft && better.Stand == stand)
                return false;

            var currentTile = placing ? target : targetExit.Tile;
            if ((placing || Stairs.HasExitAt(mine, targetExit))
                && (Stairs.IsWithinReach(farmer, currentTile) ? 0 : SafeRoutes(mine, farmer).Distance(stand)) is int distance)
            {
                int fall = better.Shaft || !placing && targetExit.IsShaft ? PlanShaft(mine, farmer, config).Levels : 0;
                var currentRank = DescentChoice.Rank(placing, !placing && targetExit.IsShaft ? fall : 0, distance,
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
        !infestedClearFinished && MustClearMonsters(mine) && mine.shouldCreateLadderOnThisLevel();

    private (int Levels, int Damage) PlanShaft(MineShaft mine, Farmer farmer, ModConfig config)
    {
        if (!config.AutoShafts || !MineExpedition.IsSkullCavern(mine))
            return default;

        var (levels, damage) = Stairs.ForecastShaft(mine, config.PredictShaftDepth);
        bool safe = DecisionRules.CanAcceptDamage(farmer.health, damage, config.ShaftMinimumHealth)
            || (config.HealBeforeRiskyActions && explosions.Count == 0
                && DecisionRules.CanAcceptDamage(survival.HealthAfterAvailableRiskHealing(farmer, config),
                    damage, config.ShaftMinimumHealth));
        return safe ? (levels, damage) : default;
    }

    private void StartDescent(DescentPlanner.Action plan)
    {
        leadingPullsToExit = false;
        if (plan.Volcano is { } action)
        {
            StartVolcanoAction(VolcanoGoal.Exit, action);
            return;
        }
        stand = plan.Stand;
        if (plan.Place)
            target = plan.Tile;
        else
            targetExit = new MineExit(plan.Tile, plan.Shaft);
        ChangePhase(plan.Place ? Phase.WalkToPlace : Phase.WalkToExit);
    }

    private void PreparePlacedLadderExit(Farmer farmer, bool fastStaircases)
    {
        if (!fastStaircases || Stairs.IsWithinReach(farmer, targetExit.Tile))
            stand = farmer.TilePoint;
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
        if (leadingPullsToExit && !inReach && !CanContinueLeadingPulls(mine, farmer, config, stand))
        {
            leadingPullsToExit = false;
            if (!PrepareToLeave(mine, farmer, config, atExit: false))
                return;
        }
        MoveStatus move = inReach ? MoveStatus.Arrived : Walk(mine, farmer, stand);
        if (DescentWalkPending(mine, farmer, config, move))
            return;
        if (move == MoveStatus.Blocked)
        {
            if (!single)
            {
                RecordFailedWalk(mine, farmer, stand);
                ReplanFloor();
            }
            else
                Handoff(farmer, helper.Translation.Get("status.exit-unreachable"));
            return;
        }
        routes = null;
        if (!single && !targetExit.IsShaft && config.AutoShafts
            && GetDescentPlan(mine, farmer, config) is { Shaft: true })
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
        StartAction(new FloorTransition.Mine(targetExit.IsShaft,
            targetExit.IsShaft ? null : MineExpedition.Level(mine) + 1));
    }

    private void PlanSinglePlacement(MineShaft mine, Farmer farmer)
    {
        if (!CanPlaceStaircase(mine, farmer))
        {
            Handoff(farmer, helper.Translation.Get("status.staircase-unavailable"));
            return;
        }

        RouteMap map = Routes(mine, farmer);
        foreach (Point location in map.Tiles)
        {
            if (map.Distance(location) is not int distance || distance > 8)
                break;
            if (DescentPlanner.FindPlacementBeside(mine, farmer, location, testedPlacements.Contains) is not Point tile)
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

        bool inReach = !single && Stairs.CanPlace(mine, farmer, target);
        MoveStatus move = inReach ? MoveStatus.Arrived : Walk(mine, farmer, stand);
        if (DescentWalkPending(mine, farmer, config, move))
            return;
        if (move == MoveStatus.Blocked)
        {
            if (!single)
            {
                RecordFailedWalk(mine, farmer, stand);
                ReplanFloor();
            }
            else if (MummyCutsOff(mine, farmer, stand))
                PlanSinglePlacement(mine, farmer);
            else
                Handoff(farmer, helper.Translation.Get("status.staircase-route-blocked"));
            return;
        }
        routes = null;
        if (!PrepareToLeave(mine, farmer, config, atExit: false))
            return;
        if (!single && GetDescentPlan(mine, farmer, config) is { Place: false })
        {
            ChangePhase(Phase.PlanFloor);
            return;
        }
        SetLuckRings(farmer, config);
        if (!Stairs.TryPlace(mine, farmer, target))
        {
            testedPlacements.Add(target);
            if (single)
                PlanSinglePlacement(mine, farmer);
            else
                ReplanFloor();
            return;
        }
        monitor.Log($"Placed a staircase at {target.X},{target.Y} on mine level {MineExpedition.Level(mine)}. Tick {Game1.ticks}, skipped centering {inReach}.",
            LogLevel.Trace);
        stand = farmer.TilePoint;
        targetExit = new MineExit(target, IsShaft: false);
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
        SetLuckRings(farmer, config);
        if (CanClearInfested(mine))
        {
            ChangePhase(Phase.ClearInfested);
            return;
        }
        if (searches >= config.FindExitAttempts)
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

        blast = CanPlanFloorBlasts
            ? Mining.Plan(mine, farmer, map, config, config.BombsPerFloor - bombsUsed,
                survival.HealthAfterAvailableRiskHealing(farmer, config), findExit: true,
                isRejectedStand: tile => DescentWalkFailed(map, tile)).Actions.FirstOrDefault()
            : null;
        if (blast is not null)
        {
            findingExitWithBlast = true;
            updatesUntilCombatExitScan = 0;
            stand = blast.Stand;
            ChangePhase(Phase.WalkToBlast);
            return;
        }

        if (preferExitMonster && PlanFloorFight(mine, farmer, config, infested: false))
            return;

        if (canPickaxe && PlanNearbyStone(mine, map, StonePurpose.Exit))
        {
            preferExitMonster = true;
            return;
        }

        if (preferExitMonster || !PlanFloorFight(mine, farmer, config, infested: false))
            Handoff(farmer, helper.Translation.Get("status.exit-no-targets"));
    }

    private void RecordFailedWalk(GameLocation mine, Farmer farmer, Point failedStand, Point? failedWaypoint = null)
    {
        RouteMap previous = SafeRoutes(mine, farmer);
        var failedWalk = (previous.Origin, failedStand);
        if (!failedDescentWalks.TryGetValue(failedWalk, out HashSet<Point?>? firstSteps))
            failedDescentWalks.Add(failedWalk, firstSteps = []);
        if (firstSteps.Add(failedWaypoint ?? previous.NextStep(failedStand)))
            monitor.Log($"Could not walk from {previous.Origin} to descent stand {failedStand} on mine level {MineExpedition.Level(mine)}. Replanning.",
                LogLevel.Trace);
    }

    private void ReplanFloor()
    {
        routes = exitRoutes = null;
        ChangePhase(single && floor is VolcanoDungeon ? Phase.Inspect : Phase.PlanFloor);
    }

    private bool DescentWalkFailed(RouteMap map, Point stand) =>
        failedDescentWalks.TryGetValue((map.Origin, stand), out HashSet<Point?>? firstSteps)
        && (firstSteps.Contains(map.Origin) || firstSteps.Contains(map.NextStep(stand)));

    private bool TryOpenDescentRoute(MineShaft mine, Farmer farmer, ModConfig config, RouteMap map, bool canPlace)
    {
        if (searches >= config.FindExitAttempts || explosions.Count > 0)
            return false;

        int remaining = config.BombsPerFloor - bombsUsed;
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
        bool RejectedUse(MineObstacle.Approach path) => failedMineObstacleHits.Contains((path.Tile, path.Stand));
        var blocked = approaches.Count == 0 ? null
            : navigation.FindBlockingObstacle(mine, farmer, map, obstacles, approaches.Contains, RejectedStand, RejectedUse, crossing);
        if (blocked is null && canPlace)
            blocked = navigation.FindBlockingObstacle(mine, farmer, map, obstacles,
                tile => !RejectedStand(tile)
                    && DescentPlanner.FindPlacementBeside(mine, farmer, tile, testedPlacements.Contains).HasValue,
                RejectedStand, RejectedUse, crossing);
        if (blocked is null && approaches.Count == 0 && !mine.ladderHasSpawned && MineExpedition.IsOrdinaryMine(mine)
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
                blocked = navigation.FindBlockingObstacle(mine, farmer, map, obstacles, stoneStands.Contains,
                    RejectedStand, RejectedUse, crossing);
        }
        if (blocked is not { } route)
            return false;

        if (route.Obstacle.Tool is { } tool)
        {
            monitor.Log($"Clearing the route on mine level {mine.mineLevel} with {tool.QualifiedItemId} at {route.Tile}.", LogLevel.Trace);
            StartAction(new MineObstacleAction(route, tool));
            return true;
        }

        blast = Mining.Plan(mine, farmer, map, config, remaining,
            survival.HealthAfterAvailableRiskHealing(farmer, config), findExit: true, routeRock: route.Tile,
            isRejectedStand: tile => DescentWalkFailed(map, tile)).Actions.FirstOrDefault();
        if (blast is null)
            return false;

        findingExitWithBlast = true;
        updatesUntilCombatExitScan = 0;
        stand = blast.Stand;
        ChangePhase(Phase.WalkToBlast);
        return true;
    }

    private void ClearInfested(MineShaft mine, Farmer farmer, ModConfig config)
    {
        if (ticksInPhase > 1 && ticksInPhase % CombatExitScanInterval != 0 && ticksInPhase < MapChangeTimeout)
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
        if (ticksInPhase >= MapChangeTimeout || (remaining > 0
            && !mine.characters.OfType<Monster>().Any(monster => monster.IsInvisible || monster.Health <= 0)))
        {
            infestedClearFinished = true;
            ChangePhase(Phase.PlanFloor);
        }
    }

    private bool TryPursuePriorityMonster(GameLocation mine, Farmer farmer, ModConfig config, bool dragonToothOnly = false)
    {
        if (single || explosions.Count != 0 || (dragonToothOnly ? !ItemPolicy(config).IsHarvestTarget(DragonToothId)
            : !config.PrioritizeSpecialSlimes && config.PriorityMonsterNames.Length == 0))
            return false;

        RouteMap? routes = null;
        if (FloorCombat.FindPursuit(mine, farmer, () => routes ??= SafeRoutes(mine, farmer), config, attemptedFloorMonsters,
            () => CanBombMummy(mine, farmer, config, survival.HealthAfterAvailableRiskHealing(farmer, config)),
            dragonToothOnly) is not { } target)
            return false;

        BeginFloorFight(target.Monster, usesExitAttempt: false, farmer.StandingPixel, priorityPursuit: true);
        stand = target.Stand;
        ChangePhase(Phase.FightFloorMonster);
        if (mine is VolcanoDungeon volcano && target.LurkApproach is { } approach)
            ApproachLavaLurk(volcano, farmer, floorCombat!, routes!, approach);
        return true;
    }

    private bool CanPursue(GameLocation mine, Monster monster, ModConfig config) => FloorCombat.Priority(monster, config) > 0
        || mine is VolcanoDungeon && monster is LavaLurk && ItemPolicy(config).IsHarvestTarget(DragonToothId);

    private bool CanBombMummy(GameLocation mine, Farmer farmer, ModConfig config, int planningHealth) => CanPlanFloorBlasts
        && Mining.HasUsableExplosive(mine, farmer, config, config.BombsPerFloor - bombsUsed, planningHealth);

    private bool PlanFloorFight(GameLocation mine, Farmer farmer, ModConfig config, bool infested)
    {
        int planningHealth = survival.HealthAfterAvailableRiskHealing(farmer, config);
        bool canBombMummy = CanBombMummy(mine, farmer, config, planningHealth);
        RouteMap map = SafeRoutes(mine, farmer);
        if (canBombMummy)
        {
            foreach (Mummy mummy in mine.characters.OfType<Mummy>())
            {
                if (mummy.reviveTimer.Value <= 0 || attemptedFloorMonsters.Contains(mummy)
                    || Mining.PlanMummyBlast(mine, farmer, map, config, mummy, planningHealth) is not { } finish)
                    continue;

                BeginFloorFight(mummy, usesExitAttempt: !infested, farmer.StandingPixel);
                HeadToMummyBlast(finish);
                return true;
            }
        }

        if (FloorCombat.FindTarget(mine, farmer, map, config, attemptedFloorMonsters, infested, canBombMummy) is not { } target)
            return false;

        BeginFloorFight(target.Monster, usesExitAttempt: !infested, farmer.StandingPixel);
        stand = target.Stand;
        ChangePhase(Phase.FightFloorMonster);
        return true;
    }

    private void BeginFloorFight(Monster monster, bool usesExitAttempt, Point standingPixel, bool priorityPursuit = false)
    {
        attemptedFloorMonsters.Add(monster);
        floorCombat = new FloorCombat(monster, standingPixel, priorityPursuit);
        replannedMummyBlast = false;
        updatesUntilCombatExitScan = 0;
        if (usesExitAttempt)
        {
            searches++;
            preferExitMonster = false;
        }
    }

    private bool ContinueFloorFight(GameLocation mine, Farmer farmer, ModConfig config)
    {
        FloorCombat fight = floorCombat!;
        Monster monster = fight.Target;
        bool defeated = monster.Health <= 0 || !mine.characters.Contains(monster);
        bool rescan = --updatesUntilCombatExitScan <= 0;
        if (rescan)
            updatesUntilCombatExitScan = CombatExitScanInterval;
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
            if (CanPlanFloorBlasts && bombsUsed < config.BombsPerFloor
                && Mining.PlanMummyBlast(mine, farmer, Routes(mine, farmer), config, mummy,
                    survival.HealthAfterAvailableRiskHealing(farmer, config)) is { } finish)
                HeadToMummyBlast(finish);
            else
                FinishFloorFight();
            return false;
        }

        if (mine is VolcanoDungeon volcano && monster is LavaLurk lurk)
        {
            if (rescan || fight.HasApproach && !FloorCombat.CanStandClear(farmer, stand, lurk))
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
                stand = tile;
            else
                navigation.Stop();
        }

        return true;
    }

    private bool TryLeaveDuringFloorFight(GameLocation mine, Farmer farmer, ModConfig config, bool nearbyOnly = false)
    {
        if (floorCombat is { PriorityPursuit: true } pursuit && CanPursue(mine, pursuit.Target, config))
            return false;

        var exit = nearbyOnly
            ? mine is MineShaft shaft ? PlanMineDescent(shaft, farmer, config, allowPlacement: false,
                knownExits: Stairs.GetExits(shaft, farmer.TilePoint)) : null
            : GetDescentPlan(mine, farmer, config);
        if (exit is null)
            return false;

        floorCombat = null;
        ReplanFloor();
        return true;
    }

    private void HeadToMummyBlast(Mining.Candidate finish)
    {
        blast = finish;
        stand = finish.Stand;
        findingExitWithBlast = false;
        updatesUntilCombatExitScan = 0;
        ChangePhase(Phase.WalkToBlast);
    }

    private void FinishFloorFight()
    {
        floorCombat = null;
        ReplanFloor();
    }

    private bool CanContinueTreasureShaftSearch(GameLocation mine, Farmer farmer, ModConfig config) =>
        mine is MineShaft shaft && config.SearchTreasureShafts && treasureSearches < config.TreasureShaftAttempts && farmer.Stamina > 2
        && !shaft.ladderHasSpawned && !MustClearMonsters(shaft) && shaft.shouldCreateLadderOnThisLevel()
        && PlanShaft(shaft, farmer, config).Levels > 0;

    private bool PlanNearbyStone(GameLocation mine, RouteMap map, StonePurpose purpose, int distanceLimit = int.MaxValue,
        Func<Point, bool>? filter = null)
    {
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
                stand = approach;
                target = rock;
            }
        }
        if (best == int.MaxValue)
            return false;
        HeadToStone(target, stand, purpose);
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
            if (MovementPending(evasion) && ticksInPhase > 0)
                ticksInPhase--;
            move = evasion;
        }
        else
            move = SubmitMovement(mine, farmer, route, destination);

        if (move == MoveStatus.Blocked && !single && survival.IsHandlingObstruction)
        {
            // Give combat its full retry window before declaring a route blocked.
            routes = null;
            return MoveStatus.Waiting;
        }

        return move;
    }

    private bool DescentWalkPending(GameLocation mine, Farmer farmer, ModConfig config, MoveStatus move)
    {
        if (move == MoveStatus.TimedOut)
        {
            RecordFailedWalk(mine, farmer, stand);
            ReplanFloor();
            return true;
        }

        if (move == MoveStatus.WaitingForBug && lastBugReplanOrigin != farmer.TilePoint)
        {
            if (GetDescentPlan(mine, farmer, config, allowPlacement: false, avoidStanding: stand) is { } alternate)
                StartDescent(alternate);
            lastBugReplanOrigin = farmer.TilePoint;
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
            if (survival.HasProjectileSidestep || mine.projectiles.Count > 0 || mine.characters.Any(npc => npc is DinoMonster))
                projectileDefense = new ProjectileDefense(mine, farmer);
        }

        return projectileDefense;
    }

    private static bool MovementPending(MoveStatus move) =>
        move is MoveStatus.Moving or MoveStatus.Waiting or MoveStatus.WaitingForBug;

    private RouteMap SafeRoutes(GameLocation mine, Farmer farmer)
    {
        RouteMap map = Routes(mine, farmer);
        return !single && armoredBugEvasion.HasThreats ? armoredBugEvasion.SafeRoutes(map, farmer) : map;
    }

    private RouteMap Routes(GameLocation mine, Farmer farmer)
    {
        if (mine is MineShaft && routes is { } previous && !previous.MatchesCharacterObstacles(mine, farmer))
        {
            navigation.Stop();
            routes = exitRoutes = null;
            pickupExitScanned = false;
        }
        if (mine is VolcanoDungeon && Game1.ticks % CombatExitScanInterval == 0
            && routes is { } volcanoRoutes && !volcanoRoutes.MatchesCharacterObstacles(mine, farmer))
        {
            routes = exitRoutes = null;
            pickupExitScanned = false;
        }

        if (routes is null || routes.Origin != farmer.TilePoint)
            routes = navigation.Scan(mine, farmer);
        return routes;
    }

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
        lastBugReplanOrigin = null;
    }

    private void ChangePhase(Phase next)
    {
        ReleaseAction();
        ResetMovement();
        if (phase == Phase.Collect || (phase == Phase.PlanFloor && next != Phase.Collect))
            CancelPickupPlanning();
        ticksInPhase = 0;
        pickupDestination = null;
        phase = next;
    }

    private void Notify(string message)
    {
        Game1.chatBox.addInfoMessage(message);
        monitor.Log(message, LogLevel.Trace);
    }
}
