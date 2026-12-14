using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using Stopwatch = System.Diagnostics.Stopwatch;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Input;
using StardewModdingAPI;
using StardewValley;
using StardewValley.Enchantments;
using StardewValley.Locations;
using StardewValley.Menus;
using StardewValley.Monsters;
using StardewValley.Objects;
using StardewValley.Tools;

namespace AutoStaircase;

internal enum IntentStatus
{
    Running,
    Succeeded,
    Failed,
    Handoff
}

internal readonly record struct AtomicActionResult(
    IntentStatus Status,
    string? ReasonKey = null,
    object? ReasonTokens = null,
    Point? FailedTile = null,
    Point? FailedPlacement = null,
    (Point Rock, Point Stand)? FailedPickaxe = null,
    (VolcanoTraversal.ActionKind Kind, Point Stand, Point Tile)? FailedVolcanoAction = null,
    Point? SkippedForage = null,
    Monster? FailedMonster = null)
{
    internal static readonly AtomicActionResult RunningResult = new(IntentStatus.Running);
    internal static readonly AtomicActionResult SucceededResult = new(IntentStatus.Succeeded);

    internal static AtomicActionResult Failed(
        Point? failedTile = null,
        Point? failedPlacement = null,
        (Point Rock, Point Stand)? failedPickaxe = null,
        (VolcanoTraversal.ActionKind Kind, Point Stand, Point Tile)? failedVolcanoAction = null,
        Point? skippedForage = null,
        Monster? failedMonster = null) =>
        new(IntentStatus.Failed, null, null, failedTile, failedPlacement, failedPickaxe, failedVolcanoAction, skippedForage, failedMonster);

    internal static AtomicActionResult Handoff(string reasonKey, object? tokens = null) =>
        new(IntentStatus.Handoff, reasonKey, tokens);
}

internal abstract class FloorTransition
{
    private const int WarpTimeout = 420;
    private int updates;

    protected FloorTransition(string timeoutStatus) => TimeoutStatus = timeoutStatus;

    internal string TimeoutStatus { get; }
    internal abstract bool Matches(GameLocation origin, GameLocation destination);

    internal virtual bool Advance(GameLocation mine, out string? timeoutReason)
    {
        if (++updates >= WarpTimeout)
        {
            timeoutReason = TimeoutStatus;
            return false;
        }
        timeoutReason = null;
        return true;
    }

    internal sealed class Mine(bool isShaft, int? level) :
        FloorTransition(isShaft ? "status.shaft-timeout" : "status.descent-timeout")
    {
        private readonly long started = Stopwatch.GetTimestamp();
        private double gameSeconds;

        internal void ObserveClock()
        {
            if (Game1.shouldTimePass())
                gameSeconds += Game1.currentGameTime.ElapsedGameTime.TotalSeconds;
        }

        internal MenuTiming Elapsed => new(gameSeconds,
            (Stopwatch.GetTimestamp() - started) / (double)Stopwatch.Frequency);

        private DialogueBox? question = isShaft ? Game1.activeClickableMenu as DialogueBox : null;
        internal bool OwnsQuestion => question is not null && question == Game1.activeClickableMenu;
        internal bool IsShaft { get; } = isShaft;
        internal int? Level { get; private set; } = level;

        internal void ObserveRequest(GameLocation origin)
        {
            if (IsShaft && Level is null && Game1.locationRequest is { } request
                && MineShaft.IsGeneratedLevel(request.Name, out int requestedFloor)
                && requestedFloor > MineExpedition.Level(origin))
                Level = requestedFloor;
        }

        internal override bool Matches(GameLocation origin, GameLocation destination)
        {
            if (destination is not MineShaft mine || origin is not MineShaft source
                || MineExpedition.IsSkullCavern(mine) != MineExpedition.IsSkullCavern(source))
                return false;

            if (Level is int expected)
                return mine.mineLevel == expected;

            if (!IsShaft)
                return false;

            int delta = mine.mineLevel - source.mineLevel;
            return delta is >= 1 and <= 15;
        }

        internal override bool Advance(GameLocation mine, out string? timeoutReason)
        {
            if (question is { } menu)
            {
                if (Game1.activeClickableMenu == menu && mine.lastQuestionKey == "Shaft"
                    && !Game1.eventUp && Game1.player.health > 0)
                    menu.receiveKeyPress(Keys.Y);
                if (Game1.activeClickableMenu != menu || mine.lastQuestionKey != "Shaft")
                    question = null;
            }
            if (IsShaft && Level is int level)
                Stairs.TryDismissShaftLanding(level - MineExpedition.Level(mine));
            return base.Advance(mine, out timeoutReason);
        }

        public override string ToString() => Level?.ToString() ?? "shaft destination pending";
    }

    internal sealed class Volcano(string destination) : FloorTransition("status.volcano-route-blocked")
    {
        internal override bool Matches(GameLocation origin, GameLocation location) =>
            location.NameOrUniqueName == destination;

        public override string ToString() => destination;
    }
}

internal readonly record struct BlastThreatSummary(
    bool HasActiveUndetonated,
    bool CanTankAllActive,
    bool FarmerInUntankableBlast)
{
    internal static readonly BlastThreatSummary None = default;

    internal static BlastThreatSummary Compute(IReadOnlyList<Mining.Pending> activeBlasts, Farmer farmer, ModConfig config)
    {
        if (activeBlasts.Count == 0)
            return None;

        int totalPendingDamage = 0;
        bool hasUndetonated = false;
        for (int i = 0; i < activeBlasts.Count; i++)
        {
            Mining.Pending blast = activeBlasts[i];
            if (blast.HasDetonated)
                continue;
            hasUndetonated = true;
            totalPendingDamage += blast.PotentialDamage(farmer);
        }

        if (!hasUndetonated)
            return None;

        bool canTankAll = config.AllowTankBombs
            && DecisionRules.CanAcceptDamage(farmer.health, totalPendingDamage, config.MinimumBombHealth);

        bool farmerInUntankable = false;
        Rectangle playerBox = farmer.GetBoundingBox();
        for (int i = 0; i < activeBlasts.Count; i++)
        {
            Mining.Pending blast = activeBlasts[i];
            if (blast.HasDetonated)
                continue;

            int dmg = blast.PotentialDamage(farmer);
            bool canTank = !blast.RequiresRetreat && (dmg == 0 || canTankAll);
            if (!canTank && blast.IntersectsDamage(playerBox))
            {
                farmerInUntankable = true;
                break;
            }
        }

        return new BlastThreatSummary(hasUndetonated, canTankAll, farmerInUntankable);
    }

    internal bool CanTank(Mining.Pending blast, int potentialDamage) =>
        !blast.RequiresRetreat && (potentialDamage == 0 || CanTankAllActive);
}

internal sealed class AtomicExecutionContext
{
    internal double ValuePerSecond { get; set; }
    public GameLocation Mine { get; set; } = null!;
    public Farmer Farmer { get; set; } = null!;
    public ModConfig Config { get; set; } = null!;
    public MotionController Motion { get; init; } = null!;
    public ReflexGate Reflex { get; init; } = null!;
    public ToolControls Tools { get; init; } = null!;
    public Loot Loot { get; init; } = null!;
    public AutomaticInventory AutomaticInventory { get; init; } = null!;
    public MiningValue Valuation { get; set; } = null!;
    public MiningItemPolicy Policy { get; set; } = null!;
    public List<Mining.Pending> ActiveBlasts { get; init; } = null!;
    public BlastThreatSummary BlastThreat { get; set; }
    public HashSet<Debris> ChestRewards { get; init; } = null!;
    public Func<bool> IsPickupSafe { get; init; } = null!;
    public Action<Mining.Pending, BlastBinding> OnBlastStarted { get; init; } = null!;
    public Action<FloorTransition> OnTransitionStarted { get; init; } = null!;
    public Action<PickaxePurpose> OnPickaxeHit { get; init; } = null!;
    public Action OnVolcanoRockBroken { get; init; } = null!;
    public Func<int> GetBombsUsed { get; init; } = null!;
    public Func<Point, bool> IsRejectedStand { get; init; } = static _ => false;
    public Func<(VolcanoTraversal.ActionKind, Point, Point), bool> IsRejectedVolcanoAction { get; init; } = static _ => false;
    public bool SingleDescent { get; set; }
    public bool HasBugKiller { get; set; }
}

internal sealed class AtomicActionRunner
{
    private const int MapChangeTimeout = 180;
    private const int ClearMonsterIdleLimit = 24;
    private const int TreasureTimeout = 480;
    private const int StardropTreasureTimeout = 1020;
    private const int MaxSwingsPerPickaxeIntent = 12;

    private struct PickaxeState
    {
        public float ObstacleBeforeHit;
        public int ObstacleFallUpdates;
        public int SwingsInIntent;
    }

    // At most one interaction owns input across updates. Capture its original
    // binding here, so a planner snapshot can't redirect an in-progress action.
    private abstract record LockedAction;
    private sealed record Swing(ToolSwing Tool) : LockedAction;
    private sealed record Drawing(SlingshotFire Draw, BlastBinding Binding) : LockedAction;
    private sealed record Receiving(TreasureReceipt Receipt, TreasureChest Reward, MenuTiming Predicted) : LockedAction
    {
        public readonly long Started = Stopwatch.GetTimestamp();
        public int WaitUpdates;
        public double GameSeconds;
    }

