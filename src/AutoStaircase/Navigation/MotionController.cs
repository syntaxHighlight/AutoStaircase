using System;
using System.Collections.Generic;
using Microsoft.Xna.Framework;
using StardewModdingAPI;
using StardewValley;

namespace AutoStaircase;

internal enum MotionStatus
{
    Moving,
    Arrived,
    Evading,
    Blocked,
    TimedOut
}

/// <summary>
/// Unified Layer-3 motion facade combining global 8-way Lazy Theta* pathfinding, 60 FPS 9-action Local DWA
/// obstacle/hazard/loot steering, vanilla SMAPI 1- or 2-key directional input emission, and stall recovery.
/// </summary>
internal sealed class MotionController
{
    private const int FallbackCenterStallFrames = 18;
    private const int BlockedStallFrames = 45;
    private const int NonEvadingTimeoutFrames = 210;
    private const int EvadingTimeoutFrames = 150;
    private const int EvadingNoProgressTimeoutFrames = 240;
    private const int UnkillableWaitTimeoutFrames = 360;
    private const int UnkillableDetourTriggerFrames = 24;
    private const int AvoidTileDurationFrames = 120;
    private const int AvoidRetryCooldownFrames = 24;
    private const int NoDetourRetryCooldownFrames = 30;
    private const int RecoveryDurationFrames = 16;
    private const int LosMismatchReplanFrames = 6;
    private const int BlastEscapeMaxExpansions = 256;
    private const float AnchorProgressPixels = 24f;
    private const float GoalProgressPixels = 10f;
    private const float WaypointAdvancePixels = 18f;
    private const float WaypointLosAdvancePixels = 24f;

    private readonly IModHelper helper;
    private readonly Navigation navigation;
    private readonly LazyThetaStar pathfinder = new();
    private readonly LocalDwa dwa = new();

    private readonly List<Point> currentWaypoints = new(32);
    private readonly List<Point> detourWaypoints = new(32);
    private int waypointIndex;
    private Point? cachedTargetTile;
    private bool cachedAllowDiagonal;
    private Point? cachedPermittedWarp;
    private int cachedGridVersion = -1;
    private Point? activeAvoidTile;
    private int avoidTileFramesRemaining;
    private int avoidRetryCooldown;

    private Vector2 progressAnchor;
    private float bestTargetDist = float.PositiveInfinity;
    private bool hasProgressSample;
    private int stalledFrames;
    private int nonEvadingNoProgressFrames;
    private int evadingStallFrames;
    private int evadingNoProgressFrames;
    private int unkillableEvadeFrames;
    private bool waitingAtUnkillableChoke;
    private int recoveryFramesRemaining;
    private int losMismatchFrames;

    // Reusable zero-GC BFS scratch buffers for large-blast safe-tile escape guidance.
    private int[] evadeBfsQueue = [];
    private int[] evadeBfsParent = [];
    private int[] evadeBfsVisitedStamp = [];
    private int evadeBfsStamp;

    internal MotionController(IModHelper helper)
        : this(helper, new Navigation(helper))
    {
    }

    internal MotionController(IModHelper helper, Navigation navigation)
    {
        this.helper = helper;
        this.navigation = navigation;
    }

    internal LazyThetaStar Pathfinder => pathfinder;
    internal LocalDwa Dwa => dwa;
    internal Navigation Navigation => navigation;
    internal IReadOnlyList<Point> CurrentWaypoints => currentWaypoints;
    internal int WaypointIndex => waypointIndex;
    internal DwaAction LastAction => dwa.LastAction;

    /// <summary>
    /// Returns a topology-cached exact 4-way <see cref="RouteMap"/> for planner stand/reachability queries.
    /// </summary>
    internal RouteMap GetRouteMap(GameLocation location, Farmer farmer, Point? origin = null, Point? permittedVolcanoWarp = null) =>
        navigation.Scan(location, farmer, origin, permittedVolcanoWarp);

    /// <summary>
    /// Fast tile-distance estimate supporting both 8-way any-angle and 4-way movement.
    /// </summary>
    internal double? EstimateDistanceTiles(GameLocation location, Farmer farmer, Point from, Point to,
        bool allowDiagonal, Point? permittedVolcanoWarp = null, RouteMap? fallbackRouteMap = null) =>
        pathfinder.EstimateDistanceTiles(location, farmer, from, to, allowDiagonal, permittedVolcanoWarp, fallbackRouteMap);

