using System;
using System.Collections.Generic;
using Microsoft.Xna.Framework;
using StardewValley;
using StardewValley.Tools;

namespace AutoStaircase;

internal static class ExplosiveShotPlanner
{
    internal const double FixedFrameSeconds = 1d / 60;
    internal const double FixedFrameMilliseconds = 1000d / 60;
    private const int TileSize = BlastGeometry.TileSize;
    private const int ProjectileBoxWidth = 29;
    private const int MaxShotTargets = 48;
    private const int MaxShotTraces = 432;
    private const int NearestShotApproaches = 3;
    private const int ShotTargetRegionSize = 6;
    private const int GraceUpdates = 6;
    private const int BucketShift = 2;
    private const int BucketSize = 1 << BucketShift;

    internal readonly record struct ShotImpact(Point Center, int FlightUpdates, int EarliestFlightUpdates = 0);
    internal readonly record struct ShotOption(Point Stand, Point Aim, ShotImpact Impact, int Distance);
    private readonly record struct ShotApproach(Point Stand, Vector2 Origin, int Distance);

    internal static double ShotSeconds(int flightUpdates) =>
        0.25 + ShotGeometry.FlightSeconds(flightUpdates, FixedFrameSeconds);

    internal static double ShotChargeRemaining(Slingshot? tool, Mining.ShotRelease? lastShot)
    {
        if (tool is null || lastShot is not Mining.ShotRelease release)
            return 0;

        return Game1.options.useLegacySlingshotFiring
            ? ShotGeometry.FlightSeconds(DecisionRules.LegacyShotUpdatesRemaining(release.Update, Game1.ticks), FixedFrameSeconds)
            : DecisionRules.ShotChargeRemaining(release.Time, Game1.currentGameTime.TotalGameTime.TotalSeconds,
                tool.GetRequiredChargeTime());
    }

    internal static Point ShotAim(Vector2 origin, Point target)
    {
        var (x, y) = ShotGeometry.CursorForTarget(origin.X, origin.Y, target.X, target.Y, Game1.options.useLegacySlingshotFiring);
        return new Point(x, y);
    }

    internal static Point ShotTargetPixel(Vector2 origin, Point tile, int sample)
    {
        var (x, y) = ShotGeometry.TargetPixel((int)origin.X, (int)origin.Y, tile.X, tile.Y, sample);
        return new Point(x, y);
    }

    internal static Rectangle[] CollectCharacterBoxes(GameLocation mine)
    {
        var characters = mine.characters;
        int count = characters.Count;
        if (count == 0)
            return [];

        List<Rectangle>? boxes = null;
        for (int i = 0; i < count; i++)
        {
            NPC npc = characters[i];
            if (!npc.IsInvisible)
                (boxes ??= new List<Rectangle>(count)).Add(npc.GetBoundingBox());
        }

        return boxes is not null ? boxes.ToArray() : [];
    }

    internal static List<Point> RankShotTargets(GameLocation mine, IReadOnlyList<Point> byYield)
    {
        int cap = 2 * MaxShotTargets;
        var result = new List<Point>(Math.Min(byYield.Count, cap));
        if (byYield.Count == 0)
            return result;

        var buildings = mine.Map.GetLayer("Buildings");
        var added = new HashSet<Point>();
        var surfaceRegions = new HashSet<Point>();
        int surfaceLimit = MaxShotTargets / 3;
        for (int i = 0; i < byYield.Count && result.Count < surfaceLimit; i++)
        {
            Point tile = byYield[i];
            bool isSurface = (buildings is not null && buildings.Tiles[tile.X, tile.Y] is not null)
                || (mine.terrainFeatures.TryGetValue(tile.ToVector2(), out var feature) && !feature.isPassable());
            if (!isSurface)
                continue;

            Point region = new(tile.X / ShotTargetRegionSize, tile.Y / ShotTargetRegionSize);
            if (surfaceRegions.Add(region) && added.Add(tile))
                result.Add(tile);
        }

        var allRegions = new HashSet<Point>();
        int regionLimit = MaxShotTargets / 2;
        for (int i = 0; i < byYield.Count && allRegions.Count < regionLimit; i++)
        {
            Point tile = byYield[i];
            Point region = new(tile.X / ShotTargetRegionSize, tile.Y / ShotTargetRegionSize);
            if (allRegions.Add(region) && added.Add(tile))
                result.Add(tile);
        }

        for (int i = 0; i < byYield.Count && result.Count < cap; i++)
        {
            Point tile = byYield[i];
            if (added.Add(tile))
                result.Add(tile);
        }

        return result;
    }