    private sealed record MapChange(VolcanoTraversal.Action Action) : LockedAction
    {
        public VolcanoTraversal.WateringCharge? Charge;
        public int WaitUpdates;
    }

    private struct VolcanoState
    {
        public int WaitUpdates;
        public FloorTransition.Volcano? ArmedWarp;
    }

    private struct PlacedLadderState
    {
        public bool Awaiting;
        public MineExit Exit;
        public int WaitTicks;
    }

    private struct CombatState
    {
        public FloorCombat? Tracker;
        public Point Approach;
        public int RescanTicks;
        public Point? BlockedStand;
        public int RetryStandAt;
    }

    private readonly IMonitor monitor;

    private FloorIntent? activeIntent;
    private SnapshotBindings? bindings;

    // Intent-scoped sub-states for multi-tick atomic interactions
    private ToolSwing? settlingSwing;
    private PickaxeState pickaxeState;
    private LockedAction? locked;
    private VolcanoState volcanoState;
    private PlacedLadderState placedLadderState;
    private CombatState combatState;
    private bool settlingLoot;

    // Reusable zero-allocation buffers for DWA context construction and loot sweeping
    private readonly List<ActiveBlastHazard> blastHazardBuf = new(8);
    private readonly List<MonsterHazard> monsterHazardBuf = new(24);
    private readonly List<Rectangle> projectileDangerBuf = new(32);
    private readonly List<LootPullHint> lootHintBuf = new(16);
    private readonly List<LootDrop> sweepDropBuf = new(16);
    private readonly HashSet<string> sweepProtectedIdsBuf = new(StringComparer.Ordinal);
    private readonly HashSet<Debris> activeDebrisSetBuf = new(ReferenceEqualityComparer.Instance);

    internal AtomicActionRunner(IMonitor monitor)
    {
        this.monitor = monitor;
    }

    internal FloorIntent? CurrentIntent => activeIntent;
    internal MenuTiming ChestReceiptTime => measuredReceipt ?? VanillaActionTiming.InitialChestReceipt(Context.IsMultiplayer);
    private MenuTiming? measuredReceipt;
    internal bool HasSettlingSwing => settlingSwing is not null;
    internal bool IsTransitionLocked => placedLadderState.Awaiting || volcanoState.ArmedWarp is not null;
    internal bool WaitingForLurkApproach => combatState.Tracker?.LurkWait?.Waiting == true;
    internal Monster? FocusMonster
    {
        get
        {
            if (activeIntent is not FightTargetIntent fightIntent)
                return null;
            if (combatState.Tracker is not null)
                return combatState.Tracker.Target is { Health: > 0 } tracked ? tracked : null;
            if (bindings is not null
                && bindings.CombatTargets.TryGetValue(fightIntent.Target.Id, out CombatBinding? cb)
                && cb.Monster is { Health: > 0 } bound)
                return bound;
            return null;
        }
    }
    internal FloorTransition.Volcano? ArmedVolcanoWarp => volcanoState.ArmedWarp;

    internal Point? CurrentInteractionTargetTile(Farmer farmer)
    {
        if (activeIntent is VolcanoActionIntent volcanoIntent
            && bindings is not null
            && bindings.VolcanoActions.TryGetValue(volcanoIntent.Action.Id, out VolcanoBinding? vb)
            && vb.TraversalAction is { Kind: VolcanoTraversal.ActionKind.ClearMonster } action
            && farmer.TilePoint == action.Stand)
        {
            return action.Tile;
        }

        if (activeIntent is FightTargetIntent && FocusMonster is { Health: > 0 } monster)
            return monster.TilePoint;

        return null;
    }

    internal void SetIntent(FloorIntent intent, SnapshotBindings currentBindings)
    {
        bindings = currentBindings;
        if (IsSameOngoingIntent(activeIntent, intent))
        {
            // Keep existing multi-tick substate (swing, receipt, combat tracker, watering charge, ladder wait).
            activeIntent = intent;
            return;
        }

        ReleaseActiveSubstates();
        activeIntent = intent;
    }

    internal void ReleaseAll()
    {
        ReleaseActiveSubstates();
        activeIntent = null;
        bindings = null;
    }

    internal void ResetHard()
    {
        measuredReceipt = null;
        ReleaseAll();
        settlingSwing?.Reset();
        settlingSwing = null;
    }

    internal void ReleaseSettlingSwing()
    {
        if (settlingSwing is { } swing && swing.ReleaseIfComplete())
            settlingSwing = null;
    }

    internal void PrepareForNight()
    {
        if (locked is Receiving receiving)
            Treasure.TryDismissReceipt(receiving.Receipt);
        else if (locked is MapChange or Drawing)
            ReleaseLocked();
    }

    internal bool TickLockedSubstate(AtomicExecutionContext ctx, out AtomicActionResult result)
    {
        result = AtomicActionResult.RunningResult;
        switch (locked)
        {
            case null:
                return false;
            case Swing swing:
                if (ctx.Config.CancelPickaxeRecovery)
                    swing.Tool.TryCancelRecovery(ctx.Tools);
                if (!swing.Tool.ReleaseIfComplete())
                    return true;
                locked = null;
                result = OnSwingCompleted(ctx, swing.Tool);
                break;
            case Receiving chest:
                result = AdvanceTreasureReceipt(ctx, chest);
                break;
            case MapChange change:
                result = ctx.Mine is VolcanoDungeon volcano
                    ? AdvanceVolcanoLocked(ctx, volcano, change) : AtomicActionResult.Failed();
                break;
            case Drawing shot:
                result = AdvanceDraw(ctx, shot);
                break;
        }
        if (result.Status != IntentStatus.Running)
            ReleaseLocked();
        return true;
    }

    internal AtomicActionResult Tick(AtomicExecutionContext ctx)
    {
        if (activeIntent is null || bindings is null)
            return AtomicActionResult.SucceededResult;

        if (ctx.Tools.ChangedSelectionThisTick)
            return AtomicActionResult.RunningResult;

        AtomicActionResult result = activeIntent switch
        {
            PlaceBombIntent place => ExecuteBlast(ctx, place.Blast),
            ShootExplosiveIntent shoot => ExecuteBlast(ctx, shoot.Shot),
            PrepositionForBlastIntent prep => ExecutePreposition(ctx, prep),
            WaitForActiveBlastsIntent => ExecuteWaitBlasts(ctx),
            SweepLootIntent sweep => ExecuteSweepLoot(ctx, sweep),
            SwingPickaxeIntent pick => ExecutePickaxe(ctx, pick),
            OpenChestIntent chest => ExecuteOpenChest(ctx, chest),
            VolcanoActionIntent volcano => ExecuteVolcanoAction(ctx, volcano),
            TakeExitIntent exit => ExecuteTakeExit(ctx, exit),
            PlaceStaircaseIntent stair => ExecutePlaceStaircase(ctx, stair),
            FightTargetIntent fight => ExecuteFightTarget(ctx, fight),
            HandoffIntent handoff => AtomicActionResult.Handoff(handoff.ReasonKey),
            _ => AtomicActionResult.SucceededResult
        };
        if (!ctx.Tools.ChangedSelectionThisTick)
            return result;
        ctx.Motion.Stop();
        return AtomicActionResult.RunningResult;
    }

