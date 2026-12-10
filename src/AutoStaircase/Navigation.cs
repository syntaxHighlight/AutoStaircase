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

internal sealed class RouteMap
{
    internal record struct Node(int Distance, Point FirstStep, Point Previous = default, byte Edges = 0, bool Scanned = false);

    private readonly Dictionary<Point, Node> nodes;
    private readonly Rectangle[] characterObstacles;
    private readonly bool directed;
    private readonly bool originCenterBlocked;
    private Dictionary<Point, Dictionary<Point, int>>? distancesBySource;

    internal RouteMap(Point origin, Dictionary<Point, Node> nodes, Rectangle[] characterObstacles,
        bool originCenterBlockedByCharacter, bool directed = false, bool originCenterBlocked = false,
        Point? permittedVolcanoWarp = null)
    {
        Origin = origin;
        this.nodes = nodes;
        this.characterObstacles = characterObstacles;
        this.directed = directed;
        this.originCenterBlocked = originCenterBlocked;
        OriginCenterBlockedByCharacter = originCenterBlockedByCharacter;
        PermittedVolcanoWarp = permittedVolcanoWarp;
    }

    public Point Origin { get; }
    public IEnumerable<Point> Tiles => OriginNeedsDeparture ? nodes.Keys.Where(tile => tile != Origin) : nodes.Keys;
    public bool HasCharacterObstacles => characterObstacles.Length > 0;
    public bool OriginCenterBlockedByCharacter { get; }
    public bool OriginNeedsDeparture => OriginCenterBlockedByCharacter || originCenterBlocked;
    public Point? PermittedVolcanoWarp { get; }

    public int? Distance(Point tile) => !(OriginNeedsDeparture && tile == Origin)
        && nodes.TryGetValue(tile, out var node) ? node.Distance : null;

    public int? Distance(Point from, Point to)
    {
        if (from == Origin)
            return Distance(to);
        if (!nodes.ContainsKey(from) || Distance(to) is null)
            return null;
        if (!directed && to == Origin)
            return Distance(from);
        if (from == to)
            return 0;

        distancesBySource ??= new Dictionary<Point, Dictionary<Point, int>>();
        if (distancesBySource.TryGetValue(from, out var fromDistances))
            return fromDistances.TryGetValue(to, out int distance) ? distance : null;
        // Bug evasion permits some crossings only in the direction away from a bug.
        if (!directed && distancesBySource.TryGetValue(to, out var toDistances))
            return toDistances.TryGetValue(from, out int distance) ? distance : null;

        var distances = new Dictionary<Point, int> { [from] = 0 };
        var frontier = new Queue<Point>();
        frontier.Enqueue(from);
        while (frontier.TryDequeue(out Point current))
        {
            byte edges = nodes[current].Edges;
            int nextDistance = distances[current] + 1;
            for (int i = 0; i < Navigation.Directions.Length; i++)
            {
                if (!HasEdge(edges, i))
                    continue;

                Point neighbor = current + Navigation.Directions[i];
                if (distances.TryAdd(neighbor, nextDistance))
                    frontier.Enqueue(neighbor);
            }
        }

        distancesBySource.Add(from, distances);
        return distances.TryGetValue(to, out int result) ? result : null;
    }

    public Point? NextStep(Point tile) => nodes.TryGetValue(tile, out var node) && node.Distance > 0
        ? node.FirstStep
        : null;

    public bool HasStep(Point tile, int direction) => HasEdge(nodes[tile].Edges, direction);

    private static bool HasEdge(byte edges, int direction) => (edges & (1 << direction)) != 0;

    public Dictionary<Point, int> DistancesTo(Point destination)
    {
        var distances = new Dictionary<Point, int>();
        if (Distance(destination) is null)
            return distances;

        distances.Add(destination, 0);
        var frontier = new Queue<Point>();
        frontier.Enqueue(destination);
        while (frontier.TryDequeue(out Point tile))
        {
            int distance = distances[tile] + 1;
            for (int direction = 0; direction < Navigation.Directions.Length; direction++)
            {
                Point predecessor = tile - Navigation.Directions[direction];
                if (nodes.TryGetValue(predecessor, out Node node) && HasEdge(node.Edges, direction)
                    && distances.TryAdd(predecessor, distance))
                    frontier.Enqueue(predecessor);
            }
        }
        return distances;
    }

