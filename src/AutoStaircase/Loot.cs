using System;
using System.Collections.Generic;
using System.Diagnostics;
using Microsoft.Xna.Framework;
using StardewValley;
using StardewValley.Locations;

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

internal readonly record struct DropItemInfo(string QualifiedItemId, int Quality, Item? PhysicalItem)
{
    internal Item Materialize() => PhysicalItem ?? ItemRegistry.Create(QualifiedItemId, 1, Quality);
}

internal readonly record struct DropGeometry(Vector2 Center, Vector2 Min, Vector2 Max)
{
    public float DistanceFrom(Point point) => Math.Max(
        Math.Max(Math.Abs(Min.X - point.X), Math.Abs(Max.X - point.X)),
        Math.Max(Math.Abs(Min.Y - point.Y), Math.Abs(Max.Y - point.Y)));

    public float PullDistanceFrom(Point point) => Math.Max(Math.Abs(Min.X - point.X), Math.Abs(Max.X - point.X))
        + Math.Max(Math.Abs(Min.Y - point.Y), Math.Abs(Max.Y - point.Y));
}

internal readonly record struct LootDrop(Debris Debris, DropItemInfo ItemInfo, DropGeometry Geometry,
    float DistanceHere, double Value, bool Required, bool Special, bool InMagnetRange, bool CanAccept);

internal sealed class Loot
{
    private const int TileSize = 64;
    private const int TileCenterOffset = TileSize / 2;
    private const int PickupRadius = Debris.marginForChunkPickup;
    private const int NativePullSpeed = 8;

    static Loot()
    {
        // PickupRoutePlanner encodes Navigation.Directions into 4-bit edge masks in North, East, South, West
        // order and mirrors the tile/pickup constants below.
        Debug.Assert(Navigation.Directions.Length == 4);
        Debug.Assert(Navigation.Directions[0] == new Point(0, -1));
        Debug.Assert(Navigation.Directions[1] == new Point(1, 0));
        Debug.Assert(Navigation.Directions[2] == new Point(0, 1));
        Debug.Assert(Navigation.Directions[3] == new Point(-1, 0));
        Debug.Assert(Navigation.CenterTolerance == 7);
        Debug.Assert(TileSize == Game1.tileSize);
        Debug.Assert(PickupRadius == 64);
    }

    private sealed class PickupStop(Point tile, int distance, int detour)
    {
        public Point Tile { get; private set; } = tile;
        public int Distance { get; private set; } = distance;
        public int Detour { get; private set; } = detour;
        public List<LootDrop> Drops { get; } = [];
        public double Value { get; private set; }
        public int RequiredCount { get; private set; }
        public int CloseCount { get; private set; }
        public float FarthestGap { get; private set; }

        public void Reset(Point tile, int distance, int detour)
        {
            Tile = tile;
            Distance = distance;
            Detour = detour;
            Drops.Clear();
            Value = 0;
            RequiredCount = 0;
            CloseCount = 0;
            FarthestGap = 0;
        }

        public void ClearDrops() => Drops.Clear();

        public void Add(in LootDrop drop, float distanceToDrop)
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

    private readonly PullTracker pullTracker = new();
    private readonly PickupRouteSession routeSession;
    private readonly Dictionary<string, string?> qualifiedIdCache = new(StringComparer.Ordinal);
    private readonly HashSet<Debris> selected = [];
    private readonly HashSet<Debris> skipped = [];
    private readonly HashSet<(Point Origin, Point Stand)> rejectedStops = [];
    private readonly HashSet<Debris> activeDebris = [];
    private readonly List<Debris> staleDebris = [];
    private readonly List<LootDrop> nearby = [];
    private readonly List<LootDrop> elsewhere = [];
    private readonly List<LootDrop> committedDrops = [];
    private readonly List<LootDrop> unreachableDrops = [];
    private readonly List<LootDrop> bouncingDrops = [];
    private readonly Dictionary<Point, PickupStop> stops = [];
    private readonly List<PickupStop> stopPool = [];
    private readonly HashSet<Debris> committedStopDrops = [];
    private Point? committedStopTile;