    internal DwaContext BuildDwaContext(
        AtomicExecutionContext ctx,
        Point? permittedVolcanoWarp = null,
        bool includeLootHints = true)
    {
        GameLocation mine = ctx.Mine;
        Farmer farmer = ctx.Farmer;
        ModConfig config = ctx.Config;

        // 1. Active blast hazards (reuses per-frame unified BlastThreatSummary)
        blastHazardBuf.Clear();
        if (ctx.BlastThreat.HasActiveUndetonated)
        {
            var active = ctx.ActiveBlasts;
            for (int i = 0; i < active.Count; i++)
            {
                Mining.Pending pending = active[i];
                if (pending.HasDetonated)
                    continue;

                int dmg = pending.PotentialDamage(farmer);
                bool canTank = ctx.BlastThreat.CanTank(pending, dmg);
                float remSec = (float)Math.Max(0.05, (pending.EvasionRemainingMilliseconds ?? 1500.0) / 1000.0);
                blastHazardBuf.Add(ActiveBlastHazard.FromTile(pending.Center, pending.Radius, remSec, dmg, canTank));
                if (pending.SecondaryCenter is Point altCenter)
                    blastHazardBuf.Add(ActiveBlastHazard.FromTile(altCenter, pending.Radius, remSec, dmg, canTank));
            }
        }

        // 2. Dynamic monster hazards (exclude active melee target / volcano ClearMonster blocker)
        Monster? meleeTarget = FocusMonster;
        if (meleeTarget is not null && FloorCombat.NeedsSeparation(farmer, meleeTarget))
            meleeTarget = null;

        Point? volcanoClearTile = null;
        Rectangle? volcanoClearZone = null;
        if (activeIntent is VolcanoActionIntent clearVolcanoIntent
            && bindings is not null
            && bindings.VolcanoActions.TryGetValue(clearVolcanoIntent.Action.Id, out VolcanoBinding? clearVb)
            && clearVb.TraversalAction is { Kind: VolcanoTraversal.ActionKind.ClearMonster } clearAction)
        {
            volcanoClearTile = clearAction.Tile;
            Rectangle destination = farmer.GetBoundingBox();
            destination.Offset(Navigation.TileCenter(clearAction.Tile) - farmer.StandingPixel);
            Rectangle midpoint = destination;
            midpoint.Offset((clearAction.Stand - clearAction.Tile) * new Point(Game1.tileSize / 2));
            volcanoClearZone = Rectangle.Union(midpoint, destination);
        }

        monsterHazardBuf.Clear();
        var characters = mine.characters;
        for (int i = 0; i < characters.Count; i++)
        {
            if (characters[i] is Monster { Health: > 0, IsInvisible: false } monster)
            {
                if (monster is Mummy { reviveTimer.Value: > 0 })
                    continue;
                if (ReferenceEquals(monster, meleeTarget))
                    continue;
                if (volcanoClearZone is Rectangle clearZone
                    && FloorCombat.CanDamageNow(monster)
                    && (monster.TilePoint == volcanoClearTile || monster.GetBoundingBox().Intersects(clearZone)))
                    continue;
                monsterHazardBuf.Add(MonsterHazard.FromMonster(monster));
            }
        }

        // 3. Projectile danger boxes
        projectileDangerBuf.Clear();
        ProjectileDefense? projectiles = ctx.Reflex.ActiveProjectiles;
        projectiles?.CopyUpcomingDangerBoxes(projectileDangerBuf, maxTick: 22);

        // 4. Opportunistic magnetic loot pull hints
        lootHintBuf.Clear();
        if (includeLootHints && mine.debris.Count > 0 && blastHazardBuf.Count == 0)
        {
            int radius = ctx.Reflex.PickupRadius(farmer, config);
            Point standing = farmer.StandingPixel;
            float broadSq = (radius + 256f) * (radius + 256f);
            foreach (Debris debris in mine.debris)
            {
                if (debris.Chunks.Count == 0 || ctx.Loot.IsSkipped(debris) || PullTracker.IsPulledByOtherPlayer(farmer, debris))
                    continue;
                if (!ctx.Loot.TryGetDropInfo(debris, out DropItemInfo info))
                    continue;
                if (ctx.Policy.HandlingFor(info.QualifiedItemId) == ItemHandling.Discard)
                    continue;

                Vector2 center = PullTracker.GetGeometry(debris).Center;
                if (Vector2.DistanceSquared(center, standing.ToVector2()) > broadSq)
                    continue;

                double val = ctx.Policy.HasTargets
                    ? Math.Max(ctx.Valuation.HarvestScore(info.QualifiedItemId), ctx.Valuation.Get(info.QualifiedItemId, info.Quality, info.PhysicalItem))
                    : ctx.Valuation.Get(info.QualifiedItemId, info.Quality, info.PhysicalItem);
                if (val <= 0)
                    continue;

                int qty = debris.item?.Stack ?? debris.Chunks.Count;
                lootHintBuf.Add(new LootPullHint(
                    center,
                    (float)(val * qty),
                    radius,
                    PullTracker.HasNativePull(farmer, debris)));
                if (lootHintBuf.Count >= 16)
                    break;
            }
        }

        return new DwaContext
        {
            Location = mine,
            Farmer = farmer,
            AllowDiagonal = config.DiagonalMovement,
            ActiveBlasts = CollectionsMarshal.AsSpan(blastHazardBuf),
            Monsters = CollectionsMarshal.AsSpan(monsterHazardBuf),
            Projectiles = projectiles,
            ProjectileDangerBoxes = CollectionsMarshal.AsSpan(projectileDangerBuf),
            LootHints = CollectionsMarshal.AsSpan(lootHintBuf),
            PermittedVolcanoWarp = permittedVolcanoWarp,
            HasBugKiller = ctx.HasBugKiller,
            Grid = ctx.Motion.Pathfinder.HasGrid ? ctx.Motion.Pathfinder.Grid : null
        };
    }

    private static bool WaitingForLuckRings(AtomicExecutionContext ctx)
    {
        ctx.Reflex.UpdateRings(ctx.Farmer, ctx.Config, RingMode.Luck);
        if (!ctx.AutomaticInventory.HasWork)
            return false;
        ctx.Motion.Stop();
        return true;
    }

    private AtomicActionResult ExecuteBlast(AtomicExecutionContext ctx, BlastActionNode node)
    {
        if (!bindings!.Blasts.TryGetValue(node.Id, out BlastBinding? binding))
            return AtomicActionResult.Failed();

        Mining.Candidate? refreshed = Mining.RefreshShotTool(ctx.Farmer, binding.Candidate);
        if (refreshed is null)
            return AtomicActionResult.Failed(failedTile: binding.Candidate.Stand);

        Mining.Candidate cand = refreshed;
        if (WaitingForLuckRings(ctx))
            return AtomicActionResult.RunningResult;

        // Move to standing tile (exact center for reliable aim/placement).
        if (ctx.Farmer.TilePoint != cand.Stand || !Navigation.IsCentered(ctx.Farmer.StandingPixel, cand.Stand))
        {
            DwaContext dwa = BuildDwaContext(ctx, includeLootHints: false);
            MotionStatus move = ctx.Motion.MoveTowards(ctx.Mine, ctx.Farmer, cand.Stand, in dwa,
                ctx.Config.DiagonalMovement, exactCenter: true);
            if (move is MotionStatus.Moving or MotionStatus.Evading)
                return AtomicActionResult.RunningResult;
            if (move is MotionStatus.Blocked or MotionStatus.TimedOut)
                return AtomicActionResult.Failed(failedTile: cand.Stand);
        }

        if (cand.DownedMummy is not null && Mining.WaitForMummyShot(cand))
        {
            if (TryEvadeImminentHazard(ctx))
                return AtomicActionResult.RunningResult;
            ctx.Motion.Stop();
            return AtomicActionResult.RunningResult;
        }

        if (TryEvadeImminentHazard(ctx, evadeBlasts: false))
            return AtomicActionResult.RunningResult;

        return StartBlast(ctx, ReferenceEquals(cand, binding.Candidate) ? binding : binding with { Candidate = cand });
    }

    private AtomicActionResult AdvanceDraw(AtomicExecutionContext ctx, Drawing shot)
    {
        ctx.Motion.Stop();
        if (!shot.Draw.AmmoUnchanged)
            return AtomicActionResult.Handoff("status.blast-unconfirmed");
        if (shot.Draw.TimedOut)
            return AtomicActionResult.Failed();
        if (!shot.Draw.CanContinue || ctx.BlastThreat.FarmerInUntankableBlast
            || ctx.Farmer.TilePoint != shot.Binding.Candidate.Stand)
            return AtomicActionResult.SucceededResult;
        if (!shot.Draw.Ready)
            return AtomicActionResult.RunningResult;

        // Revalidate from the current position, including changes made by other
        // players during the draw. The same checks apply to begin and release.
        return StartBlast(ctx, shot.Binding, shot.Draw);
    }

    private AtomicActionResult StartBlast(AtomicExecutionContext ctx, BlastBinding binding, SlingshotFire? draw = null)
    {
        if (ctx.GetBombsUsed() >= ctx.Config.BombsPerFloor)
            return AtomicActionResult.Failed();

        Mining.Candidate cand = binding.Candidate;
        RouteMap routes = ctx.Motion.GetRouteMap(ctx.Mine, ctx.Farmer);
        Mining.BlastStart start = Mining.TryStart(
            ctx.Tools, ctx.AutomaticInventory, ctx.Mine, ctx.Farmer, cand, ctx.Config,
            routes.Distance, binding.IsFindExit, ctx.ActiveBlasts, draw,
            valuation: ctx.Valuation, retreatRoutes: routes);

        switch (start)
        {
            case Mining.BlastStart.Drawing next:
                locked = new Drawing(next.Draw, binding);
                ctx.Motion.Stop();
                return AtomicActionResult.RunningResult;
            case Mining.BlastStart.Preparing:
                ctx.Motion.Stop();
                return AtomicActionResult.RunningResult;
            case Mining.BlastStart.Replan:
                return AtomicActionResult.SucceededResult;
            case Mining.BlastStart.Started confirmed:
                ctx.OnBlastStarted(confirmed.Explosion, binding);
                ctx.Motion.InvalidateCache();
                return AtomicActionResult.SucceededResult;
            case Mining.BlastStart.Rejected rejected:
                monitor.Log($"Blast rejected for {cand.ItemId} at {cand.Stand}->{cand.Center}: {rejected.Reason}", LogLevel.Trace);
                if (draw is not null)
                    return AtomicActionResult.SucceededResult;
                if (ctx.Tools.ChangedSelectionThisTick)
                    return AtomicActionResult.RunningResult;
                if (rejected.DamageRequiringHealing > 0 && ctx.Config.HealBeforeRiskyActions
                    && ctx.Reflex.TryPrepareForRisk(ctx.Farmer, ctx.Config, rejected.DamageRequiringHealing, ctx.Config.MinimumBombHealth))
                {
                    ctx.Motion.Stop();
                    return AtomicActionResult.RunningResult;
                }
                return AtomicActionResult.Failed(failedTile: cand.Stand);
            default:
                return AtomicActionResult.Handoff("status.blast-unconfirmed");
        }
    }