    /// <summary>
    /// Advances the farmer one tick toward <paramref name="targetTile"/> using Lazy Theta* + Local DWA
    /// and emits vanilla SMAPI directional movement key presses (1 key for cardinal, 2 keys for diagonal).
    /// </summary>
    internal MotionStatus MoveTowards(GameLocation location, Farmer farmer, Point targetTile,
        in DwaContext context, bool allowDiagonal, bool exactCenter = false)
    {
        if (!farmer.CanMove)
            return MotionStatus.Moving;

        if (cachedTargetTile != targetTile)
        {
            ResetStallTracking();
            currentWaypoints.Clear();
            waypointIndex = 0;
            activeAvoidTile = null;
            avoidTileFramesRemaining = 0;
            cachedTargetTile = targetTile;
        }

        if (avoidRetryCooldown > 0)
            avoidRetryCooldown--;
        if (avoidTileFramesRemaining > 0 && --avoidTileFramesRemaining == 0)
            activeAvoidTile = null;

        Point farmerTile = farmer.TilePoint;
        Point standing = farmer.StandingPixel;
        if (activeAvoidTile == farmerTile)
        {
            activeAvoidTile = null;
            avoidTileFramesRemaining = 0;
        }

        bool gridOk = pathfinder.EnsureGrid(location, farmer, context.PermittedVolcanoWarp);
        WalkabilityGrid? activeGrid = gridOk ? pathfinder.Grid : null;
        bool threatened = LocalDwa.IsPositionThreatened(farmer, in context, activeGrid);

        bool arrivedGeometrically = farmerTile == targetTile
            && (!exactCenter || Navigation.IsCentered(standing, targetTile));
        if (arrivedGeometrically && !threatened)
        {
            ResetProgress();
            return MotionStatus.Arrived;
        }

        bool inRecovery = recoveryFramesRemaining > 0;
        bool effectiveDiagonal = allowDiagonal && !inRecovery;

        if (!gridOk)
        {
            if (threatened)
                return StepEvasionOnly(location, farmer, in context, effectiveDiagonal, threatened, activeGrid);

            Stop();
            return MotionStatus.Blocked;
        }

        Vector2? waypointPixel;
        bool isFinalWaypoint;

        if (farmerTile == targetTile)
        {
            waypointPixel = Navigation.TileCenter(targetTile).ToVector2();
            isFinalWaypoint = true;
        }
        else
        {
            if (NeedsReplan(farmerTile, targetTile, effectiveDiagonal, context.PermittedVolcanoWarp))
            {
                Point? avoid = activeAvoidTile;
                bool found = pathfinder.FindPath(farmerTile, targetTile, effectiveDiagonal, currentWaypoints, avoid);

                if (!found && avoid.HasValue)
                {
                    // Temporary detour is no longer available (e.g. topology changed); fall back to direct path and wait safely.
                    activeAvoidTile = null;
                    avoidTileFramesRemaining = 0;
                    effectiveDiagonal = allowDiagonal && !inRecovery;
                    found = pathfinder.FindPath(farmerTile, targetTile, effectiveDiagonal, currentWaypoints);
                }

                if (!found)
                {
                    currentWaypoints.Clear();
                    waypointIndex = 0;
                    if (threatened)
                        return StepEvasionOnly(location, farmer, in context, effectiveDiagonal, threatened, activeGrid);

                    Stop();
                    return MotionStatus.Blocked;
                }

                waypointIndex = 0;
                losMismatchFrames = 0;
                cachedTargetTile = targetTile;
                cachedAllowDiagonal = effectiveDiagonal;
                cachedPermittedWarp = context.PermittedVolcanoWarp;
                cachedGridVersion = pathfinder.GridVersion;
            }

            if (unkillableEvadeFrames >= UnkillableDetourTriggerFrames && avoidRetryCooldown == 0)
            {
                TryRerouteAroundUnkillable(farmerTile, standing, targetTile, ref effectiveDiagonal, in context);
            }

            AdvanceWaypoints(farmerTile, standing, effectiveDiagonal);

            if (inRecovery && !Navigation.IsCentered(standing, farmerTile) && pathfinder.IsWalkable(farmerTile))
            {
                // First step of 4-way stall recovery: align back onto current tile center to clear any corner snag.
                waypointPixel = Navigation.TileCenter(farmerTile).ToVector2();
                isFinalWaypoint = false;
            }
            else if (waypointIndex < currentWaypoints.Count)
            {
                Point wpTile = currentWaypoints[waypointIndex];
                waypointPixel = Navigation.TileCenter(wpTile).ToVector2();
                isFinalWaypoint = waypointIndex == currentWaypoints.Count - 1 && wpTile == targetTile;
            }
            else
            {
                waypointPixel = Navigation.TileCenter(targetTile).ToVector2();
                isFinalWaypoint = true;
            }
        }

        bool mustStopAtGoal = isFinalWaypoint && exactCenter;
        if (threatened && TryFindBlastEscapeWaypoint(farmer, farmerTile, effectiveDiagonal, in context, out Vector2 escapeWaypoint))
        {
            waypointPixel = escapeWaypoint;
            mustStopAtGoal = false;
        }

        DwaContext effectiveContext = BuildEffectiveContext(location, farmer, in context,
            waypointPixel, targetTile, effectiveDiagonal, mustStopAtGoal, threatened, activeGrid);
        DwaResult result = dwa.Choose(in effectiveContext);

        if (recoveryFramesRemaining > 0)
            recoveryFramesRemaining--;

        if (result.Status == DwaStatus.Blocked)
        {
            Stop();
            return MotionStatus.Blocked;
        }

        if (result.Status == DwaStatus.Arrived)
        {
            ResetProgress();
            return MotionStatus.Arrived;
        }

        // Track net displacement from anchor and monotone goal approach for stall/oscillation detection.
        bool hasNearbyUnkillable = HasNearbyUnkillableMonster(standing, in context);
        MotionStatus? stallStatus = UpdateStallTracking(standing, farmerTile, targetTile, result.Status, hasNearbyUnkillable);
        if (stallStatus is MotionStatus failed)
            return failed;

        if (!result.Action.IsZero && !EmitDirectionKeys(result.Action))
        {
            Stop();
            return MotionStatus.Blocked;
        }

        return result.Status == DwaStatus.Evading ? MotionStatus.Evading : MotionStatus.Moving;
    }

