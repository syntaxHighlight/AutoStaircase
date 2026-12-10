using System;
using System.Collections.Generic;
using System.Diagnostics;
using Microsoft.Xna.Framework;
using StardewValley;
using PixelVector = System.Numerics.Vector2;

namespace AutoStaircase;

internal sealed class PickupRouteSession
{
    private const int TileSize = 64;
    private const int TileCenterOffset = TileSize / 2;
    private const int SearchDropLimit = 24;
    private const int SearchExpansionBatch = 64;
    private const int SearchLegLimit = 6;
    private const int SceneRefreshThrottleTicks = 6;
    private static readonly long SearchSlice = Stopwatch.Frequency / 1000;
    private static readonly long SearchTimeout = Stopwatch.Frequency * 120 / 1000;

    private sealed class PickupSearch(PickupRoutePlanner planner, Debris[] targets, Point origin, Point standing,
        Point? exit, int radius, float speed, long started)
    {
        public PickupRoutePlanner Planner { get; } = planner;
        public Debris[] Targets { get; } = targets;
        public Point Origin { get; } = origin;
        public Point Standing { get; } = standing;
        public Point? Exit { get; } = exit;
        public int Radius { get; } = radius;
        public float Speed { get; } = speed;
        public long Started { get; } = started;
        public bool Finished { get; set; }
    }

    private sealed class PickupLeg(HashSet<Debris> targets, HashSet<Debris> legTargets, Point? finalDestination)
    {
        public Queue<Point> Waypoints { get; } = new();
        public Queue<PickupRoutePlanner.Step> RemainingSteps { get; } = new();
        public HashSet<Debris> Targets { get; } = targets;
        public HashSet<Debris> LegTargets { get; set; } = legTargets;
        public int? WaitUntilTick { get; set; }
        public Point? FinalDestination { get; } = finalDestination;
    }

    private readonly Func<List<LootDrop>, Point, LootStatus, bool, LootPlan> select;
    private readonly Func<List<LootDrop>, Point, LootPlan?> tryBuildCapacityBlock;
    private readonly HashSet<Point> searchedTiles = [];
    private readonly HashSet<Debris> searchScene = [];
    private readonly List<LootDrop> readyBuffer = [];
    private readonly List<LootDrop> candidateBuffer = [];
    private readonly List<LootDrop> legDropBuffer = [];
    private readonly List<LootDrop> plannedDropBuffer = [];
    private int searchSceneTick = int.MinValue;
    private PickupSearch? search;
    private PickupLeg? leg;
    private bool rejectedLeg;

    internal PickupRouteSession(
        Func<List<LootDrop>, Point, LootStatus, bool, LootPlan> select,
        Func<List<LootDrop>, Point, LootPlan?> tryBuildCapacityBlock)
    {
        this.select = select;
        this.tryBuildCapacityBlock = tryBuildCapacityBlock;
    }

    internal bool IsPlanning => search is { Finished: false };

    internal double PlanningElapsedMilliseconds => search is { } active
        ? (Stopwatch.GetTimestamp() - active.Started) * 1000d / Stopwatch.Frequency
        : 0;

    internal bool AdvancePlanning()
    {
        if (search is not { } active)
            return true;

        long deadline = active.Started + SearchTimeout;
        long now = Stopwatch.GetTimestamp();
        active.Finished = active.Finished || now >= deadline
            || active.Planner.Advance(Math.Min(deadline, now + SearchSlice), SearchExpansionBatch);
        return active.Finished;
    }

    internal void Cancel()
    {
        // A pending search has not committed a leg. A later floor decision, such as
        // an on-the-spot mining failure, can still make this pickup worthwhile.
        if (search is { } unused)
            searchedTiles.Remove(unused.Origin);
        search = null;
        leg = null;
        rejectedLeg = false;
    }

    internal void RejectStep()
    {
        Cancel();
        rejectedLeg = true;
    }

    internal void Reset()
    {
        searchedTiles.Clear();
        searchScene.Clear();
        readyBuffer.Clear();
        candidateBuffer.Clear();
        legDropBuffer.Clear();
        plannedDropBuffer.Clear();
        searchSceneTick = int.MinValue;
        Cancel();
    }