    private AtomicActionResult ExecutePreposition(AtomicExecutionContext ctx, PrepositionForBlastIntent prep)
    {
        if (ctx.ActiveBlasts.Count == 0)
            return AtomicActionResult.SucceededResult;

        Point edge = new(prep.EdgeTile.X, prep.EdgeTile.Y);
        DwaContext dwa = BuildDwaContext(ctx, includeLootHints: false);
        MotionStatus move = ctx.Motion.MoveTowards(ctx.Mine, ctx.Farmer, edge, in dwa,
            ctx.Config.DiagonalMovement, exactCenter: false);

        if (move is MotionStatus.Blocked or MotionStatus.TimedOut)
            ctx.Motion.Evade(ctx.Mine, ctx.Farmer, in dwa, ctx.Config.DiagonalMovement);

        return AtomicActionResult.RunningResult;
    }

    private AtomicActionResult ExecuteWaitBlasts(AtomicExecutionContext ctx)
    {
        if (ctx.ActiveBlasts.Count == 0)
            return AtomicActionResult.SucceededResult;

        DwaContext dwa = BuildDwaContext(ctx, includeLootHints: false);
        if (LocalDwa.IsPositionThreatened(ctx.Farmer, in dwa))
            ctx.Motion.Evade(ctx.Mine, ctx.Farmer, in dwa, ctx.Config.DiagonalMovement);
        else
            ctx.Motion.Stop();

        return AtomicActionResult.RunningResult;
    }

    private AtomicActionResult ExecuteSweepLoot(AtomicExecutionContext ctx, SweepLootIntent sweep)
    {
        if (ctx.ActiveBlasts.Count == 0)
            ctx.Reflex.UpdateRings(ctx.Farmer, ctx.Config, RingMode.Magnetism);

        // Gather still-active drops belonging to this sweep intent.
        sweepDropBuf.Clear();
        int radius = ctx.Farmer.GetAppliedMagneticRadius();
        Point standing = ctx.Farmer.StandingPixel;
        Debris? blockedDrop = null;
        DropItemInfo blockedInfo = default;
        bool blockedInRange = false;
        bool blockedMustMakeRoom = false;
        bool blockedRequired = false;
        HashSet<string> protectedIds = sweepProtectedIdsBuf;
        protectedIds.Clear();

        activeDebrisSetBuf.Clear();
        foreach (Debris d in ctx.Mine.debris)
            activeDebrisSetBuf.Add(d);

        for (int i = 0; i < sweep.LootIds.Length; i++)
        {
            if (!bindings!.Loot.TryGetValue(sweep.LootIds[i], out LootBinding? lb))
                continue;

            for (int k = 0; k < lb.ItemIds.Length; k++)
                protectedIds.Add(lb.ItemIds[k]);

            for (int d = 0; d < lb.Drops.Length; d++)
            {
                Debris debris = lb.Drops[d];
                if (debris.Chunks.Count == 0 || !activeDebrisSetBuf.Contains(debris)
                    || ctx.Loot.IsSkipped(debris) || PullTracker.IsPulledByOtherPlayer(ctx.Farmer, debris))
                    continue;
                if (!ctx.Loot.TryGetDropInfo(debris, out DropItemInfo info))
                    continue;

                bool dropRequired = ctx.ChestRewards.Contains(debris)
                    || (ctx.Mine is VolcanoDungeon
                        && MiningItemPolicy.Includes(ctx.Policy.HandlingFor(info.QualifiedItemId), ItemHandling.Target));
                DropGeometry geom = PullTracker.GetGeometry(debris);
                bool inRange = debris.isEssentialItem() || PullTracker.IsInRange(geom.Center, standing, radius);
                bool canAccept = Loot.CanAccept(ctx.Farmer, debris, in info);
                sweepDropBuf.Add(new LootDrop(debris, info, geom, geom.DistanceFrom(standing), 1.0,
                    dropRequired, lb.Special, inRange, canAccept));

                if (!canAccept)
                {
                    bool dropMustMakeRoom = dropRequired || ctx.Policy.ShouldMakeRoom(info.QualifiedItemId);
                    if (blockedDrop is null || (dropRequired && !blockedRequired)
                        || (dropMustMakeRoom && !blockedMustMakeRoom))
                    {
                        blockedDrop = debris;
                        blockedInfo = info;
                        blockedInRange = inRange;
                        blockedMustMakeRoom = dropMustMakeRoom;
                        blockedRequired = dropRequired;
                    }
                }
            }
        }

        if (sweepDropBuf.Count == 0)
            return AtomicActionResult.SucceededResult;

        // Handle full inventory before walking into or waiting on blocked drops.
        if (blockedDrop is not null)
        {
            bool reached = blockedInRange || ctx.Farmer.TilePoint == new Point(sweep.TargetTile.X, sweep.TargetTile.Y);
            if (blockedMustMakeRoom)
            {
                if (reached && InventoryCleanup.TryFreeSlot(ctx, blockedDrop, blockedInfo, protectedIds, blockedRequired))
                    return AtomicActionResult.RunningResult;
                if (reached || !InventoryCleanup.CanFreeSlot(ctx, blockedDrop, blockedInfo, protectedIds, blockedRequired))
                {
                    if (blockedRequired || ctx.Policy.IsPriority(blockedInfo.QualifiedItemId))
                        return AtomicActionResult.Handoff("status.pickup-inventory-full", new { Item = blockedInfo.Materialize().DisplayName });
                    ctx.Loot.SkipDrop(blockedDrop);
                    return AtomicActionResult.SucceededResult;
                }
            }
            else if (reached || ctx.Policy.HandlingFor(blockedInfo.QualifiedItemId) != ItemHandling.Discard)
            {
                if (reached && ctx.Policy.HandlingFor(blockedInfo.QualifiedItemId) == ItemHandling.Discard
                    && (ctx.AutomaticInventory.HasWork || InventoryCleanup.TryRecover(ctx, blockedDrop)))
                    return AtomicActionResult.RunningResult;
                ctx.Loot.SkipDrop(blockedDrop);
                return AtomicActionResult.SucceededResult;
            }
        }

        Point targetTile = new(sweep.TargetTile.X, sweep.TargetTile.Y);
        bool allInMagnetRange = true;
        bool allSafelyPulling = true;
        bool allAttached = true;
        bool anyNeedApproach = false;
        int innerRadius = Math.Max(32, radius - 24);
        for (int i = 0; i < sweepDropBuf.Count; i++)
        {
            LootDrop drop = sweepDropBuf[i];
            if (!drop.InMagnetRange)
                allInMagnetRange = false;
            if (!PullTracker.HasNativePull(ctx.Farmer, drop.Debris))
            {
                allAttached = false;
                if (!drop.Debris.isEssentialItem() && !PullTracker.IsInRange(drop.Geometry.Center, standing, innerRadius))
                    allSafelyPulling = false;
            }
            if (ctx.Loot.ShouldApproach(drop.Debris))
                anyNeedApproach = true;
        }

        // Fresh drops can bounce before attaching. Spend the inner margin walking, then
        // hold at the edge until native pull starts so we don't oscillate across the boundary.
        if (allInMagnetRange && !anyNeedApproach)
        {
            if (TryEvadeImminentHazard(ctx))
                return AtomicActionResult.RunningResult;

            if ((!settlingLoot || allAttached) && allSafelyPulling && sweep.LeadTile is GridPoint lead)
            {
                Point nextStand = new(lead.X, lead.Y);
                if (ctx.Farmer.TilePoint != nextStand)
                {
                    DwaContext leadDwa = BuildDwaContext(ctx, includeLootHints: false);
                    MotionStatus leadMove = ctx.Motion.MoveTowards(ctx.Mine, ctx.Farmer, nextStand, in leadDwa,
                        ctx.Config.DiagonalMovement, exactCenter: false);
                    if (leadMove is MotionStatus.Moving or MotionStatus.Evading)
                        return AtomicActionResult.RunningResult;
                }
            }

            settlingLoot = true;
            ctx.Motion.Stop();
            ctx.Loot.SetUnsettled(sweepDropBuf);

            if (ctx.Config.PauseWhilePullingLoot && !ctx.Reflex.IsHandlingObstruction && ctx.IsPickupSafe()
                && ctx.Loot.CanBeginPullPause(ctx.Mine, ctx.Farmer)
                && ctx.AutomaticInventory.TryPausePickup(ctx.Farmer, InventoryPauseReason.PullingLoot,
                    ctx.Config.AllowMultiplayerInventoryPause))
            {
                ctx.Loot.BeginPullPause();
                return AtomicActionResult.RunningResult;
            }

            return WaitForPickup(ctx);
        }

        // Walk directly toward target tile (disable secondary loot hints to prevent tug-of-war twitching).
        settlingLoot = false;
        DwaContext dwa = BuildDwaContext(ctx, includeLootHints: false);
        MotionStatus move = ctx.Motion.MoveTowards(ctx.Mine, ctx.Farmer, targetTile, in dwa,
            ctx.Config.DiagonalMovement, exactCenter: true);

        if (move is MotionStatus.Moving or MotionStatus.Evading)
            return AtomicActionResult.RunningResult;

        if (move is MotionStatus.Blocked or MotionStatus.TimedOut)
            return AtomicActionResult.Failed(failedTile: targetTile);

        // Arrived at target tile; evade incoming hazards or wait briefly for magnetic pickup to complete.
        if (TryEvadeImminentHazard(ctx))
            return AtomicActionResult.RunningResult;

        // A pile may have bounced away during the walk. Replan without blacklisting it.
        if (!allInMagnetRange)
            return AtomicActionResult.SucceededResult;

        return WaitForPickup(ctx);
    }