    /// <summary>
    /// Runs a pure hazard-evasion DWA tick without a pathfinding goal (useful when holding position or trapped).
    /// </summary>
    internal MotionStatus Evade(GameLocation location, Farmer farmer, in DwaContext context, bool allowDiagonal)
    {
        if (!farmer.CanMove)
            return MotionStatus.Moving;

        bool gridOk = pathfinder.EnsureGrid(location, farmer, context.PermittedVolcanoWarp);
        WalkabilityGrid? activeGrid = gridOk ? pathfinder.Grid : null;
        bool threatened = context.StandingThreatened ?? LocalDwa.IsPositionThreatened(farmer, in context, activeGrid);
        return StepEvasionOnly(location, farmer, in context, allowDiagonal, threatened, activeGrid);
    }

    /// <summary>
    /// Temporarily pauses movement output and resets DWA hysteresis while a hard reflex owns the tick,
    /// preserving stall timers, active waypoints, and <see cref="activeAvoidTile"/>.
    /// </summary>
    internal void PauseForReflex()
    {
        dwa.Reset();
    }

    /// <summary>
    /// Resets active path, DWA hysteresis, and stall state. SMAPI automatically releases unrenewed presses on the next tick.
    /// </summary>
    internal void Stop()
    {
        currentWaypoints.Clear();
        waypointIndex = 0;
        cachedTargetTile = null;
        cachedAllowDiagonal = false;
        cachedPermittedWarp = null;
        activeAvoidTile = null;
        avoidTileFramesRemaining = 0;
        ResetStallTracking();
        dwa.Reset();
    }

    /// <summary>
    /// Invalidates cached walkability grids and route maps after terrain/topology changes (explosions, broken rocks, floor change).
    /// </summary>
    internal void InvalidateCache()
    {
        pathfinder.InvalidateCache();
        navigation.InvalidateTopologyCache();
        currentWaypoints.Clear();
        waypointIndex = 0;
        activeAvoidTile = null;
        avoidTileFramesRemaining = 0;
        cachedGridVersion = -1;
    }

    private MotionStatus StepEvasionOnly(GameLocation location, Farmer farmer, in DwaContext context,
        bool allowDiagonal, bool standingThreatened, WalkabilityGrid? activeGrid)
    {
        Vector2? escapeWaypoint = null;
        if (standingThreatened && activeGrid is not null
            && TryFindBlastEscapeWaypoint(farmer, farmer.TilePoint, allowDiagonal, in context, out Vector2 foundWaypoint))
        {
            escapeWaypoint = foundWaypoint;
        }

        DwaContext evadeContext = BuildEffectiveContext(location, farmer, in context,
            waypointPixel: escapeWaypoint, finalTile: null, allowDiagonal, mustStopAtGoal: false,
            standingThreatened, activeGrid);
        DwaResult result = dwa.Choose(in evadeContext);

        if (result.Status == DwaStatus.Blocked)
            return MotionStatus.Blocked;

        if (!result.Action.IsZero && !EmitDirectionKeys(result.Action))
            return MotionStatus.Blocked;

        return result.Status == DwaStatus.Evading ? MotionStatus.Evading : MotionStatus.Moving;
    }