    internal LootPlan? PlanRoute(Farmer farmer, RouteMap routes, RouteMap? exitRoutes, double valuePerTile,
        int ordinaryCap, int radius, List<LootDrop> nearby, List<LootDrop> elsewhere, LootSearchOptions options,
        bool commit, bool preferExitProgress, Func<string, bool>? canFreeSlotFor)
    {
        if (commit && leg is { } current)
        {
            if (preferExitProgress && !WorthFinishing(current, routes, exitRoutes, nearby, elsewhere, valuePerTile, options.PixelsPerUpdate))
                leg = null;
            else if (FollowLeg(farmer, routes, radius, nearby, elsewhere) is { } movement)
                return movement;
        }
        if (rejectedLeg)
        {
            rejectedLeg = false;
            return null;
        }

        Point position = farmer.StandingPixel;
        Point origin = routes.Origin;
        if (exitRoutes?.Distance(origin) is null)
            exitRoutes = null;
        Point? exit = exitRoutes?.Origin;
        long started = search?.Started ?? Stopwatch.GetTimestamp();
        if (search is { } active && (active.Origin != origin || active.Standing != position
            || active.Exit != exit || active.Radius != radius || active.Speed != options.PixelsPerUpdate))
        {
            bool moved = active.Origin != origin || active.Standing != position;
            searchedTiles.Remove(active.Origin);
            search = null;
            if (moved)
                return null;
        }

        if (search is null && elsewhere.Count == 0 && (nearby.Count == 0 || exit is null || exit == origin))
            return null;

        bool hasBouncing = CollectReadyDrops(nearby, elsewhere);
        if (!SceneMatches(readyBuffer))
        {
            bool withinThrottle = Game1.ticks >= searchSceneTick
                && Game1.ticks - searchSceneTick < SceneRefreshThrottleTicks;
            bool canDeferRefresh = search is { } existing
                ? (!existing.Finished || (hasBouncing && withinThrottle))
                    && HasAnyTarget(existing.Targets, readyBuffer)
                : hasBouncing && searchScene.Count > 0 && withinThrottle;

            if (!canDeferRefresh)
            {
                UpdateSearchScene(readyBuffer);
                searchedTiles.Clear();
                // A new explosion drop or a native pickup changes the comparisons. Keep the
                // original deadline so movement cannot be postponed by a stream of new drops.
                search = null;
            }
        }

        if (search is null)
        {
            if (readyBuffer.Count == 0 || searchedTiles.Count >= SearchLegLimit || searchedTiles.Contains(origin)
                || Stopwatch.GetTimestamp() >= started + SearchTimeout)
                return null;

            candidateBuffer.Clear();
            for (int i = 0; i < readyBuffer.Count; i++)
            {
                LootDrop drop = readyBuffer[i];
                if (drop.CanAccept
                    || ((drop.Required || drop.Special) && canFreeSlotFor?.Invoke(drop.ItemInfo.QualifiedItemId) == true))
                    candidateBuffer.Add(drop);
            }
            if (candidateBuffer.Count == 0)
                return null;

            searchedTiles.Add(origin);
            RouteMap safe = options.SafeRoutes();
            if (safe.OriginCenterBlockedByCharacter)
                return null;
            Dictionary<Point, int>? safeExitDistances = exit is Point destination && !ReferenceEquals(safe, routes)
                ? safe.DistancesTo(destination) : null;
            if (safeExitDistances is not null && !safeExitDistances.ContainsKey(origin))
                return null;

            candidateBuffer.Sort(CompareRouteCandidate);
            int candidateCount = Math.Min(candidateBuffer.Count, SearchDropLimit);

            PickupRoutePlanner.Node? GetNode(PickupRoutePlanner.Cell cell)
            {
                var tile = new Point(cell.X, cell.Y);
                if (!safe.TryGetNode(tile, out _, out byte edges))
                    return null;

                int? distance = safeExitDistances is null ? exitRoutes?.Distance(tile)
                    : safeExitDistances.TryGetValue(tile, out int remaining) ? remaining : null;
                return new PickupRoutePlanner.Node(edges, distance);
            }

            // Native attraction averages chunk positions with a half-tile offset. Y velocity
            // is stored as upward motion and becomes negative on the screen.
            var snapshot = new PickupRoutePlanner.Drop[candidateCount];
            var targetArray = new Debris[candidateCount];
            for (int i = 0; i < candidateCount; i++)
            {
                LootDrop drop = candidateBuffer[i];
                Debris debris = drop.Debris;
                targetArray[i] = debris;
                int chunkCount = debris.Chunks.Count;
                var chunks = new PickupRoutePlanner.Chunk[chunkCount];
                for (int c = 0; c < chunkCount; c++)
                {
                    Chunk chunk = debris.Chunks[c];
                    chunks[c] = new PickupRoutePlanner.Chunk(
                        new PixelVector(chunk.position.Value.X + TileCenterOffset, chunk.position.Value.Y + TileCenterOffset),
                        new PixelVector(chunk.xVelocity.Value, -chunk.yVelocity.Value));
                }

                snapshot[i] = new PickupRoutePlanner.Drop(i, chunks, drop.Value, drop.Required, drop.Special,
                    debris.isEssentialItem(), Ready: true);
            }

            var planner = new PickupRoutePlanner(GetNode, new PickupRoutePlanner.Cell(origin.X, origin.Y),
                new PixelVector(position.X, position.Y), exit is Point goal ? new PickupRoutePlanner.Cell(goal.X, goal.Y) : null,
                snapshot, radius, options.PixelsPerUpdate,
                valuePerTile * options.PixelsPerUpdate / TileSize, ordinaryCap);
            if (!SceneMatches(readyBuffer))
                UpdateSearchScene(readyBuffer);
            search = new PickupSearch(planner, targetArray, origin, position, exit,
                radius, options.PixelsPerUpdate, started);
        }

        if (!AdvancePlanning())
            return new LootPlan(LootStatus.Planning);

        if (!commit)
        {
            // Keep the completed proposal until the floor planner chooses it. No leg or
            // pickup commitment exists until Collect executes the proposal.
            if (search.Planner.Best is { Steps.Count: > 0 } proposal)
                return new LootPlan(LootStatus.Move, Net: proposal.Score);
            search = null;
            return null;
        }

        return StartLeg(farmer, routes, exitRoutes, radius, nearby, elsewhere);
    }

