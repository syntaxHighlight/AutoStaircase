using System;
using System.Collections.Generic;
using Microsoft.Xna.Framework;
using StardewValley;
using StardewValley.Monsters;

namespace AutoStaircase;

internal sealed class ArmoredBugEvasion
{
    internal readonly record struct Plan(Point? Step, MoveStatus Status = MoveStatus.WaitingForBug);

    private const int NearbyPixels = 160;
    private const int PatrolLookaheadUpdates = 12;
    private const int ClearancePixels = 8;
    private const int ReplanInterval = 12;
    private const int WaitLimit = 240;

    private List<(Rectangle Patrol, Rectangle Body)> threats = [];
    private List<(Rectangle Patrol, Rectangle Body)> previousThreats = [];
    private Rectangle threatsBounds;
    private (RouteMap Source, Point Standing, byte OriginDepartureMask, RouteMap Safe)? safeRoutes;
    private Point? destination;
    private Queue<Point>? path;
    private Point? retreat;
    private bool nearbyThreat;
    private bool blocked;
    private int nextPlanTick;
    private int waitingUpdates;

    public bool HasThreats => threats.Count > 0;
    public bool NeedsAttention => nearbyThreat || blocked;

    public void Observe(GameLocation location, Farmer farmer)
    {
        bool hadThreats = HasThreats;
        (previousThreats, threats) = (threats, previousThreats);
        threats.Clear();
        threatsBounds = Rectangle.Empty;
        nearbyThreat = false;
        Rectangle nearby = farmer.GetBoundingBox();
        nearby.Inflate(NearbyPixels, NearbyPixels);
        var characters = location.characters;
        for (int i = 0; i < characters.Count; i++)
        {
            if (characters[i] is not Bug { Health: > 0, DamageToFarmer: > 0, IsMonster: true, IsInvisible: false } bug
                || !bug.isArmoredBug.Value)
                continue;

            Rectangle box = bug.GetBoundingBox();
            Rectangle ahead = box;
            Point direction = Navigation.Directions[bug.FacingDirection];
            ahead.Offset(direction * new Point((bug.speed + (int)bug.addedSpeed) * PatrolLookaheadUpdates));
            Rectangle patrol = Rectangle.Union(box, ahead);
            patrol.Inflate(ClearancePixels, ClearancePixels);
            threatsBounds = threats.Count == 0 ? patrol : Rectangle.Union(threatsBounds, patrol);
            threats.Add((patrol, box));
            nearbyThreat |= nearby.Intersects(patrol);
        }

        if (HasThreats && MeleeGeometry.HasBugKiller(farmer))
        {
            threats.Clear();
            threatsBounds = Rectangle.Empty;
            nearbyThreat = false;
        }

        if (!ThreatsEqual(threats, previousThreats))
            safeRoutes = null;

        if (hadThreats && !HasThreats)
            Reset();
    }

    public Point? NextCombatTile(RouteMap routes, Farmer farmer, Point? target)
    {
        if (destination == target)
        {
            Point origin = routes.Origin;
            bool centered = Navigation.IsCentered(farmer.StandingPixel, origin);
            Point? planned = retreat == origin && centered ? null : retreat;
            if (planned is null && path is { Count: > 0 })
                planned = path.Peek() == origin && centered
                    ? SecondElement(path)
                    : path.Peek();
            if (planned is Point step && AllowsTileCrossing(routes, farmer, origin, step))
                return step;
        }
        if (target is not Point goal)
            return null;

        if (!blocked)
        {
            if (routes.Distance(goal) is not > 0)
                return null;
            if (!HasThreats)
                return routes.NextStep(goal);
            if (IsUnfilteredPathClearOfThreats(routes, farmer, goal, out Point direct))
                return direct;
            if (SafeRoutes(routes, farmer).NextStep(goal) is Point safe)
                return safe;
        }

        return routes.NextStep(goal) is Point next && AllowsTileCrossing(routes, farmer, routes.Origin, next) ? next : null;
    }

    public bool BlocksMove(Farmer farmer, Point? nextWaypoint)
    {
        Rectangle current = farmer.GetBoundingBox();
        return ManeuverTile() is not null || !CanCross(current,
            BoxAt(current, farmer.StandingPixel, nextWaypoint), permitsSweep: null);
    }

    internal RouteMap SafeRoutes(RouteMap routes, Farmer farmer)
    {
        if (!HasThreats)
            return routes;

        Point origin = routes.Origin;
        byte departureMask = 0;
        if (routes.TryGetEdges(origin, out byte originEdges))
        {
            for (int dir = 0; dir < Navigation.Directions.Length; dir++)
            {
                if (RouteMap.HasEdge(originEdges, dir)
                    && Navigation.CanLeaveOffCenter(farmer.currentLocation, farmer, origin + Navigation.Directions[dir]))
                    departureMask |= (byte)(1 << dir);
            }
        }

        Point standing = farmer.StandingPixel;
        if (safeRoutes is { } cached && cached.Source == routes && cached.Standing == standing
            && cached.OriginDepartureMask == departureMask)
            return cached.Safe;

        Rectangle current = farmer.GetBoundingBox();
        RouteMap safe = routes.FilterCrossings((from, to) =>
            CanCrossTiles(origin, current, standing, from, to)
            && (from != origin || CanDepartOrigin(origin, to, departureMask)));
        safeRoutes = (routes, standing, departureMask, safe);
        return safe;
    }