    private AtomicActionResult WaitForPickup(AtomicExecutionContext ctx) =>
        ctx.Loot.ShouldReplanPickup(sweepDropBuf, ctx.Farmer.StandingPixel)
            ? AtomicActionResult.SucceededResult
            : AtomicActionResult.RunningResult;

    private AtomicActionResult ExecutePickaxe(AtomicExecutionContext ctx, SwingPickaxeIntent pick)
    {
        if (!bindings!.Pickaxes.TryGetValue(pick.Node.Id, out PickaxeBinding? binding))
            return AtomicActionResult.Failed();

        if (binding.Obstacle is { } obs)
            return ExecuteMineObstacle(ctx, binding, obs);

        Point rock = binding.Rock;
        Point stand = binding.Stand;

        if (!HasStone(ctx.Mine, rock))
        {
            ctx.Motion.InvalidateCache();
            return AtomicActionResult.SucceededResult;
        }

        if (ctx.Farmer.Stamina <= 2)
            return AtomicActionResult.Failed(failedPickaxe: (rock, stand));

        if (TryEvadeImminentHazard(ctx))
            return AtomicActionResult.RunningResult;

        // Walk to adjacent stand if not already standing on it.
        if (ctx.Farmer.TilePoint != stand)
        {
            DwaContext dwa = BuildDwaContext(ctx, includeLootHints: true);
            MotionStatus move = ctx.Motion.MoveTowards(ctx.Mine, ctx.Farmer, stand, in dwa,
                ctx.Config.DiagonalMovement, exactCenter: false);
            if (move is MotionStatus.Moving or MotionStatus.Evading)
                return AtomicActionResult.RunningResult;
            if (move is MotionStatus.Blocked or MotionStatus.TimedOut)
                return AtomicActionResult.Failed(failedTile: stand);
        }

        if (WaitingForLuckRings(ctx))
            return AtomicActionResult.RunningResult;
        ToolSwing? swing = ToolSwing.Start(ctx.Tools, ctx.Mine, ctx.Farmer, rock);
        if (swing is not null)
        {
            locked = new Swing(swing);
            ctx.Motion.Stop();
            return AtomicActionResult.RunningResult;
        }

        // Off-center inside stand tile can occasionally miss aim; center once before failing.
        if (!Navigation.IsCentered(ctx.Farmer.StandingPixel, stand))
        {
            DwaContext dwa = BuildDwaContext(ctx, includeLootHints: false);
            MotionStatus centerMove = ctx.Motion.MoveTowards(ctx.Mine, ctx.Farmer, stand, in dwa,
                ctx.Config.DiagonalMovement, exactCenter: true);
            if (centerMove is MotionStatus.Moving or MotionStatus.Evading)
                return AtomicActionResult.RunningResult;
            if (centerMove is MotionStatus.Blocked or MotionStatus.TimedOut)
                return AtomicActionResult.Failed(failedPickaxe: (rock, stand));

            swing = ToolSwing.Start(ctx.Tools, ctx.Mine, ctx.Farmer, rock);
            if (swing is not null)
            {
                locked = new Swing(swing);
                ctx.Motion.Stop();
                return AtomicActionResult.RunningResult;
            }
        }

        return AtomicActionResult.Failed(failedPickaxe: (rock, stand));
    }

    private AtomicActionResult ExecuteMineObstacle(AtomicExecutionContext ctx, PickaxeBinding binding, MineObstacle.Approach path)
    {
        if (ctx.Mine is not MineShaft shaft || !path.Obstacle.IsPresent(shaft))
        {
            ctx.Motion.InvalidateCache();
            return AtomicActionResult.SucceededResult;
        }

        if (path.Obstacle.IsFalling)
        {
            if (++pickaxeState.ObstacleFallUpdates >= MapChangeTimeout)
                return AtomicActionResult.Failed(failedPickaxe: (path.Tile, path.Stand));
            return AtomicActionResult.RunningResult;
        }
        pickaxeState.ObstacleFallUpdates = 0;

        if (TryEvadeImminentHazard(ctx))
            return AtomicActionResult.RunningResult;

        if (ctx.Farmer.TilePoint != path.Stand || !Navigation.IsCentered(ctx.Farmer.StandingPixel, path.Stand))
        {
            DwaContext dwa = BuildDwaContext(ctx, includeLootHints: false);
            MotionStatus move = ctx.Motion.MoveTowards(shaft, ctx.Farmer, path.Stand, in dwa,
                ctx.Config.DiagonalMovement, exactCenter: true);
            if (move is MotionStatus.Moving or MotionStatus.Evading)
                return AtomicActionResult.RunningResult;
            if (move is MotionStatus.Blocked or MotionStatus.TimedOut)
                return AtomicActionResult.Failed(failedTile: path.Stand);
        }

        if (WaitingForLuckRings(ctx))
            return AtomicActionResult.RunningResult;
        pickaxeState.ObstacleBeforeHit = path.Obstacle.Remaining;
        if (path.Obstacle.Tool is MeleeWeapon weapon)
        {
            if (!TryStartMeleeObstacleSwing(ctx, weapon, path.Tile))
                return AtomicActionResult.Failed(failedPickaxe: (path.Tile, path.Stand));
            if (++pickaxeState.SwingsInIntent >= MaxSwingsPerPickaxeIntent)
                return AtomicActionResult.Failed(failedPickaxe: (path.Tile, path.Stand));
            ctx.Motion.Stop();
            return AtomicActionResult.RunningResult;
        }

        if (ctx.Farmer.Stamina <= 2 || path.Obstacle.Tool is not { } tool
            || ToolSwing.StartAdjacent(ctx.Tools, shaft, ctx.Farmer, path.Tile, tool,
                () => path.Obstacle.IsPresent(shaft)) is not { } swing)
            return AtomicActionResult.Failed(failedPickaxe: (path.Tile, path.Stand));

        locked = new Swing(swing);
        ctx.Motion.Stop();
        return AtomicActionResult.RunningResult;
    }

    private AtomicActionResult OnSwingCompleted(AtomicExecutionContext ctx, ToolSwing finished)
    {
        if (activeIntent is VolcanoActionIntent volcanoIntent
            && bindings!.VolcanoActions.TryGetValue(volcanoIntent.Action.Id, out VolcanoBinding? vb)
            && vb.TraversalAction is { } traversal)
        {
            ctx.Motion.InvalidateCache();
            if (!HasStone(ctx.Mine, traversal.Tile))
            {
                if (finished.ImpactApplied)
                    ctx.OnVolcanoRockBroken();
                return AtomicActionResult.SucceededResult;
            }
            if (!finished.ImpactApplied || ++pickaxeState.SwingsInIntent >= MaxSwingsPerPickaxeIntent)
                return AtomicActionResult.Failed(failedVolcanoAction: (traversal.Kind, traversal.Stand, traversal.Tile));
            return AtomicActionResult.RunningResult;
        }

        if (activeIntent is SwingPickaxeIntent pick
            && bindings!.Pickaxes.TryGetValue(pick.Node.Id, out PickaxeBinding? binding))
        {
            if (binding.Obstacle is { } obs && ctx.Mine is MineShaft shaft)
            {
                if (!obs.Obstacle.IsPresent(shaft))
                {
                    ctx.OnPickaxeHit(PickaxePurpose.Exit);
                    ctx.Motion.InvalidateCache();
                    return AtomicActionResult.SucceededResult;
                }
                if (!finished.ImpactApplied)
                    return AtomicActionResult.Failed(failedPickaxe: (obs.Tile, obs.Stand));
                if (obs.Obstacle.Source is BreakableContainer)
                {
                    if (++pickaxeState.SwingsInIntent >= MaxSwingsPerPickaxeIntent)
                        return AtomicActionResult.Failed(failedPickaxe: (obs.Tile, obs.Stand));
                    return AtomicActionResult.RunningResult;
                }
                if (obs.Obstacle.Remaining >= pickaxeState.ObstacleBeforeHit)
                    return AtomicActionResult.Failed(failedPickaxe: (obs.Tile, obs.Stand));
                return AtomicActionResult.RunningResult;
            }

            if (finished.ImpactApplied)
            {
                ctx.OnPickaxeHit(binding.Purpose);
                pickaxeState.SwingsInIntent++;

                if (!HasStone(ctx.Mine, binding.Rock))
                {
                    ctx.Motion.InvalidateCache();
                    return AtomicActionResult.SucceededResult;
                }

                // Continue hitting multi-swing rocks (Iridium, Cinder Shards, Mystic Stone) without replanning per hit.
                if (ctx.Farmer.Stamina > 2 && pickaxeState.SwingsInIntent < MaxSwingsPerPickaxeIntent)
                    return AtomicActionResult.RunningResult;

                ctx.Motion.InvalidateCache();
                return AtomicActionResult.Failed(failedPickaxe: (binding.Rock, binding.Stand));
            }

            if (HasStone(ctx.Mine, binding.Rock))
                return AtomicActionResult.Failed(failedPickaxe: (binding.Rock, binding.Stand));

            ctx.Motion.InvalidateCache();
            return AtomicActionResult.SucceededResult;
        }

        return AtomicActionResult.SucceededResult;
    }