    private bool CollectReadyDrops(List<LootDrop> nearby, List<LootDrop> elsewhere)
    {
        readyBuffer.Clear();
        bool hasBouncing = false;
        for (int i = 0; i < nearby.Count; i++)
        {
            LootDrop drop = nearby[i];
            if (drop.Debris.chunksMoveTowardPlayer)
                readyBuffer.Add(drop);
            else
                hasBouncing = true;
        }

        for (int i = 0; i < elsewhere.Count; i++)
        {
            LootDrop drop = elsewhere[i];
            if (drop.Debris.chunksMoveTowardPlayer)
                readyBuffer.Add(drop);
            else
                hasBouncing = true;
        }

        return hasBouncing;
    }

    private bool SceneMatches(List<LootDrop> ready)
    {
        if (ready.Count != searchScene.Count)
            return false;

        for (int i = 0; i < ready.Count; i++)
        {
            if (!searchScene.Contains(ready[i].Debris))
                return false;
        }

        return true;
    }

    private void UpdateSearchScene(List<LootDrop> ready)
    {
        searchScene.Clear();
        for (int i = 0; i < ready.Count; i++)
            searchScene.Add(ready[i].Debris);
        searchSceneTick = Game1.ticks;
    }

    private bool HasNewReadyDrops(List<LootDrop> nearby, List<LootDrop> elsewhere)
    {
        for (int i = 0; i < nearby.Count; i++)
        {
            Debris debris = nearby[i].Debris;
            if (debris.chunksMoveTowardPlayer && !searchScene.Contains(debris))
                return true;
        }

        for (int i = 0; i < elsewhere.Count; i++)
        {
            Debris debris = elsewhere[i].Debris;
            if (debris.chunksMoveTowardPlayer && !searchScene.Contains(debris))
                return true;
        }

        return false;
    }

