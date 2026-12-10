using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.Xna.Framework;
using StardewModdingAPI;
using StardewValley;
using StardewValley.Locations;
using StardewValley.Monsters;

namespace AutoStaircase;

internal enum MoveStatus
{
    Arrived,
    Moving,
    Waiting,
    WaitingForBug,
    Blocked,
    TimedOut
}

internal sealed partial class Navigation(IModHelper helper)
{
    internal static readonly Point[] Directions = [new(0, -1), new(1, 0), new(0, 1), new(-1, 0)];
    private const int TileSize = 64;
    // Keep both edges of the 48-pixel player box inside a 64-pixel tile at a turn.
    internal const int CenterTolerance = 7;
    private const int StalledUpdatesLimit = 24;
    private const int CollisionProbePixels = 16;

    private Point? destination;
    private Point? waypoint;
    private Point? edgeDepartureDirection;
    private Queue<Point>? volcanoPath;
    private RouteMap? volcanoPathMap;
    private bool steering;
    private Point lastPosition;
    private int stalledUpdates;

    private GameLocation? cachedLocation;
    private xTile.Map? cachedMap;
    private TopologySignature cachedSignature;
    private RouteMap? cachedRouteMap;

    public Point? FailedWaypoint { get; private set; }

    internal static double SecondsPerTile(Farmer farmer) =>
        DecisionRules.AdjustWalkingCost(TileSize / (66d * Farmer.runningSpeed), Farmer.runningSpeed,
            farmer.speed + farmer.addedSpeed + farmer.temporarySpeedBuff);

    internal static Point TileCenter(Point tile) =>
        new(tile.X * TileSize + TileSize / 2, tile.Y * TileSize + TileSize / 2);

    internal static Point EdgeMidpoint(Point center, Point direction) =>
        center + new Point(direction.X * (TileSize / 2), direction.Y * (TileSize / 2));

    internal static IEnumerable<Rectangle> DownedMummyObstacles(GameLocation location, Farmer farmer) =>
        CharacterObstacles(location, farmer, onlyDownedMummies: true);

    internal static IEnumerable<Rectangle> RouteObstacles(GameLocation location, Farmer farmer, Func<NPC, bool>? include = null) =>
        CharacterObstacles(location, farmer, onlyDownedMummies: location is not VolcanoDungeon, include);

    internal static Rectangle[] RouteObstaclesArray(GameLocation location, Farmer farmer, Func<NPC, bool>? include = null)
    {
        if (farmer.temporarilyInvincible || !farmer.TemporaryPassableTiles.IsEmpty())
            return [];

        var characters = location.characters;
        int count = characters.Count;
        if (count == 0)
            return [];

        bool onlyDownedMummies = location is not VolcanoDungeon;
        Rectangle farmerBox = farmer.GetBoundingBox();
        List<Rectangle>? boxes = null;
        for (int i = 0; i < count; i++)
        {
            NPC npc = characters[i];
            if (npc.IsInvisible || npc.farmerPassesThrough || npc is Monster { isGlider.Value: true }
                || (onlyDownedMummies && npc is not Mummy { reviveTimer.Value: > 0 })
                || (include is not null && !include(npc)))
                continue;

            // Native overlap checks let the farmer move off a character already underfoot.
            Rectangle box = npc.GetBoundingBox();
            if (npc.layingDown)
            {
                box.Y -= TileSize;
                box.Height += TileSize;
            }

            if (!box.Intersects(farmerBox))
                (boxes ??= []).Add(box);
        }

        return boxes is not null ? boxes.ToArray() : [];
    }

    internal static bool MatchesRouteObstacles(GameLocation location, Farmer farmer, Rectangle[] expected)
    {
        if (farmer.temporarilyInvincible || !farmer.TemporaryPassableTiles.IsEmpty())
            return expected.Length == 0;

        var characters = location.characters;
        int count = characters.Count;
        if (count == 0)
            return expected.Length == 0;

        bool onlyDownedMummies = location is not VolcanoDungeon;
        Rectangle farmerBox = farmer.GetBoundingBox();
        int matched = 0;
        for (int i = 0; i < count; i++)
        {
            NPC npc = characters[i];
            if (npc.IsInvisible || npc.farmerPassesThrough || npc is Monster { isGlider.Value: true }
                || (onlyDownedMummies && npc is not Mummy { reviveTimer.Value: > 0 }))
                continue;

            // Native overlap checks let the farmer move off a character already underfoot.
            Rectangle box = npc.GetBoundingBox();
            if (npc.layingDown)
            {
                box.Y -= TileSize;
                box.Height += TileSize;
            }

            if (box.Intersects(farmerBox))
                continue;

            if (matched >= expected.Length || expected[matched] != box)
                return false;
            matched++;
        }

        return matched == expected.Length;
    }