    /// <summary>
    /// When the farmer is standing inside an un-tankable blast zone (e.g. Mega Bomb near a wall),
    /// runs a bounded zero-GC BFS over the shared <see cref="WalkabilityGrid"/> to locate the nearest
    /// blast-free walkable tile and returns a clear LOS/first-step guide waypoint for LocalDwa.
    /// </summary>
    private bool TryFindBlastEscapeWaypoint(Farmer farmer, Point farmerTile, bool allowDiagonal,
        in DwaContext context, out Vector2 escapeWaypoint)
    {
        escapeWaypoint = default;
        if (!pathfinder.HasGrid || context.ActiveBlasts.Length == 0)
            return false;

        Rectangle farmerBox = farmer.GetBoundingBox();
        if (!LocalDwa.IsInsideUntankableBlast(farmerBox, context.ActiveBlasts))
            return false;

        WalkabilityGrid grid = pathfinder.Grid;
        int w = grid.Width;
        int h = grid.Height;
        if ((uint)farmerTile.X >= (uint)w || (uint)farmerTile.Y >= (uint)h)
            return false;

        int total = w * h;
        if (evadeBfsQueue.Length < total)
        {
            evadeBfsQueue = new int[total];
            evadeBfsParent = new int[total];
            evadeBfsVisitedStamp = new int[total];
            evadeBfsStamp = 0;
        }

        if (++evadeBfsStamp == int.MaxValue)
        {
            Array.Clear(evadeBfsVisitedStamp, 0, evadeBfsVisitedStamp.Length);
            evadeBfsStamp = 1;
        }
        int stamp = evadeBfsStamp;

        bool[] walkable = grid.WalkableArray;
        byte[] orthoEdges = grid.OrthoEdgesArray;
        int permittedWarpIdx = grid.PermittedWarpIdx;
        Point standing = farmer.StandingPixel;
        int boxOffsetX = farmerBox.X - standing.X;
        int boxOffsetY = farmerBox.Y - standing.Y;
        int boxW = farmerBox.Width;
        int boxH = farmerBox.Height;
        ReadOnlySpan<Rectangle> obstacles = context.CharacterObstacles.Length > 0
            ? context.CharacterObstacles
            : grid.CharacterObstacles;

        int startIdx = farmerTile.Y * w + farmerTile.X;
        int head = 0;
        int tail = 0;
        evadeBfsVisitedStamp[startIdx] = stamp;
        evadeBfsParent[startIdx] = startIdx;
        evadeBfsQueue[tail++] = startIdx;

        bool startWalkable = walkable[startIdx];
        int foundIdx = -1;
        int expansions = 0;

        while (head < tail && expansions < BlastEscapeMaxExpansions)
        {
            int cur = evadeBfsQueue[head++];
            expansions++;

            if (cur != startIdx && cur != permittedWarpIdx)
            {
                int cy = cur / w;
                int cx = cur - cy * w;
                Point center = Navigation.TileCenter(new Point(cx, cy));
                Rectangle tileBox = new(center.X + boxOffsetX, center.Y + boxOffsetY, boxW, boxH);

                if (!LocalDwa.IsInsideUntankableBlast(tileBox, context.ActiveBlasts)
                    && !BoxBlockedByObstacles(tileBox, obstacles))
                {
                    foundIdx = cur;
                    break;
                }
            }

            if (cur == permittedWarpIdx && cur != startIdx)
                continue;

            int curY = cur / w;
            int curX = cur - curY * w;
            byte edges = orthoEdges[cur];
            bool leavingObstructedStart = cur == startIdx && (!startWalkable || cur == permittedWarpIdx);

            for (int d = 0; d < 4; d++)
            {
                int nx = curX + WalkabilityGrid.OrthoDx[d];
                int ny = curY + WalkabilityGrid.OrthoDy[d];
                if ((uint)nx >= (uint)w || (uint)ny >= (uint)h)
                    continue;

                int nb = ny * w + nx;
                if (evadeBfsVisitedStamp[nb] == stamp)
                    continue;

                if (leavingObstructedStart)
                {
                    if (!walkable[nb])
                        continue;
                }
                else if ((edges & WalkabilityGrid.OrthoMask[d]) == 0)
                {
                    continue;
                }

                evadeBfsVisitedStamp[nb] = stamp;
                evadeBfsParent[nb] = cur;
                evadeBfsQueue[tail++] = nb;
            }
        }

        if (foundIdx < 0)
            return false;

        // Walk back from the safe tile to pick the farthest tile along the escape path with clear LOS
        // (or the immediate first ortho step in 4-way mode) so DWA never pushes into a wall corner.
        int guideIdx = foundIdx;
        int curNode = foundIdx;
        int firstStepIdx = foundIdx;
        int guard = BlastEscapeMaxExpansions + 1;
        bool foundLos = false;

        while (curNode != startIdx && --guard > 0)
        {
            int py = curNode / w;
            int px = curNode - py * w;
            if (allowDiagonal && !foundLos && pathfinder.HasLineOfSight(farmerTile, new Point(px, py)))
            {
                guideIdx = curNode;
                foundLos = true;
            }

            int parent = evadeBfsParent[curNode];
            if (parent == startIdx)
            {
                firstStepIdx = curNode;
                break;
            }
            curNode = parent;
        }

        if (!allowDiagonal || !foundLos)
            guideIdx = firstStepIdx;

        int gy = guideIdx / w;
        int gx = guideIdx - gy * w;
        escapeWaypoint = Navigation.TileCenter(new Point(gx, gy)).ToVector2();
        return true;
    }

