using System;
using System.Collections.Generic;
using Microsoft.Xna.Framework;
using StardewValley;

namespace AutoStaircase;

internal static class BlastGeometry
{
    internal const int TileSize = ShotGeometry.TileSize;
    private const int CachedRadiusLimit = 7;

    private static readonly Point[]?[] CachedOffsets = new Point[]?[CachedRadiusLimit + 1];

    internal static Point TileAtPixel(Point pixel) => new(pixel.X >> 6, pixel.Y >> 6);

    internal static Rectangle BlastDamageArea(Point center, int radius) =>
        new((center.X - radius) * TileSize, (center.Y - radius) * TileSize,
            (2 * radius + 1) * TileSize, (2 * radius + 1) * TileSize);

    internal static Rectangle RetreatCollisionBaseBox(Farmer farmer)
    {
        Rectangle box = farmer.GetBoundingBox();
        Point standing = farmer.StandingPixel;
        box.Offset(-standing.X, -standing.Y);
        box.Inflate(8, 8);
        return box;
    }

    internal static bool IsOutsideBlastDamage(Rectangle retreatBaseBox, Point tile, Rectangle damageArea)
    {
        Point pixel = Navigation.TileCenter(tile);
        Rectangle atTile = retreatBaseBox;
        atTile.Offset(pixel.X, pixel.Y);
        return !damageArea.Intersects(atTile);
    }

    internal static bool IsOutsideBlastDamage(Farmer farmer, Point tile, Point center, int radius) =>
        IsOutsideBlastDamage(RetreatCollisionBaseBox(farmer), tile, BlastDamageArea(center, radius));

    internal static Point[] BlastOffsets(int radius)
    {
        if ((uint)radius <= CachedRadiusLimit)
        {
            Point[]? cached = CachedOffsets[radius];
            if (cached is not null)
                return cached;

            Point[] computed = ComputeBlastOffsets(radius);
            CachedOffsets[radius] = computed;
            return computed;
        }

        return ComputeBlastOffsets(radius);
    }

    private static Point[] ComputeBlastOffsets(int radius)
    {
        bool[,] outline = Game1.getCircleOutlineGrid(radius);
        var offsets = new List<Point>();
        // Use the native outline and the same filled columns as GameLocation.explode.
        for (int x = 0; x <= 2 * radius; x++)
        {
            int outlineCount = 0;
            for (int y = 0; y <= 2 * radius; y++)
            {
                bool onOutline = outline[x, y];
                if (x == 0 || y == 0 || x == 2 * radius || y == 2 * radius)
                    outlineCount = onOutline ? 1 : 0;
                else if (onOutline)
                    outlineCount += y <= radius ? 1 : -1;

                if (outlineCount > 0 || (onOutline && x > 0 && x < 2 * radius && y > 0 && y < 2 * radius))
                    offsets.Add(new Point(x, y));
            }
        }

        return offsets.ToArray();
    }

    internal static Point[] CoveredStones(Point center, int radius, Point[] offsets, int mapHeight,
        IReadOnlyDictionary<Point, double> values)
    {
        int startX = Math.Max(0, center.X - radius);
        int startY = Math.Max(0, center.Y - radius);
        int maxY = mapHeight - 1;
        List<Point>? covered = null;
        int lastX = -1;
        int lastY = -1;
        for (int i = 0; i < offsets.Length; i++)
        {
            Point offset = offsets[i];
            int tx = startX + offset.X;
            int ty = startY + offset.Y;
            if (ty > maxY)
                ty = maxY;
            if (tx == lastX && ty == lastY)
                continue;
            lastX = tx;
            lastY = ty;

            Point tile = new(tx, ty);
            if (values.ContainsKey(tile))
                (covered ??= []).Add(tile);
        }

        return covered?.ToArray() ?? [];
    }

    internal static void CollectCentersCoveringTile(Point tile, int radius, Point[] offsets,
        int mapWidth, int mapHeight, bool[]? filterMask, bool[] markBuffer, List<Point> output)
    {
        output.Clear();
        MarkCentersCoveringTile(tile, radius, offsets, mapWidth, mapHeight, filterMask, markBuffer, output);
        ClearMarks(markBuffer, mapWidth, output);
    }

    internal static void CollectCentersCoveringAnyStone(IReadOnlyDictionary<Point, double> stones, int radius,
        Point[] offsets, int mapWidth, int mapHeight, bool[] markBuffer, List<Point> output)
    {
        output.Clear();
        foreach (Point tile in stones.Keys)
            MarkCentersCoveringTile(tile, radius, offsets, mapWidth, mapHeight, null, markBuffer, output);
        ClearMarks(markBuffer, mapWidth, output);
    }

