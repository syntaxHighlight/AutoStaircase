using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using Microsoft.Xna.Framework;
using StardewValley;

namespace AutoStaircase;

internal sealed class RouteMap
{
    private readonly int width;
    private readonly int height;
    private readonly int[] distance;
    private readonly int[] firstStepIdx;
    private readonly int[] previousIdx;
    private readonly byte[] edges;
    private readonly Point[] reachableTiles;
    private readonly Rectangle[] characterObstacles;
    private readonly bool directed;
    private readonly bool originCenterBlocked;
    private Dictionary<int, int[]>? distancesBySource;

    internal RouteMap(
        Point origin,
        int width,
        int height,
        int[] distance,
        int[] firstStepIdx,
        int[] previousIdx,
        byte[] edges,
        Point[] reachableTiles,
        Rectangle[] characterObstacles,
        bool originCenterBlockedByCharacter,
        bool directed = false,
        bool originCenterBlocked = false,
        Point? permittedVolcanoWarp = null)
    {
        Origin = origin;
        this.width = width;
        this.height = height;
        this.distance = distance;
        this.firstStepIdx = firstStepIdx;
        this.previousIdx = previousIdx;
        this.edges = edges;
        this.reachableTiles = reachableTiles;
        this.characterObstacles = characterObstacles;
        this.directed = directed;
        this.originCenterBlocked = originCenterBlocked;
        OriginCenterBlockedByCharacter = originCenterBlockedByCharacter;
        PermittedVolcanoWarp = permittedVolcanoWarp;
    }

    internal static RouteMap Empty(
        Point origin,
        Rectangle[] characterObstacles,
        bool originCenterBlockedByCharacter,
        bool originCenterBlocked = false,
        Point? permittedVolcanoWarp = null) =>
        new(origin, 0, 0, [], [], [], [], [], characterObstacles,
            originCenterBlockedByCharacter, directed: false, originCenterBlocked, permittedVolcanoWarp);