    private static bool BoxBlockedByObstacles(Rectangle box, ReadOnlySpan<Rectangle> obstacles)
    {
        for (int i = 0; i < obstacles.Length; i++)
        {
            if (obstacles[i].Intersects(box))
                return true;
        }

        return false;
    }

    private bool NeedsReplan(Point farmerTile, Point targetTile, bool allowDiagonal, Point? permittedWarp)
    {
        if (cachedTargetTile != targetTile
            || cachedAllowDiagonal != allowDiagonal
            || cachedPermittedWarp != permittedWarp
            || cachedGridVersion != pathfinder.GridVersion
            || currentWaypoints.Count == 0
            || waypointIndex >= currentWaypoints.Count)
        {
            losMismatchFrames = 0;
            return true;
        }

        Point currentWp = currentWaypoints[waypointIndex];
        if (farmerTile == currentWp)
        {
            losMismatchFrames = 0;
            return false;
        }

        if (allowDiagonal)
        {
            if (pathfinder.HasLineOfSight(farmerTile, currentWp, activeAvoidTile))
            {
                losMismatchFrames = 0;
                return false;
            }

            if (waypointIndex + 1 < currentWaypoints.Count
                && pathfinder.HasLineOfSight(farmerTile, currentWaypoints[waypointIndex + 1], activeAvoidTile))
            {
                losMismatchFrames = 0;
                return false;
            }

            // Tolerate brief 1-tile 8-way staircase grazing when an adjacent ortho tile still has LOS to currentWp;
            // immediately replan if evasion pushed us completely behind an obstacle.
            if (HasOrthoNeighborWithLos(farmerTile, currentWp))
                return ++losMismatchFrames >= LosMismatchReplanFrames;

            losMismatchFrames = 0;
            return true;
        }
        else
        {
            // In 4-way mode each waypoint is 1 orthogonal step away unless farmer drifted during evasion.
            int manhattan = Math.Abs(farmerTile.X - currentWp.X) + Math.Abs(farmerTile.Y - currentWp.Y);
            if (manhattan > 1)
                return true;
        }

        return false;
    }

    private bool HasOrthoNeighborWithLos(Point farmerTile, Point targetWp)
    {
        WalkabilityGrid grid = pathfinder.Grid;
        byte edges = grid.GetOrthoEdges(farmerTile.X, farmerTile.Y);
        for (int d = 0; d < 4; d++)
        {
            if ((edges & WalkabilityGrid.OrthoMask[d]) == 0)
                continue;

            Point nb = new(farmerTile.X + WalkabilityGrid.OrthoDx[d], farmerTile.Y + WalkabilityGrid.OrthoDy[d]);
            if (pathfinder.HasLineOfSight(nb, targetWp, activeAvoidTile))
                return true;
        }

        return false;
    }

    private void AdvanceWaypoints(Point farmerTile, Point standing, bool allowDiagonal)
    {
        Vector2 standingVec = standing.ToVector2();

        while (waypointIndex < currentWaypoints.Count - 1)
        {
            Point wp = currentWaypoints[waypointIndex];
            Point nextWp = currentWaypoints[waypointIndex + 1];
            Point wpCenter = Navigation.TileCenter(wp);
            float distSq = Vector2.DistanceSquared(standingVec, wpCenter.ToVector2());

            if (!allowDiagonal)
            {
                if (farmerTile != wp)
                    break;

                // Allow continuous straight motion without full stop-centering; require centering before a 90-degree turn.
                bool straightThrough = waypointIndex > 0
                    && (nextWp - wp) == (wp - currentWaypoints[waypointIndex - 1]);
                if (straightThrough || Navigation.IsCentered(standing, wp))
                {
                    waypointIndex++;
                    losMismatchFrames = 0;
                    continue;
                }

                break;
            }

            if (farmerTile == wp && distSq <= WaypointAdvancePixels * WaypointAdvancePixels)
            {
                waypointIndex++;
                losMismatchFrames = 0;
                continue;
            }

            if (distSq <= WaypointLosAdvancePixels * WaypointLosAdvancePixels
                && pathfinder.HasLineOfSight(farmerTile, nextWp, activeAvoidTile))
            {
                waypointIndex++;
                losMismatchFrames = 0;
                continue;
            }

            break;
        }
    }