    internal static IEnumerable<ShotOption> FindShotOptions(GameLocation mine, Farmer farmer, Slingshot tool,
        RouteMap routes, IEnumerable<Point> targets, int rangeTiles, int maxWalk, Func<Point, bool>? isRejectedStand = null)
    {
        var standList = new List<(Point Tile, int Distance)>();
        foreach (Point tile in routes.Tiles)
        {
            if (routes.TryGetNode(tile, out int distance, out _) && distance <= maxWalk
                && isRejectedStand?.Invoke(tile) != true)
                standList.Add((tile, distance));
        }

        if (standList.Count == 0)
            yield break;

        standList.Sort(static (first, second) =>
        {
            int cmp = first.Distance.CompareTo(second.Distance);
            if (cmp != 0)
                return cmp;
            cmp = first.Tile.Y.CompareTo(second.Tile.Y);
            return cmp != 0 ? cmp : first.Tile.X.CompareTo(second.Tile.X);
        });

        int minBx = int.MaxValue;
        int minBy = int.MaxValue;
        int maxBx = int.MinValue;
        int maxBy = int.MinValue;
        for (int i = 0; i < standList.Count; i++)
        {
            Point tile = standList[i].Tile;
            int bx = tile.X >> BucketShift;
            int by = tile.Y >> BucketShift;
            if (bx < minBx) minBx = bx;
            if (bx > maxBx) maxBx = bx;
            if (by < minBy) minBy = by;
            if (by > maxBy) maxBy = by;
        }

        int bucketWidth = maxBx - minBx + 1;
        int bucketHeight = maxBy - minBy + 1;
        var buckets = new List<int>?[bucketWidth * bucketHeight];
        for (int i = 0; i < standList.Count; i++)
        {
            Point tile = standList[i].Tile;
            int idx = ((tile.Y >> BucketShift) - minBy) * bucketWidth + ((tile.X >> BucketShift) - minBx);
            (buckets[idx] ??= []).Add(i);
        }

        Point farmerTile = farmer.TilePoint;
        var originCache = new Vector2[standList.Count];
        var hasOrigin = new bool[standList.Count];

        Vector2 GetOrigin(int standIndex)
        {
            if (!hasOrigin[standIndex])
            {
                Point tile = standList[standIndex].Tile;
                originCache[standIndex] = tile == farmerTile
                    ? tool.GetShootOrigin(farmer)
                    : tool.AdjustForHeight(Navigation.TileCenter(tile).ToVector2(), for_cursor: false);
                hasOrigin[standIndex] = true;
            }

            return originCache[standIndex];
        }

        var options = new List<(Point Tile, ShotApproach[] Stands)>(MaxShotTargets);
        var hitBuffer = new List<int>(64);
        int inspectedTargets = 0;
        int targetLimit = 2 * MaxShotTargets;
        foreach (Point tile in targets)
        {
            if (inspectedTargets++ >= targetLimit)
                break;

            ShotApproach[] approaches = ShotApproaches(tile, standList, buckets, minBx, maxBx, minBy, maxBy,
                bucketWidth, rangeTiles, hitBuffer, GetOrigin);
            if (approaches.Length > 0)
            {
                options.Add((tile, approaches));
                if (options.Count >= MaxShotTargets)
                    break;
            }
        }

        if (options.Count == 0)
            yield break;

        Rectangle[] characterBoxes = CollectCharacterBoxes(mine);
        var traced = new HashSet<(Point Stand, int X, int Y)>();
        for (int approach = 0; approach < NearestShotApproaches + 8; approach++)
        for (int sample = 0; sample < ShotGeometry.AimSamples; sample++)
        {
            for (int i = 0; i < options.Count; i++)
            {
                var (tile, approaches) = options[i];
                if (approach >= approaches.Length)
                    continue;

                var (stand, origin, distance) = approaches[approach];
                Point target = ShotTargetPixel(origin, tile, sample);
                var (x, y) = ShotGeometry.Heading(target.X - (int)origin.X, target.Y - (int)origin.Y);
                if ((x == 0 && y == 0) || !traced.Add((stand, x, y)))
                    continue;

                if (FindImpact(mine, farmer, tool, origin, ShotAim(origin, target), rangeTiles, characterBoxes) is { } impact)
                    yield return new ShotOption(stand, target, impact, distance);
                if (traced.Count == MaxShotTraces)
                    yield break;
            }
        }
    }