    private static bool CanDepartOrigin(Point origin, Point to, byte departureMask)
    {
        int dx = to.X - origin.X;
        int dy = to.Y - origin.Y;
        for (int dir = 0; dir < Navigation.Directions.Length; dir++)
        {
            Point step = Navigation.Directions[dir];
            if (step.X == dx && step.Y == dy)
                return (departureMask & (1 << dir)) != 0;
        }

        return false;
    }

    internal bool AllowsTileCrossing(RouteMap routes, Farmer farmer, Point from, Point to) =>
        CanCrossTiles(routes.Origin, farmer.GetBoundingBox(), farmer.StandingPixel, from, to);

    public Plan? PlanMove(RouteMap routes, Farmer farmer, Point? target, Point? nextWaypoint = null,
        Func<Rectangle, bool>? permitsSweep = null, bool allowDetour = true)
    {
        if (destination != target)
        {
            Reset();
            destination = target;
        }

        Point origin = routes.Origin;
        Point standing = farmer.StandingPixel;
        Rectangle current = farmer.GetBoundingBox();
        Rectangle AtTile(Point tile) => BoxAt(current, standing, tile);

        AdvanceManeuver(farmer, origin);
        if (ManeuverTile() is Point step)
        {
            if (CanStep(step))
                return Step(step);
            path = null;
            retreat = null;
        }

        if (!HasThreats)
        {
            Reset();
            return null;
        }

        if (allowDetour && target is Point end && routes.Distance(end) is > 0)
        {
            if (Game1.ticks >= nextPlanTick)
            {
                nextPlanTick = Game1.ticks + ReplanInterval;
                RouteMap effectiveRoutes = IsUnfilteredPathClearOfThreats(routes, farmer, end, out _)
                    ? routes : SafeRoutes(routes, farmer);
                path = effectiveRoutes.PathTo(end);
                if (path is { Count: > 0 } && CanStep(path.Peek()))
                {
                    blocked = false;
                    return Step(path.Peek());
                }
                path = null;
            }
        }
        else if (CanCross(current, BoxAt(current, standing, nextWaypoint), permitsSweep: null))
        {
            Reset();
            return null;
        }

        blocked = true;
        if (Threatens(current))
        {
            int bestClearance = int.MinValue;
            for (int i = 0; i < Navigation.Directions.Length; i++)
            {
                Point neighbor = origin + Navigation.Directions[i];
                Rectangle box = AtTile(neighbor);
                if (!routes.HasStep(origin, i) || !CanCross(current, box, permitsSweep)
                    || !Navigation.CanLeaveOffCenter(farmer.currentLocation, farmer, neighbor))
                    continue;

                int clearance = MinimumClearance(box);
                if (clearance > bestClearance)
                {
                    bestClearance = clearance;
                    retreat = neighbor;
                }
            }

            if (retreat is Point away)
                return Step(away);
        }

        return new Plan(null, WaitForProgress(MoveStatus.WaitingForBug));

        bool CanStep(Point tile)
        {
            Point offset = tile - origin;
            int direction = Array.IndexOf(Navigation.Directions, offset);
            bool canReach = tile == origin
                ? !routes.OriginCenterBlockedByCharacter && Navigation.CanCenter(farmer.currentLocation, farmer)
                : direction >= 0 && routes.HasStep(origin, direction)
                    && Navigation.CanLeaveOffCenter(farmer.currentLocation, farmer, tile);
            return canReach && CanCross(current, AtTile(tile), permitsSweep);
        }
    }

    public MoveStatus RecordStep(MoveStatus result)
    {
        if (result == MoveStatus.Waiting)
            return result;
        if (result == MoveStatus.Blocked)
        {
            if (path is { Count: > 0 })
            {
                Reset();
                return result;
            }

            retreat = null;
            return WaitForProgress(MoveStatus.Waiting);
        }

        return WaitForProgress(result == MoveStatus.Arrived ? MoveStatus.Waiting : result);
    }

    private void AdvanceManeuver(Farmer farmer, Point origin)
    {
        if (!Navigation.IsCentered(farmer.StandingPixel, origin))
            return;

        if (retreat == origin)
        {
            retreat = null;
            waitingUpdates = 0;
        }
        if (path is { Count: > 0 } && path.Peek() == origin)
        {
            path.Dequeue();
            waitingUpdates = 0;
        }
    }

    private Plan Step(Point step) => waitingUpdates + 1 < WaitLimit ? new Plan(step) : new Plan(null, MoveStatus.TimedOut);