    private void TryRerouteAroundUnkillable(
        Point farmerTile,
        Point standing,
        Point targetTile,
        ref bool effectiveDiagonal,
        in DwaContext context)
    {
        Vector2? activeWpPixel = waypointIndex < currentWaypoints.Count
            ? Navigation.TileCenter(currentWaypoints[waypointIndex]).ToVector2()
            : Navigation.TileCenter(targetTile).ToVector2();

        Point? blockingTile = TryFindBlockingUnkillableTile(farmerTile, standing, activeWpPixel, in context);
        if (blockingTile is not Point avoid)
        {
            avoidRetryCooldown = AvoidRetryCooldownFrames;
            return;
        }

        bool detourDiagonal = effectiveDiagonal;
        bool detourFound = pathfinder.FindPath(farmerTile, targetTile, detourDiagonal, detourWaypoints, avoid);

        if (detourFound && detourWaypoints.Count > 0)
        {
            currentWaypoints.Clear();
            currentWaypoints.AddRange(detourWaypoints);
            waypointIndex = 0;
            losMismatchFrames = 0;
            effectiveDiagonal = detourDiagonal;
            cachedTargetTile = targetTile;
            cachedAllowDiagonal = detourDiagonal;
            cachedPermittedWarp = context.PermittedVolcanoWarp;
            cachedGridVersion = pathfinder.GridVersion;
            activeAvoidTile = avoid;
            avoidTileFramesRemaining = AvoidTileDurationFrames;
            avoidRetryCooldown = AvoidRetryCooldownFrames;
            unkillableEvadeFrames = 0;
            waitingAtUnkillableChoke = false;
        }
        else
        {
            // True 1-tile choke point with no alternate route: keep waiting safely near the corridor mouth.
            avoidRetryCooldown = NoDetourRetryCooldownFrames;
            waitingAtUnkillableChoke = true;
        }
    }

    private Point? TryFindBlockingUnkillableTile(
        Point farmerTile,
        Point standing,
        Vector2? waypointPixel,
        in DwaContext context)
    {
        ReadOnlySpan<MonsterHazard> monsters = context.Monsters;
        if (monsters.Length == 0)
            return null;

        Vector2 farmerPos = standing.ToVector2();
        Vector2 forwardDir = Vector2.Zero;
        bool hasForward = false;
        if (waypointPixel is Vector2 wp)
        {
            Vector2 delta = wp - farmerPos;
            float lenSq = delta.LengthSquared();
            if (lenSq > 1f)
            {
                forwardDir = delta / MathF.Sqrt(lenSq);
                hasForward = true;
            }
        }

        Point? bestTile = null;
        float bestScore = float.PositiveInfinity;

        for (int i = 0; i < monsters.Length; i++)
        {
            ref readonly MonsterHazard m = ref monsters[i];
            if (!((m.IsArmoredBug && !context.HasBugKiller) || m.IsSpiker))
                continue;

            Vector2 mCenter = new(m.BoundingBox.Center.X, m.BoundingBox.Center.Y);
            Vector2 toMonster = mCenter - farmerPos;
            float distSq = toMonster.LengthSquared();
            if (distSq > 288f * 288f)
                continue;

            float dist = MathF.Sqrt(distSq);
            float forwardDot = hasForward ? Vector2.Dot(toMonster, forwardDir) : dist;
            if (hasForward && forwardDot < -48f && dist > 112f)
                continue;

            Point candidate = ResolveWalkableAvoidTile(in m, farmerTile);
            if (candidate == farmerTile || !pathfinder.IsWalkable(candidate))
                continue;

            float score = dist - (hasForward ? MathF.Max(0f, forwardDot) * 0.35f : 0f);
            if (score < bestScore)
            {
                bestScore = score;
                bestTile = candidate;
            }
        }

        return bestTile;
    }

