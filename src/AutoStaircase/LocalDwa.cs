using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using Microsoft.Xna.Framework;
using StardewValley;
using StardewValley.Locations;
using StardewValley.Monsters;

namespace AutoStaircase;

internal readonly record struct DwaAction(sbyte Dx, sbyte Dy)
{
    internal static readonly DwaAction None = new(0, 0);
    internal bool IsZero => Dx == 0 && Dy == 0;
    internal bool IsDiagonal => Dx != 0 && Dy != 0;
}

internal enum DwaStatus
{
    Moving,
    Arrived,
    Evading,
    Blocked
}

internal readonly record struct DwaResult(DwaAction Action, DwaStatus Status, float Score);

/// <summary>
/// Active bomb or explosive hazard evaluated in <see cref="LocalDwa"/>.
/// For Stardew's square blast damage box of tile radius R, use <see cref="FromTile"/>
/// where <see cref="BlastRadiusPixels"/> is <c>(R + 0.5f) * 64f</c>.
/// </summary>
internal readonly record struct ActiveBlastHazard(
    Vector2 CenterPixel,
    float BlastRadiusPixels,
    float RemainingSeconds,
    int Damage,
    bool CanTank)
{
    internal static ActiveBlastHazard FromTile(Point centerTile, int radiusTiles, float remainingSeconds, int damage, bool canTank) =>
        new(Navigation.TileCenter(centerTile).ToVector2(), (radiusTiles + 0.5f) * 64f, remainingSeconds, damage, canTank);
}

/// <summary>
/// Dynamic monster hazard with screen-space velocity (+X right, +Y down) in pixels per tick.
/// </summary>
internal readonly record struct MonsterHazard(
    Rectangle BoundingBox,
    Vector2 VelocityPerTick,
    bool IsArmoredBug,
    bool IsSpiker,
    int Damage,
    bool IsFlying = false)
{
    internal static MonsterHazard FromMonster(Monster monster)
    {
        // Native Stardew monster yVelocity is inverted (+Y up); convert to screen space (+Y down).
        Vector2 velocity = new(monster.xVelocity, -monster.yVelocity);
        if (velocity == Vector2.Zero && !monster.isGlider.Value && monster.isMoving())
        {
            int facing = monster.FacingDirection;
            if ((uint)facing < (uint)Navigation.Directions.Length)
                velocity = Navigation.Directions[facing].ToVector2() * (monster.speed + monster.addedSpeed);
        }

        // Bugs and Spikers bounce off walls along fixed patrol paths rather than flying through walls.
        bool isFlying = monster.isGlider.Value && monster is not Bug && monster is not Spiker;

        return new MonsterHazard(
            monster.GetBoundingBox(),
            velocity,
            IsArmoredBug: monster is Bug bug && bug.isArmoredBug.Value,
            IsSpiker: monster is Spiker,
            Damage: monster.DamageToFarmer,
            IsFlying: isFlying);
    }
}

/// <summary>
/// Nearby collectible drop hint for opportunistic magnetic arc-pulling.
/// </summary>
internal readonly record struct LootPullHint(
    Vector2 Position,
    float Value,
    float MagneticRadius,
    bool IsPulling = false);

/// <summary>
/// Stack-only, zero-allocation input context for a single 60 FPS <see cref="LocalDwa.Choose"/> evaluation.
/// </summary>
internal readonly ref struct DwaContext
{
    public GameLocation Location { get; init; }
    public Farmer Farmer { get; init; }
    public Vector2? WaypointPixel { get; init; }
    public Point? FinalTile { get; init; }
    public bool AllowDiagonal { get; init; }
    public bool MustStopAtGoal { get; init; }
    public ReadOnlySpan<ActiveBlastHazard> ActiveBlasts { get; init; }
    public ReadOnlySpan<MonsterHazard> Monsters { get; init; }
    public ProjectileDefense? Projectiles { get; init; }
    public ReadOnlySpan<Rectangle> ProjectileDangerBoxes { get; init; }
    public ReadOnlySpan<LootPullHint> LootHints { get; init; }
    public Point? PermittedVolcanoWarp { get; init; }
    public bool HasBugKiller { get; init; }
    public ReadOnlySpan<Rectangle> CharacterObstacles { get; init; }
    public WalkabilityGrid? Grid { get; init; }
    public bool? StandingThreatened { get; init; }
}

/// <summary>
/// 60 FPS unified 9-action Dynamic Window Approach (DWA) local motion controller.
/// Zero heap allocations per frame; fuses waypoint progress, anti-corner-snagging collision probes,
/// bomb countdown risk fields, monster velocity extrapolation, projectile evasion, and magnetic loot pull.
/// </summary>
internal sealed class LocalDwa
{
    private const int TileSize = 64;
    private const float DiagonalScale = 0.70710678f;
    private const float BlastSafetyMarginPixels = 8f;
    private const float GoalArrivalPixels = 7f;

    // 3 forward rollout horizons: 4 ticks (~0.067s), 10 ticks (~0.167s), 18 ticks (~0.300s).
    private static readonly int[] LookaheadTicks = [4, 10, 18];
    private static readonly float[] StepWeights = [0.45f, 0.35f, 0.20f];

    private static readonly DwaAction[] Actions =
    [
        new(0, 0),   // None
        new(0, -1),  // N
        new(1, -1),  // NE
        new(1, 0),   // E
        new(1, 1),   // SE
        new(0, 1),   // S
        new(-1, 1),  // SW
        new(-1, 0),  // W
        new(-1, -1), // NW
    ];

    // Scoring weights calibrated so: Lethal/Unacceptable Hazards >> Goal Progress & Smoothness > Opportunistic Loot.
    private const float WaypointProgressWeight = 2.2f;
    private const float HysteresisBonus = 4.5f;
    private const float SmoothTurnBonus = 1.5f;
    private const float ReversalPenalty = -3.0f;
    private const float DiagonalScrapePenalty = -28f;
    private const float ImmediateWallClipPenalty = -35f;
    private const float MidLookaheadWallPenalty = -18f;
    private const float FarLookaheadWallPenalty = -8f;
    private const float StopAtGoalBonus = 36f;
    private const float IdleOffGoalPenalty = -75f;
    private const float OneTickApproachWeight = 1.0f;