    private AtomicActionResult ExecuteOpenChest(AtomicExecutionContext ctx, OpenChestIntent chestIntent)
    {
        if (!bindings!.Chests.TryGetValue(chestIntent.Chest.Id, out TreasureChest reward))
            return AtomicActionResult.Failed();

        if (!reward.Chest.Items.HasAny() || !ctx.Config.AutoCollectTreasure)
            return AtomicActionResult.SucceededResult;

        if (TryEvadeImminentHazard(ctx))
            return AtomicActionResult.RunningResult;

        if (!Stairs.IsWithinReach(ctx.Farmer, reward.Tile))
        {
            Point stand = new(chestIntent.Chest.Stand.X, chestIntent.Chest.Stand.Y);
            DwaContext dwa = BuildDwaContext(ctx, includeLootHints: false);
            MotionStatus move = ctx.Motion.MoveTowards(ctx.Mine, ctx.Farmer, stand, in dwa,
                ctx.Config.DiagonalMovement, exactCenter: false);
            if (move is MotionStatus.Moving or MotionStatus.Evading)
                return AtomicActionResult.RunningResult;
            if (move is MotionStatus.Blocked or MotionStatus.TimedOut)
                return AtomicActionResult.Failed(failedTile: stand);
        }

        TreasureOpenResult outcome = Treasure.TryOpen(ctx.Mine, ctx.Farmer, reward, out TreasureReceipt? receipt);
        if (outcome == TreasureOpenResult.Started && receipt is not null)
        {
            locked = new Receiving(receipt, reward, chestIntent.Chest.ReceiptTime);
            ctx.Motion.Stop();
            return AtomicActionResult.RunningResult;
        }

        if (outcome == TreasureOpenResult.InventoryFull
            && Treasure.FirstItem(reward.Chest) is { } blockedItem
            && InventoryCleanup.TryFreeSlot(ctx, blockedItem, () => ReferenceEquals(Treasure.FirstItem(reward.Chest), blockedItem)))
            return AtomicActionResult.RunningResult;

        return AtomicActionResult.Handoff(outcome == TreasureOpenResult.InventoryFull
            ? "status.treasure-inventory-full"
            : "status.treasure-open-failed");
    }

    private AtomicActionResult AdvanceTreasureReceipt(AtomicExecutionContext ctx, Receiving chestState)
    {
        if (Game1.activeClickableMenu is ItemGrabMenu)
            return AtomicActionResult.Handoff("status.treasure-menu-open");

        var (receipt, reward, predicted) = chestState;
        if (Game1.shouldTimePass())
            chestState.GameSeconds += Game1.currentGameTime.ElapsedGameTime.TotalSeconds;
        if (!reward.Chest.Items.HasAny())
        {
            if (receipt.DroppedItems is { } items)
            {
                foreach (Debris debris in ctx.Farmer.currentLocation.debris)
                {
                    if (debris.item is { } drop && items.Any(item => ReferenceEquals(item, drop)))
                        ctx.ChestRewards.Add(debris);
                }
            }
            else
            {
                Treasure.TryDismissReceipt(receipt);
            }

            if (Context.CanPlayerMove)
            {
                if (receipt.DroppedItems is null && !receipt.IsStardrop)
                {
                    double real = (Stopwatch.GetTimestamp() - chestState.Started) / (double)Stopwatch.Frequency;
                    measuredReceipt = new MenuTiming(chestState.GameSeconds, real);
                    monitor.Log($"Chest receipt: updates={chestState.WaitUpdates + 1}, expected game/real={predicted.Game:F3}/{predicted.Real:F3}s, actual={chestState.GameSeconds:F3}/{real:F3}s.", LogLevel.Trace);
                }
                ctx.Motion.InvalidateCache();
                return AtomicActionResult.SucceededResult;
            }
        }

        if (++chestState.WaitUpdates >= (receipt.IsStardrop ? StardropTreasureTimeout : TreasureTimeout))
            return AtomicActionResult.Handoff("status.treasure-manual");

        return AtomicActionResult.RunningResult;
    }

    private AtomicActionResult ExecuteVolcanoAction(AtomicExecutionContext ctx, VolcanoActionIntent volcanoIntent)
    {
        if (ctx.Mine is not VolcanoDungeon volcano
            || !bindings!.VolcanoActions.TryGetValue(volcanoIntent.Action.Id, out VolcanoBinding? binding))
            return AtomicActionResult.Failed();

        // Case A: Dragon Tooth forage
        if (binding.ForageTile is Point forageTile)
            return ExecuteVolcanoForage(ctx, volcano, forageTile, new Point(volcanoIntent.Action.Stand.X, volcanoIntent.Action.Stand.Y));

        // Case B: VolcanoTraversal.Action
        if (binding.TraversalAction is not { } action)
            return AtomicActionResult.Failed();

        if (VolcanoTraversal.IsComplete(volcano, ctx.Farmer, action))
        {
            ctx.Motion.InvalidateCache();
            return AtomicActionResult.SucceededResult;
        }

        bool isExit = action.Kind == VolcanoTraversal.ActionKind.Exit;
        if (!isExit && TryEvadeImminentHazard(ctx))
            return AtomicActionResult.RunningResult;

        if (isExit && volcanoState.ArmedWarp is null && Navigation.IsCentered(ctx.Farmer.StandingPixel, action.Stand))
            volcanoState.ArmedWarp = new FloorTransition.Volcano(action.Destination!);

        Point dest = volcanoState.ArmedWarp is not null ? action.Tile : action.Stand;
        bool exactCenter = action.Kind is VolcanoTraversal.ActionKind.CoolLava or VolcanoTraversal.ActionKind.RefillWater
            || isExit;

        if (ctx.Farmer.TilePoint != dest || (exactCenter && !Navigation.IsCentered(ctx.Farmer.StandingPixel, dest)))
        {
            volcanoState.WaitUpdates = 0;
            Point? permittedWarp = volcanoState.ArmedWarp is not null ? action.Tile : null;
            DwaContext dwa = BuildDwaContext(ctx, permittedVolcanoWarp: permittedWarp, includeLootHints: !isExit);
            MotionStatus move = ctx.Motion.MoveTowards(volcano, ctx.Farmer, dest, in dwa,
                allowDiagonal: ctx.Config.DiagonalMovement && volcanoState.ArmedWarp is null, exactCenter: exactCenter);
            if (move is MotionStatus.Moving or MotionStatus.Evading)
                return AtomicActionResult.RunningResult;

            if (move is MotionStatus.Blocked or MotionStatus.TimedOut)
            {
                if (volcanoState.ArmedWarp is not null)
                {
                    volcanoState.ArmedWarp = null;
                    return AtomicActionResult.Failed(failedTile: action.Stand);
                }
                return AtomicActionResult.Failed(failedTile: action.Stand);
            }
        }

        switch (action.Kind)
        {
            case VolcanoTraversal.ActionKind.Exit:
                volcanoState.ArmedWarp ??= new FloorTransition.Volcano(action.Destination!);
                return AtomicActionResult.RunningResult;

            case VolcanoTraversal.ActionKind.ClearMonster:
                ctx.Motion.Stop();
                if (++volcanoState.WaitUpdates >= ClearMonsterIdleLimit)
                    return AtomicActionResult.Failed(failedVolcanoAction: (action.Kind, action.Stand, action.Tile));
                return AtomicActionResult.RunningResult;

            case VolcanoTraversal.ActionKind.BreakRock:
                if (WaitingForLuckRings(ctx))
                    return AtomicActionResult.RunningResult;
                if (volcano.Objects.TryGetValue(action.Tile.ToVector2(), out StardewValley.Object? volcanoObj)
                    && (volcanoObj is BreakableContainer || volcanoObj.IsWeeds())
                    && MineObstacle.AvailableMeleeCutter(ctx.Farmer, allowScythe: volcanoObj.IsWeeds()) is { } meleeCutter
                    && TryStartMeleeObstacleSwing(ctx, meleeCutter, action.Tile))
                {
                    if (++pickaxeState.SwingsInIntent >= MaxSwingsPerPickaxeIntent)
                        return AtomicActionResult.Failed(failedVolcanoAction: (action.Kind, action.Stand, action.Tile));
                    ctx.Motion.Stop();
                    return AtomicActionResult.RunningResult;
                }
                if (ctx.Farmer.Stamina <= 2
                    || ToolSwing.Start(ctx.Tools, volcano, ctx.Farmer, action.Tile) is not { } swing)
                    return AtomicActionResult.Failed(failedVolcanoAction: (action.Kind, action.Stand, action.Tile));
                locked = new Swing(swing);
                ctx.Motion.Stop();
                return AtomicActionResult.RunningResult;

            case VolcanoTraversal.ActionKind.GateSwitch:
                // Wait for the native tile-touch update, including remote map changes.
                locked = new MapChange(action);
                ctx.Motion.Stop();
                return AtomicActionResult.RunningResult;

            case VolcanoTraversal.ActionKind.CoolLava:
            case VolcanoTraversal.ActionKind.RefillWater:
                if (!VolcanoTraversal.TryWater(volcano, ctx.Farmer, ctx.Tools, action, out VolcanoTraversal.WateringCharge? charge))
                    return AtomicActionResult.Failed(failedVolcanoAction: (action.Kind, action.Stand, action.Tile));
                locked = new MapChange(action) { Charge = charge };
                ctx.Motion.Stop();
                return AtomicActionResult.RunningResult;
        }

        return AtomicActionResult.SucceededResult;
    }

