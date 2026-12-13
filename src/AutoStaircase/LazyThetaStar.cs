using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using Microsoft.Xna.Framework;
using StardewValley;

namespace AutoStaircase;

/// <summary>
/// Global 8-directional any-angle pathfinder (Lazy Theta*) consuming the shared <see cref="WalkabilityGrid"/>,
/// with connected-component O(1) reachability checks and player-bounding-box line-of-sight smoothing.
/// </summary>
internal sealed class LazyThetaStar
{
    private const float Sqrt2 = 1.41421356f;
    private const float DiagonalFallbackFactor = 0.85f;
    private const int BoundedEstimateExpansions = 256;
    private const int UnboundedEstimateCap = 4096;
    private const int DistanceCacheSize = 512; // Power of two for fast masking.
    private const int DistanceCacheMask = DistanceCacheSize - 1;

    private struct DistanceCacheEntry
    {
        public int GridVersion;
        public int FromIdx;
        public int ToIdx;
        public bool AllowDiagonal;
        public double Distance;
    }

    private readonly WalkabilityGrid grid;

    // Reusable search buffers (generation-stamped to avoid per-search clearing).
    private int searchStamp;
    private int[] seenStamp = [];
    private int[] closedStamp = [];
    private float[] gScore = [];
    private int[] parentIdx = [];
    private readonly PriorityQueue<int, float> open = new(256);
    private readonly DistanceCacheEntry[] distanceCache = new DistanceCacheEntry[DistanceCacheSize];

    internal LazyThetaStar()
        : this(WalkabilityGrid.Shared)
    {
    }

    internal LazyThetaStar(WalkabilityGrid grid)
    {
        this.grid = grid;
    }

    internal WalkabilityGrid Grid => grid;
    internal int Width => grid.Width;
    internal int Height => grid.Height;
    internal int GridVersion => grid.GridVersion;
    internal bool HasGrid => grid.HasGrid;

    internal void InvalidateCache() => grid.InvalidateCache();

    internal bool EnsureGrid(GameLocation location, Farmer farmer, Point? permittedVolcanoWarp = null)
    {
        if (!grid.EnsureGrid(location, farmer, permittedVolcanoWarp))
            return false;

        EnsureSearchBufferCapacity(grid.Width * grid.Height);
        return true;
    }