    private static bool HasAnyTarget(Debris[] targets, List<LootDrop> ready)
    {
        for (int i = 0; i < ready.Count; i++)
        {
            Debris debris = ready[i].Debris;
            for (int t = 0; t < targets.Length; t++)
            {
                if (ReferenceEquals(targets[t], debris))
                    return true;
            }
        }

        return false;
    }

    private static bool HasAnyTarget(HashSet<Debris> targets, List<LootDrop> nearby, List<LootDrop> elsewhere)
    {
        for (int i = 0; i < nearby.Count; i++)
        {
            if (targets.Contains(nearby[i].Debris))
                return true;
        }

        for (int i = 0; i < elsewhere.Count; i++)
        {
            if (targets.Contains(elsewhere[i].Debris))
                return true;
        }

        return false;
    }

    private static bool WorthFinishing(PickupLeg active, RouteMap routes, RouteMap? exitRoutes, List<LootDrop> nearby,
        List<LootDrop> elsewhere, double valuePerTile, float pixelsPerUpdate)
    {
        double value = 0;
        for (int i = 0; i < nearby.Count; i++)
        {
            LootDrop drop = nearby[i];
            if (!active.Targets.Contains(drop.Debris))
                continue;
            if (drop.Required)
                return true;

            value += drop.Value;
        }

        for (int i = 0; i < elsewhere.Count; i++)
        {
            LootDrop drop = elsewhere[i];
            if (!active.Targets.Contains(drop.Debris))
                continue;
            if (drop.Required)
                return true;

            value += drop.Value;
        }

        double waitCost = active.WaitUntilTick is int waitUntil
            ? valuePerTile * pixelsPerUpdate * Math.Max(0, waitUntil - Game1.ticks) / TileSize
            : 0;
        if (active.FinalDestination is not Point end)
            return active.WaitUntilTick.HasValue && value > waitCost;
        if (routes.Distance(end) is not int walking)
            return false;

        if (exitRoutes?.Distance(routes.Origin) is int direct && exitRoutes.Distance(end) is int afterPickup)
            walking = DecisionRules.ExtraDistance(walking, afterPickup, direct);
        return value > waitCost + walking * valuePerTile;
    }

    private LootPlan? StartLeg(Farmer farmer, RouteMap routes, RouteMap? exitRoutes, int radius,
        List<LootDrop> nearby, List<LootDrop> elsewhere)
    {
        PickupSearch active = search!;
        search = null;
        if (active.Planner.Best is not { Steps.Count: > 0 } plan)
            return null;

        var targets = new HashSet<Debris>(plan.CoveredIds.Count);
        foreach (int id in plan.CoveredIds)
            targets.Add(active.Targets[id]);

        var legTargets = new HashSet<Debris>(plan.FirstLegCoveredIds.Count);
        foreach (int id in plan.FirstLegCoveredIds)
            legTargets.Add(active.Targets[id]);

        PickupRoutePlanner.Step first = plan.Steps[0];
        Point start = routes.Origin;
        if (first.WaitUpdates == 0)
        {
            var firstTile = new Point(first.Tile.X, first.Tile.Y);
            // If a retreat would only hurry piles already flying toward the farmer, let
            // the live pull and the ordinary forward waypoint determine when to move.
            HashSet<Debris> retreatTargets = legTargets.Count > 0 ? legTargets : targets;
            if (exitRoutes?.Distance(firstTile) > exitRoutes?.Distance(start)
                && AllContainedInNearby(retreatTargets, nearby))
                return null;
        }

        Point? finalDestination = null;
        for (int i = plan.Steps.Count - 1; i >= 0; i--)
        {
            if (plan.Steps[i].WaitUpdates == 0)
            {
                finalDestination = new Point(plan.Steps[i].Tile.X, plan.Steps[i].Tile.Y);
                break;
            }
        }

        var nextLeg = new PickupLeg(targets, legTargets, finalDestination);
        for (int i = 0; i < plan.Steps.Count; i++)
            nextLeg.RemainingSteps.Enqueue(plan.Steps[i]);

        if (!LoadNextSegment(nextLeg, routes, start, farmer.StandingPixel))
            return null;

        leg = nextLeg;
        return FollowLeg(farmer, routes, radius, nearby, elsewhere);
    }