    internal Loot()
    {
        routeSession = new PickupRouteSession(Select, TryBuildCapacityBlock);
    }

    internal bool IsPlanning => routeSession.IsPlanning;

    internal double PlanningElapsedMilliseconds => routeSession.PlanningElapsedMilliseconds;

    internal bool AdvancePlanning() => routeSession.AdvancePlanning();

    internal void CancelRoutePlanning() => routeSession.Cancel();

    internal void RejectRouteStep() => routeSession.RejectStep();

    internal void RejectStop(Point origin, Point stand)
    {
        rejectedStops.Add((origin, stand));
        ClearCommittedStop();
        routeSession.RejectStep();
    }

    internal void SkipDrop(Debris drop)
    {
        skipped.Add(drop);
        selected.Remove(drop);
        pullTracker.ForgetDrop(drop);
        ClearCommittedStop();
        routeSession.Cancel();
    }

    internal bool CanBeginPullPause(GameLocation location, Farmer farmer) =>
        pullTracker.CanBeginPullPause(location, farmer);

    internal bool HasPullToProtect(GameLocation location, Farmer farmer, Func<Item, double> value) =>
        HasPullToProtect(location, farmer,
            (qualifiedId, quality, physical) => value(physical ?? ItemRegistry.Create(qualifiedId, 1, quality)));

    internal bool HasPullToProtect(GameLocation location, Farmer farmer, Func<string, int, Item?, double> value)
    {
        Point position = farmer.StandingPixel;
        int radius = farmer.GetAppliedMagneticRadius();
        foreach (Debris debris in location.debris)
        {
            if (debris.Chunks.Count == 0 || skipped.Contains(debris) || PullTracker.IsPulledByOtherPlayer(farmer, debris))
                continue;

            if (selected.Contains(debris))
                return true;
            if (PullTracker.HasNativePull(farmer, debris)
                && (debris.isEssentialItem() || PullTracker.IsInRange(PullTracker.GetGeometry(debris).Center, position, radius))
                && TryGetDropInfo(debris, out DropItemInfo info)
                && value(info.QualifiedItemId, info.Quality, info.PhysicalItem) > 0)
                return true;
        }

        return false;
    }

    internal bool CanLeadPullsTowards(GameLocation location, Farmer farmer, Point nextWaypoint, Func<Item, double> value) =>
        CanLeadPullsTowards(location, farmer, nextWaypoint,
            (qualifiedId, quality, physical) => value(physical ?? ItemRegistry.Create(qualifiedId, 1, quality)));

    internal bool CanLeadPullsTowards(GameLocation location, Farmer farmer, Point nextWaypoint,
        Func<string, int, Item?, double> value)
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
            if (debris.Chunks.Count == 0 || skipped.Contains(debris) || PullTracker.IsPulledByOtherPlayer(farmer, debris))
                continue;

            bool attached = PullTracker.HasNativePull(farmer, debris);
            bool required = selected.Contains(debris);
            if (!(required || attached) || !TryGetDropInfo(debris, out DropItemInfo info)
                || (!required && value(info.QualifiedItemId, info.Quality, info.PhysicalItem) <= 0))
                continue;

            if (!attached || pullTracker.ShouldWalkAfterPullPause(debris) || !CanAccept(farmer, debris, info))
                return false;

            if (!debris.isEssentialItem())
            {
                Vector2 center = PullTracker.GetGeometry(debris).Center;
                if (!PullTracker.IsInRange(center, position, radius) || !PullTracker.IsInRange(center, end, safeRadius))
                    return false;
            }

            attachedAny = true;
        }