    private static void MarkCentersCoveringTile(Point tile, int radius, Point[] offsets,
        int mapWidth, int mapHeight, bool[]? filterMask, bool[] markBuffer, List<Point> output)
    {
        int sx = tile.X;
        int sy = tile.Y;
        int maxMapX = mapWidth - 1;
        int maxMapY = mapHeight - 1;
        if ((uint)sx >= (uint)mapWidth || (uint)sy >= (uint)mapHeight)
            return;

        bool bottomRow = sy == maxMapY;
        int clampedRadiusX = Math.Min(radius, maxMapX);
        int clampedRadiusY = Math.Min(radius, maxMapY);

        for (int i = 0; i < offsets.Length; i++)
        {
            Point offset = offsets[i];
            int reqStartX = sx - offset.X;
            if (reqStartX < 0)
                continue;

            int minCx;
            int maxCx;
            if (reqStartX == 0)
            {
                minCx = 0;
                maxCx = clampedRadiusX;
            }
            else
            {
                int cx = reqStartX + radius;
                if (cx > maxMapX)
                    continue;
                minCx = cx;
                maxCx = cx;
            }

            int reqStartY = sy - offset.Y;
            int minCy;
            int maxCy;
            if (bottomRow)
            {
                int minStartY = reqStartY > 0 ? reqStartY : 0;
                minCy = minStartY == 0 ? 0 : minStartY + radius;
                if (minCy > maxMapY)
                    continue;
                maxCy = maxMapY;
            }
            else
            {
                if (reqStartY < 0)
                    continue;
                if (reqStartY == 0)
                {
                    minCy = 0;
                    maxCy = clampedRadiusY;
                }
                else
                {
                    int cy = reqStartY + radius;
                    if (cy > maxMapY)
                        continue;
                    minCy = cy;
                    maxCy = cy;
                }
            }

            for (int cy = minCy; cy <= maxCy; cy++)
            {
                int row = cy * mapWidth;
                for (int cx = minCx; cx <= maxCx; cx++)
                {
                    int idx = row + cx;
                    if (markBuffer[idx] || (filterMask is not null && !filterMask[idx]))
                        continue;

                    markBuffer[idx] = true;
                    output.Add(new Point(cx, cy));
                }
            }
        }
    }

    private static void ClearMarks(bool[] markBuffer, int mapWidth, List<Point> marked)
    {
        for (int i = 0; i < marked.Count; i++)
        {
            Point p = marked[i];
            markBuffer[p.Y * mapWidth + p.X] = false;
        }
    }

    internal sealed class StoneGrid
    {
        private readonly int minX;
        private readonly int minY;
        private readonly int maxX;
        private readonly int maxY;
        private readonly int width;
        private readonly int height;
        private readonly double[] values;

        private StoneGrid(int minX, int minY, int maxX, int maxY, double[] values)
        {
            this.minX = minX;
            this.minY = minY;
            this.maxX = maxX;
            this.maxY = maxY;
            width = maxX - minX + 1;
            height = maxY - minY + 1;
            this.values = values;
        }

        internal static StoneGrid? TryBuild(IReadOnlyDictionary<Point, double> stones, int mapWidth, int mapHeight)
        {
            if (stones.Count == 0)
                return null;

            int minX = int.MaxValue;
            int minY = int.MaxValue;
            int maxX = int.MinValue;
            int maxY = int.MinValue;
            foreach (Point tile in stones.Keys)
            {
                if ((uint)tile.X >= (uint)mapWidth || (uint)tile.Y >= (uint)mapHeight)
                    continue;
                if (tile.X < minX) minX = tile.X;
                if (tile.X > maxX) maxX = tile.X;
                if (tile.Y < minY) minY = tile.Y;
                if (tile.Y > maxY) maxY = tile.Y;
            }

            if (minX > maxX)
                return null;

            int width = maxX - minX + 1;
            int height = maxY - minY + 1;
            double[] grid = new double[width * height];
            Array.Fill(grid, double.NaN);
            foreach (var (tile, value) in stones)
            {
                if ((uint)tile.X >= (uint)mapWidth || (uint)tile.Y >= (uint)mapHeight)
                    continue;
                grid[(tile.Y - minY) * width + (tile.X - minX)] = value;
            }

            return new StoneGrid(minX, minY, maxX, maxY, grid);
        }

        internal bool TryCollectCovered(Point center, int radius, Point[] offsets, int mapHeight,
            int cost, int minimumNet, int findExitMinStones, bool findExit, Point? routeRock,
            List<Point> buffer, out Point[] covered, out double net)
        {
            int startX = Math.Max(0, center.X - radius);
            int startY = Math.Max(0, center.Y - radius);
            int maxMapY = mapHeight - 1;
            int endX = startX + 2 * radius;
            int endY = Math.Min(maxMapY, startY + 2 * radius);

            if (endX < minX || startX > maxX || endY < minY || startY > maxY)
            {
                covered = [];
                net = 0;
                return false;
            }

            buffer.Clear();
            double totalValue = 0;
            bool hasRouteRock = routeRock.HasValue;
            Point targetRock = routeRock.GetValueOrDefault();
            bool hitsRouteRock = false;

            int lastX = -1;
            int lastY = -1;
            int gMinX = minX;
            int gMinY = minY;
            int gWidth = width;
            int gHeight = height;
            double[] grid = values;

            for (int i = 0; i < offsets.Length; i++)
            {
                Point offset = offsets[i];
                int tx = startX + offset.X;
                int ty = startY + offset.Y;
                if (ty > maxMapY)
                    ty = maxMapY;
                if (tx == lastX && ty == lastY)
                    continue;
                lastX = tx;
                lastY = ty;

                int gx = tx - gMinX;
                int gy = ty - gMinY;
                if ((uint)gx >= (uint)gWidth || (uint)gy >= (uint)gHeight)
                    continue;

                double value = grid[gy * gWidth + gx];
                if (double.IsNaN(value))
                    continue;

                totalValue += value;
                if (hasRouteRock && tx == targetRock.X && ty == targetRock.Y)
                    hitsRouteRock = true;
                buffer.Add(new Point(tx, ty));
            }

            int count = buffer.Count;
            net = totalValue - cost;
            bool enough = hasRouteRock
                ? hitsRouteRock
                : count > 0 && (findExit ? count >= findExitMinStones : net >= minimumNet);
            if (!enough)
            {
                covered = [];
                return false;
            }

            covered = buffer.ToArray();
            return true;
        }
    }
}
