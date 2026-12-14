using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.Xna.Framework;
using StardewModdingAPI;
using StardewValley;
using StardewValley.Locations;
using StardewValley.Monsters;

namespace AutoStaircase;

internal sealed partial class Navigation
{
    internal static readonly Point[] Directions = [new(0, -1), new(1, 0), new(0, 1), new(-1, 0)];
    private const int TileSize = 64;
    // Keep both edges of the 48-pixel player box inside a 64-pixel tile at a turn.
    internal const int CenterTolerance = 7;
    private const int CollisionProbePixels = 16;

    private readonly WalkabilityGrid grid;

    private int cachedGridVersion = -1;
    private RouteMap? cachedRouteMap;
    private Dictionary<int, int[]>? sharedDistancesBySource;
    private int[] bfsQueueScratch = [];

    internal Navigation(IModHelper _)
        : this(WalkabilityGrid.Shared)
    {
    }

    internal Navigation(WalkabilityGrid grid)
    {
        this.grid = grid;
    }

    internal WalkabilityGrid Grid => grid;

    internal static double SecondsPerTile(Farmer farmer) =>
        DecisionRules.AdjustWalkingCost(TileSize / (66d * Farmer.runningSpeed), Farmer.runningSpeed,
            farmer.speed + farmer.addedSpeed + farmer.temporarySpeedBuff);

    internal static Point TileCenter(Point tile) =>
        new(tile.X * TileSize + TileSize / 2, tile.Y * TileSize + TileSize / 2);

    internal static Point EdgeMidpoint(Point center, Point direction) =>
        center + new Point(direction.X * (TileSize / 2), direction.Y * (TileSize / 2));

