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

    internal static double EstimateScatterSweepSeconds(int scatterSpanTiles, double magnetRadiusTiles, double moveTilesPerSecond)
    {
        if (scatterSpanTiles <= 0)
            return 0.0;
        double excessTiles = Math.Max(0.0, scatterSpanTiles - Math.Max(1.0, 2.0 * magnetRadiusTiles - 0.75));
        return excessTiles / Math.Max(1.0, moveTilesPerSecond);
    }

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
        private int minX;
        private int minY;
        private int maxX;
        private int maxY;
        private int width;
        private int height;
        private int[] indices = Array.Empty<int>();
        private double[] values = Array.Empty<double>();

        internal bool TryPopulate(
            IReadOnlyDictionary<Point, double> stones,
            int mapWidth,
            int mapHeight,
            Dictionary<Point, int> stoneIndexMap,
            out double[] stoneValues)
        {
            stoneIndexMap.Clear();
            if (stones.Count == 0)
            {
                width = 0;
                height = 0;
                values = Array.Empty<double>();
                stoneValues = values;
                return false;
            }

            int loX = int.MaxValue;
            int loY = int.MaxValue;
            int hiX = int.MinValue;
            int hiY = int.MinValue;
            foreach (Point tile in stones.Keys)
            {
                if ((uint)tile.X >= (uint)mapWidth || (uint)tile.Y >= (uint)mapHeight)
                    continue;
                if (tile.X < loX) loX = tile.X;
                if (tile.X > hiX) hiX = tile.X;
                if (tile.Y < loY) loY = tile.Y;
                if (tile.Y > hiY) hiY = tile.Y;
            }

            if (loX > hiX)
            {
                width = 0;
                height = 0;
                values = Array.Empty<double>();
                stoneValues = values;
                return false;
            }

            minX = loX;
            minY = loY;
            maxX = hiX;
            maxY = hiY;
            width = hiX - loX + 1;
            height = hiY - loY + 1;

            int gridSize = width * height;
            if (indices.Length < gridSize)
                indices = new int[gridSize];
            Array.Fill(indices, -1, 0, gridSize);

            stoneValues = new double[stones.Count];
            int sIdx = 0;
            foreach (var (tile, val) in stones)
            {
                stoneIndexMap[tile] = sIdx;
                stoneValues[sIdx] = val;
                if ((uint)tile.X < (uint)mapWidth && (uint)tile.Y < (uint)mapHeight)
                    indices[(tile.Y - loY) * width + (tile.X - loX)] = sIdx;
                sIdx++;
            }

            values = stoneValues;
            return true;
        }

        internal int GetStoneIndex(int tx, int ty)
        {
            int gx = tx - minX;
            int gy = ty - minY;
            if ((uint)gx >= (uint)width || (uint)gy >= (uint)height)
                return -1;
            return indices[gy * width + gx];
        }

        internal double GetStoneValue(int stoneIndex) => values[stoneIndex];

        internal bool TryCollectCovered(
            Point center,
            int radius,
            Point[] offsets,
            int mapHeight,
            List<int> indexBuffer,
            out double grossValue,
            out double sumX,
            out double sumY,
            Func<Point, bool>? guaranteedExitPred,
            out bool guaranteedExit) =>
            TryCollectCovered(center, radius, offsets, mapHeight, indexBuffer,
                out grossValue, out sumX, out sumY, out _, guaranteedExitPred, out guaranteedExit);

        internal bool TryCollectCovered(
            Point center,
            int radius,
            Point[] offsets,
            int mapHeight,
            List<int> indexBuffer,
            out double grossValue,
            out double sumX,
            out double sumY,
            out int scatterSpanTiles,
            Func<Point, bool>? guaranteedExitPred,
            out bool guaranteedExit)
        {
            grossValue = 0.0;
            sumX = 0.0;
            sumY = 0.0;
            scatterSpanTiles = 0;
            guaranteedExit = false;

            int startX = Math.Max(0, center.X - radius);
            int startY = Math.Max(0, center.Y - radius);
            int maxMapY = mapHeight - 1;
            int endX = startX + 2 * radius;
            int endY = Math.Min(maxMapY, startY + 2 * radius);

            if (endX < minX || startX > maxX || endY < minY || startY > maxY)
            {
                indexBuffer.Clear();
                return false;
            }

            indexBuffer.Clear();
            int lastX = -1;
            int lastY = -1;
            int gMinX = minX;
            int gMinY = minY;
            int gWidth = width;
            int gHeight = height;
            int[] idxGrid = indices;
            double[] stoneVals = values;
            int minValX = int.MaxValue;
            int maxValX = int.MinValue;
            int minValY = int.MaxValue;
            int maxValY = int.MinValue;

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

                int sIdx = idxGrid[gy * gWidth + gx];
                if (sIdx < 0)
                    continue;

                indexBuffer.Add(sIdx);
                double val = stoneVals[sIdx];
                if (val > 0.0)
                {
                    grossValue += val;
                    sumX += tx * val;
                    sumY += ty * val;
                    if (tx < minValX) minValX = tx;
                    if (tx > maxValX) maxValX = tx;
                    if (ty < minValY) minValY = ty;
                    if (ty > maxValY) maxValY = ty;
                }
                if (!guaranteedExit && guaranteedExitPred is not null && guaranteedExitPred(new Point(tx, ty)))
                    guaranteedExit = true;
            }

            if (minValX <= maxValX)
                scatterSpanTiles = Math.Max(maxValX - minValX, maxValY - minValY);

            return indexBuffer.Count > 0;
        }
    }
}