    private Point ResolveWalkableAvoidTile(in MonsterHazard monster, Point farmerTile)
    {
        Point currentTile = PixelToTile(monster.BoundingBox.Center);
        if (currentTile != farmerTile && pathfinder.IsWalkable(currentTile))
            return currentTile;

        if (monster.VelocityPerTick != Vector2.Zero)
        {
            Point projectedPixel = new(
                monster.BoundingBox.Center.X + (int)MathF.Round(monster.VelocityPerTick.X * 6f),
                monster.BoundingBox.Center.Y + (int)MathF.Round(monster.VelocityPerTick.Y * 6f));
            Point projectedTile = PixelToTile(projectedPixel);
            if (projectedTile != farmerTile && pathfinder.IsWalkable(projectedTile))
                return projectedTile;
        }

        if (waypointIndex < currentWaypoints.Count)
        {
            Point nextWp = currentWaypoints[waypointIndex];
            if (nextWp != farmerTile
                && Math.Abs(nextWp.X - currentTile.X) <= 1
                && Math.Abs(nextWp.Y - currentTile.Y) <= 1
                && pathfinder.IsWalkable(nextWp))
            {
                return nextWp;
            }
        }

        return currentTile;
    }

    private static bool HasNearbyUnkillableMonster(Point standing, in DwaContext context)
    {
        ReadOnlySpan<MonsterHazard> monsters = context.Monsters;
        if (monsters.Length == 0)
            return false;

        Vector2 farmerPos = standing.ToVector2();
        for (int i = 0; i < monsters.Length; i++)
        {
            ref readonly MonsterHazard m = ref monsters[i];
            if (!((m.IsArmoredBug && !context.HasBugKiller) || m.IsSpiker))
                continue;

            Vector2 mCenter = new(m.BoundingBox.Center.X, m.BoundingBox.Center.Y);
            if (Vector2.DistanceSquared(farmerPos, mCenter) <= 288f * 288f)
                return true;
        }

        return false;
    }

    private static Point PixelToTile(Point pixel) =>
        new(pixel.X >= 0 ? pixel.X / 64 : (pixel.X - 63) / 64,
            pixel.Y >= 0 ? pixel.Y / 64 : (pixel.Y - 63) / 64);

    private MotionStatus? UpdateStallTracking(
        Point standing,
        Point farmerTile,
        Point targetTile,
        DwaStatus dwaStatus,
        bool hasNearbyUnkillable)
    {
        Vector2 currentPos = standing.ToVector2();
        float distToTarget = ComputeRemainingPathDistance(currentPos, targetTile);

        if (!hasProgressSample)
        {
            progressAnchor = currentPos;
            bestTargetDist = distToTarget;
            hasProgressSample = true;
            stalledFrames = 0;
            nonEvadingNoProgressFrames = 0;
            evadingStallFrames = 0;
            evadingNoProgressFrames = 0;
            unkillableEvadeFrames = 0;
            waitingAtUnkillableChoke = false;
            return null;
        }

        bool movedFromAnchor = Vector2.DistanceSquared(currentPos, progressAnchor) >= AnchorProgressPixels * AnchorProgressPixels;
        bool closerToTarget = distToTarget <= bestTargetDist - GoalProgressPixels;

        if (closerToTarget)
        {
            bestTargetDist = distToTarget;
            nonEvadingNoProgressFrames = 0;
            evadingNoProgressFrames = 0;
            unkillableEvadeFrames = 0;
            waitingAtUnkillableChoke = false;
        }
        else
        {
            if (dwaStatus == DwaStatus.Evading && hasNearbyUnkillable)
            {
                unkillableEvadeFrames++;
            }
            else if (!hasNearbyUnkillable)
            {
                unkillableEvadeFrames = 0;
                waitingAtUnkillableChoke = false;
            }
            else if (unkillableEvadeFrames > 0)
            {
                unkillableEvadeFrames--;
            }

            if (dwaStatus == DwaStatus.Evading)
                evadingNoProgressFrames++;
            else
                nonEvadingNoProgressFrames++;
        }

        int evadeNoProgressLimit = waitingAtUnkillableChoke || hasNearbyUnkillable
            ? UnkillableWaitTimeoutFrames
            : EvadingNoProgressTimeoutFrames;

        if (movedFromAnchor || closerToTarget)
        {
            progressAnchor = currentPos;
            stalledFrames = 0;
            evadingStallFrames = 0;
            if (recoveryFramesRemaining > 0 && Navigation.IsCentered(standing, farmerTile))
                recoveryFramesRemaining = 0;

            if (nonEvadingNoProgressFrames >= NonEvadingTimeoutFrames
                || evadingNoProgressFrames >= evadeNoProgressLimit)
            {
                Stop();
                return MotionStatus.TimedOut;
            }

            return null;
        }

        if (dwaStatus == DwaStatus.Evading)
        {
            int evadeLimit = waitingAtUnkillableChoke || hasNearbyUnkillable
                ? UnkillableWaitTimeoutFrames
                : EvadingTimeoutFrames;
            if (++evadingStallFrames == FallbackCenterStallFrames * 2 && !waitingAtUnkillableChoke)
            {
                recoveryFramesRemaining = RecoveryDurationFrames;
                currentWaypoints.Clear();
                waypointIndex = 0;
                cachedAllowDiagonal = false;
            }
            if (evadingStallFrames >= evadeLimit
                || evadingNoProgressFrames >= evadeNoProgressLimit)
            {
                Stop();
                return MotionStatus.TimedOut;
            }
            return null;
        }

        stalledFrames++;
        if (stalledFrames == FallbackCenterStallFrames)
        {
            // ~18 frames without net progress: drop to 4-way exact centering recovery and force fresh 4-way path.
            recoveryFramesRemaining = RecoveryDurationFrames;
            currentWaypoints.Clear();
            waypointIndex = 0;
            cachedAllowDiagonal = false;
        }
        else if (stalledFrames >= BlockedStallFrames)
        {
            Stop();
            return dwaStatus == DwaStatus.Blocked ? MotionStatus.Blocked : MotionStatus.TimedOut;
        }

        if (nonEvadingNoProgressFrames >= NonEvadingTimeoutFrames)
        {
            Stop();
            return MotionStatus.TimedOut;
        }

        return null;
    }