    private static IEnumerable<Rectangle> CharacterObstacles(GameLocation location, Farmer farmer, bool onlyDownedMummies,
        Func<NPC, bool>? include = null)
    {
        if (farmer.temporarilyInvincible || !farmer.TemporaryPassableTiles.IsEmpty())
            yield break;

        Rectangle farmerBox = farmer.GetBoundingBox();
        foreach (NPC npc in location.characters)
        {
            if (npc.IsInvisible || npc.farmerPassesThrough || npc is Monster { isGlider.Value: true }
                || (onlyDownedMummies && npc is not Mummy { reviveTimer.Value: > 0 })
                || (include is not null && !include(npc)))
                continue;

            // Native overlap checks let the farmer move off a character already underfoot.
            Rectangle box = npc.GetBoundingBox();
            if (npc.layingDown)
            {
                box.Y -= TileSize;
                box.Height += TileSize;
            }

            if (!box.Intersects(farmerBox))
                yield return box;
        }
    }

    public RouteMap Scan(GameLocation location, Farmer farmer, Point? origin = null, Point? permittedVolcanoWarp = null)
    {
        Point start = origin ?? farmer.TilePoint;
        bool canCacheTopology = permittedVolcanoWarp is null && farmer.TemporaryPassableTiles.IsEmpty();
        TopologySignature signature = default;
        bool hasSignature = false;

        if (canCacheTopology && cachedRouteMap is { } previous
            && ReferenceEquals(location, cachedLocation)
            && ReferenceEquals(location.Map, cachedMap)
            && previous.ContainsNode(start)
            && previous.MatchesCharacterObstacles(location, farmer))
        {
            signature = ComputeTopologySignature(location, farmer);
            hasSignature = true;
            if (signature == cachedSignature)
            {
                RouteMap rerooted = previous.Reroot(start);
                cachedRouteMap = rerooted;
                return rerooted;
            }
        }

        var nodes = new Dictionary<Point, RouteMap.Node>();
        Rectangle[] characterObstacles = RouteObstaclesArray(location, farmer);
        var collision = new LocationCollision(location, farmer, characterObstacles);
        HashSet<Point>? warpTiles = VolcanoWarpTiles(location);
        bool originIsUnintendedWarp = warpTiles?.Contains(start) == true && start != permittedVolcanoWarp;
        bool originCenterBlocked = collision.CharacterBlocksAt(TileCenter(start));
        bool originTerrainBlocked = location is VolcanoDungeon && collision.CollidesAt(TileCenter(start));
        bool originMustLeave = originIsUnintendedWarp || originTerrainBlocked;
        if (origin.HasValue && (originCenterBlocked || (originMustLeave && origin != farmer.TilePoint)))
            return new RouteMap(start, nodes, characterObstacles, originCenterBlocked,
                originCenterBlocked: originMustLeave, permittedVolcanoWarp: permittedVolcanoWarp);

        nodes.Add(start, new RouteMap.Node(0, start));
        var frontier = new Queue<Point>();
        var walkable = new Dictionary<Point, bool>();

        bool CanStandAt(Point tile)
        {
            if (!walkable.TryGetValue(tile, out bool passable))
            {
                passable = (tile == permittedVolcanoWarp || warpTiles?.Contains(tile) != true)
                    && collision.HasFloor(tile) && !collision.CollidesAt(TileCenter(tile));
                walkable.Add(tile, passable);
            }

            return passable;
        }

        frontier.Enqueue(start);
        while (frontier.TryDequeue(out Point current))
        {
            if (current == permittedVolcanoWarp && warpTiles?.Contains(current) == true)
                continue;

            var node = nodes[current];
            Point center = TileCenter(current);
            bool leavingObstructedOrigin = current == start && (originCenterBlocked || originTerrainBlocked);
            bool leavesWarpOrigin = current == start && originIsUnintendedWarp;
            for (int i = 0; i < Directions.Length; i++)
            {
                Point offset = Directions[i];
                Point neighbor = current + offset;
                bool discovered = nodes.TryGetValue(neighbor, out var next);
                // The other endpoint has already accepted or rejected this crossing once it was scanned.
                if (discovered ? next.Scanned : !CanStandAt(neighbor))
                    continue;

                Point midpoint = EdgeMidpoint(center, offset);
                // Pass the route's characterObstacles with pathfinding: true so transient live monsters
                // never pollute the cached RouteMap when leaving a mummy-obstructed origin.
                bool blocked = leavingObstructedOrigin
                    ? !CanLeaveOffCenterCore(location, farmer, neighbor, characterObstacles, pathfinding: true, permittedVolcanoWarp)
                    : collision.CollidesAt(midpoint);
                if (blocked)
                    continue;

                node.Edges |= (byte)(1 << i);
                if (!discovered)
                {
                    next = new RouteMap.Node(node.Distance + 1, current == start ? neighbor : node.FirstStep, current);
                    frontier.Enqueue(neighbor);
                }

                if (!leavingObstructedOrigin && !leavesWarpOrigin
                    && (neighbor != permittedVolcanoWarp || warpTiles?.Contains(neighbor) != true))
                    next.Edges |= (byte)(1 << ((i + 2) % Directions.Length));

                nodes[neighbor] = next;
            }

            node.Scanned = true;
            nodes[current] = node;
        }

        bool directed = originMustLeave || originCenterBlocked
            || (permittedVolcanoWarp is Point terminal && warpTiles?.Contains(terminal) == true);
        var result = new RouteMap(start, nodes, characterObstacles, originCenterBlocked, directed,
            originMustLeave, permittedVolcanoWarp);

        if (canCacheTopology && !directed && CanStandAt(start))
        {
            cachedLocation = location;
            cachedMap = location.Map;
            cachedSignature = hasSignature ? signature : ComputeTopologySignature(location, farmer);
            cachedRouteMap = result;
        }
        else if (canCacheTopology)
        {
            cachedLocation = null;
            cachedMap = null;
            cachedRouteMap = null;
        }

        return result;
    }

