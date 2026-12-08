using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using Microsoft.Xna.Framework;
using StardewValley;
using StardewValley.Locations;
using PixelVector = System.Numerics.Vector2;

namespace AutoStaircase;

internal enum LootStatus
{
    Complete,
    Move,
    Waiting,
    InventoryFull,
    Unreachable,
    Planning
}

internal sealed record LootInventoryBlock(Debris Drop, Item Item, IReadOnlySet<string> ProtectedIds, bool InMagnetRange);

internal readonly record struct LootPlan(LootStatus Status, Point StandingTile = default,
    LootInventoryBlock? InventoryBlock = null, bool DirectStep = false, double Net = 0, bool Required = false);

internal readonly record struct LootSearchOptions(Func<RouteMap> SafeRoutes, float PixelsPerUpdate);

internal sealed class Loot
{
    private const int TileSize = 64;
    private const int TileCenterOffset = TileSize / 2;
    private const int PickupRadius = Debris.marginForChunkPickup;
    private const int NativePullSpeed = 8;
    private const int PullGraceTicks = 8;
    private const int PausedPullGraceTicks = 12;
    private const int SearchDropLimit = 24;
    private const int SearchExpansionBatch = 64;
    private const int SearchLegLimit = 6;
    private static readonly long SearchSlice = Stopwatch.Frequency / 1000;
    private static readonly long SearchTimeout = Stopwatch.Frequency * 120 / 1000;

    private readonly record struct DropGeometry(Vector2 Center, Vector2 Min, Vector2 Max)
    {
        public float DistanceFrom(Point point) => Math.Max(
            Math.Max(Math.Abs(Min.X - point.X), Math.Abs(Max.X - point.X)),
            Math.Max(Math.Abs(Min.Y - point.Y), Math.Abs(Max.Y - point.Y)));

        public float PullDistanceFrom(Point point) => Math.Max(Math.Abs(Min.X - point.X), Math.Abs(Max.X - point.X))
            + Math.Max(Math.Abs(Min.Y - point.Y), Math.Abs(Max.Y - point.Y));
    }

    private readonly record struct PullProgress(DropGeometry Geometry, int LastProgressTick);
    private sealed record Drop(Debris Debris, Item Item, DropGeometry Geometry, float DistanceHere,
        double Value, bool Required, bool Special, bool InMagnetRange);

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

    private sealed record PickupLeg(Queue<Point> Waypoints, HashSet<Debris> Targets, HashSet<Debris> LegTargets,
        int? WaitUntilTick = null);

    private sealed class PickupStop(Point tile, int distance, int detour)
    {
        public Point Tile { get; } = tile;
        public int Distance { get; } = distance;
        public int Detour { get; } = detour;
        public List<Drop> Drops { get; } = [];
        public double Value { get; private set; }
        public int RequiredCount { get; private set; }
        public int CloseCount { get; private set; }
        public float FarthestGap { get; private set; }

        public void Add(Drop drop, float distanceToDrop)
        {
            Drops.Add(drop);
            Value += drop.Value;
            if (drop.Required)
                RequiredCount++;
            float gap = distanceToDrop - (PickupRadius - Navigation.CenterTolerance);
            if (gap <= 0)
                CloseCount++;
            FarthestGap = Math.Max(FarthestGap, gap);
        }
    }

    private readonly HashSet<Debris> selected = [];
    private readonly HashSet<Debris> skipped = [];
    private readonly HashSet<(Point Origin, Point Stand)> rejectedStops = [];
    private readonly Dictionary<Debris, int> waitingUpdates = [];
    private readonly Dictionary<Debris, PullProgress> pullProgress = [];
    private readonly HashSet<Debris> pullPauseAttempted = [];
    private readonly HashSet<Debris> walkAfterPullPause = [];
    private readonly HashSet<Point> searchedTiles = [];
    private HashSet<Debris> searchScene = [];
    private PickupSearch? search;
    private PickupLeg? leg;
    private bool rejectedLeg;
    private (Point Tile, HashSet<Debris> Drops)? committedStop;
    private List<Drop>? unsettled;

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