    private bool TryEvadeImminentHazard(AtomicExecutionContext ctx, bool evadeBlasts = true, bool evadeProjectiles = true)
    {
        bool threatened = (evadeBlasts && ctx.BlastThreat.FarmerInUntankableBlast)
            || (evadeProjectiles && ctx.Reflex.ActiveProjectiles is { } projectiles && projectiles.Hits(Point.Zero));

        if (!threatened)
            return false;

        DwaContext dwa = BuildDwaContext(ctx, includeLootHints: false);
        ctx.Motion.Evade(ctx.Mine, ctx.Farmer, in dwa, ctx.Config.DiagonalMovement);
        return true;
    }

    private static AtomicActionResult AdvanceVolcanoLocked(AtomicExecutionContext ctx, VolcanoDungeon volcano, MapChange change)
    {
        VolcanoTraversal.Action action = change.Action;
        if (VolcanoTraversal.IsComplete(volcano, ctx.Farmer, action))
        {
            ctx.Motion.InvalidateCache();
            return AtomicActionResult.SucceededResult;
        }

        if (change.Charge is { } charge)
        {
            if (charge.Hold())
                return AtomicActionResult.RunningResult;
            change.Charge = null;
        }

        return ++change.WaitUpdates >= MapChangeTimeout
            ? AtomicActionResult.Failed(failedVolcanoAction: (action.Kind, action.Stand, action.Tile))
            : AtomicActionResult.RunningResult;
    }

    private AtomicActionResult ExecuteVolcanoForage(AtomicExecutionContext ctx, VolcanoDungeon volcano, Point forageTile, Point stand)
    {
        Vector2 vec = forageTile.ToVector2();
        if (!volcano.Objects.TryGetValue(vec, out StardewValley.Object? item)
            || item.QualifiedItemId != VolcanoDrops.DragonToothId
            || !item.IsSpawnedObject)
            return AtomicActionResult.SucceededResult;

        if (!Stairs.IsWithinReach(ctx.Farmer, forageTile))
        {
            DwaContext dwa = BuildDwaContext(ctx, includeLootHints: true);
            MotionStatus move = ctx.Motion.MoveTowards(volcano, ctx.Farmer, stand, in dwa,
                ctx.Config.DiagonalMovement, exactCenter: false);
            if (move is MotionStatus.Moving or MotionStatus.Evading)
                return AtomicActionResult.RunningResult;
            if (move is MotionStatus.Blocked or MotionStatus.TimedOut)
                return AtomicActionResult.Failed(failedTile: stand);
        }

        if (ctx.Farmer.couldInventoryAcceptThisItem(item))
        {
            ctx.Motion.Stop();
            if (Game1.tryToCheckAt(vec, ctx.Farmer) && !volcano.Objects.ContainsKey(vec))
                return AtomicActionResult.SucceededResult;
            return AtomicActionResult.Failed(skippedForage: forageTile);
        }

        if (ctx.Policy.ShouldMakeRoom(VolcanoDrops.DragonToothId))
        {
            if (InventoryCleanup.TryFreeSlot(ctx, item,
                    () => volcano.Objects.TryGetValue(vec, out var current) && ReferenceEquals(current, item), required: false))
                return AtomicActionResult.RunningResult;
            if (ctx.Policy.IsPriority(item.QualifiedItemId) || MiningItemPolicy.Includes(ctx.Policy.HandlingFor(item.QualifiedItemId), ItemHandling.Target))
                return AtomicActionResult.Handoff("status.pickup-inventory-full", new { Item = item.DisplayName });
        }

        return AtomicActionResult.Failed(skippedForage: forageTile);
    }

    private AtomicActionResult ExecuteTakeExit(AtomicExecutionContext ctx, TakeExitIntent exitIntent)
    {
        if (ctx.Mine is not MineShaft shaft
            || !bindings!.Exits.TryGetValue(exitIntent.Exit.Id, out ExitBinding? binding))
            return AtomicActionResult.Failed();

        MineExit exit = binding.Exit;
        if (!Stairs.HasExitAt(shaft, exit))
            return AtomicActionResult.Failed();

        if (!Stairs.IsWithinReach(ctx.Farmer, exit.Tile))
        {
            DwaContext dwa = BuildDwaContext(ctx, includeLootHints: !ctx.SingleDescent);
            MotionStatus move = ctx.Motion.MoveTowards(shaft, ctx.Farmer, binding.Stand, in dwa,
                ctx.Config.DiagonalMovement, exactCenter: false);
            if (move is MotionStatus.Moving or MotionStatus.Evading)
                return AtomicActionResult.RunningResult;
            if (move is MotionStatus.Blocked or MotionStatus.TimedOut)
                return AtomicActionResult.Failed(failedTile: binding.Stand);
        }

        if (exit.IsShaft && !DecisionRules.CanAcceptDamage(ctx.Farmer.health, binding.ShaftDamage, ctx.Config.ShaftMinimumHealth))
        {
            if (ctx.Config.HealBeforeRiskyActions
                && ctx.Reflex.TryPrepareForRisk(ctx.Farmer, ctx.Config, binding.ShaftDamage, ctx.Config.ShaftMinimumHealth))
            {
                ctx.Motion.Stop();
                return AtomicActionResult.RunningResult;
            }
            return AtomicActionResult.Failed();
        }

        if (WaitingForLuckRings(ctx))
            return AtomicActionResult.RunningResult;
        ctx.Motion.Stop();
        if (!Stairs.TryUse(shaft, ctx.Farmer, exit))
        {
            return ctx.SingleDescent
                ? AtomicActionResult.Handoff("status.exit-use-failed")
                : AtomicActionResult.Failed(failedTile: binding.Stand);
        }

        monitor.Log($"Used a {(exit.IsShaft ? "shaft" : "ladder")} at {exit.Tile.X},{exit.Tile.Y} on mine level {MineExpedition.Level(shaft)}. Tick {Game1.ticks}.", LogLevel.Trace);
        var transition = new FloorTransition.Mine(exit.IsShaft,
            exit.IsShaft ? null : MineExpedition.Level(shaft) + 1);
        transition.ObserveRequest(shaft);
        ctx.OnTransitionStarted(transition);
        return AtomicActionResult.SucceededResult;
    }

    private AtomicActionResult ExecutePlaceStaircase(AtomicExecutionContext ctx, PlaceStaircaseIntent stair)
    {
        if (ctx.Mine is not MineShaft shaft)
            return AtomicActionResult.Failed();

        if (placedLadderState.Awaiting)
            return TryUsePlacedLadder(ctx, shaft);

        Point targetTile = new(stair.Tile.X, stair.Tile.Y);
        Point standTile = new(stair.Stand.X, stair.Stand.Y);

        if (!Stairs.CanPlace(shaft, ctx.Farmer, targetTile))
        {
            DwaContext dwa = BuildDwaContext(ctx, includeLootHints: false);
            MotionStatus move = ctx.Motion.MoveTowards(shaft, ctx.Farmer, standTile, in dwa,
                ctx.Config.DiagonalMovement, exactCenter: false);
            if (move is MotionStatus.Moving or MotionStatus.Evading)
                return AtomicActionResult.RunningResult;
            if (move is MotionStatus.Blocked or MotionStatus.TimedOut)
                return AtomicActionResult.Failed(failedTile: standTile);
        }

        if (WaitingForLuckRings(ctx))
            return AtomicActionResult.RunningResult;
        ctx.Motion.Stop();
        if (!Stairs.TryPlace(ctx.Tools, shaft, ctx.Farmer, targetTile))
            return AtomicActionResult.Failed(failedPlacement: targetTile);

        monitor.Log($"Placed a staircase at {targetTile.X},{targetTile.Y} on mine level {MineExpedition.Level(shaft)}. Tick {Game1.ticks}.", LogLevel.Trace);
        placedLadderState = new PlacedLadderState
        {
            Awaiting = true,
            Exit = new MineExit(targetTile, IsShaft: false),
            WaitTicks = 0
        };

        // A second interaction requires a new input update, even when placement
        // synchronously created the ladder.

        return AtomicActionResult.RunningResult;
    }