    private static ShotApproach[] ShotApproaches(Point target, List<(Point Tile, int Distance)> stands,
        List<int>?[] buckets, int minBx, int maxBx, int minBy, int maxBy, int bucketWidth,
        int rangeTiles, List<int> hitBuffer, Func<int, Vector2> getOrigin)
    {
        int limit = rangeTiles + 1;
        int limitSq = limit * limit;
        int bx0 = Math.Max(minBx, (target.X - limit) >> BucketShift);
        int bx1 = Math.Min(maxBx, (target.X + limit) >> BucketShift);
        int by0 = Math.Max(minBy, (target.Y - limit) >> BucketShift);
        int by1 = Math.Min(maxBy, (target.Y + limit) >> BucketShift);
        if (bx0 > bx1 || by0 > by1)
            return [];

        hitBuffer.Clear();
        for (int by = by0; by <= by1; by++)
        {
            int bucketMinY = by << BucketShift;
            int bucketMaxY = bucketMinY + (BucketSize - 1);
            int dy = target.Y < bucketMinY ? bucketMinY - target.Y : target.Y > bucketMaxY ? target.Y - bucketMaxY : 0;
            int dySq = dy * dy;
            int rowOffset = (by - minBy) * bucketWidth;

            for (int bx = bx0; bx <= bx1; bx++)
            {
                List<int>? bucket = buckets[rowOffset + (bx - minBx)];
                if (bucket is null)
                    continue;

                int bucketMinX = bx << BucketShift;
                int bucketMaxX = bucketMinX + (BucketSize - 1);
                int dx = target.X < bucketMinX ? bucketMinX - target.X : target.X > bucketMaxX ? target.X - bucketMaxX : 0;
                if (dx * dx + dySq > limitSq)
                    continue;

                for (int i = 0; i < bucket.Count; i++)
                {
                    int standIndex = bucket[i];
                    Point stand = stands[standIndex].Tile;
                    if (ShotGeometry.CanReachTile(stand.X - target.X, stand.Y - target.Y, rangeTiles))
                        hitBuffer.Add(standIndex);
                }
            }
        }

        if (hitBuffer.Count == 0)
            return [];

        hitBuffer.Sort();

        Span<int> near = stackalloc int[NearestShotApproaches];
        int nearCount = 0;
        Span<int> sectors = stackalloc int[8];
        sectors.Fill(-1);
        int filledSectors = 0;

        for (int i = 0; i < hitBuffer.Count; i++)
        {
            int standIndex = hitBuffer[i];
            Point stand = stands[standIndex].Tile;
            if (nearCount < NearestShotApproaches)
            {
                bool overlaps = false;
                for (int n = 0; n < nearCount; n++)
                {
                    if (Mining.SameApproach(stands[near[n]].Tile, stand))
                    {
                        overlaps = true;
                        break;
                    }
                }
                if (!overlaps)
                    near[nearCount++] = standIndex;
            }

            int sector = ShotGeometry.ApproachSector(stand.X - target.X, stand.Y - target.Y);
            if (sectors[sector] < 0)
            {
                sectors[sector] = standIndex;
                filledSectors++;
            }

            if (nearCount == NearestShotApproaches && filledSectors == 8)
                break;
        }

        Span<int> orderedSectors = stackalloc int[8];
        int sectorCount = 0;
        for (int s = 0; s < 8; s++)
        {
            int idx = sectors[s];
            if (idx < 0)
                continue;

            int pos = sectorCount++;
            while (pos > 0 && orderedSectors[pos - 1] > idx)
            {
                orderedSectors[pos] = orderedSectors[pos - 1];
                pos--;
            }
            orderedSectors[pos] = idx;
        }

        Span<int> resultIndices = stackalloc int[NearestShotApproaches + 8];
        int resultCount = 0;
        if (nearCount > 0)
            resultIndices[resultCount++] = near[0];

        for (int i = 0; i < sectorCount; i++)
            TryAddDistinct(resultIndices, ref resultCount, orderedSectors[i]);

        for (int i = 1; i < nearCount; i++)
            TryAddDistinct(resultIndices, ref resultCount, near[i]);

        var result = new ShotApproach[resultCount];
        for (int i = 0; i < resultCount; i++)
        {
            int standIndex = resultIndices[i];
            var (tile, distance) = stands[standIndex];
            result[i] = new ShotApproach(tile, getOrigin(standIndex), distance);
        }

        return result;

        static void TryAddDistinct(Span<int> list, ref int count, int value)
        {
            for (int i = 0; i < count; i++)
            {
                if (list[i] == value)
                    return;
            }
            list[count++] = value;
        }
    }