    private MoveStatus WaitForProgress(MoveStatus state) =>
        ++waitingUpdates < WaitLimit ? state : MoveStatus.TimedOut;

    public void Reset()
    {
        destination = null;
        path = null;
        retreat = null;
        blocked = false;
        nextPlanTick = 0;
        waitingUpdates = 0;
    }

    private Point? ManeuverTile() => retreat ?? (path is { Count: > 0 } ? path.Peek() : null);

    private bool Threatens(Rectangle box)
    {
        if (threats.Count == 0 || !threatsBounds.Intersects(box))
            return false;

        for (int i = 0; i < threats.Count; i++)
        {
            if (threats[i].Patrol.Intersects(box))
                return true;
        }

        return false;
    }

    private bool IsUnfilteredPathClearOfThreats(RouteMap routes, Farmer farmer, Point goal, out Point firstStep)
    {
        firstStep = default;
        Point origin = routes.Origin;
        if (!routes.TryGetNode(goal, out int distance, out Point previous, out _) || distance <= 0)
            return false;

        Rectangle current = farmer.GetBoundingBox();
        Point standing = farmer.StandingPixel;
        Point tile = goal;
        while (true)
        {
            Rectangle start = previous == origin ? current : BoxAt(current, standing, previous);
            Rectangle next = BoxAt(current, standing, tile);
            next.Inflate(Navigation.CenterTolerance, Navigation.CenterTolerance);
            if (threatsBounds.Intersects(Rectangle.Union(start, next)))
                return false;

            if (previous == origin)
            {
                firstStep = tile;
                return Navigation.CanLeaveOffCenter(farmer.currentLocation, farmer, tile);
            }

            tile = previous;
            if (!routes.TryGetNode(tile, out int stepDistance, out previous, out _) || stepDistance <= 0)
                return false;
        }
    }

    private bool CanCrossTiles(Point origin, Rectangle current, Point standing, Point from, Point to)
    {
        if (threats.Count == 0)
            return true;

        Rectangle start = from == origin ? current : BoxAt(current, standing, from);
        Rectangle next = BoxAt(current, standing, to);
        next.Inflate(Navigation.CenterTolerance, Navigation.CenterTolerance);
        Rectangle sweep = Rectangle.Union(start, next);
        return !threatsBounds.Intersects(sweep) || AllowsCrossing(start, next, sweep);
    }

    private bool CanCross(Rectangle current, Rectangle next, Func<Rectangle, bool>? permitsSweep)
    {
        next.Inflate(Navigation.CenterTolerance, Navigation.CenterTolerance);
        Rectangle sweep = Rectangle.Union(current, next);
        return AllowsCrossing(current, next, sweep) && (permitsSweep is null || permitsSweep(sweep));
    }

    public bool AllowsCrossing(Rectangle current, Rectangle end, Rectangle sweep)
    {
        if (threats.Count == 0 || !threatsBounds.Intersects(sweep))
            return true;

        for (int i = 0; i < threats.Count; i++)
        {
            var (patrol, body) = threats[i];
            if (!patrol.Intersects(sweep))
                continue;

            Point movement = end.Center - current.Center;
            Point away = current.Center - body.Center;
            // Stay out of the projected patrol if outside it. From inside, every escape step
            // must move away from the bug, even if a narrow corridor takes two steps to clear.
            if (!patrol.Intersects(current) || movement.X * away.X + movement.Y * away.Y < 0
                || (body.Intersects(sweep) && !body.Intersects(current))
                || (patrol.Intersects(end) && Clearance(body, end) <= Clearance(body, current)))
                return false;
        }

        return true;
    }

    private static bool ThreatsEqual(List<(Rectangle Patrol, Rectangle Body)> first, List<(Rectangle Patrol, Rectangle Body)> second)
    {
        if (first.Count != second.Count)
            return false;

        for (int i = 0; i < first.Count; i++)
        {
            if (first[i].Patrol != second[i].Patrol || first[i].Body != second[i].Body)
                return false;
        }

        return true;
    }

    private static Point? SecondElement(Queue<Point> queue)
    {
        int index = 0;
        foreach (Point item in queue)
        {
            if (index++ == 1)
                return item;
        }

        return null;
    }

    private static Rectangle BoxAt(Rectangle box, Point standing, Point? tile)
    {
        if (tile is Point next)
            box.Offset(Navigation.TileCenter(next) - standing);
        return box;
    }

    private int MinimumClearance(Rectangle box)
    {
        int clearance = int.MaxValue;
        for (int i = 0; i < threats.Count; i++)
            clearance = Math.Min(clearance, Clearance(threats[i].Patrol, box));
        return clearance;
    }

    private static int Clearance(Rectangle first, Rectangle second) => Math.Max(
        Math.Max(first.Left - second.Right, second.Left - first.Right),
        Math.Max(first.Top - second.Bottom, second.Top - first.Bottom));
}