    private static HashSet<Point>? VolcanoWarpTiles(GameLocation location)
    {
        if (location is not VolcanoDungeon)
            return null;

        var warps = new HashSet<Point>();
        for (int i = 0; i < location.warps.Count; i++)
        {
            Warp warp = location.warps[i];
            if (!warp.npcOnly.Value)
                warps.Add(new Point(warp.X, warp.Y));
        }

        return warps;
    }

    internal MineObstacle.Approach? FindBlockingObstacle(MineShaft mine, Farmer farmer, RouteMap currentRoutes,
        IReadOnlyDictionary<Point, MineObstacle> obstacles, Func<Point, bool> isGoal, Func<Point, bool> isRejectedStand,
        Func<MineObstacle.Approach, bool> rejected, Func<Point, Point, bool>? allowsCrossing) =>
        FindBlockingObstacle(mine, farmer, currentRoutes, obstacles, [isGoal], isRejectedStand, rejected, allowsCrossing);

    internal MineObstacle.Approach? FindBlockingObstacle(MineShaft mine, Farmer farmer, RouteMap currentRoutes,
        IReadOnlyDictionary<Point, MineObstacle> obstacles, IReadOnlyList<Func<Point, bool>> goalPriorities,
        Func<Point, bool> isRejectedStand, Func<MineObstacle.Approach, bool> rejected, Func<Point, Point, bool>? allowsCrossing)
    {
        int goalCount = goalPriorities.Count;
        if (goalCount == 0)
            return null;

        // 0 = unknown, 1 = active, 2 = inactive (already reachable in currentRoutes).
        byte[] goalState = new byte[goalCount];
        int highestActive = -1;
        for (int p = 0; p < goalCount; p++)
        {
            if (AnyTileMatches(currentRoutes, goalPriorities[p]))
            {
                goalState[p] = 2;
            }
            else
            {
                goalState[p] = 1;
                highestActive = p;
                break;
            }
        }
        if (highestActive < 0)
            return null;

        MineObstacle.Approach?[] bestByPriority = new MineObstacle.Approach?[goalCount];

        var collision = new LocationCollision(mine, farmer, RouteObstaclesArray(mine, farmer));
        // Null denotes a wall. A traversable tile can be open or occupied by one removable obstacle.
        var cells = new Dictionary<Point, (MineObstacle? Obstacle, bool Walkable)>();
        (MineObstacle? Obstacle, bool Walkable) Cell(Point tile)
        {
            if (cells.TryGetValue(tile, out var known))
                return known;

            (MineObstacle? Obstacle, bool Walkable) result = default;
            if (collision.HasFloor(tile))
            {
                if (!collision.CollidesAt(TileCenter(tile)))
                    result = (null, true);
                else if (obstacles.TryGetValue(tile, out var obstacle) && collision.CanCrossAfterClearing(tile, obstacle))
                    result = (obstacle, true);
            }

            cells.Add(tile, result);
            return result;
        }

        var frontier = new PriorityQueue<(Point Tile, MineObstacle.Approach? First), (int Obstacles, int Steps)>();
        var costs = new Dictionary<Point, (int Obstacles, int Steps)>();
        foreach (Point stand in currentRoutes.Tiles)
        {
            if (isRejectedStand(stand) || !currentRoutes.TryGetNode(stand, out int distance, out _))
                continue;
            var cost = (0, distance);
            frontier.Enqueue((stand, null), cost);
            costs.Add(stand, cost);
        }

        while (frontier.TryDequeue(out var node, out var cost))
        {
            if (cost != costs[node.Tile])
                continue;
            if (node.First is not null)
            {
                if (goalPriorities[highestActive](node.Tile))
                    return node.First;

                for (int p = highestActive + 1; p < goalCount; p++)
                {
                    if (goalState[p] == 2 || bestByPriority[p] is not null)
                        continue;
                    if (goalState[p] == 0)
                    {
                        if (AnyTileMatches(currentRoutes, goalPriorities[p]))
                        {
                            goalState[p] = 2;
                            continue;
                        }
                        goalState[p] = 1;
                    }
                    if (goalPriorities[p](node.Tile))
                        bestByPriority[p] = node.First;
                }
            }

            MineObstacle? previous = node.First is null ? null : Cell(node.Tile).Obstacle;
            Point center = TileCenter(node.Tile);
            foreach (Point direction in Directions)
            {
                Point next = node.Tile + direction;
                var (obstacle, walkable) = Cell(next);
                if (!walkable || (node.First is null && obstacle is null))
                    continue;

                var nextCost = (cost.Obstacles + (obstacle is not null && !ReferenceEquals(obstacle, previous) ? 1 : 0),
                    cost.Steps + 1);
                if (costs.TryGetValue(next, out var best) && best.CompareTo(nextCost) <= 0)
                    continue;

                Point midpoint = EdgeMidpoint(center, direction);
                bool blockedMidpoint = previous is not null || obstacle is not null
                    ? collision.CollidesAtExcluding(midpoint, previous?.Source, obstacle?.Source)
                    : collision.CollidesAt(midpoint);
                if (blockedMidpoint)
                    continue;
                if (allowsCrossing is not null && !allowsCrossing(node.Tile, next))
                    continue;

                MineObstacle.Approach first = node.First ?? new MineObstacle.Approach(obstacle!, next, node.Tile);
                if (node.First is null && rejected(first))
                    continue;
                costs[next] = nextCost;
                frontier.Enqueue((next, first), nextCost);
            }
        }

        for (int p = highestActive + 1; p < goalCount; p++)
        {
            if (bestByPriority[p] is { } found)
                return found;
        }

        return null;
    }