    internal void CancelRoutePlanning()
    {
        // A pending search has not committed a leg. A later floor decision, such as
        // an on-the-spot mining failure, can still make this pickup worthwhile.
        if (search is { } unused)
            searchedTiles.Remove(unused.Origin);
        search = null;
        leg = null;
        rejectedLeg = false;
    }

    internal void RejectRouteStep()
    {
        CancelRoutePlanning();
        rejectedLeg = true;
    }

    internal void RejectStop(Point origin, Point stand)
    {
        rejectedStops.Add((origin, stand));
        committedStop = null;
        RejectRouteStep();
    }

    internal void SkipDrop(Debris drop)
    {
        skipped.Add(drop);
        selected.Remove(drop);
        pullProgress.Remove(drop);
        waitingUpdates.Remove(drop);
        committedStop = null;
        CancelRoutePlanning();
    }

    internal bool CanBeginPullPause(GameLocation location, Farmer farmer) =>
        IsPullingUnsettled(location, farmer, starting: true);

    internal bool HasPullToProtect(GameLocation location, Farmer farmer, Func<Item, double> value)
    {
        Point position = farmer.StandingPixel;
        int radius = farmer.GetAppliedMagneticRadius();
        foreach (Debris debris in location.debris)
        {
            if (debris.Chunks.Count == 0 || skipped.Contains(debris))
                continue;

            if (selected.Contains(debris))
                return true;
            if (HasNativePull(farmer, debris) && (debris.isEssentialItem() || IsInRange(GetGeometry(debris).Center, position, radius))
                && ToItem(debris) is { } item && value(item) > 0)
                return true;
        }

        return false;
    }

    internal bool CanLeadPullsTowards(GameLocation location, Farmer farmer, Point nextWaypoint, Func<Item, double> value)
    {
        Point position = farmer.StandingPixel;
        if (Navigation.IsCentered(position, nextWaypoint))
            return false;

        Point end = Navigation.TileCenter(nextWaypoint);
        int radius = farmer.GetAppliedMagneticRadius();
        // Keep room for centering error and one native update of debris moving away.
        int safeRadius = radius - Navigation.CenterTolerance - NativePullSpeed;
        bool attachedAny = false;
        foreach (Debris debris in location.debris)
        {
            if (debris.Chunks.Count == 0 || skipped.Contains(debris))
                continue;

            bool attached = HasNativePull(farmer, debris);
            bool required = selected.Contains(debris);
            if (!(required || attached) || ToItem(debris) is not { } item || (!required && value(item) <= 0))
                continue;

            if (!attached || walkAfterPullPause.Contains(debris) || !CanAccept(farmer, debris, item))
                return false;

            if (!debris.isEssentialItem())
            {
                Vector2 center = GetGeometry(debris).Center;
                if (!IsInRange(center, position, radius) || !IsInRange(center, end, safeRadius))
                    return false;
            }

            attachedAny = true;
        }

        return attachedAny;
    }

    internal void BeginPullPause()
    {
        foreach (Drop drop in unsettled!)
        {
            pullPauseAttempted.Add(drop.Debris);
            pullProgress.Remove(drop.Debris);
        }
    }

    internal bool ContinuePullPause(GameLocation location, Farmer farmer)
    {
        if (IsPullingUnsettled(location, farmer, starting: false))
            return true;

        bool retryOnFoot = false;
        foreach (Drop drop in unsettled!)
        {
            if (drop.Debris.Chunks.Count > 0 && location.debris.Contains(drop.Debris))
                retryOnFoot |= walkAfterPullPause.Add(drop.Debris);
        }

        if (retryOnFoot)
        {
            // Drop the simulated wait. The next plan looks for a closer standing position.
            committedStop = null;
            CancelRoutePlanning();
        }
        return false;
    }

    private bool IsPullingUnsettled(GameLocation location, Farmer farmer, bool starting)
    {
        if (unsettled is null)
            return false;

        Point position = farmer.StandingPixel;
        int radius = farmer.GetAppliedMagneticRadius();
        bool pulling = false;
        foreach (Drop drop in unsettled)
        {
            Debris debris = drop.Debris;
            if (debris.Chunks.Count == 0 || !location.debris.Contains(debris) || (starting && pullPauseAttempted.Contains(debris)))
                continue;

            DropGeometry geometry = GetGeometry(debris);
            bool inRange = debris.isEssentialItem() || IsInRange(geometry.Center, position, radius);
            pulling |= IsPullingTo(farmer, debris, geometry, position, inRange, holding: !starting);
        }

        return pulling;
    }