    public Point Origin { get; }
    public IEnumerable<Point> Tiles => reachableTiles;
    public bool HasCharacterObstacles => characterObstacles.Length > 0;
    public bool OriginCenterBlockedByCharacter { get; }
    public bool OriginNeedsDeparture => OriginCenterBlockedByCharacter || originCenterBlocked;
    public Point? PermittedVolcanoWarp { get; }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool TryGetIndex(Point tile, out int idx)
    {
        if ((uint)tile.X < (uint)width && (uint)tile.Y < (uint)height)
        {
            idx = tile.Y * width + tile.X;
            return true;
        }

        idx = -1;
        return false;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private Point IndexToPoint(int idx)
    {
        int y = idx / width;
        return new Point(idx - y * width, y);
    }

    public int? Distance(Point tile)
    {
        if (OriginNeedsDeparture && tile == Origin)
            return null;
        if (!TryGetIndex(tile, out int idx))
            return null;
        int d = distance[idx];
        return d >= 0 ? d : null;
    }

    internal bool TryGetNode(Point tile, out int distance, out byte edges)
    {
        if (!(OriginNeedsDeparture && tile == Origin) && TryGetIndex(tile, out int idx) && this.distance[idx] >= 0)
        {
            distance = this.distance[idx];
            edges = this.edges[idx];
            return true;
        }

        distance = 0;
        edges = 0;
        return false;
    }

    internal bool TryGetNode(Point tile, out int distance, out Point previous, out byte edges)
    {
        if (!(OriginNeedsDeparture && tile == Origin) && TryGetIndex(tile, out int idx) && this.distance[idx] >= 0)
        {
            distance = this.distance[idx];
            int prev = previousIdx[idx];
            previous = prev >= 0 ? IndexToPoint(prev) : default;
            edges = this.edges[idx];
            return true;
        }

        distance = 0;
        previous = default;
        edges = 0;
        return false;
    }

    internal bool TryGetEdges(Point tile, out byte edges)
    {
        if (TryGetIndex(tile, out int idx) && distance[idx] >= 0)
        {
            edges = this.edges[idx];
            return true;
        }

        edges = 0;
        return false;
    }

    internal bool ContainsNode(Point tile) => TryGetIndex(tile, out int idx) && distance[idx] >= 0;

    internal static bool HasEdge(byte edges, int direction) => (edges & (1 << direction)) != 0;

    public int? Distance(Point from, Point to)
    {
        if (from == Origin)
            return Distance(to);
        if (!TryGetIndex(from, out int fromIdx) || distance[fromIdx] < 0 || Distance(to) is null)
            return null;
        if (!directed && to == Origin)
            return Distance(from);
        if (from == to)
            return 0;

        int toIdx = to.Y * width + to.X;
        distancesBySource ??= new Dictionary<int, int[]>();
        if (distancesBySource.TryGetValue(fromIdx, out int[]? fromDistances))
        {
            int d = fromDistances[toIdx];
            return d >= 0 ? d : null;
        }

        // Bug evasion permits some crossings only in the direction away from a bug.
        if (!directed && distancesBySource.TryGetValue(toIdx, out int[]? toDistances))
        {
            int d = toDistances[fromIdx];
            return d >= 0 ? d : null;
        }

        int w = width;
        int total = w * height;
        int[] dist = new int[total];
        Array.Fill(dist, -1);
        int[] queue = new int[total];

        dist[fromIdx] = 0;
        int head = 0;
        int tail = 0;
        queue[tail++] = fromIdx;

        while (head < tail)
        {
            int cur = queue[head++];
            byte curEdges = edges[cur];
            if (curEdges == 0)
                continue;

            int nextDist = dist[cur] + 1;
            if ((curEdges & WalkabilityGrid.NorthMask) != 0)
            {
                int nb = cur - w;
                if (dist[nb] < 0)
                {
                    dist[nb] = nextDist;
                    queue[tail++] = nb;
                }
            }
            if ((curEdges & WalkabilityGrid.EastMask) != 0)
            {
                int nb = cur + 1;
                if (dist[nb] < 0)
                {
                    dist[nb] = nextDist;
                    queue[tail++] = nb;
                }
            }
            if ((curEdges & WalkabilityGrid.SouthMask) != 0)
            {
                int nb = cur + w;
                if (dist[nb] < 0)
                {
                    dist[nb] = nextDist;
                    queue[tail++] = nb;
                }
            }
            if ((curEdges & WalkabilityGrid.WestMask) != 0)
            {
                int nb = cur - 1;
                if (dist[nb] < 0)
                {
                    dist[nb] = nextDist;
                    queue[tail++] = nb;
                }
            }
        }

        distancesBySource.Add(fromIdx, dist);
        int result = dist[toIdx];
        return result >= 0 ? result : null;
    }

    public Point? NextStep(Point tile) =>
        TryGetIndex(tile, out int idx) && distance[idx] > 0 ? IndexToPoint(firstStepIdx[idx]) : null;

    public bool HasStep(Point tile, int direction) =>
        TryGetIndex(tile, out int idx) && distance[idx] >= 0 && HasEdge(edges[idx], direction);

    public Dictionary<Point, int> DistancesTo(Point destination)
    {
        var result = new Dictionary<Point, int>();
        if (Distance(destination) is null)
            return result;

        int w = width;
        int h = height;
        int total = w * h;
        int destIdx = destination.Y * w + destination.X;

        int[] dist = new int[total];
        Array.Fill(dist, -1);
        int[] queue = new int[total];

        dist[destIdx] = 0;
        int head = 0;
        int tail = 0;
        queue[tail++] = destIdx;
        result.Add(destination, 0);

        while (head < tail)
        {
            int cur = queue[head++];
            int cy = cur / w;
            int cx = cur - cy * w;
            int nextDist = dist[cur] + 1;

            // Predecessor to the South reaches cur via NorthMask (dir 0).
            if (cy + 1 < h)
            {
                int pred = cur + w;
                if (distance[pred] >= 0 && (edges[pred] & WalkabilityGrid.NorthMask) != 0 && dist[pred] < 0)
                {
                    dist[pred] = nextDist;
                    queue[tail++] = pred;
                    result.Add(new Point(cx, cy + 1), nextDist);
                }
            }
            // Predecessor to the West reaches cur via EastMask (dir 1).
            if (cx > 0)
            {
                int pred = cur - 1;
                if (distance[pred] >= 0 && (edges[pred] & WalkabilityGrid.EastMask) != 0 && dist[pred] < 0)
                {
                    dist[pred] = nextDist;
                    queue[tail++] = pred;
                    result.Add(new Point(cx - 1, cy), nextDist);
                }
            }
            // Predecessor to the North reaches cur via SouthMask (dir 2).
            if (cy > 0)
            {
                int pred = cur - w;
                if (distance[pred] >= 0 && (edges[pred] & WalkabilityGrid.SouthMask) != 0 && dist[pred] < 0)
                {
                    dist[pred] = nextDist;
                    queue[tail++] = pred;
                    result.Add(new Point(cx, cy - 1), nextDist);
                }
            }
            // Predecessor to the East reaches cur via WestMask (dir 3).
            if (cx + 1 < w)
            {
                int pred = cur + 1;
                if (distance[pred] >= 0 && (edges[pred] & WalkabilityGrid.WestMask) != 0 && dist[pred] < 0)
                {
                    dist[pred] = nextDist;
                    queue[tail++] = pred;
                    result.Add(new Point(cx + 1, cy), nextDist);
                }
            }
        }

        return result;
    }

    public RouteMap FilterCrossings(Func<Point, Point, bool> canCross)
    {
        if (!TryGetIndex(Origin, out int originIdx) || distance[originIdx] < 0)
        {
            return Empty(Origin, characterObstacles, OriginCenterBlockedByCharacter,
                originCenterBlocked, PermittedVolcanoWarp);
        }

        int w = width;
        int total = w * height;
        int[] newDist = new int[total];
        Array.Fill(newDist, -1);
        int[] newFirst = new int[total];
        int[] newPrev = new int[total];
        byte[] newEdges = new byte[total];
        int[] queue = new int[total];

        newDist[originIdx] = 0;
        newFirst[originIdx] = originIdx;
        newPrev[originIdx] = -1;
        int head = 0;
        int tail = 0;
        queue[tail++] = originIdx;

        while (head < tail)
        {
            int cur = queue[head++];
            byte curEdges = edges[cur];
            if (curEdges == 0)
                continue;

            Point curPoint = IndexToPoint(cur);
            int nextDist = newDist[cur] + 1;
            int curFirst = newFirst[cur];
            byte filteredEdges = 0;

            for (int d = 0; d < 4; d++)
            {
                if (!HasEdge(curEdges, d))
                    continue;

                Point nextPoint = curPoint + Navigation.Directions[d];
                if (!canCross(curPoint, nextPoint))
                    continue;

                filteredEdges |= (byte)(1 << d);
                int nextIdx = nextPoint.Y * w + nextPoint.X;
                if (newDist[nextIdx] < 0)
                {
                    newDist[nextIdx] = nextDist;
                    newFirst[nextIdx] = cur == originIdx ? nextIdx : curFirst;
                    newPrev[nextIdx] = cur;
                    queue[tail++] = nextIdx;
                }
            }

            newEdges[cur] = filteredEdges;
        }

        Point[] reachable = BuildReachableArray(queue, tail, originIdx, OriginNeedsDeparture, w);
        return new RouteMap(Origin, w, height, newDist, newFirst, newPrev, newEdges, reachable,
            characterObstacles, OriginCenterBlockedByCharacter, directed: true,
            originCenterBlocked, PermittedVolcanoWarp);
    }

    internal RouteMap Reroot(Point newOrigin)
    {
        if (newOrigin == Origin)
            return this;

        int w = width;
        int total = w * height;
        int originIdx = newOrigin.Y * w + newOrigin.X;

        int[] newDist = new int[total];
        Array.Fill(newDist, -1);
        int[] newFirst = new int[total];
        int[] newPrev = new int[total];
        int[] queue = new int[total];

        newDist[originIdx] = 0;
        newFirst[originIdx] = originIdx;
        newPrev[originIdx] = -1;
        int head = 0;
        int tail = 0;
        queue[tail++] = originIdx;

        while (head < tail)
        {
            int cur = queue[head++];
            byte curEdges = edges[cur];
            if (curEdges == 0)
                continue;

            int nextDist = newDist[cur] + 1;
            int curFirst = newFirst[cur];

            if ((curEdges & WalkabilityGrid.NorthMask) != 0)
            {
                int nb = cur - w;
                if (newDist[nb] < 0)
                {
                    newDist[nb] = nextDist;
                    newFirst[nb] = cur == originIdx ? nb : curFirst;
                    newPrev[nb] = cur;
                    queue[tail++] = nb;
                }
            }
            if ((curEdges & WalkabilityGrid.EastMask) != 0)
            {
                int nb = cur + 1;
                if (newDist[nb] < 0)
                {
                    newDist[nb] = nextDist;
                    newFirst[nb] = cur == originIdx ? nb : curFirst;
                    newPrev[nb] = cur;
                    queue[tail++] = nb;
                }
            }
            if ((curEdges & WalkabilityGrid.SouthMask) != 0)
            {
                int nb = cur + w;
                if (newDist[nb] < 0)
                {
                    newDist[nb] = nextDist;
                    newFirst[nb] = cur == originIdx ? nb : curFirst;
                    newPrev[nb] = cur;
                    queue[tail++] = nb;
                }
            }
            if ((curEdges & WalkabilityGrid.WestMask) != 0)
            {
                int nb = cur - 1;
                if (newDist[nb] < 0)
                {
                    newDist[nb] = nextDist;
                    newFirst[nb] = cur == originIdx ? nb : curFirst;
                    newPrev[nb] = cur;
                    queue[tail++] = nb;
                }
            }
        }

        Point[] reachable = BuildReachableArray(queue, tail, originIdx, OriginNeedsDeparture, w);
        return new RouteMap(newOrigin, w, height, newDist, newFirst, newPrev, edges, reachable,
            characterObstacles, OriginCenterBlockedByCharacter, directed,
            originCenterBlocked, PermittedVolcanoWarp);
    }

    internal static Point[] BuildReachableArray(int[] visitedOrder, int count, int originIdx, bool excludeOrigin, int width)
    {
        if (count == 0)
            return [];

        int outCount = excludeOrigin && visitedOrder[0] == originIdx ? count - 1 : count;
        if (outCount <= 0)
            return [];

        Point[] tiles = new Point[outCount];
        int start = excludeOrigin && visitedOrder[0] == originIdx ? 1 : 0;
        for (int i = 0; i < outCount; i++)
        {
            int idx = visitedOrder[start + i];
            int y = idx / width;
            tiles[i] = new Point(idx - y * width, y);
        }

        return tiles;
    }

    public Queue<Point>? PathTo(Point target)
    {
        if (Distance(target) is not > 0)
            return null;

        int originIdx = Origin.Y * width + Origin.X;
        int cur = target.Y * width + target.X;
        var path = new Stack<Point>();
        while (cur != originIdx && cur >= 0)
        {
            path.Push(IndexToPoint(cur));
            cur = previousIdx[cur];
        }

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
            if (direction < 0 || !TryGetIndex(from, out int fromIdx) || distance[fromIdx] < 0
                || !HasEdge(edges[fromIdx], direction))
                return false;

            from = to;
        }
        return true;
    }

    public bool MatchesCharacterObstacles(GameLocation location, Farmer farmer) =>
        Navigation.MatchesRouteObstacles(location, farmer, characterObstacles);

    public Point? NearestAdjacent(Point tile, Func<Point, bool>? accepts = null)
    {
        Point? nearest = null;
        int best = int.MaxValue;
        foreach (Point offset in Navigation.Directions)
        {
            Point candidate = tile + offset;
            if (Distance(candidate) is int d && d < best && (accepts is null || accepts(candidate)))
            {
                nearest = candidate;
                best = d;
            }
        }

        return nearest;
    }
}
