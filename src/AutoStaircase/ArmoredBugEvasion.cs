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

    private readonly List<(Rectangle Patrol, Rectangle Body)> threats = [];
    private (RouteMap Source, Point Standing, RouteMap Safe)? safeRoutes;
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
        threats.Clear();
        // Native collisions at the departure tile can change even if the patrols do not.
        safeRoutes = null;
        nearbyThreat = false;
        Rectangle nearby = farmer.GetBoundingBox();
        nearby.Inflate(NearbyPixels, NearbyPixels);
        foreach (NPC npc in location.characters)
        {
            if (npc is not Bug { Health: > 0, DamageToFarmer: > 0, IsMonster: true, IsInvisible: false } bug
                || !bug.isArmoredBug.Value)
                continue;

            Rectangle box = bug.GetBoundingBox();
            Rectangle ahead = box;
            Point direction = Navigation.Directions[bug.FacingDirection];
            ahead.Offset(direction * new Point((bug.speed + (int)bug.addedSpeed) * PatrolLookaheadUpdates));
            Rectangle patrol = Rectangle.Union(box, ahead);
            patrol.Inflate(ClearancePixels, ClearancePixels);
            threats.Add((patrol, box));
            nearbyThreat |= nearby.Intersects(patrol);
        }

        if (HasThreats && Survival.HasBugKiller(farmer))
        {
            threats.Clear();
            nearbyThreat = false;
        }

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
                    ? path.Count > 1 ? path.ElementAt(1) : null
                    : path.Peek();
            if (planned is Point step && AllowsTileCrossing(routes, farmer, origin, step))
                return step;
        }
        if (target is not Point goal)
            return null;

        if (!blocked && SafeRoutes(routes, farmer).NextStep(goal) is Point safe)
            return safe;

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

        Point standing = farmer.StandingPixel;
        if (safeRoutes is { } cached && cached.Source == routes && cached.Standing == standing)
            return cached.Safe;

        Rectangle current = farmer.GetBoundingBox();
        Point origin = routes.Origin;
        RouteMap safe = routes.FilterCrossings((from, to) =>
            CanCrossTiles(origin, current, standing, from, to)
            && (from != origin || Navigation.CanLeaveOffCenter(farmer.currentLocation, farmer, to)));
        safeRoutes = (routes, standing, safe);
        return safe;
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
                path = SafeRoutes(routes, farmer).PathTo(end);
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

    private bool Threatens(Rectangle box) => threats.Exists(threat => threat.Patrol.Intersects(box));

    private bool CanCrossTiles(Point origin, Rectangle current, Point standing, Point from, Point to) => CanCross(
        from == origin ? current : BoxAt(current, standing, from), BoxAt(current, standing, to), permitsSweep: null);

    private bool CanCross(Rectangle current, Rectangle next, Func<Rectangle, bool>? permitsSweep)
    {
        next.Inflate(Navigation.CenterTolerance, Navigation.CenterTolerance);
        Rectangle sweep = Rectangle.Union(current, next);
        return AllowsCrossing(current, next, sweep) && (permitsSweep is null || permitsSweep(sweep));
    }

    public bool AllowsCrossing(Rectangle current, Rectangle end, Rectangle sweep)
    {
        foreach (var (patrol, body) in threats)
        {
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

    private static Rectangle BoxAt(Rectangle box, Point standing, Point? tile)
    {
        if (tile is Point next)
            box.Offset(Navigation.TileCenter(next) - standing);
        return box;
    }

    private int MinimumClearance(Rectangle box)
    {
        int clearance = int.MaxValue;
        foreach (var (patrol, _) in threats)
            clearance = Math.Min(clearance, Clearance(patrol, box));
        return clearance;
    }

    private static int Clearance(Rectangle first, Rectangle second) => Math.Max(
        Math.Max(first.Left - second.Right, second.Left - first.Right),
        Math.Max(first.Top - second.Bottom, second.Top - first.Bottom));
}