    private static bool AnyTileMatches(RouteMap routes, Func<Point, bool> predicate)
    {
        foreach (Point tile in routes.Tiles)
        {
            if (predicate(tile))
                return true;
        }

        return false;
    }

    public Point? NextWaypoint(RouteMap routes, Farmer farmer, Point target) =>
        PlanMovement(routes, farmer, target, steer: false).Waypoint;

    public MoveStatus Move(RouteMap routes, Farmer farmer, Point target, bool steer, Func<Point, bool>? waitBeforeMoving)
    {
        FailedWaypoint = null;
        Point position = farmer.StandingPixel;
        if (destination != target || steering != steer)
        {
            Stop();
            destination = target;
            steering = steer;
            lastPosition = position;
        }

        if (!steer && farmer.currentLocation is VolcanoDungeon)
        {
            if (volcanoPath is { Count: > 0 } path && path.Peek() == routes.Origin && IsCentered(position, routes.Origin))
                path.Dequeue();
            if (volcanoPathMap != routes)
            {
                if (volcanoPath is null || !routes.ContainsPath(volcanoPath))
                    volcanoPath = routes.PathTo(target);
                volcanoPathMap = routes;
            }
        }

        var movement = PlanMovement(routes, farmer, target, steer);
        waypoint = movement.Waypoint;
        edgeDepartureDirection = movement.Outward;
        if (waypoint is not Point next)
            return Finish(movement.Arrived ? MoveStatus.Arrived : MoveStatus.Blocked);

        Point offset = TileCenter(next) - position;
        Point delta = offset;
        if (edgeDepartureDirection is Point direction)
        {
            if (delta.X * direction.X + delta.Y * direction.Y > CenterTolerance)
                delta = direction;
            else
                edgeDepartureDirection = null;
        }

        bool horizontal = Math.Abs(delta.X) >= Math.Abs(delta.Y);
        int facing = horizontal ? delta.X < 0 ? 3 : 1 : delta.Y < 0 ? 0 : 2;
        if (farmer.currentLocation is VolcanoDungeon volcano
            && VolcanoWarpBlocks(volcano, farmer, farmer.nextPosition(facing), routes.PermittedVolcanoWarp))
            return Finish(MoveStatus.Blocked);

        Point motion = horizontal ? new Point(offset.X, 0) : new Point(0, offset.Y);
        if (waitBeforeMoving?.Invoke(motion) == true)
        {
            stalledUpdates = 0;
            return MoveStatus.Waiting;
        }

        stalledUpdates = position == lastPosition ? stalledUpdates + 1 : 0;
        lastPosition = position;
        if (stalledUpdates >= StalledUpdatesLimit)
            return Finish(MoveStatus.Blocked);

        InputButton[] bindings = horizontal
            ? delta.X < 0 ? Game1.options.moveLeftButton : Game1.options.moveRightButton
            : delta.Y < 0 ? Game1.options.moveUpButton : Game1.options.moveDownButton;
        foreach (InputButton binding in bindings)
        {
            SButton button = binding.ToSButton();
            if (button != SButton.None)
            {
                helper.Input.Press(button);
                return MoveStatus.Moving;
            }
        }

        return Finish(MoveStatus.Blocked);
    }