    public RouteMap FilterCrossings(Func<Point, Point, bool> canCross)
    {
        var filtered = new Dictionary<Point, Node>();
        if (nodes.ContainsKey(Origin))
        {
            var frontier = new Queue<Point>();
            filtered.Add(Origin, new Node(0, Origin));
            frontier.Enqueue(Origin);
            while (frontier.TryDequeue(out Point current))
            {
                Node node = filtered[current];
                byte edges = nodes[current].Edges;
                for (int i = 0; i < Navigation.Directions.Length; i++)
                {
                    if (!HasEdge(edges, i))
                        continue;

                    Point next = current + Navigation.Directions[i];
                    if (!canCross(current, next))
                        continue;

                    node.Edges |= (byte)(1 << i);
                    Point first = current == Origin ? next : node.FirstStep;
                    if (filtered.TryAdd(next, new Node(node.Distance + 1, first, current)))
                        frontier.Enqueue(next);
                }

                filtered[current] = node;
            }
        }

        return new RouteMap(Origin, filtered, characterObstacles, OriginCenterBlockedByCharacter, directed: true,
            originCenterBlocked, PermittedVolcanoWarp);
    }

    public Queue<Point>? PathTo(Point target)
    {
        if (Distance(target) is not > 0)
            return null;

        var path = new Stack<Point>();
        for (Point tile = target; tile != Origin; tile = nodes[tile].Previous)
            path.Push(tile);
        return new Queue<Point>(path);
    }

    internal bool ContainsPath(Queue<Point> path)
    {
        Point from = Origin;
        foreach (Point to in path)
        {
            if (to == from)
                continue;

            int direction = Array.IndexOf(Navigation.Directions, to - from);
            if (direction < 0 || !nodes.TryGetValue(from, out Node node) || !HasEdge(node.Edges, direction))
                return false;

            from = to;
        }
        return true;
    }

    public bool MatchesCharacterObstacles(GameLocation location, Farmer farmer) =>
        characterObstacles.SequenceEqual(Navigation.RouteObstacles(location, farmer));

    public Point? NearestAdjacent(Point tile, Func<Point, bool>? accepts = null)
    {
        Point? nearest = null;
        int best = int.MaxValue;
        foreach (Point offset in Navigation.Directions)
        {
            Point candidate = tile + offset;
            if (Distance(candidate) is int distance && distance < best && (accepts is null || accepts(candidate)))
            {
                nearest = candidate;
                best = distance;
            }
        }

        return nearest;
    }
}