    internal int SkipUnsettled(int? waitLimit = null)
    {
        int count = 0;
        foreach (Drop drop in unsettled!)
        {
            if (waitLimit is int limit)
            {
                int updates = waitingUpdates.GetValueOrDefault(drop.Debris) + 1;
                if (updates < limit)
                {
                    waitingUpdates[drop.Debris] = updates;
                    continue;
                }
            }

            SkipDrop(drop.Debris);
            count++;
        }
        unsettled = null;
        return count;
    }

    public LootPlan Plan(
        GameLocation location,
        Farmer farmer,
        RouteMap routes,
        RouteMap? exitRoutes,
        Func<Item, double> value,
        double valuePerTile,
        double settleCost,
        int ordinaryCap,
        MiningItemPolicy policy,
        IReadOnlySet<Debris> chestRewards,
        Func<Point, Point?>? nextWaypoint = null,
        LootSearchOptions? searchOptions = null,
        bool commit = true,
        bool preferExitProgress = false,
        int? magneticRadius = null,
        bool chestRewardsOnly = false)
    {
        selected.RemoveWhere(debris => debris.Chunks.Count == 0 || !location.debris.Contains(debris)
            || (preferExitProgress && !HasNativePull(farmer, debris)));
        int? committedDistance = committedStop is { } pending ? routes.Distance(pending.Tile) : null;
        if (committedDistance is null)
            committedStop = null;

        bool hasSelected = selected.Count > 0;
        int? directDistance = exitRoutes?.Distance(routes.Origin);
        int radius = magneticRadius ?? farmer.GetAppliedMagneticRadius();
        int standingRadius = radius - Navigation.CenterTolerance;
        Point position = farmer.StandingPixel;
        var nearby = new List<Drop>();
        var elsewhere = new List<Drop>();
        var committedDrops = new List<Drop>();
        double nearbyValue = 0;

        foreach (Debris debris in location.debris)
        {
            if (skipped.Contains(debris))
                continue;

            Item? item = ToItem(debris);
            if (item is null)
                continue;

            bool chestReward = chestRewards.Contains(debris);
            if (chestRewardsOnly && !chestReward)
                continue;

            ItemHandling? handling = policy.HandlingFor(item.QualifiedItemId);
            bool target = MiningItemPolicy.Includes(handling, ItemHandling.Target);
            bool required = chestReward || selected.Contains(debris)
                || location is VolcanoDungeon && target;
            if (handling == ItemHandling.Discard && !required)
                continue;

            int quantity = debris.item?.Stack ?? debris.Chunks.Count;
            double stackValue = value(item) * quantity;
            bool priority = MiningItemPolicy.Includes(handling, ItemHandling.Priority);
            bool special = chestReward || target || priority;
            bool nearbyPriority = policy.HasTargets && priority;
            if (!required && !special && stackValue <= 0)
                continue;

            DropGeometry geometry = GetGeometry(debris);
            float distanceHere = geometry.DistanceFrom(position);
            bool inMagnetRange = debris.isEssentialItem() || IsInRange(geometry.Center, position, radius);
            if (nearbyPriority && !inMagnetRange && !target && !required)
                continue;
            var drop = new Drop(debris, item, geometry, distanceHere, stackValue, required, special, inMagnetRange);
            if (!walkAfterPullPause.Contains(debris)
                && (nearbyPriority && inMagnetRange || IsPullingTo(farmer, debris, geometry, position, inMagnetRange)
                    || inMagnetRange && distanceHere <= PickupRadius))
            {
                // Incidental ordinary pickups can join the sweep if they fit. Inventory
                // cleanup remains available for the groups and priorities we chose to collect.
                if (required || special || preferExitProgress || CanAccept(farmer, drop))
                {
                    nearby.Add(drop);
                    nearbyValue += drop.Value;
                }
            }
            else
                elsewhere.Add(drop);

            if (committedStop is { } stop && stop.Drops.Contains(debris)
                && CanPullFrom(drop, Navigation.TileCenter(stop.Tile), standingRadius))
                committedDrops.Add(drop);
        }

        if (committedStop is { } commitment)
        {
            if (committedDrops.Count > 0 && !Navigation.IsCentered(position, commitment.Tile))
            {
                int? detour = DetourTo(commitment.Tile, committedDistance!.Value);
                double net = detour is int distance ? PickupNet(committedDrops.Sum(drop => drop.Value), distance) : 0;
                bool required = !preferExitProgress || committedDrops.Exists(drop => drop.Required);
                if (required || net > 0)
                    return MoveTo(farmer, routes, commitment.Tile, committedDrops, nearby, standingRadius, nextWaypoint, commit)
                        with { Net = net, Required = required };
            }

            committedStop = null;
        }

        if (searchOptions is { } options && !elsewhere.Exists(drop => walkAfterPullPause.Contains(drop.Debris))
            && PlanRoute(farmer, routes, exitRoutes, valuePerTile, ordinaryCap, radius, nearby, elsewhere,
                options, commit, preferExitProgress) is { } routePlan)
        {
            bool required = hasSelected || location is VolcanoDungeon
                && (nearby.Exists(drop => drop.Required) || elsewhere.Exists(drop => drop.Required));
            return routePlan with { Required = required };
        }

        var stops = new Dictionary<Point, PickupStop>();
        List<Drop>? unreachable = null;
        List<Drop>? stillBouncing = null;

        // A native ore drop is frequently one Debris per piece. Use the combined value of the
        // pieces pulled from the same standing tile to decide whether the shared walk is worthwhile.
        foreach (Drop drop in elsewhere)
        {
            Vector2 center = drop.Geometry.Center;
            int firstX = (int)Math.Ceiling((center.X - standingRadius - TileCenterOffset) / TileSize);
            int lastX = (int)Math.Floor((center.X + standingRadius - TileCenterOffset) / TileSize);
            int firstY = (int)Math.Ceiling((center.Y - standingRadius - TileCenterOffset) / TileSize);
            int lastY = (int)Math.Floor((center.Y + standingRadius - TileCenterOffset) / TileSize);
            bool reachable = false;
            for (int y = firstY; y <= lastY; y++)
            {
                for (int x = firstX; x <= lastX; x++)
                {
                    var tile = new Point(x, y);
                    float distanceToDrop = drop.Geometry.DistanceFrom(Navigation.TileCenter(tile));
                    if (distanceToDrop + Navigation.CenterTolerance >= drop.DistanceHere)
                        continue;

                    if (!stops.TryGetValue(tile, out PickupStop? stop))
                    {
                        if (routes.Distance(tile) is not int distance || DetourTo(tile, distance) is not int detour
                            || rejectedStops.Contains((routes.Origin, tile)))
                            continue;

                        stops.Add(tile, stop = new PickupStop(tile, distance, detour));
                    }

                    if (!DecisionRules.AllowsDetour(stop.Detour, ordinaryCap, drop.Required || drop.Special))
                        continue;

                    stop.Add(drop, distanceToDrop);
                    reachable = true;
                }
            }
            if (drop.Required && !reachable && !drop.InMagnetRange)
            {
                if (drop.Debris.chunksMoveTowardPlayer)
                    (unreachable ??= []).Add(drop);
                else
                    (stillBouncing ??= []).Add(drop);
            }
        }

        PickupStop? best = null;
        double bestNet = 0;
        foreach (PickupStop stop in stops.Values)
        {
            double net = PickupNet(stop.Value, stop.Detour);
            if (stop.Drops.Count > 0 && (stop.RequiredCount > 0 || net > 0)
                && (best is null || ComesBefore(stop, net, best, bestNet)))
            {
                best = stop;
                bestNet = net;
            }
        }

        if (best is not null)
        {
            LootPlan plan = MoveTo(farmer, routes, best.Tile, best.Drops, nearby, standingRadius, nextWaypoint, commit);
            if (commit && plan.Status is LootStatus.Move or LootStatus.InventoryFull)
            {
                var group = new HashSet<Debris>();
                foreach (Drop drop in best.Drops)
                    group.Add(drop.Debris);
                committedStop = (best.Tile, group);
            }
            return plan with { Net = bestNet, Required = hasSelected || nearby.Exists(drop => drop.Special)
                || location is VolcanoDungeon && best.RequiredCount > 0 };
        }

        if (nearby.Count > 0)
            return WaitForNearby(PickupNet(nearbyValue));

        // A wall may prevent reaching the collection radius. Native attraction can still pull
        // the item from here when the farmer is inside the wider magnet range.
        foreach (Drop drop in elsewhere)
        {
            if (!drop.InMagnetRange)
                continue;

            nearby.Add(drop);
            nearbyValue += drop.Value;
        }
        if (nearby.Count > 0)
        {
            double net = PickupNet(nearbyValue);
            if (net > 0)
                return WaitForNearby(net);

            nearby.RemoveAll(drop => !drop.Required && !drop.Special);
            if (nearby.Count > 0)
                return WaitForNearby(PickupNet(nearby.Sum(drop => drop.Value)));
        }

        if (stillBouncing is not null)
        {
            if (commit)
                unsettled = stillBouncing;
            return new LootPlan(LootStatus.Waiting, routes.Origin, Required: true);
        }

        if (unreachable is not null)
        {
            if (commit)
                unsettled = unreachable;
            return new LootPlan(LootStatus.Unreachable, Required: true);
        }

        return new LootPlan(LootStatus.Complete);

        double PickupNet(double stackValue, int detour = 0) => DecisionRules.PickupNet(stackValue, detour, valuePerTile, settleCost);

        int? DetourTo(Point tile, int distance) => directDistance is not int direct ? distance
            : exitRoutes!.Distance(tile) is int toExit ? DecisionRules.ExtraDistance(distance, toExit, direct) : null;

        // A priority drop already in magnet range keeps the existing wait even at a non-positive net.
        LootPlan WaitForNearby(double net) => Select(farmer, nearby, routes.Origin, LootStatus.Waiting, commit)
            with { Net = net, Required = hasSelected || nearby.Exists(drop => drop.Special) };
    }