    private LootPlan? FollowLeg(Farmer farmer, RouteMap routes, int radius, List<LootDrop> nearby,
        List<LootDrop> elsewhere)
    {
        PickupLeg active = leg!;
        if (!HasAnyTarget(active.Targets, nearby, elsewhere))
        {
            leg = null;
            return null;
        }

        if (active.WaitUntilTick is int waitUntil)
        {
            // Native debris keeps moving during planning, including with the inventory open.
            if (Game1.ticks < waitUntil)
            {
                CollectMatchingDrops(nearby, null, active.LegTargets, legDropBuffer);
                if (legDropBuffer.Count == 0 && active.RemainingSteps.Count > 0)
                    CollectMatchingDrops(nearby, null, active.Targets, legDropBuffer);
                if (legDropBuffer.Count > 0)
                    return select(legDropBuffer, routes.Origin, LootStatus.Waiting, true);
            }

            active.WaitUntilTick = null;
            if (!TryAdvanceCorner(active, farmer, routes, nearby, elsewhere))
            {
                leg = null;
                return null;
            }
        }

        if (active.WaitUntilTick is null)
        {
            while (active.Waypoints.TryPeek(out Point reached) && Navigation.IsCentered(farmer.StandingPixel, reached))
                active.Waypoints.Dequeue();

            if (active.Waypoints.Count == 0 && !TryAdvanceCorner(active, farmer, routes, nearby, elsewhere))
            {
                leg = null;
                return null;
            }
        }

        if (active.WaitUntilTick is int nextWait)
        {
            if (Game1.ticks < nextWait)
            {
                CollectMatchingDrops(nearby, null, active.LegTargets, legDropBuffer);
                if (legDropBuffer.Count == 0 && active.RemainingSteps.Count > 0)
                    CollectMatchingDrops(nearby, null, active.Targets, legDropBuffer);
                if (legDropBuffer.Count > 0)
                    return select(legDropBuffer, routes.Origin, LootStatus.Waiting, true);
            }

            leg = null;
            return null;
        }

        if (!active.Waypoints.TryPeek(out Point next))
        {
            leg = null;
            return null;
        }

        int standingRadius = radius - Navigation.CenterTolerance;
        Point endpoint = Navigation.TileCenter(next);
        for (int i = 0; i < nearby.Count; i++)
        {
            if (!PullTracker.CanPullFrom(nearby[i], endpoint, standingRadius))
                return select(nearby, routes.Origin, LootStatus.Waiting, true);
        }

        if (nearby.Count > 0
            && select(nearby, routes.Origin, LootStatus.Waiting, true) is { Status: LootStatus.InventoryFull } full)
            return full;

        CollectMatchingDrops(nearby, elsewhere, active.LegTargets, legDropBuffer);
        if (legDropBuffer.Count == 0)
        {
            // First leg is a transition segment with no direct pickups: pre-check capacity on
            // planned targets before walking so we avoid traversing an unusable transition leg.
            CollectMatchingDrops(nearby, elsewhere, active.Targets, plannedDropBuffer);
            if (tryBuildCapacityBlock(plannedDropBuffer, next) is { } blocked)
                return blocked with { DirectStep = true };
        }

        return select(legDropBuffer, next, LootStatus.Move, true) with { DirectStep = true };
    }

    private bool TryAdvanceCorner(PickupLeg active, Farmer farmer, RouteMap routes, List<LootDrop> nearby,
        List<LootDrop> elsewhere)
    {
        if (active.RemainingSteps.Count == 0 || HasNewReadyDrops(nearby, elsewhere))
            return false;

        active.LegTargets = active.Targets;
        return LoadNextSegment(active, routes, routes.Origin, farmer.StandingPixel);
    }