    internal static void FillDownedMummyObstacles(GameLocation location, Farmer farmer, Rectangle farmerBox, List<Rectangle> output)
    {
        if (farmer.temporarilyInvincible || !farmer.TemporaryPassableTiles.IsEmpty())
            return;

        var characters = location.characters;
        for (int i = 0; i < characters.Count; i++)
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
                output.Add(box);
        }
    }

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

        // Unified static-grid contract: live monsters in VolcanoDungeon are never baked into
        // static hard obstacles (LocalDwa handles dynamic monster avoidance). Only downed mummies
        // are static character obstacles unless a caller supplies an explicit filter.
        bool onlyDownedMummies = include is null || location is not VolcanoDungeon;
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

        Rectangle farmerBox = farmer.GetBoundingBox();
        int matched = 0;
        for (int i = 0; i < count; i++)
        {
            NPC npc = characters[i];
            if (npc.IsInvisible || npc.farmerPassesThrough || npc is Monster { isGlider.Value: true }
                || npc is not Mummy { reviveTimer.Value: > 0 })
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
        if (!grid.EnsureGrid(location, farmer, permittedVolcanoWarp))
        {
            cachedRouteMap = null;
            cachedGridVersion = -1;
            return RouteMap.Empty(start, [], originCenterBlockedByCharacter: false,
                permittedVolcanoWarp: permittedVolcanoWarp);
        }

        bool canCacheTopology = permittedVolcanoWarp is null && farmer.TemporaryPassableTiles.IsEmpty();
        if (canCacheTopology && cachedRouteMap is { } previous
            && cachedGridVersion == grid.GridVersion
            && previous.ContainsNode(start))
        {
            if (previous.Origin == start)
                return previous;

            RouteMap rerooted = previous.Reroot(start);
            cachedRouteMap = rerooted;
            return rerooted;
        }

        int w = grid.Width;
        int h = grid.Height;
        int total = w * h;
        Rectangle[] characterObstacles = grid.CharacterObstacles;
        bool inBounds = (uint)start.X < (uint)w && (uint)start.Y < (uint)h;
        bool originIsUnintendedWarp = grid.IsUnintendedVolcanoWarp(start);
        bool originCenterBlockedByChar = grid.CharacterBlocksTileCenter(farmer, start);
        bool originWalkable = inBounds && grid.IsTileWalkable(start.X, start.Y);
        bool originTerrainBlocked = location is VolcanoDungeon && !originWalkable && !originIsUnintendedWarp;
        bool originMustLeave = originIsUnintendedWarp || originTerrainBlocked;

        if (!inBounds || (origin.HasValue && (originCenterBlockedByChar || (originMustLeave && origin != farmer.TilePoint))))
        {
            return RouteMap.Empty(start, characterObstacles, originCenterBlockedByChar,
                originCenterBlocked: originMustLeave, permittedVolcanoWarp: permittedVolcanoWarp);
        }

        bool[] gridWalkable = grid.WalkableArray;
        byte[] gridEdges = grid.OrthoEdgesArray;
        int permittedWarpIdx = grid.PermittedWarpIdx;

        int[] dist = new int[total];
        Array.Fill(dist, -1);
        int[] firstStep = new int[total];
        byte[] routeEdges = new byte[total];
        Buffer.BlockCopy(gridEdges, 0, routeEdges, 0, total);

        if (bfsQueueScratch.Length < total)
            bfsQueueScratch = new int[total];
        int[] queue = bfsQueueScratch;

        int startIdx = start.Y * w + start.X;
        dist[startIdx] = 0;
        firstStep[startIdx] = startIdx;
        int head = 0;
        int tail = 0;
        queue[tail++] = startIdx;

        bool leavingObstructedOrigin = originCenterBlockedByChar || originTerrainBlocked;
        bool leavesWarpOrigin = originIsUnintendedWarp;

        if (leavingObstructedOrigin || leavesWarpOrigin || (!originWalkable && startIdx != permittedWarpIdx))
        {
            routeEdges[startIdx] = 0;
            if (leavingObstructedOrigin || leavesWarpOrigin)
            {
                // Do not allow returning to an obstructed or unintended-warp origin tile.
                if (start.Y > 0)
                    routeEdges[startIdx - w] &= (byte)(~WalkabilityGrid.SouthMask & 0xFF);
                if (start.X + 1 < w)
                    routeEdges[startIdx + 1] &= (byte)(~WalkabilityGrid.WestMask & 0xFF);
                if (start.Y + 1 < h)
                    routeEdges[startIdx + w] &= (byte)(~WalkabilityGrid.NorthMask & 0xFF);
                if (start.X > 0)
                    routeEdges[startIdx - 1] &= (byte)(~WalkabilityGrid.EastMask & 0xFF);
            }

            LocationCollision? localCollision = !leavingObstructedOrigin
                ? new LocationCollision(location, farmer, characterObstacles)
                : null;
            Point center = TileCenter(start);

            for (int d = 0; d < 4; d++)
            {
                int nx = start.X + WalkabilityGrid.OrthoDx[d];
                int ny = start.Y + WalkabilityGrid.OrthoDy[d];
                if ((uint)nx >= (uint)w || (uint)ny >= (uint)h)
                    continue;

                int nbIdx = ny * w + nx;
                if (!gridWalkable[nbIdx])
                    continue;

                Point neighbor = new(nx, ny);
                bool blocked = leavingObstructedOrigin
                    ? !CanLeaveOffCenterCore(location, farmer, neighbor, characterObstacles, pathfinding: true, permittedVolcanoWarp)
                    : localCollision!.CollidesAt(EdgeMidpoint(center, Directions[d]));
                if (blocked)
                    continue;

                routeEdges[startIdx] |= WalkabilityGrid.OrthoMask[d];
                dist[nbIdx] = 1;
                firstStep[nbIdx] = nbIdx;
                queue[tail++] = nbIdx;
            }

            head = 1;
        }

        while (head < tail)
        {
            int cur = queue[head++];
            if (cur == permittedWarpIdx)
                continue;

            byte curEdges = routeEdges[cur];
            if (curEdges == 0)
                continue;

            int nextDist = dist[cur] + 1;
            int curFirst = firstStep[cur];

            if ((curEdges & WalkabilityGrid.NorthMask) != 0)
            {
                int nb = cur - w;
                if (dist[nb] < 0)
                {
                    dist[nb] = nextDist;
                    firstStep[nb] = cur == startIdx ? nb : curFirst;
                    queue[tail++] = nb;
                }
            }
            if ((curEdges & WalkabilityGrid.EastMask) != 0)
            {
                int nb = cur + 1;
                if (dist[nb] < 0)
                {
                    dist[nb] = nextDist;
                    firstStep[nb] = cur == startIdx ? nb : curFirst;
                    queue[tail++] = nb;
                }
            }
            if ((curEdges & WalkabilityGrid.SouthMask) != 0)
            {
                int nb = cur + w;
                if (dist[nb] < 0)
                {
                    dist[nb] = nextDist;
                    firstStep[nb] = cur == startIdx ? nb : curFirst;
                    queue[tail++] = nb;
                }
            }
            if ((curEdges & WalkabilityGrid.WestMask) != 0)
            {
                int nb = cur - 1;
                if (dist[nb] < 0)
                {
                    dist[nb] = nextDist;
                    firstStep[nb] = cur == startIdx ? nb : curFirst;
                    queue[tail++] = nb;
                }
            }
        }

        bool directed = originMustLeave || originCenterBlockedByChar || permittedWarpIdx >= 0;
        Point[] reachable = RouteMap.BuildReachableArray(queue, tail, startIdx, originMustLeave || originCenterBlockedByChar, w);
        if (cachedGridVersion != grid.GridVersion)
            sharedDistancesBySource = null;
        Dictionary<int, int[]>? sharedDist = !directed
            ? (sharedDistancesBySource ??= new Dictionary<int, int[]>())
            : null;
        var result = new RouteMap(start, w, h, dist, firstStep, routeEdges, reachable,
            characterObstacles, originCenterBlockedByChar, directed, originMustLeave, permittedVolcanoWarp, sharedDist);

        if (canCacheTopology && !directed && originWalkable)
        {
            cachedRouteMap = result;
            cachedGridVersion = grid.GridVersion;
        }
        else if (canCacheTopology)
        {
            cachedRouteMap = null;
            cachedGridVersion = -1;
        }

        return result;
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

    internal void InvalidateTopologyCache()
    {
        grid.InvalidateCache();
        cachedRouteMap = null;
        sharedDistancesBySource = null;
        cachedGridVersion = -1;
    }

    internal static bool IsCentered(Point position, Point tile)
    {
        Point delta = TileCenter(tile) - position;
        return Math.Abs(delta.X) <= CenterTolerance && Math.Abs(delta.Y) <= CenterTolerance;
    }
}
