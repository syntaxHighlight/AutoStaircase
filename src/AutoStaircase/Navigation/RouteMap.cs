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
        byte[] edges,
        Point[] reachableTiles,
        Rectangle[] characterObstacles,
        bool originCenterBlockedByCharacter,
        bool directed = false,
        bool originCenterBlocked = false,
        Point? permittedVolcanoWarp = null,
        Dictionary<int, int[]>? sharedDistancesBySource = null)
    {
        Origin = origin;
        this.width = width;
        this.height = height;
        this.distance = distance;
        this.firstStepIdx = firstStepIdx;
        this.edges = edges;
        this.reachableTiles = reachableTiles;
        this.characterObstacles = characterObstacles;
        this.directed = directed;
        this.originCenterBlocked = originCenterBlocked;
        OriginCenterBlockedByCharacter = originCenterBlockedByCharacter;
        PermittedVolcanoWarp = permittedVolcanoWarp;
        distancesBySource = sharedDistancesBySource;
    }

    internal static RouteMap Empty(
        Point origin,
        Rectangle[] characterObstacles,
        bool originCenterBlockedByCharacter,
        bool originCenterBlocked = false,
        Point? permittedVolcanoWarp = null) =>
        new(origin, 0, 0, [], [], [], [], characterObstacles,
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

    internal bool HasCachedSource(Point from) =>
        from == Origin || (distancesBySource is not null && TryGetIndex(from, out int idx) && distancesBySource.ContainsKey(idx));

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
        int[] queue = System.Buffers.ArrayPool<int>.Shared.Rent(total);
        try
        {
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
        }
        finally
        {
            System.Buffers.ArrayPool<int>.Shared.Return(queue);
        }

        distancesBySource.Add(fromIdx, dist);
        int result = dist[toIdx];
        return result >= 0 ? result : null;
    }

    public Point? NextStep(Point tile) =>
        TryGetIndex(tile, out int idx) && distance[idx] > 0 ? IndexToPoint(firstStepIdx[idx]) : null;

    public bool HasStep(Point tile, int direction) =>
        TryGetIndex(tile, out int idx) && distance[idx] >= 0 && HasEdge(edges[idx], direction);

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
        int[] queue = new int[total];

        newDist[originIdx] = 0;
        newFirst[originIdx] = originIdx;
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
                    queue[tail++] = nb;
                }
            }
        }

        Point[] reachable = BuildReachableArray(queue, tail, originIdx, OriginNeedsDeparture, w);
        return new RouteMap(newOrigin, w, height, newDist, newFirst, edges, reachable,
            characterObstacles, OriginCenterBlockedByCharacter, directed,
            originCenterBlocked, PermittedVolcanoWarp, directed ? null : distancesBySource);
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