internal sealed class Navigation(IModHelper helper)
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

    public Point? FailedWaypoint { get; private set; }

    internal sealed class LocationCollision(GameLocation location, Farmer farmer, Rectangle[] characterObstacles)
    {
        private readonly Rectangle farmerBox = farmer.GetBoundingBox();
        private readonly Point standing = farmer.StandingPixel;
        private readonly xTile.Layers.Layer back = location.Map.GetLayer("Back");
        private readonly Rectangle[] volcanoTerrain = location is VolcanoDungeon
            ? location.resourceClumps.Select(clump => clump.getBoundingBox())
                .Concat(location.largeTerrainFeatures.Select(feature => feature.getBoundingBox())).ToArray() : [];

        private const CollisionMask SolidFeatures = CollisionMask.All & ~(CollisionMask.Characters | CollisionMask.Farmers);

        public bool HasFloor(Point tile) =>
            tile.X >= 0 && tile.X < back.LayerWidth && tile.Y >= 0 && tile.Y < back.LayerHeight
            && back.Tiles[tile.X, tile.Y] is not null;

        public bool CanCrossAfterBreakingRock(Point tile)
        {
            Vector2 position = tile.ToVector2();
            // The hypothetical tile lacks its stone, but retains terrain, walls, and map barriers.
            Point center = TileCenter(tile);
            return location.Objects.TryGetValue(position, out var stone) && stone.IsBreakableStone()
                && !HasPersistentBlock(tile, CollisionMask.Objects)
                && !CharacterBlocksAt(center)
                && !(location is VolcanoDungeon volcano && VolcanoWaterBlocks(volcano, BoxAt(center)))
                && location.isTilePassable(position);
        }

        internal bool CanCrossAfterClearing(Point tile, MineObstacle obstacle)
        {
            Vector2 position = tile.ToVector2();
            if (!location.isTilePassable(position) || CharacterBlocksAt(TileCenter(tile)))
                return false;
            if (obstacle.Source is StardewValley.Object)
                return !HasPersistentBlock(tile, CollisionMask.Objects);
            if (HasPersistentBlock(tile, CollisionMask.TerrainFeatures))
                return false;

            // Only the selected tree or clump is removed in this hypothetical route.
            if (location.terrainFeatures.TryGetValue(position, out var feature)
                && !ReferenceEquals(feature, obstacle.Source) && !feature.isPassable())
                return false;
            if (location.resourceClumps.Any(clump => !ReferenceEquals(clump, obstacle.Source) && clump.occupiesTile(tile.X, tile.Y)))
                return false;
            Rectangle area = new(tile.X * TileSize, tile.Y * TileSize, TileSize, TileSize);
            return !location.largeTerrainFeatures.Any(feature => !feature.isPassable() && feature.getBoundingBox().Intersects(area));
        }

        // Cooling can change the Buildings tile, but cannot remove objects or terrain.
        public bool HasPersistentBlock(Point tile, CollisionMask ignored = CollisionMask.None)
        {
            var floor = back.Tiles[tile.X, tile.Y];
            return floor.Properties.ContainsKey("TemporaryBarrier") || floor.Properties.ContainsKey("Passable")
                || floor.TileIndexProperties.ContainsKey("Passable")
                || location.IsTileOccupiedBy(tile.ToVector2(), SolidFeatures & ~ignored, CollisionMask.All);
        }

        public bool CollidesAt(Point pixel)
        {
            Rectangle box = BoxAt(pixel);
            // Native collision ignores clumps that overlap the real farmer, even
            // when testing points elsewhere in a route. Keep their full footprint.
            return CharactersBlock(box, volcanoTerrain)
                || ProbeCollision(location, farmer, box, characterObstacles, pathfinding: true);
        }

        public bool CharacterBlocksAt(Point pixel) => CharactersBlock(BoxAt(pixel), characterObstacles);

        private Rectangle BoxAt(Point pixel)
        {
            Rectangle box = farmerBox;
            box.Offset(pixel - standing);
            return box;
        }

    }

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
        var nodes = new Dictionary<Point, RouteMap.Node>();
        Rectangle[] characterObstacles = RouteObstacles(location, farmer).ToArray();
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
                bool blocked = leavingObstructedOrigin
                    ? !CanLeaveOffCenter(location, farmer, neighbor, permittedVolcanoWarp)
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
        return new RouteMap(start, nodes, characterObstacles, originCenterBlocked, directed,
            originMustLeave, permittedVolcanoWarp);
    }

    private static HashSet<Point>? VolcanoWarpTiles(GameLocation location) => location is VolcanoDungeon
        ? location.warps.Where(warp => !warp.npcOnly.Value).Select(warp => new Point(warp.X, warp.Y)).ToHashSet()
        : null;

    internal MineObstacle.Approach? FindBlockingObstacle(MineShaft mine, Farmer farmer, RouteMap currentRoutes,
        IReadOnlyDictionary<Point, MineObstacle> obstacles, Func<Point, bool> isGoal, Func<Point, bool> isRejectedStand,
        Func<MineObstacle.Approach, bool> rejected, Func<Point, Point, bool>? allowsCrossing)
    {
        if (currentRoutes.Tiles.Any(isGoal))
            return null;

        var collision = new LocationCollision(mine, farmer, RouteObstacles(mine, farmer).ToArray());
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
            if (isRejectedStand(stand))
                continue;
            var cost = (0, currentRoutes.Distance(stand)!.Value);
            frontier.Enqueue((stand, null), cost);
            costs.Add(stand, cost);
        }

        while (frontier.TryDequeue(out var node, out var cost))
        {
            if (cost != costs[node.Tile])
                continue;
            if (node.First is not null && isGoal(node.Tile))
                return node.First;

            MineObstacle? previous = node.First is null ? null : Cell(node.Tile).Obstacle;
            Point center = TileCenter(node.Tile);
            foreach (Point direction in Directions)
            {
                Point next = node.Tile + direction;
                var (obstacle, walkable) = Cell(next);
                if (!walkable || node.First is null && obstacle is null)
                    continue;

                var nextCost = (cost.Obstacles + (obstacle is not null && !ReferenceEquals(obstacle, previous) ? 1 : 0),
                    cost.Steps + 1);
                if (costs.TryGetValue(next, out var best) && best.CompareTo(nextCost) <= 0)
                    continue;

                Point midpoint = EdgeMidpoint(center, direction);
                if (previous is not null || obstacle is not null ? collision.CharacterBlocksAt(midpoint) : collision.CollidesAt(midpoint))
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

        return null;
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

        if (inVolcano && step is Point straight && CanContinueStraight(farmer, straight)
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
        Point direction = neighbor - farmer.TilePoint;
        Point delta = TileCenter(neighbor) - farmer.StandingPixel;
        int along = delta.X * direction.X + delta.Y * direction.Y;
        Point outward = direction * new Point(along - CenterTolerance);
        Point finish = direction * new Point(CenterTolerance);
        Point align = delta - outward - finish;
        Rectangle box = farmer.GetBoundingBox();
        Rectangle[]? obstacles = location is VolcanoDungeon ? RouteObstacles(location, farmer).ToArray() : null;

        // Step out along the open edge before aligning across it in the next tile.
        if (!CanWalkSegment(location, farmer, box, outward, obstacles, permittedVolcanoWarp))
            return false;

        box.Offset(outward);
        if (!CanWalkSegment(location, farmer, box, align, obstacles, permittedVolcanoWarp))
            return false;

        box.Offset(align);
        return CanWalkSegment(location, farmer, box, finish, obstacles, permittedVolcanoWarp);
    }

    internal static bool CanCenter(GameLocation location, Farmer farmer)
    {
        Point delta = TileCenter(farmer.TilePoint) - farmer.StandingPixel;
        if (Math.Abs(delta.X) <= CenterTolerance && Math.Abs(delta.Y) <= CenterTolerance)
            return true;

        Point first = Math.Abs(delta.X) >= Math.Abs(delta.Y) ? new Point(delta.X, 0) : new Point(0, delta.Y);
        Rectangle box = farmer.GetBoundingBox();
        Rectangle[]? obstacles = location is VolcanoDungeon ? RouteObstacles(location, farmer).ToArray() : null;
        if (!CanWalkSegment(location, farmer, box, first, obstacles, permittedVolcanoWarp: null))
            return false;

        box.Offset(first);
        return CanWalkSegment(location, farmer, box, delta - first, obstacles, permittedVolcanoWarp: null);
    }

    private static bool CanWalkSegment(GameLocation location, Farmer farmer, Rectangle start, Point delta,
        Rectangle[]? obstacles, Point? permittedVolcanoWarp)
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
            if (ProbeCollision(location, farmer, box, obstacles ?? [], pathfinding: obstacles is not null)
                || (location is VolcanoDungeon volcano && VolcanoWarpBlocks(volcano, farmer, box, permittedVolcanoWarp)))
                return false;
        }

        return true;
    }

    private static bool VolcanoWarpBlocks(VolcanoDungeon volcano, Farmer farmer, Rectangle box, Point? permittedVolcanoWarp) =>
        volcano.isCollidingWithWarp(box, farmer) is Warp warp && new Point(warp.X, warp.Y) != permittedVolcanoWarp;

    private static bool ProbeCollision(GameLocation location, Farmer farmer, Rectangle box, Rectangle[] obstacles, bool pathfinding) =>
        CharactersBlock(box, obstacles)
        || location.isCollidingPosition(box, Game1.viewport, isFarmer: true, 0, glider: false,
            farmer, pathfinding, skipCollisionEffects: true)
        || (location is VolcanoDungeon volcano && VolcanoWaterBlocks(volcano, box));

    private static bool CharactersBlock(Rectangle box, Rectangle[] obstacles)
    {
        foreach (Rectangle obstacle in obstacles)
        {
            if (obstacle.Intersects(box))
                return true;
        }

        return false;
    }

    private static bool VolcanoWaterBlocks(VolcanoDungeon volcano, Rectangle box)
    {
        // Cooling retains the water marker, while the unlocked entrance bridge removes it.
        for (int y = box.Top / TileSize; y <= (box.Bottom - 1) / TileSize; y++)
        for (int x = box.Left / TileSize; x <= (box.Right - 1) / TileSize; x++)
        {
            if (volcano.isWaterTile(x, y) && !volcano.IsCooledLava(x, y))
                return true;
        }

        return false;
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