    private (Point? Waypoint, Point? Outward, bool Arrived) PlanMovement(RouteMap routes, Farmer farmer, Point target, bool steer)
    {
        Point tile = farmer.TilePoint;
        Point position = farmer.StandingPixel;
        bool blockedCenter = routes.Origin == tile && routes.OriginNeedsDeparture;
        Point? step = routes.NextStep(target);
        bool inVolcano = farmer.currentLocation is VolcanoDungeon;
        if (inVolcano && !steer && destination == target && volcanoPath is { Count: > 0 } path
            && (volcanoPathMap == routes || routes.ContainsPath(path)))
        {
            step = path.Peek();
            if (step == tile && (blockedCenter || IsCentered(position, tile)))
                step = path.Count > 1 ? path.ElementAt(1) : null;
        }

        if (destination == target && steering == steer && waypoint is Point previous && !IsCentered(position, previous)
            && (!inVolcano || steer || previous == tile || step == previous)
            && (!blockedCenter || edgeDepartureDirection is not null))
            return (previous, edgeDepartureDirection, false);

        if (blockedCenter || (steer && target != tile))
        {
            if (steer)
                step = target;
            return step is Point outward && CanLeaveOffCenter(farmer.currentLocation, farmer, outward, routes.PermittedVolcanoWarp)
                ? (outward, outward - tile, false) : default;
        }

        if (step is Point straight && CanContinueStraight(farmer, straight)
            && CanLeaveOffCenter(farmer.currentLocation, farmer, straight, routes.PermittedVolcanoWarp))
            return (straight, straight - tile, false);

        if (!IsCentered(position, tile))
            return (tile, null, false);
        if (tile == target)
            return (null, null, true);

        return (step, null, false);
    }

    private static bool CanContinueStraight(Farmer farmer, Point next)
    {
        Point direction = next - farmer.TilePoint;
        Point offset = farmer.StandingPixel - TileCenter(farmer.TilePoint);
        // Already past the tile center, with the player lined up for this edge.
        return direction.X * offset.X + direction.Y * offset.Y > CenterTolerance
            && Math.Abs(direction.X * offset.Y - direction.Y * offset.X) <= CenterTolerance;
    }