    public void Reset()
    {
        selected.Clear();
        skipped.Clear();
        rejectedStops.Clear();
        waitingUpdates.Clear();
        pullProgress.Clear();
        pullPauseAttempted.Clear();
        walkAfterPullPause.Clear();
        searchedTiles.Clear();
        searchScene.Clear();
        CancelRoutePlanning();
        committedStop = null;
        unsettled = null;
    }

    private LootPlan? PlanRoute(Farmer farmer, RouteMap routes, RouteMap? exitRoutes, double valuePerTile,
        int ordinaryCap, int radius, List<Drop> nearby, List<Drop> elsewhere, LootSearchOptions options, bool commit,
        bool preferExitProgress)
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
            search = null;
            return null;
        }

        if (search is null && elsewhere.Count == 0 && (nearby.Count == 0 || exit is null || exit == origin))
            return null;

        var ready = nearby.Concat(elsewhere).Where(drop => drop.Debris.chunksMoveTowardPlayer).ToArray();
        if (!searchScene.SetEquals(ready.Select(drop => drop.Debris)))
        {
            searchScene = ready.Select(drop => drop.Debris).ToHashSet();
            searchedTiles.Clear();
            // A new explosion drop or a native pickup changes the comparisons. Keep the
            // original deadline so movement cannot be postponed by a stream of new drops.
            search = null;
        }

        if (search is null)
        {
            if (ready.Length == 0 || searchedTiles.Count >= SearchLegLimit || !searchedTiles.Add(origin)
                || Stopwatch.GetTimestamp() >= started + SearchTimeout)
                return null;

            Drop[] candidates = ready.OrderByDescending(drop => drop.Required).ThenByDescending(drop => drop.Special)
                .ThenBy(drop => drop.DistanceHere).ThenByDescending(drop => drop.Value)
                .Where(drop => CanAccept(farmer, drop)).Take(SearchDropLimit).ToArray();
            if (candidates.Length == 0)
                return null;

            RouteMap safe = options.SafeRoutes();
            if (safe.OriginCenterBlockedByCharacter)
                return null;
            var safeExitDistances = exit is Point destination && !ReferenceEquals(safe, routes)
                ? safe.DistancesTo(destination) : null;
            if (safeExitDistances is not null && !safeExitDistances.ContainsKey(origin))
                return null;

            PickupRoutePlanner.Node? GetNode(PickupRoutePlanner.Cell cell)
            {
                var tile = new Point(cell.X, cell.Y);
                if (safe.Distance(tile) is null)
                    return null;

                byte directions = 0;
                for (int i = 0; i < Navigation.Directions.Length; i++)
                {
                    if (safe.HasStep(tile, i))
                        directions |= (byte)(1 << i);
                }
                int? distance = safeExitDistances is null ? exitRoutes?.Distance(tile)
                    : safeExitDistances.TryGetValue(tile, out int remaining) ? remaining : null;
                return new PickupRoutePlanner.Node(directions, distance);
            }

            // Native attraction averages chunk positions with a half-tile offset. Y velocity
            // is stored as upward motion and becomes negative on the screen.
            PickupRoutePlanner.Drop[] snapshot = candidates.Select((drop, id) => new PickupRoutePlanner.Drop(id,
                drop.Debris.Chunks.Select(chunk => new PickupRoutePlanner.Chunk(
                    new PixelVector(chunk.position.Value.X + TileCenterOffset, chunk.position.Value.Y + TileCenterOffset),
                    new PixelVector(chunk.xVelocity.Value, -chunk.yVelocity.Value))).ToArray(),
                drop.Value, drop.Required, drop.Special, drop.Debris.isEssentialItem(), Ready: true)).ToArray();
            var planner = new PickupRoutePlanner(GetNode, new PickupRoutePlanner.Cell(origin.X, origin.Y),
                new PixelVector(position.X, position.Y), exit is Point goal ? new PickupRoutePlanner.Cell(goal.X, goal.Y) : null,
                snapshot, radius, options.PixelsPerUpdate,
                valuePerTile * options.PixelsPerUpdate / TileSize, ordinaryCap);
            search = new PickupSearch(planner, candidates.Select(drop => drop.Debris).ToArray(), origin, position, exit,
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

    private static bool WorthFinishing(PickupLeg leg, RouteMap routes, RouteMap? exitRoutes, List<Drop> nearby,
        List<Drop> elsewhere, double valuePerTile, float pixelsPerUpdate)
    {
        double value = 0;
        foreach (Drop drop in nearby.Concat(elsewhere))
        {
            if (!leg.Targets.Contains(drop.Debris))
                continue;
            if (drop.Required)
                return true;

            value += drop.Value;
        }

        if (leg.WaitUntilTick is int waitUntil)
            return value > valuePerTile * pixelsPerUpdate * Math.Max(0, waitUntil - Game1.ticks) / TileSize;
        if (leg.Waypoints.Count == 0)
            return false;

        Point end = leg.Waypoints.Last();
        if (routes.Distance(end) is not int walking)
            return false;

        if (exitRoutes?.Distance(routes.Origin) is int direct && exitRoutes.Distance(end) is int afterPickup)
            walking = DecisionRules.ExtraDistance(walking, afterPickup, direct);
        return value > walking * valuePerTile;
    }

    private LootPlan? StartLeg(Farmer farmer, RouteMap routes, RouteMap? exitRoutes, int radius, List<Drop> nearby,
        List<Drop> elsewhere)
    {
        PickupSearch active = search!;
        search = null;
        if (active.Planner.Best is not { Steps.Count: > 0 } plan)
            return null;

        var targets = plan.CoveredIds.Select(id => active.Targets[id]).ToHashSet();
        var legTargets = plan.FirstLegCoveredIds.Select(id => active.Targets[id]).ToHashSet();
        PickupRoutePlanner.Step first = plan.Steps[0];
        if (first.WaitUpdates > 0)
        {
            int updates = plan.Steps.TakeWhile(step => step.WaitUpdates > 0).Sum(step => step.WaitUpdates);
            leg = new PickupLeg(new Queue<Point>(), targets, legTargets, Game1.ticks + updates);
            return FollowLeg(farmer, routes, radius, nearby, elsewhere);
        }

        var waypoints = new Queue<Point>();
        Point start = routes.Origin;
        var firstTile = new Point(first.Tile.X, first.Tile.Y);
        // If a retreat would only hurry piles already flying toward the farmer, let
        // the live pull and the ordinary forward waypoint determine when to move.
        var retreatTargets = legTargets.Count > 0 ? legTargets : targets;
        if (exitRoutes?.Distance(firstTile) > exitRoutes?.Distance(start)
            && retreatTargets.All(target => nearby.Any(drop => drop.Debris == target)))
            return null;

        Point direction = firstTile - start;
        foreach (PickupRoutePlanner.Step step in plan.Steps)
        {
            var tile = new Point(step.Tile.X, step.Tile.Y);
            if (step.WaitUpdates > 0 || tile - start != direction)
                break;

            waypoints.Enqueue(tile);
            start = tile;
        }

        leg = new PickupLeg(waypoints, targets, legTargets);
        return FollowLeg(farmer, routes, radius, nearby, elsewhere);
    }

    private LootPlan? FollowLeg(Farmer farmer, RouteMap routes, int radius, List<Drop> nearby,
        List<Drop> elsewhere)
    {
        PickupLeg active = leg!;
        if (active.WaitUntilTick is int waitUntil)
        {
            // Native debris keeps moving during planning, including with the inventory open.
            if (Game1.ticks < waitUntil)
            {
                var waiting = nearby.Where(drop => active.LegTargets.Contains(drop.Debris)).ToList();
                if (waiting.Count > 0)
                    return Select(farmer, waiting, routes.Origin, LootStatus.Waiting);
            }

            leg = null;
            return null;
        }

        while (active.Waypoints.TryPeek(out Point reached) && Navigation.IsCentered(farmer.StandingPixel, reached))
            active.Waypoints.Dequeue();

        if (!active.Waypoints.TryPeek(out Point next)
            || !nearby.Concat(elsewhere).Any(drop => active.Targets.Contains(drop.Debris)))
        {
            leg = null;
            return null;
        }

        int standingRadius = radius - Navigation.CenterTolerance;
        Point endpoint = Navigation.TileCenter(next);
        if (nearby.Any(drop => !CanPullFrom(drop, endpoint, standingRadius)))
            return Select(farmer, nearby, routes.Origin, LootStatus.Waiting);

        if (nearby.Count > 0 && Select(farmer, nearby, routes.Origin, LootStatus.Waiting) is { Status: LootStatus.InventoryFull } full)
            return full;

        var targets = nearby.Concat(elsewhere).Where(drop => active.LegTargets.Contains(drop.Debris)).ToList();
        return Select(farmer, targets, next, LootStatus.Move) with { DirectStep = true };
    }

    private LootPlan MoveTo(Farmer farmer, RouteMap routes, Point tile, List<Drop> targets,
        List<Drop> nearby, int standingRadius, Func<Point, Point?>? nextWaypoint, bool commit)
    {
        Point? step = nextWaypoint is null ? routes.NextStep(tile) : nextWaypoint(tile);
        Point next = Navigation.TileCenter(step ?? routes.Origin);
        foreach (Drop drop in nearby)
        {
            if (!CanPullFrom(drop, next, standingRadius))
                return Select(farmer, nearby, routes.Origin, LootStatus.Waiting, commit);
        }

        if (commit)
        {
            foreach (Drop drop in nearby)
                selected.Add(drop.Debris);
        }

        return Select(farmer, targets, tile, LootStatus.Move, commit);
    }

    private static bool CanPullFrom(Drop drop, Point position, int radius) =>
        drop.Debris.isEssentialItem() || IsInRange(drop.Geometry.Center, position, radius);

    private static DropGeometry GetGeometry(Debris debris)
    {
        // The game averages a pile for attraction, but tests every chunk for collection.
        Vector2 sum = Vector2.Zero;
        var min = new Vector2(float.PositiveInfinity);
        var max = new Vector2(float.NegativeInfinity);
        foreach (Chunk chunk in debris.Chunks)
        {
            Vector2 position = chunk.position.Value + new Vector2(TileCenterOffset);
            sum += position;
            min = Vector2.Min(min, position);
            max = Vector2.Max(max, position);
        }

        return new DropGeometry(sum / debris.Chunks.Count, min, max);
    }

    private bool IsPullingTo(Farmer farmer, Debris debris, DropGeometry geometry, Point position, bool inRange,
        bool holding = false)
    {
        if (!inRange || !HasNativePull(farmer, debris))
        {
            pullProgress.Remove(debris);
            return false;
        }

        // Give a new native attachment time to start moving. After that, compare both samples
        // from the current farmer position so walking closer does not count as movement of the drop.
        int lastProgress = Game1.ticks;
        if (pullProgress.TryGetValue(debris, out PullProgress previous))
        {
            // While paused, motion on either axis can advance a pile. Keep the last
            // useful sample so tiny oscillations cannot restart the grace period.
            if (holding && geometry.PullDistanceFrom(position) + 1 > previous.Geometry.PullDistanceFrom(position))
                return Game1.ticks - previous.LastProgressTick <= PausedPullGraceTicks;
            if (!holding && geometry.DistanceFrom(position) >= previous.Geometry.DistanceFrom(position))
                lastProgress = previous.LastProgressTick;
        }

        pullProgress[debris] = new PullProgress(geometry, lastProgress);
        return Game1.ticks - lastProgress <= PullGraceTicks;
    }

    private static bool IsInRange(Vector2 center, Point position, int radius) =>
        Math.Abs(center.X - position.X) <= radius && Math.Abs(center.Y - position.Y) <= radius;

    private static bool HasNativePull(Farmer farmer, Debris debris) =>
        debris.chunksMoveTowardPlayer && ReferenceEquals(debris.player.Value, farmer);

    private LootPlan Select(Farmer farmer, List<Drop> drops, Point tile, LootStatus success, bool commit = true)
    {
        Drop? blocked = null;
        foreach (Drop drop in drops)
        {
            if (!CanAccept(farmer, drop))
                blocked ??= drop;
            else if (commit)
                selected.Add(drop.Debris);
        }

        if (blocked is not null)
        {
            if (!commit)
                return new LootPlan(LootStatus.InventoryFull, tile);

            var protectedIds = drops.Select(drop => drop.Item.QualifiedItemId).ToHashSet(StringComparer.Ordinal);
            foreach (Debris pending in selected)
            {
                if (ToItem(pending) is { } item)
                    protectedIds.Add(item.QualifiedItemId);
            }
            return new LootPlan(LootStatus.InventoryFull, tile,
                new LootInventoryBlock(blocked.Debris, blocked.Item, protectedIds, blocked.InMagnetRange));
        }

        if (commit && success == LootStatus.Waiting)
            unsettled = drops;
        return new LootPlan(success, tile);
    }

    private static bool ComesBefore(PickupStop candidate, double net, PickupStop other, double otherNet)
    {
        // Recover as much of the previously selected group as possible when a new stop is needed.
        if (candidate.RequiredCount != other.RequiredCount)
            return candidate.RequiredCount > other.RequiredCount;

        if (net != otherNet)
            return net > otherNet;

        if (candidate.CloseCount != other.CloseCount)
            return candidate.CloseCount > other.CloseCount;

        if (candidate.FarthestGap != other.FarthestGap)
            return candidate.FarthestGap < other.FarthestGap;

        return candidate.Detour < other.Detour
            || (candidate.Detour == other.Detour && candidate.Distance < other.Distance)
            || (candidate.Detour == other.Detour && candidate.Distance == other.Distance && candidate.Value > other.Value);
    }

    private static Item? ToItem(Debris debris)
    {
        if (debris.Chunks.Count == 0)
            return null;

        return debris.debrisType.Value switch
        {
            Debris.DebrisType.ARCHAEOLOGY or Debris.DebrisType.OBJECT or Debris.DebrisType.RESOURCE =>
                debris.item ?? (debris.itemId.Value is string id ? ItemRegistry.Create(id, 1, debris.itemQuality) : null),
            _ => null
        };
    }

    private static bool CanAccept(Farmer farmer, Drop drop) => CanAccept(farmer, drop.Debris, drop.Item);

    private static bool CanAccept(Farmer farmer, Debris debris, Item item)
    {
        // Physical item stacks travel as one item. Resource debris is collected one chunk at a time.
        if (debris.item is Item physicalItem && debris.debrisType.Value != Debris.DebrisType.RESOURCE)
            return farmer.couldInventoryAcceptThisItem(physicalItem);

        return farmer.couldInventoryAcceptThisItem(item.QualifiedItemId, 1,
            debris.debrisType.Value == Debris.DebrisType.RESOURCE ? 0 : item.Quality);
    }
}