    private float ComputeRemainingPathDistance(Vector2 currentPos, Point targetTile)
    {
        if (currentWaypoints.Count == 0 || waypointIndex >= currentWaypoints.Count)
            return Vector2.Distance(currentPos, Navigation.TileCenter(targetTile).ToVector2());

        Vector2 prev = Navigation.TileCenter(currentWaypoints[waypointIndex]).ToVector2();
        float total = Vector2.Distance(currentPos, prev);
        for (int i = waypointIndex + 1; i < currentWaypoints.Count; i++)
        {
            Vector2 next = Navigation.TileCenter(currentWaypoints[i]).ToVector2();
            total += Vector2.Distance(prev, next);
            prev = next;
        }

        return total;
    }

    private void ResetProgress()
    {
        currentWaypoints.Clear();
        waypointIndex = 0;
        activeAvoidTile = null;
        avoidTileFramesRemaining = 0;
        ResetStallTracking();
        dwa.Reset();
    }

    private void ResetStallTracking()
    {
        hasProgressSample = false;
        bestTargetDist = float.PositiveInfinity;
        stalledFrames = 0;
        nonEvadingNoProgressFrames = 0;
        evadingStallFrames = 0;
        evadingNoProgressFrames = 0;
        unkillableEvadeFrames = 0;
        waitingAtUnkillableChoke = false;
        avoidRetryCooldown = 0;
        recoveryFramesRemaining = 0;
        losMismatchFrames = 0;
    }

    private static DwaContext BuildEffectiveContext(
        GameLocation location,
        Farmer farmer,
        in DwaContext source,
        Vector2? waypointPixel,
        Point? finalTile,
        bool allowDiagonal,
        bool mustStopAtGoal,
        bool? standingThreatened,
        WalkabilityGrid? grid) =>
        new()
        {
            Location = location,
            Farmer = farmer,
            WaypointPixel = waypointPixel,
            FinalTile = finalTile,
            AllowDiagonal = allowDiagonal,
            MustStopAtGoal = mustStopAtGoal,
            ActiveBlasts = source.ActiveBlasts,
            Monsters = source.Monsters,
            Projectiles = source.Projectiles,
            ProjectileDangerBoxes = source.ProjectileDangerBoxes,
            LootHints = source.LootHints,
            PermittedVolcanoWarp = source.PermittedVolcanoWarp,
            HasBugKiller = source.HasBugKiller,
            CharacterObstacles = source.CharacterObstacles,
            Grid = grid ?? source.Grid,
            StandingThreatened = standingThreatened ?? source.StandingThreatened
        };

    private bool EmitDirectionKeys(DwaAction action)
    {
        bool pressedAny = false;
        bool ok = true;

        if (action.Dx != 0)
        {
            InputButton[] horiz = action.Dx < 0 ? Game1.options.moveLeftButton : Game1.options.moveRightButton;
            bool pressed = PressFirstBinding(horiz);
            pressedAny |= pressed;
            ok &= pressed;
        }

        if (action.Dy != 0)
        {
            InputButton[] vert = action.Dy < 0 ? Game1.options.moveUpButton : Game1.options.moveDownButton;
            bool pressed = PressFirstBinding(vert);
            pressedAny |= pressed;
            ok &= pressed;
        }

        return ok && pressedAny;
    }

    private bool PressFirstBinding(InputButton[] bindings)
    {
        for (int i = 0; i < bindings.Length; i++)
        {
            SButton button = bindings[i].ToSButton();
            if (button != SButton.None)
            {
                helper.Input.Press(button);
                return true;
            }
        }

        return false;
    }
}