    internal static ShotImpact? FindImpact(GameLocation mine, Farmer farmer, Slingshot tool, Vector2 origin, Point aim,
        int rangeTiles, Rectangle[]? characterBoxes = null)
    {
        Vector2 target = tool.AdjustForHeight(aim.ToVector2());
        bool reverse = Game1.options.useLegacySlingshotFiring;
        float multiplier = 1f + farmer.buffs.WeaponSpeedMultiplier;
        if (multiplier <= 0)
            return null;

        Rectangle[] boxes = characterBoxes ?? CollectCharacterBoxes(mine);
        bool hasTerrain = mine.terrainFeatures.Length > 0;
        if (Trace(19f * multiplier) is not { } slower || Trace(20f * multiplier) is not { } faster
            || slower.Center != faster.Center)
            return null;

        return slower with
        {
            FlightUpdates = Math.Max(slower.FlightUpdates, faster.FlightUpdates),
            EarliestFlightUpdates = Math.Min(slower.FlightUpdates, faster.FlightUpdates)
        };

        ShotImpact? Trace(float speed)
        {
            Vector2 velocity = Utility.getVelocityTowardPoint(origin, target, speed);
            if (velocity == Vector2.Zero)
                return null;
            if (reverse)
                velocity = -velocity;
            Vector2 position = origin - new Vector2(TileSize / 2);
            int updateLimit = ShotGeometry.FlightUpdateLimit(rangeTiles, speed);
            for (int tick = 1; tick <= updateLimit; tick++)
            {
                position += velocity;
                if (tick <= GraceUpdates)
                    continue;

                Point pixel = position.ToPoint() + new Point(TileSize / 2);
                Rectangle area = new(pixel.X - ProjectileBoxWidth / 2, pixel.Y - ProjectileBoxWidth / 2,
                    ProjectileBoxWidth, ProjectileBoxWidth);

                bool blocked = false;
                for (int i = 0; i < boxes.Length; i++)
                {
                    if (boxes[i].Intersects(area))
                    {
                        blocked = true;
                        break;
                    }
                }

                if (!blocked)
                {
                    blocked = (hasTerrain && Navigation.HasImpassableBorderTerrain(mine, area))
                        || !mine.isTileOnMap(position / TileSize)
                        || mine.isCollidingPosition(area, Game1.viewport, isFarmer: false, 0, glider: true,
                            farmer, pathfinding: false, projectile: true, skipCollisionEffects: true);
                }

                if (blocked)
                    return new ShotImpact(BlastGeometry.TileAtPixel(pixel), tick);
            }

            return null;
        }
    }
}