    private void EnsureSearchBufferCapacity(int total)
    {
        if (seenStamp.Length >= total)
            return;

        seenStamp = new int[total];
        closedStamp = new int[total];
        gScore = new float[total];
        parentIdx = new int[total];
        searchStamp = 0;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal bool IsWalkable(int x, int y) => grid.IsTileWalkable(x, y);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal bool IsWalkable(Point tile) => grid.IsTileWalkable(tile);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal int GetComponentId(Point tile) => grid.GetComponentId(tile);

    internal bool AreConnected(Point a, Point b) => grid.AreConnected(a, b);

    /// <summary>
    /// Checks whether a straight line from the center of tile <paramref name="a"/> to the center of tile
    /// <paramref name="b"/> is completely clear for the player's collision box (plus anti-corner-snag margin).
    /// </summary>
    internal bool HasLineOfSight(Point a, Point b) => HasLineOfSight(a, b, avoidIdx: -1);

    internal bool HasLineOfSight(Point a, Point b, Point? avoidTile)
    {
        int avoidIdx = -1;
        int w = grid.Width;
        int h = grid.Height;
        if (avoidTile is Point at && (uint)at.X < (uint)w && (uint)at.Y < (uint)h)
            avoidIdx = at.Y * w + at.X;
        return HasLineOfSight(a, b, avoidIdx);
    }

    private bool HasLineOfSight(Point a, Point b, int avoidIdx)
    {
        int w = grid.Width;
        int h = grid.Height;
        if ((uint)a.X >= (uint)w || (uint)a.Y >= (uint)h
            || (uint)b.X >= (uint)w || (uint)b.Y >= (uint)h)
            return false;

        bool[] walkable = grid.WalkableArray;
        byte[] orthoEdges = grid.OrthoEdgesArray;
        int permittedWarpIdx = grid.PermittedWarpIdx;

        int aIdx = a.Y * w + a.X;
        int bIdx = b.Y * w + b.X;
        if (!walkable[aIdx] || !walkable[bIdx] || aIdx == avoidIdx || bIdx == avoidIdx)
            return false;

        if (aIdx == bIdx)
            return true;

        int dx = b.X - a.X;
        int dy = b.Y - a.Y;

        // Pure vertical fast path.
        if (dx == 0)
        {
            int sy = dy > 0 ? 1 : -1;
            byte edgeMask = sy > 0 ? WalkabilityGrid.SouthMask : WalkabilityGrid.NorthMask;
            int stepIdx = sy * w;
            int idx = aIdx;
            while (idx != bIdx)
            {
                if (idx == permittedWarpIdx || (orthoEdges[idx] & edgeMask) == 0)
                    return false;
                idx += stepIdx;
                if (!walkable[idx] || idx == avoidIdx)
                    return false;
            }
            return true;
        }

        // Pure horizontal fast path.
        if (dy == 0)
        {
            int sx = dx > 0 ? 1 : -1;
            byte edgeMask = sx > 0 ? WalkabilityGrid.EastMask : WalkabilityGrid.WestMask;
            int idx = aIdx;
            while (idx != bIdx)
            {
                if (idx == permittedWarpIdx || (orthoEdges[idx] & edgeMask) == 0)
                    return false;
                idx += sx;
                if (!walkable[idx] || idx == avoidIdx)
                    return false;
            }
            return true;
        }

        // Never pull a diagonal/multi-tile shortcut into or out of a volcano warp tile.
        if (aIdx == permittedWarpIdx || bIdx == permittedWarpIdx)
            return false;

        // Adjacent diagonal fast path: all 4 tiles and all 4 edges of the 2x2 quad must be passable.
        if (Math.Abs(dx) == 1 && Math.Abs(dy) == 1)
            return CanStepDiagonal(a.X, a.Y, dx, dy, avoidIdx);

        // General arbitrary-angle Minkowski-inflated sweep at <= 0.25 tile step.
        int steps = Math.Max(Math.Abs(dx), Math.Abs(dy)) * 4;
        float invSteps = 1f / steps;
        float startX = a.X + 0.5f;
        float startY = a.Y + 0.5f;
        float rx = grid.HalfWidthTiles;
        float ry = grid.HalfHeightTiles;

        int prevMinX = -1, prevMaxX = -1, prevMinY = -1, prevMaxY = -1;
        for (int i = 0; i <= steps; i++)
        {
            float t = i * invSteps;
            float px = startX + dx * t;
            float py = startY + dy * t;

            int minX = (int)MathF.Floor(px - rx);
            int maxX = (int)MathF.Floor(px + rx);
            int minY = (int)MathF.Floor(py - ry);
            int maxY = (int)MathF.Floor(py + ry);

            if (minX == prevMinX && maxX == prevMaxX && minY == prevMinY && maxY == prevMaxY)
                continue;
            prevMinX = minX;
            prevMaxX = maxX;
            prevMinY = minY;
            prevMaxY = maxY;

            if ((uint)minX >= (uint)w || (uint)maxX >= (uint)w || (uint)minY >= (uint)h || (uint)maxY >= (uint)h)
                return false;

            for (int y = minY; y <= maxY; y++)
            {
                int row = y * w;
                for (int x = minX; x <= maxX; x++)
                {
                    int idx = row + x;
                    if (!walkable[idx] || idx == permittedWarpIdx || idx == avoidIdx)
                        return false;
                }
            }

            if (maxX > minX)
            {
                for (int y = minY; y <= maxY; y++)
                {
                    if ((orthoEdges[y * w + minX] & WalkabilityGrid.EastMask) == 0)
                        return false;
                }
            }

            if (maxY > minY)
            {
                int row = minY * w;
                for (int x = minX; x <= maxX; x++)
                {
                    if ((orthoEdges[row + x] & WalkabilityGrid.SouthMask) == 0)
                        return false;
                }
            }
        }

        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool CanStepDiagonal(int x, int y, int dx, int dy, int avoidIdx = -1)
    {
        int nx = x + dx;
        int ny = y + dy;
        int w = grid.Width;
        int h = grid.Height;
        if ((uint)nx >= (uint)w || (uint)ny >= (uint)h)
            return false;

        bool[] walkable = grid.WalkableArray;
        byte[] orthoEdges = grid.OrthoEdgesArray;
        int permittedWarpIdx = grid.PermittedWarpIdx;

        int idx = y * w + x;
        int horizIdx = y * w + nx;
        int vertIdx = ny * w + x;
        int diagIdx = ny * w + nx;

        if (!walkable[horizIdx] || !walkable[vertIdx] || !walkable[diagIdx])
            return false;

        // Never cut diagonally across or into a volcano warp tile or avoided tile.
        if (idx == permittedWarpIdx || horizIdx == permittedWarpIdx || vertIdx == permittedWarpIdx || diagIdx == permittedWarpIdx)
            return false;
        if (avoidIdx >= 0 && (idx == avoidIdx || horizIdx == avoidIdx || vertIdx == avoidIdx || diagIdx == avoidIdx))
            return false;

        // Require all 4 orthogonal edges of the 2x2 quad to be clear so corners never snag.
        byte hMask = dx > 0 ? WalkabilityGrid.EastMask : WalkabilityGrid.WestMask;
        byte vMask = dy > 0 ? WalkabilityGrid.SouthMask : WalkabilityGrid.NorthMask;
        return (orthoEdges[idx] & hMask) != 0
            && (orthoEdges[idx] & vMask) != 0
            && (orthoEdges[horizIdx] & vMask) != 0
            && (orthoEdges[vertIdx] & hMask) != 0;
    }

    /// <summary>
    /// Ensures the cached walkability grid is fresh, then computes a path from <paramref name="startTile"/>
    /// to <paramref name="goalTile"/>. Output waypoints exclude <paramref name="startTile"/> and end at <paramref name="goalTile"/>.
    /// </summary>
    internal bool FindPath(GameLocation location, Farmer farmer, Point startTile, Point goalTile,
        bool allowDiagonal, List<Point> outputWaypoints, Point? permittedVolcanoWarp = null, Point? avoidTile = null)
    {
        if (!EnsureGrid(location, farmer, permittedVolcanoWarp))
        {
            outputWaypoints.Clear();
            return false;
        }

        return FindPath(startTile, goalTile, allowDiagonal, outputWaypoints, avoidTile);
    }

    /// <summary>
    /// Computes an any-angle Lazy Theta* path (when <paramref name="allowDiagonal"/> is true) or exact 4-way A* path
    /// (when false) on the current walkability grid. Output waypoints exclude <paramref name="startTile"/> and end at <paramref name="goalTile"/>.
    /// When <paramref name="avoidTile"/> is supplied, routes around that tile as a temporary obstacle and returns <c>false</c>
    /// if no alternative path exists.
    /// </summary>
    internal bool FindPath(Point startTile, Point goalTile, bool allowDiagonal, List<Point> outputWaypoints,
        Point? avoidTile = null)
    {
        outputWaypoints.Clear();
        int w = grid.Width;
        int h = grid.Height;
        if (w <= 0 || h <= 0)
            return false;

        if ((uint)startTile.X >= (uint)w || (uint)startTile.Y >= (uint)h
            || (uint)goalTile.X >= (uint)w || (uint)goalTile.Y >= (uint)h)
            return false;

        if (startTile == goalTile)
            return true;

        if (!AreConnected(startTile, goalTile))
            return false;

        int startIdx = startTile.Y * w + startTile.X;
        int goalIdx = goalTile.Y * w + goalTile.X;
        int avoidIdx = -1;
        if (avoidTile is Point at && (uint)at.X < (uint)w && (uint)at.Y < (uint)h)
        {
            int candidate = at.Y * w + at.X;
            if (candidate == goalIdx)
                return false;
            if (candidate != startIdx)
                avoidIdx = candidate;
        }

        // O(D) direct line-of-sight fast path.
        if (allowDiagonal && HasLineOfSight(startTile, goalTile, avoidIdx))
        {
            outputWaypoints.Add(goalTile);
            return true;
        }

        float cost = RunSearch(startTile, goalTile, allowDiagonal, maxExpansions: int.MaxValue, avoidIdx: avoidIdx);
        if (float.IsNaN(cost))
            return false;

        int cur = goalIdx;
        int guard = w * h + 1;
        while (cur != startIdx && --guard > 0)
        {
            int cy = cur / w;
            int cx = cur - cy * w;
            outputWaypoints.Add(new Point(cx, cy));
            int next = parentIdx[cur];
            if (next == cur)
                break;
            cur = next;
        }

        if (cur != startIdx)
        {
            outputWaypoints.Clear();
            return false;
        }

        outputWaypoints.Reverse();
        return true;
    }

    internal double? EstimateDistanceTiles(GameLocation location, Farmer farmer, Point from, Point to,
        bool allowDiagonal, Point? permittedVolcanoWarp = null, RouteMap? fallbackRouteMap = null)
    {
        if (!EnsureGrid(location, farmer, permittedVolcanoWarp))
            return fallbackRouteMap?.Distance(from, to);

        return EstimateDistanceTiles(from, to, allowDiagonal, fallbackRouteMap);
    }

    /// <summary>
    /// Fast path-length estimate in tiles. Uses O(1) connected-component rejection, direct LOS Euclidean shortcut,
    /// a direct-mapped per-grid cache, and bounded Lazy Theta* before falling back to <paramref name="fallbackRouteMap"/>.
    /// </summary>
    internal double? EstimateDistanceTiles(Point from, Point to, bool allowDiagonal, RouteMap? fallbackRouteMap = null)
    {
        if (from == to)
            return 0d;

        int w = grid.Width;
        int h = grid.Height;
        if (w <= 0 || h <= 0)
            return fallbackRouteMap?.Distance(from, to);

        if ((uint)from.X >= (uint)w || (uint)from.Y >= (uint)h
            || (uint)to.X >= (uint)w || (uint)to.Y >= (uint)h)
            return null;

        if (!AreConnected(from, to))
        {
            if (fallbackRouteMap is not null && fallbackRouteMap.Distance(from, to) is int fallbackDist)
                return allowDiagonal ? fallbackDist * DiagonalFallbackFactor : fallbackDist;
            return null;
        }

        // Direct line-of-sight fast paths.
        if (allowDiagonal)
        {
            if (HasLineOfSight(from, to))
            {
                double dx = to.X - from.X;
                double dy = to.Y - from.Y;
                return Math.Sqrt(dx * dx + dy * dy);
            }
        }
        else if ((from.X == to.X || from.Y == to.Y) && HasLineOfSight(from, to))
        {
            return Math.Abs(to.X - from.X) + Math.Abs(to.Y - from.Y);
        }

        bool[] walkable = grid.WalkableArray;
        int permittedWarpIdx = grid.PermittedWarpIdx;
        int currentGridVersion = grid.GridVersion;

        int fromIdx = from.Y * w + from.X;
        int toIdx = to.Y * w + to.X;
        int cacheSlot = DistanceCacheSlot(fromIdx, toIdx, allowDiagonal);
        ref DistanceCacheEntry entry = ref distanceCache[cacheSlot];
        if (entry.GridVersion == currentGridVersion
            && entry.AllowDiagonal == allowDiagonal
            && ((entry.FromIdx == fromIdx && entry.ToIdx == toIdx)
                || (entry.FromIdx == toIdx && entry.ToIdx == fromIdx && walkable[fromIdx] && walkable[toIdx]
                    && fromIdx != permittedWarpIdx && toIdx != permittedWarpIdx)))
        {
            return entry.Distance;
        }

        float bounded = RunSearch(from, to, allowDiagonal, BoundedEstimateExpansions);
        if (!float.IsNaN(bounded))
        {
            double result = bounded;
            entry = new DistanceCacheEntry
            {
                GridVersion = currentGridVersion,
                FromIdx = fromIdx,
                ToIdx = toIdx,
                AllowDiagonal = allowDiagonal,
                Distance = result
            };
            return result;
        }

        if (fallbackRouteMap is not null && fallbackRouteMap.Distance(from, to) is int gridDist)
        {
            double approx = allowDiagonal ? gridDist * DiagonalFallbackFactor : gridDist;
            entry = new DistanceCacheEntry
            {
                GridVersion = currentGridVersion,
                FromIdx = fromIdx,
                ToIdx = toIdx,
                AllowDiagonal = allowDiagonal,
                Distance = approx
            };
            return approx;
        }

        float full = RunSearch(from, to, allowDiagonal, UnboundedEstimateCap);
        if (!float.IsNaN(full))
        {
            double result = full;
            entry = new DistanceCacheEntry
            {
                GridVersion = currentGridVersion,
                FromIdx = fromIdx,
                ToIdx = toIdx,
                AllowDiagonal = allowDiagonal,
                Distance = result
            };
            return result;
        }

        // Same connected component guaranteed; fall back to geometric lower bound.
        double fallbackDx = to.X - from.X;
        double fallbackDy = to.Y - from.Y;
        return allowDiagonal
            ? Math.Sqrt(fallbackDx * fallbackDx + fallbackDy * fallbackDy)
            : Math.Abs(fallbackDx) + Math.Abs(fallbackDy);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int DistanceCacheSlot(int fromIdx, int toIdx, bool allowDiagonal)
    {
        int lo = fromIdx < toIdx ? fromIdx : toIdx;
        int hi = fromIdx < toIdx ? toIdx : fromIdx;
        int hash = unchecked((lo * 73856093) ^ (hi * 19349663) ^ (allowDiagonal ? 83492791 : 0));
        return hash & DistanceCacheMask;
    }

    private float RunSearch(Point startTile, Point goalTile, bool allowDiagonal, int maxExpansions, int avoidIdx = -1)
    {
        int w = grid.Width;
        int h = grid.Height;
        EnsureSearchBufferCapacity(w * h);

        bool[] walkable = grid.WalkableArray;
        byte[] orthoEdges = grid.OrthoEdgesArray;
        int permittedWarpIdx = grid.PermittedWarpIdx;

        int startIdx = startTile.Y * w + startTile.X;
        int goalIdx = goalTile.Y * w + goalTile.X;

        if (++searchStamp == int.MaxValue)
        {
            Array.Clear(seenStamp, 0, seenStamp.Length);
            Array.Clear(closedStamp, 0, closedStamp.Length);
            searchStamp = 1;
        }
        int stamp = searchStamp;

        open.Clear();
        bool startWalkable = walkable[startIdx];
        bool startIsSpecial = !startWalkable || startIdx == permittedWarpIdx;
        seenStamp[startIdx] = stamp;
        gScore[startIdx] = 0f;
        parentIdx[startIdx] = startIdx;
        open.Enqueue(startIdx, Heuristic(startTile.X, startTile.Y, goalTile.X, goalTile.Y, allowDiagonal));

        int expansions = 0;
        while (open.TryDequeue(out int s, out _))
        {
            if (closedStamp[s] == stamp)
                continue;

            int sy = s / w;
            int sx = s - sy * w;

            // Lazy Theta* vertex validation on dequeue: check line-of-sight once per expanded node.
            if (allowDiagonal && s != startIdx)
            {
                int p = parentIdx[s];
                if (p != s && !(p == startIdx && startIsSpecial))
                {
                    int py = p / w;
                    int px = p - py * w;
                    if (!HasLineOfSight(new Point(px, py), new Point(sx, sy), avoidIdx))
                    {
                        float oldG = gScore[s];
                        ReparentFromClosedNeighbors(s, sx, sy, stamp, startIdx, startWalkable, avoidIdx);
                        // If reparenting increased gScore[s], re-enqueue s when open contains a lower-f
                        // candidate (critical for goalIdx and obstacle corners to preserve optimality).
                        if (gScore[s] > oldG + 1e-4f)
                        {
                            float newF = gScore[s] + Heuristic(sx, sy, goalTile.X, goalTile.Y, allowDiagonal);
                            if (open.TryPeek(out _, out float nextF) && nextF + 1e-4f < newF)
                            {
                                open.Enqueue(s, newF);
                                continue;
                            }
                        }
                    }
                }
            }

            closedStamp[s] = stamp;
            if (s == goalIdx)
                return gScore[s];

            if (++expansions > maxExpansions)
                return float.NaN;

            if (s == permittedWarpIdx && s != startIdx)
                continue;

            int parentOfS = parentIdx[s];
            int pOfSY = parentOfS / w;
            int pOfSX = parentOfS - pOfSY * w;
            bool canUseLazyParent = allowDiagonal && s != startIdx && !(parentOfS == startIdx && startIsSpecial);

            // Expand 4 orthogonal neighbors.
            byte edges = orthoEdges[s];
            bool leavingObstructedStart = s == startIdx && startIsSpecial;
            for (int d = 0; d < 4; d++)
            {
                int nx = sx + WalkabilityGrid.OrthoDx[d];
                int ny = sy + WalkabilityGrid.OrthoDy[d];
                if ((uint)nx >= (uint)w || (uint)ny >= (uint)h)
                    continue;

                int n = ny * w + nx;
                if (n == avoidIdx || closedStamp[n] == stamp)
                    continue;

                if (leavingObstructedStart)
                {
                    if (!walkable[n])
                        continue;
                }
                else
                {
                    if ((edges & WalkabilityGrid.OrthoMask[d]) == 0)
                        continue;
                }

                RelaxNeighbor(s, n, nx, ny, 1f, goalTile.X, goalTile.Y, allowDiagonal, stamp,
                    canUseLazyParent, parentOfS, pOfSX, pOfSY, permittedWarpIdx);
            }

            // Expand 4 diagonal neighbors (strict 2x2 clear quad; never from an obstructed start tile).
            if (allowDiagonal && !leavingObstructedStart)
            {
                for (int d = 0; d < 4; d++)
                {
                    int ddx = WalkabilityGrid.DiagDx[d];
                    int ddy = WalkabilityGrid.DiagDy[d];
                    if (!CanStepDiagonal(sx, sy, ddx, ddy, avoidIdx))
                        continue;

                    int nx = sx + ddx;
                    int ny = sy + ddy;
                    int n = ny * w + nx;
                    if (closedStamp[n] == stamp)
                        continue;

                    RelaxNeighbor(s, n, nx, ny, Sqrt2, goalTile.X, goalTile.Y, allowDiagonal: true, stamp,
                        canUseLazyParent, parentOfS, pOfSX, pOfSY, permittedWarpIdx);
                }
            }
        }

        return float.NaN;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void RelaxNeighbor(int s, int n, int nx, int ny, float stepCost, int goalX, int goalY,
        bool allowDiagonal, int stamp, bool canUseLazyParent, int parentOfS, int pOfSX, int pOfSY, int permittedWarpIdx)
    {
        float tentativeG;
        int candidateParent;

        if (canUseLazyParent && n != permittedWarpIdx)
        {
            float dx = nx - pOfSX;
            float dy = ny - pOfSY;
            tentativeG = gScore[parentOfS] + MathF.Sqrt(dx * dx + dy * dy);
            candidateParent = parentOfS;
        }
        else
        {
            tentativeG = gScore[s] + stepCost;
            candidateParent = s;
        }

        if (seenStamp[n] != stamp || tentativeG + 1e-4f < gScore[n])
        {
            seenStamp[n] = stamp;
            gScore[n] = tentativeG;
            parentIdx[n] = candidateParent;
            float f = tentativeG + Heuristic(nx, ny, goalX, goalY, allowDiagonal);
            open.Enqueue(n, f);
        }
    }

    private void ReparentFromClosedNeighbors(int s, int sx, int sy, int stamp, int startIdx, bool startWalkable, int avoidIdx)
    {
        int w = grid.Width;
        int h = grid.Height;
        byte[] orthoEdges = grid.OrthoEdgesArray;
        int permittedWarpIdx = grid.PermittedWarpIdx;

        float bestG = float.PositiveInfinity;
        int bestParent = parentIdx[s];

        // Check closed orthogonal neighbors that can reach s.
        for (int d = 0; d < 4; d++)
        {
            int nx = sx + WalkabilityGrid.OrthoDx[d];
            int ny = sy + WalkabilityGrid.OrthoDy[d];
            if ((uint)nx >= (uint)w || (uint)ny >= (uint)h)
                continue;

            int nb = ny * w + nx;
            if (closedStamp[nb] != stamp)
                continue;

            byte edgeToS = WalkabilityGrid.OrthoMask[(d + 2) & 3];
            bool validEdge = (nb == startIdx && (!startWalkable || nb == permittedWarpIdx))
                || (orthoEdges[nb] & edgeToS) != 0;
            if (!validEdge)
                continue;

            float candidateG = gScore[nb] + 1f;
            if (candidateG < bestG)
            {
                bestG = candidateG;
                bestParent = nb;
            }
        }

        // Check closed diagonal neighbors that have a valid 2x2 quad to s.
        for (int d = 0; d < 4; d++)
        {
            int ddx = WalkabilityGrid.DiagDx[d];
            int ddy = WalkabilityGrid.DiagDy[d];
            int nx = sx + ddx;
            int ny = sy + ddy;
            if ((uint)nx >= (uint)w || (uint)ny >= (uint)h)
                continue;

            int nb = ny * w + nx;
            if (closedStamp[nb] != stamp || (nb == startIdx && (!startWalkable || nb == permittedWarpIdx)))
                continue;

            if (!CanStepDiagonal(nx, ny, -ddx, -ddy, avoidIdx))
                continue;

            float candidateG = gScore[nb] + Sqrt2;
            if (candidateG < bestG)
            {
                bestG = candidateG;
                bestParent = nb;
            }
        }

        if (!float.IsPositiveInfinity(bestG))
        {
            gScore[s] = bestG;
            parentIdx[s] = bestParent;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static float Heuristic(int x, int y, int gx, int gy, bool allowDiagonal)
    {
        int dx = Math.Abs(gx - x);
        int dy = Math.Abs(gy - y);
        return allowDiagonal ? MathF.Sqrt(dx * dx + dy * dy) : dx + dy;
    }
}