    private const float BlastInsidePenalty = -480f;
    private const float BlastEnterUnexposedPenalty = -1300f;
    private const float BlastEscapeBonus = 920f;
    private const float BlastEdgeGradientWeight = 18f;

    private const float UnkillableHazardPenalty = -1800f;
    private const float UnkillableBufferPenalty = -220f;
    private const int UnkillableBugInflate = 4;
    private const int UnkillableSpikerInflate = 5;
    private const int HostileMonsterInflate = 6;
    private const int ThreatCheckUnkillableTicks = 6;
    private const int ThreatCheckHostileTicks = 10;
    private const int HostileMaxExtrapTicks = 15;
    private const int UnkillableBufferPixels = 10;
    private const float ZeroActionBufferScale = 0.08f;
    private const float SafeWaitBonus = 20f;
    private const float MonsterContactPenalty = -620f;
    private const float MonsterBufferPenalty = -85f;

    private const float ProjectileBoxPenalty = -1250f;
    private const float ProjectileDefensePenalty = -1250f;
    private const float MaxProjectilePenalty = -1500f;
    private const float ProjectileSidestepBonus = 320f;

    private const float SevereHazardThreshold = -180f;

    private readonly List<Rectangle> obstacleBuffer = new(16);
    private DwaAction lastAction = DwaAction.None;

    internal DwaAction LastAction => lastAction;

    internal void Reset() => lastAction = DwaAction.None;

    /// <summary>
    /// Returns whether <paramref name="box"/> currently overlaps any un-tankable active blast hazard.
    /// </summary>
    internal static bool IsInsideUntankableBlast(Rectangle box, ReadOnlySpan<ActiveBlastHazard> blasts)
    {
        for (int i = 0; i < blasts.Length; i++)
        {
            ref readonly ActiveBlastHazard blast = ref blasts[i];
            if (!blast.CanTank && blast.Damage > 0 && BlastPenetration(box, in blast) > 0f)
                return true;
        }

        return false;
    }

    /// <summary>
    /// Evaluates whether the farmer's current position is exposed to an imminent un-tankable blast,
    /// projectile, armored bug, spiker, or close hostile monster.
    /// </summary>
    internal static bool IsPositionThreatened(in DwaContext context) =>
        IsPositionThreatened(context.Farmer, in context, context.Grid);

    internal static bool IsPositionThreatened(Farmer farmer, in DwaContext context) =>
        IsPositionThreatened(farmer, in context, context.Grid);