        return attachedAny;
    }

    internal void BeginPullPause() => pullTracker.BeginPullPause();

    internal bool ContinuePullPause(GameLocation location, Farmer farmer)
    {
        if (pullTracker.ContinuePullPause(location, farmer, out bool retryOnFoot))
            return true;

        if (retryOnFoot)
        {
            // Drop the simulated wait. The next plan looks for a closer standing position.
            ClearCommittedStop();
            routeSession.Cancel();
        }

        return false;
    }

    internal int SkipUnsettled(int? waitLimit = null) =>
        pullTracker.SkipUnsettled(waitLimit, SkipDrop);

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
        bool chestRewardsOnly = false,
        Func<string, bool>? canFreeSlotFor = null) =>
        Plan(location, farmer, routes, exitRoutes,
            (qualifiedId, quality, physical) => value(physical ?? ItemRegistry.Create(qualifiedId, 1, quality)),
            valuePerTile, settleCost, ordinaryCap, policy, chestRewards, nextWaypoint, searchOptions,
            commit, preferExitProgress, magneticRadius, chestRewardsOnly, canFreeSlotFor);

    internal LootPlan Plan(
        GameLocation location,
        Farmer farmer,
        RouteMap routes,
        RouteMap? exitRoutes,
        Func<string, int, Item?, double> value,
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
        bool chestRewardsOnly = false,
        Func<string, bool>? canFreeSlotFor = null)
    {
        activeDebris.Clear();
        foreach (Debris debris in location.debris)
        {
            if (debris.Chunks.Count > 0)
                activeDebris.Add(debris);
        }

        if (selected.Count > 0)
        {
            staleDebris.Clear();
            foreach (Debris debris in selected)
            {
                if (!activeDebris.Contains(debris)
                    || PullTracker.IsPulledByOtherPlayer(farmer, debris)
                    || (preferExitProgress && !PullTracker.HasNativePull(farmer, debris)))
                    staleDebris.Add(debris);
            }

            for (int i = 0; i < staleDebris.Count; i++)
                selected.Remove(staleDebris[i]);
        }

        int? committedDistance = committedStopTile is Point pendingTile ? routes.Distance(pendingTile) : null;
        if (committedDistance is null)
            ClearCommittedStop();

        bool hasSelected = selected.Count > 0;
        int? directDistance = exitRoutes?.Distance(routes.Origin);
        int radius = magneticRadius ?? farmer.GetAppliedMagneticRadius();
        int standingRadius = radius - Navigation.CenterTolerance;
        Point position = farmer.StandingPixel;
        nearby.Clear();
        elsewhere.Clear();
        committedDrops.Clear();
        double nearbyValue = 0;
        Point? committedCenter = committedStopTile is Point stopTile ? Navigation.TileCenter(stopTile) : null;

        foreach (Debris debris in location.debris)
        {
            if (debris.Chunks.Count == 0 || skipped.Contains(debris) || PullTracker.IsPulledByOtherPlayer(farmer, debris))
                continue;

            if (!TryGetDropInfo(debris, out DropItemInfo itemInfo))
                continue;

            bool chestReward = chestRewards.Contains(debris);
            if (chestRewardsOnly && !chestReward)
                continue;

            ItemHandling? handling = policy.HandlingFor(itemInfo.QualifiedItemId);
            bool target = MiningItemPolicy.Includes(handling, ItemHandling.Target);
            bool required = chestReward || selected.Contains(debris)
                || (location is VolcanoDungeon && target);
            if (handling == ItemHandling.Discard && !required)
                continue;

            int quantity = debris.item?.Stack ?? debris.Chunks.Count;
            double stackValue = value(itemInfo.QualifiedItemId, itemInfo.Quality, itemInfo.PhysicalItem) * quantity;
            bool priority = MiningItemPolicy.Includes(handling, ItemHandling.Priority);
            bool special = chestReward || target || priority;
            bool nearbyPriority = policy.HasTargets && priority;
            if (!required && !special && stackValue <= 0)
                continue;

            DropGeometry geometry = PullTracker.GetGeometry(debris);
            float distanceHere = geometry.DistanceFrom(position);
            bool inMagnetRange = debris.isEssentialItem() || PullTracker.IsInRange(geometry.Center, position, radius);
            if (nearbyPriority && !inMagnetRange && !target && !required)
                continue;

            bool canAccept = CanAccept(farmer, debris, itemInfo);
            var drop = new LootDrop(debris, itemInfo, geometry, distanceHere, stackValue, required, special, inMagnetRange, canAccept);
            if (!pullTracker.ShouldWalkAfterPullPause(debris)
                && (nearbyPriority && inMagnetRange
                    || pullTracker.IsPullingTo(farmer, debris, geometry, position, inMagnetRange)
                    || (inMagnetRange && distanceHere <= PickupRadius)))
            {
                // Incidental ordinary pickups can join the sweep if they fit. Inventory
                // cleanup remains available for the groups and priorities we chose to collect.
                if (required || special || preferExitProgress || canAccept)
                {
                    nearby.Add(drop);
                    nearbyValue += drop.Value;
                }
            }
            else if (required || special || canAccept)
            {
                elsewhere.Add(drop);
            }

            if (committedCenter is Point committedPoint && (required || special || canAccept)
                && committedStopDrops.Contains(debris)
                && PullTracker.CanPullFrom(drop, committedPoint, standingRadius))
                committedDrops.Add(drop);
        }

        if (committedStopTile is Point commitmentTile)
        {
            if (committedDrops.Count > 0 && !Navigation.IsCentered(position, commitmentTile))
            {
                int? detour = DetourTo(commitmentTile, committedDistance!.Value);
                double committedValue = 0;
                bool hasRequiredCommitted = false;
                for (int i = 0; i < committedDrops.Count; i++)
                {
                    committedValue += committedDrops[i].Value;
                    hasRequiredCommitted |= committedDrops[i].Required;
                }

                double net = detour is int distance ? PickupNet(committedValue, distance) : 0;
                bool required = !preferExitProgress || hasRequiredCommitted;
                if (required || net > 0)
                    return MoveTo(routes, commitmentTile, committedDrops, nearby, standingRadius, nextWaypoint, commit)
                        with { Net = net, Required = required };
            }

            ClearCommittedStop();
        }

        if (searchOptions is { } options && !HasWalkAfterPullPause(elsewhere)
            && routeSession.PlanRoute(farmer, routes, exitRoutes, valuePerTile, ordinaryCap, radius, nearby, elsewhere,
                options, commit, preferExitProgress, canFreeSlotFor) is { } routePlan)
        {
            bool required = hasSelected || (location is VolcanoDungeon
                && (HasRequired(nearby) || HasRequired(elsewhere)));
            return routePlan with { Required = required };
        }

        stops.Clear();
        int usedStops = 0;
        unreachableDrops.Clear();
        bouncingDrops.Clear();

        // A native ore drop is frequently one Debris per piece. Use the combined value of the
        // pieces pulled from the same standing tile to decide whether the shared walk is worthwhile.
        for (int i = 0; i < elsewhere.Count; i++)
        {
            LootDrop drop = elsewhere[i];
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

                        if (usedStops < stopPool.Count)
                        {
                            stop = stopPool[usedStops++];
                            stop.Reset(tile, distance, detour);
                        }
                        else
                        {
                            stop = new PickupStop(tile, distance, detour);
                            stopPool.Add(stop);
                            usedStops++;
                        }

                        stops.Add(tile, stop);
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
                    unreachableDrops.Add(drop);
                else
                    bouncingDrops.Add(drop);
            }
        }

        PickupStop? best = null;
        double bestNet = 0;
        for (int i = 0; i < usedStops; i++)
        {
            PickupStop stop = stopPool[i];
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
            LootPlan plan = MoveTo(routes, best.Tile, best.Drops, nearby, standingRadius, nextWaypoint, commit);
            if (commit && plan.Status is LootStatus.Move or LootStatus.InventoryFull)
            {
                committedStopTile = best.Tile;
                committedStopDrops.Clear();
                for (int i = 0; i < best.Drops.Count; i++)
                    committedStopDrops.Add(best.Drops[i].Debris);
            }

            return plan with
            {
                Net = bestNet,
                Required = hasSelected || HasSpecial(nearby) || (location is VolcanoDungeon && best.RequiredCount > 0)
            };
        }

        if (nearby.Count > 0)
            return WaitForNearby(PickupNet(nearbyValue));

        // A wall may prevent reaching the collection radius. Native attraction can still pull
        // the item from here when the farmer is inside the wider magnet range.
        for (int i = 0; i < elsewhere.Count; i++)
        {
            LootDrop drop = elsewhere[i];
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

            double priorityValue = 0;
            for (int i = nearby.Count - 1; i >= 0; i--)
            {
                if (!nearby[i].Required && !nearby[i].Special)
                    nearby.RemoveAt(i);
                else
                    priorityValue += nearby[i].Value;
            }

            if (nearby.Count > 0)
                return WaitForNearby(PickupNet(priorityValue));
        }

        if (bouncingDrops.Count > 0)
        {
            if (commit)
                pullTracker.SetUnsettled(bouncingDrops);
            return new LootPlan(LootStatus.Waiting, routes.Origin, Required: true);
        }

        if (unreachableDrops.Count > 0)
        {
            if (commit)
                pullTracker.SetUnsettled(unreachableDrops);
            return new LootPlan(LootStatus.Unreachable, Required: true);
        }

        return new LootPlan(LootStatus.Complete);

        double PickupNet(double stackValue, int detour = 0) => DecisionRules.PickupNet(stackValue, detour, valuePerTile, settleCost);

        int? DetourTo(Point tile, int distance) => directDistance is not int direct ? distance
            : exitRoutes!.Distance(tile) is int toExit ? DecisionRules.ExtraDistance(distance, toExit, direct) : null;

        // A priority drop already in magnet range keeps the existing wait even at a non-positive net.
        LootPlan WaitForNearby(double net) => Select(nearby, routes.Origin, LootStatus.Waiting, commit)
            with { Net = net, Required = hasSelected || HasSpecial(nearby) };
    }

    public void Reset()
    {
        selected.Clear();
        skipped.Clear();
        rejectedStops.Clear();
        activeDebris.Clear();
        staleDebris.Clear();
        nearby.Clear();
        elsewhere.Clear();
        committedDrops.Clear();
        unreachableDrops.Clear();
        bouncingDrops.Clear();
        stops.Clear();
        for (int i = 0; i < stopPool.Count; i++)
            stopPool[i].ClearDrops();
        ClearCommittedStop();
        pullTracker.Reset();
        routeSession.Reset();
    }

    private void ClearCommittedStop()
    {
        committedStopTile = null;
        committedStopDrops.Clear();
    }

    private bool HasWalkAfterPullPause(List<LootDrop> drops)
    {
        for (int i = 0; i < drops.Count; i++)
        {
            if (pullTracker.ShouldWalkAfterPullPause(drops[i].Debris))
                return true;
        }

        return false;
    }

    private static bool HasRequired(List<LootDrop> drops)
    {
        for (int i = 0; i < drops.Count; i++)
        {
            if (drops[i].Required)
                return true;
        }

        return false;
    }

    private static bool HasSpecial(List<LootDrop> drops)
    {
        for (int i = 0; i < drops.Count; i++)
        {
            if (drops[i].Special)
                return true;
        }

        return false;
    }

    private LootPlan MoveTo(RouteMap routes, Point tile, List<LootDrop> targets,
        List<LootDrop> nearbyDrops, int standingRadius, Func<Point, Point?>? nextWaypoint, bool commit)
    {
        Point? step = nextWaypoint is null ? routes.NextStep(tile) : nextWaypoint(tile);
        Point next = Navigation.TileCenter(step ?? routes.Origin);
        for (int i = 0; i < nearbyDrops.Count; i++)
        {
            if (!PullTracker.CanPullFrom(nearbyDrops[i], next, standingRadius))
                return Select(nearbyDrops, routes.Origin, LootStatus.Waiting, commit);
        }

        if (commit)
        {
            for (int i = 0; i < nearbyDrops.Count; i++)
                selected.Add(nearbyDrops[i].Debris);
        }

        return Select(targets, tile, LootStatus.Move, commit);
    }

    private LootPlan Select(List<LootDrop> drops, Point tile, LootStatus success, bool commit = true)
    {
        LootDrop? blocked = null;
        for (int i = 0; i < drops.Count; i++)
        {
            LootDrop drop = drops[i];
            if (!drop.CanAccept)
                blocked ??= drop;
            else if (commit)
                selected.Add(drop.Debris);
        }

        if (blocked is { } blockedDrop)
        {
            if (!commit)
                return new LootPlan(LootStatus.InventoryFull, tile);

            return BuildInventoryBlockPlan(blockedDrop, drops, tile);
        }

        if (commit && success == LootStatus.Waiting)
            pullTracker.SetUnsettled(drops);
        return new LootPlan(success, tile);
    }

    private LootPlan? TryBuildCapacityBlock(List<LootDrop> drops, Point tile)
    {
        for (int i = 0; i < drops.Count; i++)
        {
            LootDrop drop = drops[i];
            if (!drop.CanAccept)
                return BuildInventoryBlockPlan(drop, drops, tile);
        }

        return null;
    }

    private LootPlan BuildInventoryBlockPlan(in LootDrop blocked, List<LootDrop> drops, Point tile)
    {
        var protectedIds = new HashSet<string>(StringComparer.Ordinal);
        for (int i = 0; i < drops.Count; i++)
            protectedIds.Add(drops[i].ItemInfo.QualifiedItemId);
        foreach (Debris pending in selected)
        {
            if (TryGetDropInfo(pending, out DropItemInfo pendingInfo))
                protectedIds.Add(pendingInfo.QualifiedItemId);
        }

        return new LootPlan(LootStatus.InventoryFull, tile,
            new LootInventoryBlock(blocked.Debris, blocked.ItemInfo.Materialize(), protectedIds, blocked.InMagnetRange));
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

    private bool TryGetDropInfo(Debris debris, out DropItemInfo info)
    {
        if (debris.Chunks.Count == 0)
        {
            info = default;
            return false;
        }

        Debris.DebrisType type = debris.debrisType.Value;
        if (type is not (Debris.DebrisType.ARCHAEOLOGY or Debris.DebrisType.OBJECT or Debris.DebrisType.RESOURCE))
        {
            info = default;
            return false;
        }

        if (debris.item is { } physical)
        {
            int quality = type == Debris.DebrisType.RESOURCE ? 0 : physical.Quality;
            info = new DropItemInfo(physical.QualifiedItemId, quality, physical);
            return true;
        }

        if (debris.itemId.Value is not { Length: > 0 } rawId)
        {
            info = default;
            return false;
        }

        if (!qualifiedIdCache.TryGetValue(rawId, out string? qualified))
        {
            qualified = ItemRegistry.QualifyItemId(rawId);
            qualifiedIdCache[rawId] = qualified;
        }

        if (string.IsNullOrEmpty(qualified))
        {
            info = default;
            return false;
        }

        int debrisQuality = type == Debris.DebrisType.RESOURCE ? 0 : debris.itemQuality;
        info = new DropItemInfo(qualified, debrisQuality, PhysicalItem: null);
        return true;
    }

    private static bool CanAccept(Farmer farmer, Debris debris, in DropItemInfo info)
    {
        // Physical item stacks travel as one item. Resource debris is collected one chunk at a time.
        if (info.PhysicalItem is { } physical && debris.debrisType.Value != Debris.DebrisType.RESOURCE)
            return farmer.couldInventoryAcceptThisItem(physical);

        var items = farmer.Items;
        int maxItems = farmer.MaxItems;
        if (items.Count < maxItems)
            return true;

        int limit = Math.Min(items.Count, maxItems);
        for (int slot = 0; slot < limit; slot++)
        {
            Item? existing = items[slot];
            if (existing is null)
                return true;

            if (existing.QualifiedItemId == info.QualifiedItemId
                && existing.Quality == info.Quality
                && existing.Stack < existing.maximumStackSize()
                && existing.GetType() == typeof(StardewValley.Object)
                && existing is StardewValley.Object obj
                && !obj.bigCraftable.Value
                && !obj.IsRecipe
                && obj.preserve.Value is null
                && string.IsNullOrEmpty(obj.preservedParentSheetIndex.Value)
                && obj.orderData.Value is null)
                return true;
        }

        // Fall back to the native check when the bag is full so non-inventory pickups (e.g. Qi Gems,
        // Golden Walnuts, Gold Coins) and special receive behaviors match Stardew 1.6.15 exactly.
        return farmer.couldInventoryAcceptThisItem(info.QualifiedItemId, 1, info.Quality);
    }
}