    internal static bool CanLeaveOffCenter(GameLocation location, Farmer farmer, Point neighbor, Point? permittedVolcanoWarp = null)
    {
        bool inVolcano = location is VolcanoDungeon;
        Rectangle[] obstacles = inVolcano ? RouteObstaclesArray(location, farmer) : [];
        return CanLeaveOffCenterCore(location, farmer, neighbor, obstacles, pathfinding: inVolcano, permittedVolcanoWarp);
    }

    private static bool CanLeaveOffCenterCore(GameLocation location, Farmer farmer, Point neighbor,
        Rectangle[] obstacles, bool pathfinding, Point? permittedVolcanoWarp)
    {
        Point direction = neighbor - farmer.TilePoint;
        Point delta = TileCenter(neighbor) - farmer.StandingPixel;
        int along = delta.X * direction.X + delta.Y * direction.Y;
        Point outward = direction * new Point(along - CenterTolerance);
        Point finish = direction * new Point(CenterTolerance);
        Point align = delta - outward - finish;
        Rectangle box = farmer.GetBoundingBox();

        // Step out along the open edge before aligning across it in the next tile.
        if (!CanWalkSegment(location, farmer, box, outward, obstacles, pathfinding, permittedVolcanoWarp))
            return false;

        box.Offset(outward);
        if (!CanWalkSegment(location, farmer, box, align, obstacles, pathfinding, permittedVolcanoWarp))
            return false;

        box.Offset(align);
        return CanWalkSegment(location, farmer, box, finish, obstacles, pathfinding, permittedVolcanoWarp);
    }

    internal static bool CanCenter(GameLocation location, Farmer farmer)
    {
        Point delta = TileCenter(farmer.TilePoint) - farmer.StandingPixel;
        if (Math.Abs(delta.X) <= CenterTolerance && Math.Abs(delta.Y) <= CenterTolerance)
            return true;

        Point first = Math.Abs(delta.X) >= Math.Abs(delta.Y) ? new Point(delta.X, 0) : new Point(0, delta.Y);
        Rectangle box = farmer.GetBoundingBox();
        bool inVolcano = location is VolcanoDungeon;
        Rectangle[] obstacles = inVolcano ? RouteObstaclesArray(location, farmer) : [];
        if (!CanWalkSegment(location, farmer, box, first, obstacles, pathfinding: inVolcano, permittedVolcanoWarp: null))
            return false;

        box.Offset(first);
        return CanWalkSegment(location, farmer, box, delta - first, obstacles, pathfinding: inVolcano, permittedVolcanoWarp: null);
    }

    private static bool CanWalkSegment(GameLocation location, Farmer farmer, Rectangle start, Point delta,
        Rectangle[] obstacles, bool pathfinding, Point? permittedVolcanoWarp)
    {
        int length = Math.Abs(delta.X) + Math.Abs(delta.Y);
        Point direction = new(Math.Sign(delta.X), Math.Sign(delta.Y));
        for (int offset = 0; offset < length;)
        {
            offset = Math.Min(offset + CollisionProbePixels, length);
            Rectangle box = start;
            box.Offset(direction * new Point(offset));
            // VolcanoDungeon drops skipCollisionEffects when it calls the base method. Its probes
            // use pathfinding to avoid push and terrain callbacks and check physical characters here.
            if (ProbeCollision(location, farmer, box, obstacles, pathfinding)
                || (location is VolcanoDungeon volcano && VolcanoWarpBlocks(volcano, farmer, box, permittedVolcanoWarp)))
                return false;
        }

        return true;
    }

    public void Stop()
    {
        // SMAPI releases each simulated press on the next input update unless it is renewed.
        destination = null;
        waypoint = null;
        edgeDepartureDirection = null;
        volcanoPath = null;
        volcanoPathMap = null;
        stalledUpdates = 0;
        FailedWaypoint = null;
    }

    internal void InvalidateTopologyCache()
    {
        cachedLocation = null;
        cachedMap = null;
        cachedRouteMap = null;
        cachedSignature = default;
    }

    internal static bool IsCentered(Point position, Point tile)
    {
        Point delta = TileCenter(tile) - position;
        return Math.Abs(delta.X) <= CenterTolerance && Math.Abs(delta.Y) <= CenterTolerance;
    }

    private MoveStatus Finish(MoveStatus status)
    {
        Point? failed = status == MoveStatus.Blocked ? waypoint : null;
        Stop();
        FailedWaypoint = failed;
        return status;
    }
}