    private AtomicActionResult TryUsePlacedLadder(AtomicExecutionContext ctx, MineShaft shaft)
    {
        if (!Stairs.HasExitAt(shaft, placedLadderState.Exit))
        {
            if (++placedLadderState.WaitTicks >= MapChangeTimeout)
                return AtomicActionResult.Handoff("status.placed-exit-missing");
            return AtomicActionResult.RunningResult;
        }

        if (!Stairs.IsWithinReach(ctx.Farmer, placedLadderState.Exit.Tile))
        {
            DwaContext dwa = BuildDwaContext(ctx, includeLootHints: false);
            MotionStatus move = ctx.Motion.MoveTowards(shaft, ctx.Farmer, placedLadderState.Exit.Tile, in dwa,
                ctx.Config.DiagonalMovement, exactCenter: false);
            if (move is MotionStatus.Moving or MotionStatus.Evading)
                return AtomicActionResult.RunningResult;
        }

        if (!Stairs.TryUse(shaft, ctx.Farmer, placedLadderState.Exit))
            return AtomicActionResult.Handoff("status.exit-use-failed");

        placedLadderState.Awaiting = false;
        var transition = new FloorTransition.Mine(isShaft: false, MineExpedition.Level(shaft) + 1);
        transition.ObserveRequest(shaft);
        ctx.OnTransitionStarted(transition);
        return AtomicActionResult.SucceededResult;
    }

    private AtomicActionResult ExecuteFightTarget(AtomicExecutionContext ctx, FightTargetIntent fightIntent)
    {
        if (!bindings!.CombatTargets.TryGetValue(fightIntent.Target.Id, out CombatBinding? binding))
            return AtomicActionResult.Failed();

        Monster monster = binding.Monster;
        if (monster.Health <= 0 || !ctx.Mine.characters.Contains(monster))
            return AtomicActionResult.SucceededResult;

        if (monster is Mummy { reviveTimer.Value: > 0 })
            return AtomicActionResult.SucceededResult;

        if (combatState.Tracker is null || !ReferenceEquals(combatState.Tracker.Target, monster))
        {
            combatState = new CombatState
            {
                Tracker = new FloorCombat(monster, ctx.Farmer.StandingPixel, binding.Priority),
                Approach = binding.Approach,
                RescanTicks = 0
            };
        }

        if (!combatState.Tracker.CanContinue(ctx.Farmer.StandingPixel, binding.Required))
            return AtomicActionResult.Failed(failedMonster: monster);

        if (combatState.Tracker.TargetChanged || --combatState.RescanTicks <= 0)
        {
            combatState.RescanTicks = 8;
            combatState.Tracker.ObserveTargetPosition();
            RouteMap routes = ctx.Motion.GetRouteMap(ctx.Mine, ctx.Farmer);
            Point? updated;
            if (ctx.Mine is VolcanoDungeon volcano && monster is LavaLurk lurk)
            {
                var lurkApp = FloorCombat.FindLavaLurkApproach(volcano, ctx.Farmer, lurk, routes,
                    Game1.ticks < combatState.RetryStandAt ? combatState.BlockedStand : null);
                if (lurkApp is { Attack: null, MeleeGoals: { Count: > 0 } goals })
                {
                    goals.RemoveWhere(tile => ctx.IsRejectedStand(tile));
                    if (goals.Count > 0 && VolcanoTraversal.PlanShortCoolingRoute(volcano, ctx.Farmer, routes, goals,
                        tile => ctx.IsRejectedStand(tile) || !FloorCombat.CanStandClear(ctx.Farmer, tile, lurk),
                        action => ctx.IsRejectedVolcanoAction((action.Kind, action.Stand, action.Tile))
                            || !FloorCombat.CanStandClear(ctx.Farmer, action.Stand, lurk)) is not null)
                    {
                        // Lava Lurk moved into cooling-bridge range; replan immediately into CoolLava pursuit.
                        return AtomicActionResult.SucceededResult;
                    }
                }
                updated = lurkApp?.Attack ?? lurkApp?.Shore;
            }
            else
            {
                updated = FloorCombat.FindApproach(ctx.Mine, ctx.Farmer, monster, routes, binding.Priority);
            }

            combatState.Tracker.HasApproach = updated.HasValue;
            if (updated is Point nextStand)
                combatState.Approach = nextStand;
            else if (monster is not LavaLurk)
                return AtomicActionResult.Failed(failedMonster: monster);
        }

        bool hasApproach = combatState.Tracker.HasApproach;
        if (combatState.Tracker.LurkWait?.Continue(hasApproach) == false)
            return AtomicActionResult.Failed(failedMonster: monster);

        DwaContext dwa = BuildDwaContext(ctx, includeLootHints: false);
        bool centerLure = monster is Duggy { IsInvisible: true };
        if (hasApproach && (ctx.Farmer.TilePoint != combatState.Approach
            || (centerLure && !Navigation.IsCentered(ctx.Farmer.StandingPixel, combatState.Approach))))
        {
            MotionStatus move = ctx.Motion.MoveTowards(ctx.Mine, ctx.Farmer, combatState.Approach, in dwa,
                ctx.Config.DiagonalMovement, exactCenter: centerLure);
            if (move is MotionStatus.Blocked or MotionStatus.TimedOut)
            {
                if (monster is not LavaLurk)
                    return AtomicActionResult.Failed(failedTile: combatState.Approach, failedMonster: monster);

                // Keep the engagement timer while looking for a different shore after a dodge.
                combatState.BlockedStand = combatState.Approach;
                combatState.RetryStandAt = Game1.ticks + 120;
                combatState.RescanTicks = 0;
                ctx.Motion.InvalidateCache();
            }
        }
        else if (LocalDwa.IsPositionThreatened(ctx.Farmer, in dwa))
        {
            ctx.Motion.Evade(ctx.Mine, ctx.Farmer, in dwa, ctx.Config.DiagonalMovement);
        }
        else
        {
            ctx.Motion.Stop();
        }

        return AtomicActionResult.RunningResult;
    }

    private void ReleaseLocked()
    {
        LockedAction? previous = locked;
        locked = null;
        switch (previous)
        {
            case Drawing shot:
                shot.Draw.Dispose();
                break;
            case MapChange change:
                change.Charge?.Cancel();
                break;
            case Swing swing when !swing.Tool.ReleaseIfComplete():
                settlingSwing = swing.Tool;
                break;
        }
    }

    private void ReleaseActiveSubstates()
    {
        ReleaseLocked();
        pickaxeState = default;
        volcanoState = default;
        placedLadderState = default;
        combatState = default;
        settlingLoot = false;
    }

    internal static bool IsSameOngoingIntent(FloorIntent? current, FloorIntent next) => (current, next) switch
    {
        (PlaceBombIntent a, PlaceBombIntent b) => a.Blast.Id == b.Blast.Id,
        (ShootExplosiveIntent a, ShootExplosiveIntent b) => a.Shot.Id == b.Shot.Id,
        (SwingPickaxeIntent a, SwingPickaxeIntent b) => a.Node.Id == b.Node.Id,
        (OpenChestIntent a, OpenChestIntent b) => a.Chest.Id == b.Chest.Id,
        (VolcanoActionIntent a, VolcanoActionIntent b) => a.Action.Id == b.Action.Id,
        (TakeExitIntent a, TakeExitIntent b) => a.Exit.Id == b.Exit.Id,
        (PlaceStaircaseIntent a, PlaceStaircaseIntent b) => a.Tile == b.Tile,
        (FightTargetIntent a, FightTargetIntent b) => a.Target.Id == b.Target.Id,
        (PrepositionForBlastIntent a, PrepositionForBlastIntent b) => a.EdgeTile == b.EdgeTile,
        (WaitForActiveBlastsIntent, WaitForActiveBlastsIntent) => true,
        (SweepLootIntent a, SweepLootIntent b) => a.TargetTile == b.TargetTile
            && a.LeadTile == b.LeadTile
            && a.LootIds.AsSpan().SequenceEqual(b.LootIds),
        _ => false
    };

    private static bool TryStartMeleeObstacleSwing(AtomicExecutionContext ctx, MeleeWeapon weapon, Point targetTile)
    {
        if (ctx.Farmer.onBridge.Value)
            return false;
        int slot = ctx.Farmer.Items.IndexOf(weapon);
        if (slot < 0)
            return false;

        Point delta = targetTile - ctx.Farmer.TilePoint;
        if (Math.Abs(delta.X) + Math.Abs(delta.Y) != 1)
            return false;

        int facing = delta.X > 0 ? 1 : delta.X < 0 ? 3 : delta.Y > 0 ? 2 : 0;
        return ctx.Tools.TryStartAttack(ctx.Farmer, slot, weapon, facing, special: false);
    }

    private static bool HasStone(GameLocation mine, Point point) =>
        mine.Objects.TryGetValue(point.ToVector2(), out StardewValley.Object? obj)
        && (obj.IsBreakableStone() || obj is BreakableContainer || obj.IsWeeds());

    internal static bool HasBugKiller(Farmer farmer)
    {
        var items = farmer.Items;
        for (int i = 0; i < items.Count; i++)
        {
            if (items[i] is MeleeWeapon { maxDamage.Value: > 0 } weapon
                && weapon.hasEnchantmentOfType<BugKillerEnchantment>())
                return true;
        }
        return false;
    }
}