    internal static bool IsPositionThreatened(Farmer farmer, in DwaContext context, WalkabilityGrid? grid)
    {
        Rectangle currentBox = farmer.GetBoundingBox();

        if (IsInsideUntankableBlast(currentBox, context.ActiveBlasts))
            return true;

        ReadOnlySpan<Rectangle> projBoxes = context.ProjectileDangerBoxes;
        for (int i = 0; i < projBoxes.Length; i++)
        {
            if (!projBoxes[i].IsEmpty && projBoxes[i].Intersects(currentBox))
                return true;
        }

        if (context.Projectiles is not null && context.Projectiles.FirstHit8Way(currentBox, Vector2.Zero, maxTick: 24) > 0)
            return true;

        WalkabilityGrid? activeGrid = grid is not null && grid.HasGrid ? grid : null;
        ReadOnlySpan<MonsterHazard> monsters = context.Monsters;
        for (int i = 0; i < monsters.Length; i++)
        {
            ref readonly MonsterHazard m = ref monsters[i];
            bool unkillable = (m.IsArmoredBug && !context.HasBugKiller) || m.IsSpiker;
            if (unkillable)
            {
                int inflate = GetMonsterInflate(in m, unkillable: true);
                Rectangle swept = SweptMonsterBox(in m, ThreatCheckUnkillableTicks, inflate, activeGrid);
                if (swept.Intersects(currentBox))
                    return true;
            }
            else if (m.Damage > 0)
            {
                Rectangle near = SweptMonsterBox(in m, ThreatCheckHostileTicks, HostileMonsterInflate, activeGrid);
                if (near.Intersects(currentBox))
                    return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Evaluates the 9 discrete Stardew movement inputs (or 5 when <c>AllowDiagonal</c> is false) and selects
    /// the highest-scoring collision-free action.
    /// </summary>
    internal DwaResult Choose(in DwaContext context)
    {
        GameLocation location = context.Location;
        Farmer farmer = context.Farmer;
        Rectangle baseBox = farmer.GetBoundingBox();
        Vector2 startCenter = new(baseBox.Center.X, baseBox.Center.Y);
        float speed = farmer.getMovementSpeed();
        if (farmer.movementDirections.Count > 1)
            speed /= 0.707f;

        bool hasWaypoint = context.WaypointPixel.HasValue;
        Vector2 waypoint = context.WaypointPixel.GetValueOrDefault();
        float initialWaypointDist = hasWaypoint ? Vector2.Distance(startCenter, waypoint) : 0f;
        bool atGoalNow = hasWaypoint && initialWaypointDist <= GoalArrivalPixels;
        WalkabilityGrid? grid = context.Grid;
        WalkabilityGrid? activeGrid = grid is not null && grid.HasGrid ? grid : null;
        bool standingThreatened = context.StandingThreatened ?? IsPositionThreatened(farmer, in context, activeGrid);

        if (speed <= 0.01f)
        {
            lastAction = DwaAction.None;
            DwaStatus idleStatus = context.MustStopAtGoal && atGoalNow && !standingThreatened
                ? DwaStatus.Arrived
                : DwaStatus.Blocked;
            return new DwaResult(DwaAction.None, idleStatus, 0f);
        }

        // Gather physical character obstacles without heap allocation.
        ReadOnlySpan<Rectangle> obstacles;
        if (context.CharacterObstacles.Length > 0)
        {
            obstacles = context.CharacterObstacles;
        }
        else
        {
            PopulateCharacterObstacles(location, farmer, baseBox);
            obstacles = System.Runtime.InteropServices.CollectionsMarshal.AsSpan(obstacleBuffer);
        }

        // Map pixel bounds for safe collision clamping.
        int mapPixelWidth = int.MaxValue;
        int mapPixelHeight = int.MaxValue;
        if (activeGrid is not null)
        {
            mapPixelWidth = activeGrid.Width * TileSize;
            mapPixelHeight = activeGrid.Height * TileSize;
        }
        else
        {
            var backLayer = location.Map?.GetLayer("Back");
            if (backLayer is not null)
            {
                mapPixelWidth = backLayer.LayerWidth * TileSize;
                mapPixelHeight = backLayer.LayerHeight * TileSize;
            }
        }

        VolcanoDungeon? volcano = location as VolcanoDungeon;
        bool canUseFastGrid = activeGrid is not null && farmer.TemporaryPassableTiles.IsEmpty();
        bool hasResourceClumps = location.resourceClumps.Count > 0;

        // Precompute incoming projectile info once per frame.
        ProjectileDefense? projectiles = context.Projectiles;
        bool standingProjectileHit = false;
        Vector2 incomingProjUnit = Vector2.Zero;
        if (projectiles is not null)
        {
            Vector2? incoming = projectiles.IncomingDirection(Point.Zero);
            if (incoming is Vector2 dir)
            {
                standingProjectileHit = true;
                float len = dir.Length();
                if (len > 0.001f)
                    incomingProjUnit = dir / len;
            }
        }

        // Stack-allocated rollout positions for each evaluated action (3 lookahead horizons).
        Span<Vector2> simCenters = stackalloc Vector2[3];
        Span<Rectangle> simBoxes = stackalloc Rectangle[3];

        float bestScore = float.NegativeInfinity;
        DwaAction bestAction = DwaAction.None;
        bool bestHadHazardInfluence = false;

        float bestGoalOnlyScore = float.NegativeInfinity;
        float bestGoalOnlyHazardScore = 0f;
        DwaAction bestGoalOnlyAction = DwaAction.None;
        bool bestGoalOnlyBlockedByUnkillable = false;

        float noneScore = float.NegativeInfinity;
        bool noneSafeWaitEligible = false;

        int validNonZeroCount = 0;

        for (int a = 0; a < Actions.Length; a++)
        {
            DwaAction action = Actions[a];
            if (!context.AllowDiagonal && action.IsDiagonal)
                continue;

            float scale = action.IsDiagonal ? DiagonalScale : 1f;
            float vx = action.Dx * speed * scale;
            float vy = action.Dy * speed * scale;

            float collisionPenalty = 0f;
            if (action.IsZero)
            {
                simCenters[0] = startCenter;
                simCenters[1] = startCenter;
                simCenters[2] = startCenter;
                simBoxes[0] = baseBox;
                simBoxes[1] = baseBox;
                simBoxes[2] = baseBox;
            }
            else
            {
                if (!SimulateRollout(location, volcano, farmer, activeGrid, canUseFastGrid, hasResourceClumps,
                    baseBox, startCenter, obstacles,
                    context.PermittedVolcanoWarp, mapPixelWidth, mapPixelHeight,
                    action, vx, vy, hasWaypoint, waypoint,
                    clampAtWaypoint: hasWaypoint && !atGoalNow && !standingThreatened,
                    simCenters, simBoxes, out collisionPenalty))
                {
                    continue;
                }

                validNonZeroCount++;
            }

            // 1. Waypoint progress + direction hysteresis.
            float goalScore = EvaluateGoalAndSmoothness(action, startCenter, simCenters, vx, vy,
                hasWaypoint, waypoint, initialWaypointDist, context.MustStopAtGoal, atGoalNow);

            // 2. Active bomb countdown risk field.
            float blastScore = EvaluateBlasts(baseBox, startCenter, simBoxes, simCenters, context.ActiveBlasts, out bool blastEvading);

            // 3. Dynamic monster velocity extrapolation (Armored Bugs, Spikers, Serpents, etc.).
            float monsterScore = EvaluateMonsters(baseBox, startCenter, simBoxes, simCenters, context.Monsters,
                activeGrid, context.HasBugKiller, action.IsZero, out bool monsterEvading, out bool hitUnkillable, out bool hardMonsterContact);

            // 4. Projectile evasion (explicit danger boxes + ProjectileDefense).
            float projectileScore = EvaluateProjectiles(baseBox, simBoxes, action, vx, vy,
                context.ProjectileDangerBoxes, projectiles, standingProjectileHit, incomingProjUnit, out bool projEvading);

            float hazardScore = blastScore + monsterScore + projectileScore;
            bool severeHazard = hazardScore < SevereHazardThreshold;

            if (goalScore + collisionPenalty > bestGoalOnlyScore)
            {
                bestGoalOnlyScore = goalScore + collisionPenalty;
                bestGoalOnlyAction = action;
                bestGoalOnlyHazardScore = hazardScore;
                bestGoalOnlyBlockedByUnkillable = hitUnkillable;
            }

            // 5. Magnetic opportunistic loot pull (gentle brush-by bias; never overrides hazards or reverses against waypoint).
            float lootScore = severeHazard
                ? 0f
                : EvaluateLootPull(startCenter, simCenters, context.LootHints, hasWaypoint, atGoalNow, waypoint);

            float totalScore = collisionPenalty + goalScore + hazardScore + lootScore;

            if (action.IsZero)
            {
                noneScore = totalScore;
                noneSafeWaitEligible = !standingThreatened && !blastEvading && !projEvading && !hardMonsterContact;
            }

            if (totalScore > bestScore)
            {
                bestScore = totalScore;
                bestAction = action;
                bestHadHazardInfluence = blastEvading || monsterEvading || projEvading;
            }
        }

        // Graceful wait at a sealed 1-tile corridor mouth when an unkillable monster blocks forward progress
        // while standing still stays completely outside its tight projected window.
        if (hasWaypoint && !atGoalNow && noneSafeWaitEligible
            && !bestGoalOnlyAction.IsZero && bestGoalOnlyBlockedByUnkillable
            && noneScore - IdleOffGoalPenalty + SafeWaitBonus > bestScore)
        {
            bestScore = noneScore - IdleOffGoalPenalty + SafeWaitBonus;
            bestAction = DwaAction.None;
            bestHadHazardInfluence = true;
        }

        lastAction = bestAction;

        if (validNonZeroCount == 0)
        {
            if (context.MustStopAtGoal && atGoalNow && !standingThreatened)
                return new DwaResult(DwaAction.None, DwaStatus.Arrived, bestScore);

            if (hasWaypoint && !atGoalNow && !standingThreatened)
                return new DwaResult(DwaAction.None, DwaStatus.Blocked, bestScore);
        }

        if (bestAction.IsZero && context.MustStopAtGoal && atGoalNow && !standingThreatened)
            return new DwaResult(DwaAction.None, DwaStatus.Arrived, bestScore);

        bool evading = standingThreatened
            || bestHadHazardInfluence
            || (bestAction != bestGoalOnlyAction && bestGoalOnlyHazardScore < -20f);
        DwaStatus status = evading ? DwaStatus.Evading : DwaStatus.Moving;
        return new DwaResult(bestAction, status, bestScore);
    }

    private static bool SimulateRollout(
        GameLocation location,
        VolcanoDungeon? volcano,
        Farmer farmer,
        WalkabilityGrid? grid,
        bool canUseFastGrid,
        bool hasResourceClumps,
        Rectangle baseBox,
        Vector2 startCenter,
        ReadOnlySpan<Rectangle> obstacles,
        Point? permittedWarp,
        int mapPixelWidth,
        int mapPixelHeight,
        DwaAction action,
        float vx,
        float vy,
        bool hasWaypoint,
        Vector2 waypoint,
        bool clampAtWaypoint,
        Span<Vector2> outCenters,
        Span<Rectangle> outBoxes,
        out float collisionPenalty)
    {
        collisionPenalty = 0f;
        float curOx = 0f;
        float curOy = 0f;
        float prevTicks = 0f;

        float tStop = 0f;
        bool hasStopLimit = false;
        if (clampAtWaypoint && hasWaypoint)
        {
            float vLenSq = vx * vx + vy * vy;
            if (vLenSq > 0.0001f)
            {
                tStop = Vector2.Dot(waypoint - startCenter, new Vector2(vx, vy)) / vLenSq;
                hasStopLimit = tStop >= 0.5f;
            }
        }

        for (int k = 0; k < 3; k++)
        {
            float targetTicks = LookaheadTicks[k];
            if (hasStopLimit && tStop < targetTicks)
                targetTicks = tStop;

            float dt = targetTicks - prevTicks;
            if (dt <= 0f && k > 0)
            {
                outBoxes[k] = outBoxes[k - 1];
                outCenters[k] = outCenters[k - 1];
                continue;
            }

            prevTicks = targetTicks;

            float stepX = vx * dt;
            float stepY = vy * dt;
            float candOx = curOx + stepX;
            float candOy = curOy + stepY;

            if (k == 0)
            {
                // Immediate horizon (4 ticks): verify half-step (2 ticks) and full step (4 ticks) to prevent corner snagging.
                float midOx = curOx + stepX * 0.5f;
                float midOy = curOy + stepY * 0.5f;

                bool combinedClear = !CollidesAtOffset(location, volcano, farmer, grid, canUseFastGrid, hasResourceClumps, baseBox, obstacles, permittedWarp, mapPixelWidth, mapPixelHeight, midOx, midOy)
                    && !CollidesAtOffset(location, volcano, farmer, grid, canUseFastGrid, hasResourceClumps, baseBox, obstacles, permittedWarp, mapPixelWidth, mapPixelHeight, candOx, candOy);

                if (combinedClear)
                {
                    curOx = candOx;
                    curOy = candOy;
                }
                else if (action.IsDiagonal)
                {
                    // Diagonal blocked: try single-axis wall-slide probes so we know real game slide behavior,
                    // while penalizing diagonal wall-scraping so clean cardinal actions win.
                    bool xClear = !CollidesAtOffset(location, volcano, farmer, grid, canUseFastGrid, hasResourceClumps, baseBox, obstacles, permittedWarp, mapPixelWidth, mapPixelHeight, midOx, curOy)
                        && !CollidesAtOffset(location, volcano, farmer, grid, canUseFastGrid, hasResourceClumps, baseBox, obstacles, permittedWarp, mapPixelWidth, mapPixelHeight, candOx, curOy);
                    bool yClear = !CollidesAtOffset(location, volcano, farmer, grid, canUseFastGrid, hasResourceClumps, baseBox, obstacles, permittedWarp, mapPixelWidth, mapPixelHeight, curOx, midOy)
                        && !CollidesAtOffset(location, volcano, farmer, grid, canUseFastGrid, hasResourceClumps, baseBox, obstacles, permittedWarp, mapPixelWidth, mapPixelHeight, curOx, candOy);

                    if (!xClear && !yClear)
                        return false;

                    if (xClear && yClear)
                    {
                        // Both axes slide independently (sharp corner directly ahead): pick whichever brings us closer to waypoint.
                        float distX = hasWaypoint ? Vector2.DistanceSquared(new Vector2(startCenter.X + candOx, startCenter.Y + curOy), waypoint) : 0f;
                        float distY = hasWaypoint ? Vector2.DistanceSquared(new Vector2(startCenter.X + curOx, startCenter.Y + candOy), waypoint) : 1f;
                        if (distX <= distY)
                            curOx = candOx;
                        else
                            curOy = candOy;
                    }
                    else if (xClear)
                    {
                        curOx = candOx;
                    }
                    else
                    {
                        curOy = candOy;
                    }

                    collisionPenalty += DiagonalScrapePenalty;
                }
                else
                {
                    // Cardinal blocked at 4 ticks: try 2-tick half-step, then 1-tick/4px micro-step so
                    // narrow 1-tile corridors and corner alignments always stay navigable.
                    if (!CollidesAtOffset(location, volcano, farmer, grid, canUseFastGrid, hasResourceClumps, baseBox, obstacles, permittedWarp, mapPixelWidth, mapPixelHeight, midOx, midOy))
                    {
                        curOx = midOx;
                        curOy = midOy;
                        collisionPenalty += ImmediateWallClipPenalty * 0.5f;
                    }
                    else
                    {
                        float microLen = MathF.Min(MathF.Abs(vx + vy), 4f);
                        float microOx = action.Dx * microLen;
                        float microOy = action.Dy * microLen;
                        if (!CollidesAtOffset(location, volcano, farmer, grid, canUseFastGrid, hasResourceClumps, baseBox, obstacles, permittedWarp, mapPixelWidth, mapPixelHeight, microOx, microOy))
                        {
                            curOx = microOx;
                            curOy = microOy;
                            collisionPenalty += ImmediateWallClipPenalty;
                        }
                        else if (CollidesAtOffset(location, volcano, farmer, grid, canUseFastGrid, hasResourceClumps, baseBox, obstacles, permittedWarp, mapPixelWidth, mapPixelHeight, 0f, 0f)
                            && !CollidesAtOffset(location, volcano, farmer, grid, canUseFastGrid, hasResourceClumps, baseBox, obstacles, permittedWarp, mapPixelWidth, mapPixelHeight, action.Dx * 10f, action.Dy * 10f))
                        {
                            // Unstick when current bounding box slightly overlaps a tile/lava boundary.
                            curOx = action.Dx * 10f;
                            curOy = action.Dy * 10f;
                            collisionPenalty += ImmediateWallClipPenalty;
                        }
                        else
                        {
                            return false;
                        }
                    }
                }
            }
            else
            {
                // Later horizons (10 and 18 ticks): check destination, slide/clamp on obstacle with soft penalty.
                bool clear = !CollidesAtOffset(location, volcano, farmer, grid, canUseFastGrid, hasResourceClumps, baseBox, obstacles, permittedWarp, mapPixelWidth, mapPixelHeight, candOx, candOy);
                if (clear)
                {
                    curOx = candOx;
                    curOy = candOy;
                }
                else
                {
                    if (action.IsDiagonal)
                    {
                        bool xClear = !CollidesAtOffset(location, volcano, farmer, grid, canUseFastGrid, hasResourceClumps, baseBox, obstacles, permittedWarp, mapPixelWidth, mapPixelHeight, candOx, curOy);
                        bool yClear = !CollidesAtOffset(location, volcano, farmer, grid, canUseFastGrid, hasResourceClumps, baseBox, obstacles, permittedWarp, mapPixelWidth, mapPixelHeight, curOx, candOy);
                        if (xClear && (!yClear || !hasWaypoint
                            || Vector2.DistanceSquared(new Vector2(startCenter.X + candOx, startCenter.Y + curOy), waypoint)
                                <= Vector2.DistanceSquared(new Vector2(startCenter.X + curOx, startCenter.Y + candOy), waypoint)))
                        {
                            curOx = candOx;
                        }
                        else if (yClear)
                        {
                            curOy = candOy;
                        }
                    }

                    collisionPenalty += k == 1 ? MidLookaheadWallPenalty : FarLookaheadWallPenalty;
                }
            }

            Rectangle box = baseBox;
            box.Offset((int)MathF.Round(curOx), (int)MathF.Round(curOy));
            outBoxes[k] = box;
            outCenters[k] = new Vector2(startCenter.X + curOx, startCenter.Y + curOy);
        }

        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool CollidesAtOffset(
        GameLocation location,
        VolcanoDungeon? volcano,
        Farmer farmer,
        WalkabilityGrid? grid,
        bool canUseFastGrid,
        bool hasResourceClumps,
        Rectangle baseBox,
        ReadOnlySpan<Rectangle> obstacles,
        Point? permittedWarp,
        int mapPixelWidth,
        int mapPixelHeight,
        float ox,
        float oy)
    {
        Rectangle box = baseBox;
        box.Offset((int)MathF.Round(ox), (int)MathF.Round(oy));

        if (box.Left < 0 || box.Top < 0 || box.Right > mapPixelWidth || box.Bottom > mapPixelHeight)
            return true;

        for (int i = 0; i < obstacles.Length; i++)
        {
            if (obstacles[i].Intersects(box))
                return true;
        }

        if (volcano is not null && WalkabilityGrid.VolcanoWaterBlocks(volcano, box))
            return true;

        // O(1) static-grid fast pass: skip vanilla isCollidingPosition when the box stays wholly inside
        // verified walkable tiles + orthogonal crossing edges, with no resource-clump or volcano-warp overlap.
        if (canUseFastGrid
            && grid!.IsBoxWalkableFast(box)
            && !HasResourceClumpOverlap(location, hasResourceClumps, box)
            && (volcano is null || !HasUnintendedVolcanoWarpOverlap(volcano, box, permittedWarp)))
        {
            return false;
        }

        // pathfinding: true avoids push/terrain/door callbacks (consistent with Navigation.LocationCollision).
        if (location.isCollidingPosition(box, Game1.viewport, isFarmer: true, 0, glider: false,
            farmer, pathfinding: true, skipCollisionEffects: true))
            return true;

        if (volcano is not null
            && volcano.isCollidingWithWarp(box, farmer) is Warp warp
            && new Point(warp.X, warp.Y) != permittedWarp)
            return true;

        return false;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool HasResourceClumpOverlap(GameLocation location, bool hasResourceClumps, Rectangle box)
    {
        if (!hasResourceClumps)
            return false;

        var clumps = location.resourceClumps;
        int count = clumps.Count;
        for (int i = 0; i < count; i++)
        {
            if (clumps[i].getBoundingBox().Intersects(box))
                return true;
        }

        return false;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool HasUnintendedVolcanoWarpOverlap(VolcanoDungeon volcano, Rectangle box, Point? permittedWarp)
    {
        var warps = volcano.warps;
        int count = warps.Count;
        for (int i = 0; i < count; i++)
        {
            Warp warp = warps[i];
            if (warp.npcOnly.Value)
                continue;
            if (permittedWarp is Point pw && warp.X == pw.X && warp.Y == pw.Y)
                continue;

            Rectangle warpBox = new(warp.X * TileSize, warp.Y * TileSize, TileSize, TileSize);
            if (warpBox.Intersects(box))
                return true;
        }

        return false;
    }

    private float EvaluateGoalAndSmoothness(
        DwaAction action,
        Vector2 startCenter,
        ReadOnlySpan<Vector2> simCenters,
        float vx,
        float vy,
        bool hasWaypoint,
        Vector2 waypoint,
        float initialWaypointDist,
        bool mustStopAtGoal,
        bool atGoalNow)
    {
        float score = 0f;

        if (hasWaypoint)
        {
            if (mustStopAtGoal && atGoalNow)
            {
                if (action.IsZero)
                    score += StopAtGoalBonus;
                else
                    score -= Vector2.Distance(simCenters[0], waypoint) * 1.5f;
            }
            else if (action.IsZero)
            {
                // Penalize standing completely still off-goal so corner/corridor alignment steps
                // with soft wall-clip penalties always beat freezing in place, while real hazards
                // (-480 to -1800) still safely override movement.
                score += IdleOffGoalPenalty;
            }
            else
            {
                Vector2 segStart = startCenter;
                bool passedWaypoint = false;
                float bestReachedDist = initialWaypointDist;
                for (int k = 0; k < 3; k++)
                {
                    Vector2 p = simCenters[k];
                    float endDist = Vector2.Distance(p, waypoint);
                    float dist = endDist;
                    if (passedWaypoint)
                    {
                        dist = bestReachedDist;
                    }
                    else
                    {
                        Vector2 seg = p - segStart;
                        float segLenSq = seg.LengthSquared();
                        if (segLenSq > 0.0001f)
                        {
                            float proj = Vector2.Dot(seg, waypoint - segStart);
                            if (proj > 0f && proj < segLenSq)
                            {
                                dist = PointToSegmentDistance(waypoint, segStart, p);
                                passedWaypoint = true;
                            }
                        }
                    }

                    if (dist < bestReachedDist)
                        bestReachedDist = dist;

                    score += (initialWaypointDist - dist) * StepWeights[k] * WaypointProgressWeight;
                    segStart = p;
                }

                if (mustStopAtGoal && !action.IsZero)
                {
                    float oneTickDist = Vector2.Distance(startCenter + new Vector2(vx, vy), waypoint);
                    if (oneTickDist < initialWaypointDist)
                        score += (initialWaypointDist - oneTickDist) * OneTickApproachWeight;
                }
            }
        }

        // Direction hysteresis to eliminate 60 FPS oscillation between equidistant directions.
        if (!lastAction.IsZero)
        {
            if (action == lastAction)
            {
                score += HysteresisBonus;
            }
            else if (!action.IsZero)
            {
                int dot = action.Dx * lastAction.Dx + action.Dy * lastAction.Dy;
                if (dot > 0)
                    score += SmoothTurnBonus;
                else if (dot < 0)
                    score += ReversalPenalty;
            }
        }

        return score;
    }

    private static float EvaluateBlasts(
        Rectangle currentBox,
        Vector2 startCenter,
        ReadOnlySpan<Rectangle> simBoxes,
        ReadOnlySpan<Vector2> simCenters,
        ReadOnlySpan<ActiveBlastHazard> blasts,
        out bool evading)
    {
        evading = false;
        if (blasts.Length == 0)
            return 0f;

        float total = 0f;
        for (int i = 0; i < blasts.Length; i++)
        {
            ref readonly ActiveBlastHazard blast = ref blasts[i];
            if (blast.CanTank || blast.Damage <= 0)
                continue;

            float urgency = 1f / MathF.Max(0.15f, blast.RemainingSeconds);
            float damageScale = Math.Clamp(blast.Damage / 15f, 0.5f, 3.0f);
            float currentPenetration = BlastPenetration(currentBox, in blast);
            bool currentlyInside = currentPenetration > 0f;
            float currentCenterDist = currentlyInside ? Vector2.Distance(startCenter, blast.CenterPixel) : 0f;

            for (int k = 0; k < 3; k++)
            {
                float simPen = BlastPenetration(simBoxes[k], in blast);
                float weight = StepWeights[k];

                if (simPen > 0f)
                {
                    evading = true;
                    total += BlastInsidePenalty * urgency * damageScale * weight;
                    if (!currentlyInside)
                    {
                        // Strong barrier against walking into an unexposed blast zone.
                        total += BlastEnterUnexposedPenalty * urgency * weight;
                    }
                    else
                    {
                        // Already inside blast: reward reducing penetration toward the nearest safe edge.
                        float edgeGain = currentPenetration - simPen;
                        float radialGain = Vector2.Distance(simCenters[k], blast.CenterPixel) - currentCenterDist;
                        total += (edgeGain * BlastEdgeGradientWeight + radialGain * 0.6f) * urgency * weight;
                    }
                }
                else if (currentlyInside)
                {
                    // Completely escapes the blast zone!
                    evading = true;
                    total += BlastEscapeBonus * urgency * damageScale * weight;
                }
            }
        }

        return total;
    }

    private static float EvaluateMonsters(
        Rectangle currentBox,
        Vector2 startCenter,
        ReadOnlySpan<Rectangle> simBoxes,
        ReadOnlySpan<Vector2> simCenters,
        ReadOnlySpan<MonsterHazard> monsters,
        WalkabilityGrid? grid,
        bool hasBugKiller,
        bool isZeroAction,
        out bool evading,
        out bool hitUnkillable,
        out bool hardContact)
    {
        evading = false;
        hitUnkillable = false;
        hardContact = false;
        if (monsters.Length == 0)
            return 0f;

        float total = 0f;
        for (int i = 0; i < monsters.Length; i++)
        {
            ref readonly MonsterHazard m = ref monsters[i];
            bool unkillable = (m.IsArmoredBug && !hasBugKiller) || m.IsSpiker;
            if (!unkillable && m.Damage <= 0)
                continue;

            // Broad-phase skip: ignore monsters > 5.5 tiles away.
            Vector2 mCenter = new(m.BoundingBox.Center.X, m.BoundingBox.Center.Y);
            if (Vector2.DistanceSquared(startCenter, mCenter) > 360f * 360f)
                continue;

            int currentClearance = BoxClearance(currentBox, m.BoundingBox);
            float damageScale = Math.Clamp(m.Damage / 20f, 0.5f, 2.5f);

            for (int k = 0; k < 3; k++)
            {
                int ticks = LookaheadTicks[k];
                float weight = StepWeights[k];

                if (unkillable)
                {
                    // Time-aligned patrol/slide envelope for Armored Bugs (without Bug Killer) and Spikers.
                    int inflate = GetMonsterInflate(in m, unkillable: true);
                    Rectangle projected = ProjectedMonsterWindow(in m, ticks, inflate, grid);
                    int clearance = BoxClearance(simBoxes[k], projected);
                    if (clearance == 0)
                    {
                        evading = true;
                        hitUnkillable = true;
                        hardContact = true;
                        total += UnkillableHazardPenalty * weight;
                        // Still reward increasing distance from the monster body when trapped inside patrol window.
                        int bodyClearance = BoxClearance(simBoxes[k], m.BoundingBox);
                        total += (bodyClearance - currentClearance) * 14f * weight;
                    }
                    else if (clearance < UnkillableBufferPixels)
                    {
                        float bufferPenalty = UnkillableBufferPenalty * (1f - clearance / (float)UnkillableBufferPixels) * weight;
                        if (isZeroAction)
                        {
                            // Standing still outside the tight projection: avoid forcing a retreat from the corridor mouth.
                            total += bufferPenalty * ZeroActionBufferScale;
                        }
                        else
                        {
                            evading = true;
                            total += bufferPenalty;
                        }
                    }
                }
                else
                {
                    // Standard hostile monsters (Serpents, Mummies, Slimes, Magma Sprites): unified window + wall-clipped extrapolation.
                    int extrapTicks = ticks < HostileMaxExtrapTicks ? ticks : HostileMaxExtrapTicks;
                    Rectangle projected = ProjectedMonsterWindow(in m, extrapTicks, HostileMonsterInflate, grid);

                    int clearance = BoxClearance(simBoxes[k], projected);
                    if (clearance == 0)
                    {
                        evading = true;
                        hardContact = true;
                        total += MonsterContactPenalty * damageScale * weight;
                        int bodyClearance = BoxClearance(simBoxes[k], m.BoundingBox);
                        total += (bodyClearance - currentClearance) * 8f * weight;
                    }
                    else if (clearance < 20)
                    {
                        total += MonsterBufferPenalty * (1f - clearance / 20f) * damageScale * weight;
                    }
                }
            }
        }

        return total;
    }

    private static float EvaluateProjectiles(
        Rectangle currentBox,
        ReadOnlySpan<Rectangle> simBoxes,
        DwaAction action,
        float vx,
        float vy,
        ReadOnlySpan<Rectangle> dangerBoxes,
        ProjectileDefense? projectiles,
        bool standingProjectileHit,
        Vector2 incomingProjUnit,
        out bool evading)
    {
        evading = false;
        float total = 0f;

        if (projectiles is not null)
        {
            int hitTick = projectiles.FirstHit8Way(currentBox, new Vector2(vx, vy), maxTick: 24);
            if (hitTick > 0)
            {
                evading = true;
                float timeFactor = 1f - (hitTick - 1) / 30f;
                total += ProjectileDefensePenalty * timeFactor;
            }

            if (standingProjectileHit && !action.IsZero && incomingProjUnit != Vector2.Zero)
            {
                evading = true;
                float inv = action.IsDiagonal ? DiagonalScale : 1f;
                float ax = action.Dx * inv;
                float ay = action.Dy * inv;
                // Reward moving perpendicular to the incoming projectile trajectory.
                float perp = MathF.Abs(ax * -incomingProjUnit.Y + ay * incomingProjUnit.X);
                total += ProjectileSidestepBonus * perp;
            }
        }
        else if (dangerBoxes.Length > 0)
        {
            // Fallback when only static boxes are provided without ProjectileDefense: take worst single hazard (no linear sum).
            float worstBoxPenalty = 0f;
            Rectangle initialSweep = Rectangle.Union(currentBox, simBoxes[0]);
            for (int i = 0; i < dangerBoxes.Length; i++)
            {
                Rectangle hazard = dangerBoxes[i];
                if (hazard.IsEmpty)
                    continue;

                float boxPenalty = 0f;
                if (hazard.Intersects(initialSweep))
                    boxPenalty += ProjectileBoxPenalty * 0.45f;

                for (int k = 0; k < 3; k++)
                {
                    int clearance = BoxClearance(simBoxes[k], hazard);
                    if (clearance == 0)
                        boxPenalty += ProjectileBoxPenalty * 0.55f * StepWeights[k];
                    else if (clearance < 24)
                        boxPenalty -= 90f * (1f - clearance / 24f) * StepWeights[k];
                }

                if (boxPenalty < worstBoxPenalty)
                    worstBoxPenalty = boxPenalty;
            }

            if (worstBoxPenalty < 0f)
            {
                if (worstBoxPenalty <= -120f)
                    evading = true;
                total += worstBoxPenalty;
            }
        }

        return MathF.Max(total, MaxProjectilePenalty);
    }

    private static float EvaluateLootPull(
        Vector2 startCenter,
        ReadOnlySpan<Vector2> simCenters,
        ReadOnlySpan<LootPullHint> lootHints,
        bool hasWaypoint,
        bool atGoalNow,
        Vector2 waypoint)
    {
        if (lootHints.Length == 0)
            return 0f;

        // Never allow passive loot hints to pull backward against an active waypoint (prevents 60 FPS twitching).
        if (hasWaypoint && !atGoalNow)
        {
            Vector2 step = simCenters[0] - startCenter;
            if (step.LengthSquared() > 0.25f && Vector2.Dot(step, waypoint - startCenter) <= 0f)
                return 0f;
        }

        float total = 0f;
        for (int i = 0; i < lootHints.Length; i++)
        {
            ref readonly LootPullHint hint = ref lootHints[i];
            if (hint.Value <= 0f || hint.MagneticRadius <= 0f)
                continue;

            float radius = hint.MagneticRadius;
            float maxCheck = radius + 96f;
            float dx0 = MathF.Abs(hint.Position.X - startCenter.X);
            float dy0 = MathF.Abs(hint.Position.Y - startCenter.Y);
            if (dx0 > maxCheck || dy0 > maxCheck)
                continue;

            bool inRangeNow = dx0 <= radius && dy0 <= radius;
            float valueWeight = Math.Clamp(MathF.Log10(1f + hint.Value), 0.25f, 2.5f);
            float dist0 = !inRangeNow ? MathF.Sqrt(dx0 * dx0 + dy0 * dy0) : 0f;

            // Check mid (10 ticks) and far (18 ticks) horizons for magnetic brush-by capture.
            for (int k = 1; k < 3; k++)
            {
                Vector2 p = simCenters[k];
                float dxk = MathF.Abs(hint.Position.X - p.X);
                float dyk = MathF.Abs(hint.Position.Y - p.Y);
                bool inRangeSim = dxk <= radius && dyk <= radius;
                float stepWeight = StepWeights[k];

                if (!inRangeNow && inRangeSim)
                {
                    total += 8f * valueWeight * stepWeight;
                }
                else if (inRangeNow && inRangeSim)
                {
                    total += (hint.IsPulling ? 8f : 4f) * valueWeight * stepWeight;
                }
                else if (inRangeNow && !inRangeSim && hint.IsPulling)
                {
                    total -= 5f * valueWeight * stepWeight;
                }
                else if (!inRangeNow && !inRangeSim)
                {
                    float distk = MathF.Sqrt(dxk * dxk + dyk * dyk);
                    total += (dist0 - distk) * 0.04f * valueWeight * stepWeight;
                }
            }
        }

        return Math.Clamp(total, -8f, 14f);
    }

    private void PopulateCharacterObstacles(GameLocation location, Farmer farmer, Rectangle farmerBox)
    {
        obstacleBuffer.Clear();
        if (farmer.temporarilyInvincible || !farmer.TemporaryPassableTiles.IsEmpty())
            return;

        var characters = location.characters;
        int count = characters.Count;
        if (count == 0)
            return;

        // Unified contract with WalkabilityGrid/Navigation: only downed mummies are hard character obstacles;
        // live monsters (including in VolcanoDungeon) are handled by EvaluateMonsters dynamic risk fields.
        for (int i = 0; i < count; i++)
        {
            NPC npc = characters[i];
            if (npc.IsInvisible || npc.farmerPassesThrough || npc is Monster { isGlider.Value: true }
                || npc is not Mummy { reviveTimer.Value: > 0 })
                continue;

            Rectangle box = npc.GetBoundingBox();
            if (npc.layingDown)
            {
                box.Y -= TileSize;
                box.Height += TileSize;
            }

            if (!box.Intersects(farmerBox))
                obstacleBuffer.Add(box);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static float BlastPenetration(Rectangle box, in ActiveBlastHazard blast)
    {
        float half = blast.BlastRadiusPixels + BlastSafetyMarginPixels;
        float minX = blast.CenterPixel.X - half;
        float maxX = blast.CenterPixel.X + half;
        float minY = blast.CenterPixel.Y - half;
        float maxY = blast.CenterPixel.Y + half;

        if (box.Right <= minX || box.Left >= maxX || box.Bottom <= minY || box.Top >= maxY)
            return 0f;

        float penLeft = box.Right - minX;
        float penRight = maxX - box.Left;
        float penTop = box.Bottom - minY;
        float penBottom = maxY - box.Top;
        return MathF.Min(MathF.Min(penLeft, penRight), MathF.Min(penTop, penBottom));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int GetMonsterInflate(in MonsterHazard monster, bool unkillable) =>
        unkillable
            ? (monster.IsArmoredBug ? UnkillableBugInflate : UnkillableSpikerInflate)
            : HostileMonsterInflate;

    /// <summary>
    /// Computes linear velocity extrapolation offset for <paramref name="ticks"/>, clipping non-flying monsters
    /// against static walls in <paramref name="grid"/> so monsters behind a wall cannot trigger false evasion.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Point ExtrapolateMonsterOffset(in MonsterHazard monster, int ticks, WalkabilityGrid? grid)
    {
        if (ticks <= 0 || monster.VelocityPerTick == Vector2.Zero)
            return Point.Zero;

        float fullDx = monster.VelocityPerTick.X * ticks;
        float fullDy = monster.VelocityPerTick.Y * ticks;
        if (monster.IsFlying || grid is null || !grid.HasGrid)
            return new Point((int)MathF.Round(fullDx), (int)MathF.Round(fullDy));

        float dist = MathF.Sqrt(fullDx * fullDx + fullDy * fullDy);
        if (dist < 1f)
            return new Point((int)MathF.Round(fullDx), (int)MathF.Round(fullDy));

        // Sample along the extrapolation segment at <= 24px intervals; stop immediately on entering a non-walkable tile.
        int steps = Math.Max(1, (int)MathF.Ceiling(dist / 24f));
        float cx = monster.BoundingBox.Center.X;
        float cy = monster.BoundingBox.Center.Y;
        int startTx = cx >= 0f ? (int)(cx / TileSize) : (int)MathF.Floor(cx / TileSize);
        int startTy = cy >= 0f ? (int)(cy / TileSize) : (int)MathF.Floor(cy / TileSize);

        float lastValidDx = 0f;
        float lastValidDy = 0f;
        for (int s = 1; s <= steps; s++)
        {
            float frac = s / (float)steps;
            float dx = fullDx * frac;
            float dy = fullDy * frac;
            float px = cx + dx;
            float py = cy + dy;
            int tx = px >= 0f ? (int)(px / TileSize) : (int)MathF.Floor(px / TileSize);
            int ty = py >= 0f ? (int)(py / TileSize) : (int)MathF.Floor(py / TileSize);

            if ((tx != startTx || ty != startTy) && !grid.IsTileWalkable(tx, ty))
                break;

            lastValidDx = dx;
            lastValidDy = dy;
        }

        return new Point((int)MathF.Round(lastValidDx), (int)MathF.Round(lastValidDy));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Rectangle ProjectedMonsterWindow(in MonsterHazard monster, int targetTicks, int inflate, WalkabilityGrid? grid)
    {
        int tStart = Math.Max(0, targetTicks - 3);
        int tEnd = targetTicks + 2;
        Point startOffset = ExtrapolateMonsterOffset(in monster, tStart, grid);
        Point endOffset = ExtrapolateMonsterOffset(in monster, tEnd, grid);

        Rectangle start = monster.BoundingBox;
        start.Offset(startOffset);
        Rectangle end = monster.BoundingBox;
        end.Offset(endOffset);
        Rectangle window = Rectangle.Union(start, end);
        window.Inflate(inflate, inflate);
        return window;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Rectangle SweptMonsterBox(in MonsterHazard monster, int ticks, int inflate, WalkabilityGrid? grid)
    {
        Rectangle start = monster.BoundingBox;
        Rectangle end = start;
        end.Offset(ExtrapolateMonsterOffset(in monster, ticks, grid));
        Rectangle swept = Rectangle.Union(start, end);
        swept.Inflate(inflate, inflate);
        return swept;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int BoxClearance(Rectangle a, Rectangle b)
    {
        int horiz = Math.Max(a.Left - b.Right, b.Left - a.Right);
        int vert = Math.Max(a.Top - b.Bottom, b.Top - a.Bottom);
        return Math.Max(0, Math.Max(horiz, vert));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static float PointToSegmentDistance(Vector2 p, Vector2 a, Vector2 b)
    {
        Vector2 ab = b - a;
        float lenSq = ab.LengthSquared();
        if (lenSq <= 0.0001f)
            return Vector2.Distance(p, a);

        float t = Math.Clamp(Vector2.Dot(p - a, ab) / lenSq, 0f, 1f);
        Vector2 closest = a + ab * t;
        return Vector2.Distance(p, closest);
    }
}