    private static bool LoadNextSegment(PickupLeg active, RouteMap routes, Point origin, Point standingPixel)
    {
        while (active.RemainingSteps.TryPeek(out PickupRoutePlanner.Step skipped)
            && skipped.WaitUpdates == 0
            && skipped.Tile.X == origin.X && skipped.Tile.Y == origin.Y
            && Navigation.IsCentered(standingPixel, origin))
        {
            active.RemainingSteps.Dequeue();
        }

        if (!active.RemainingSteps.TryPeek(out PickupRoutePlanner.Step first))
            return false;

        active.Waypoints.Clear();
        active.WaitUntilTick = null;

        if (first.WaitUpdates > 0)
        {
            if (first.Tile.X != origin.X || first.Tile.Y != origin.Y)
                return false;

            int updates = 0;
            while (active.RemainingSteps.TryPeek(out PickupRoutePlanner.Step step)
                && step.WaitUpdates > 0
                && step.Tile.X == origin.X && step.Tile.Y == origin.Y)
            {
                updates += step.WaitUpdates;
                active.RemainingSteps.Dequeue();
            }

            if (updates <= 0)
                return false;

            active.WaitUntilTick = Game1.ticks + updates;
            return true;
        }

        var firstTile = new Point(first.Tile.X, first.Tile.Y);
        if (firstTile == origin)
        {
            if (routes.OriginCenterBlockedByCharacter || routes.Distance(origin) is null)
                return false;

            active.RemainingSteps.Dequeue();
            active.Waypoints.Enqueue(firstTile);
            return true;
        }

        Point direction = firstTile - origin;
        if (!TryGetDirectionIndex(direction, out int directionIndex))
            return false;

        Point current = origin;
        while (active.RemainingSteps.TryPeek(out PickupRoutePlanner.Step step) && step.WaitUpdates == 0)
        {
            var tile = new Point(step.Tile.X, step.Tile.Y);
            if (tile - current != direction)
                break;
            if (!routes.TryGetEdges(current, out byte edges) || !RouteMap.HasEdge(edges, directionIndex)
                || routes.Distance(tile) is null)
                break;

            active.RemainingSteps.Dequeue();
            active.Waypoints.Enqueue(tile);
            current = tile;
        }

        return active.Waypoints.Count > 0;
    }

    private static bool TryGetDirectionIndex(Point offset, out int index)
    {
        for (int i = 0; i < Navigation.Directions.Length; i++)
        {
            if (Navigation.Directions[i] == offset)
            {
                index = i;
                return true;
            }
        }

        index = -1;
        return false;
    }

    private static bool AllContainedInNearby(HashSet<Debris> targets, List<LootDrop> nearby)
    {
        foreach (Debris target in targets)
        {
            bool found = false;
            for (int i = 0; i < nearby.Count; i++)
            {
                if (ReferenceEquals(nearby[i].Debris, target))
                {
                    found = true;
                    break;
                }
            }

            if (!found)
                return false;
        }

        return true;
    }

    private static void CollectMatchingDrops(List<LootDrop> primary, List<LootDrop>? secondary,
        HashSet<Debris> targets, List<LootDrop> destination)
    {
        destination.Clear();
        for (int i = 0; i < primary.Count; i++)
        {
            LootDrop drop = primary[i];
            if (targets.Contains(drop.Debris))
                destination.Add(drop);
        }

        if (secondary is null)
            return;

        for (int i = 0; i < secondary.Count; i++)
        {
            LootDrop drop = secondary[i];
            if (targets.Contains(drop.Debris))
                destination.Add(drop);
        }
    }

    private static int CompareRouteCandidate(LootDrop a, LootDrop b)
    {
        int required = b.Required.CompareTo(a.Required);
        if (required != 0)
            return required;

        int special = b.Special.CompareTo(a.Special);
        if (special != 0)
            return special;

        int distance = a.DistanceHere.CompareTo(b.DistanceHere);
        if (distance != 0)
            return distance;

        return b.Value.CompareTo(a.Value);
    }
}
