using System;
using System.Collections.Generic;
using Microsoft.Xna.Framework;
using StardewValley;
using StardewValley.Tools;
using xTile;

namespace AutoStaircase;

internal static class ExplosiveShotPlanner
{
    internal const double FixedFrameSeconds = 1d / 60;
    internal const double FixedFrameMilliseconds = 1000d / 60;
    private const int TileSize = BlastGeometry.TileSize;
    private const int ProjectileBoxWidth = 29;
    private const int MaxShotTargets = 40;
    private const int MaxShotTraces = 160;
    private const int NearestShotApproaches = 3;
    private const int ShotTargetRegionSize = 6;
    private const int GraceUpdates = 6;
    private const int BucketShift = 2;
    private const int BucketSize = 1 << BucketShift;
    private const byte TileUnknown = 0;
    private const byte TileClear = 1;
    private const byte TileBlocked = 2;
    private const int MaxStaticRayCacheEntries = 2048;

    // Reusable single-thread scratch buffers to avoid per-replan heap allocations.
    private static bool[] centerMarkBuf = Array.Empty<bool>();
    private static bool[] usefulCenterBuf = Array.Empty<bool>();
    private static readonly List<Point> candidateCentersBuf = new(256);
    private static readonly List<(Point Center, double Value, int StoneCount, int DistSq)> scoredCentersBuf = new(256);
    private static readonly List<(Point Tile, int Distance)> standListBuf = new(256);
    private static List<int>?[] bucketArrayBuf = Array.Empty<List<int>?>();
    private static Vector2[] originCacheBuf = Array.Empty<Vector2>();
    private static bool[] hasOriginBuf = Array.Empty<bool>();
    private static readonly List<int> hitBufferBuf = new(64);
    private static readonly HashSet<(Point Stand, int X, int Y)> tracedBuf = new(MaxShotTraces);
    private static readonly List<Point> stoneBufferBuf = new(64);
    private static readonly List<ShotCandidate> orderedApproachesBuf = new(8);

    // GridVersion-keyed static projectile tile passability bitmap & cross-replan static ray cache.
    private static GameLocation? cachedLocation;
    private static Map? cachedMap;
    private static int cachedGridVersion;
    private static int cachedGridWidth;
    private static int cachedGridHeight;
    private static int cachedObjectsLength;
    private static int cachedClumpsCount;
    private static int cachedTerrainLength;
    private static bool cachedRayReverse;
    private static float cachedRayMultiplier;
    private static byte[] projectileTileState = Array.Empty<byte>();
    private static readonly Dictionary<StaticRayKey, CachedStaticRay> staticRayCache = new(256);

    private readonly record struct StaticRayKey(Vector2 Origin, Point Aim, int RangeTiles);
    private readonly record struct CachedStaticRay(
        ShotImpact? Impact,
        Point? SlowerOnlyCenter,
        ShotGeometry.PixelBounds RayBounds,
        bool HasBounds);

    internal readonly record struct ShotImpact(
        Point Center,
        int FlightUpdates,
        int EarliestFlightUpdates = 0,
        Point? SecondaryCenter = null);
    internal readonly record struct ShotOption(Point Stand, Point Aim, ShotImpact Impact, int Distance);
    internal readonly record struct ShotCandidate(
        Point Stand,
        Point Center,
        Point? SecondaryCenter,
        Point Aim,
        int FlightUpdates,
        int EarliestFlightUpdates,
        Point[] Stones,
        double ConservativeValue,
        int ExitStoneCount,
        int Distance = 0)
    {
        internal ShotImpact Impact => new(Center, FlightUpdates, EarliestFlightUpdates, SecondaryCenter);
    }
    private readonly record struct ShotApproach(Point Stand, Vector2 Origin, int Distance);

    internal static double DrawSeconds(Slingshot tool) =>
        VanillaActionTiming.DrawSeconds(Game1.options.useLegacySlingshotFiring, tool.GetRequiredChargeTime());

    internal static Point? VisibleAim(Vector2 origin, Point target)
    {
        var view = Game1.viewport;
        var cursor = ShotGeometry.VisibleCursor(origin.X, origin.Y, target.X, target.Y,
            Game1.options.useLegacySlingshotFiring, view.X, view.Y, view.Width, view.Height);
        return cursor is { } p ? new Point(p.X, p.Y) : null;
    }

    private static Point ShotAim(Vector2 origin, Point target)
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

    internal static List<Point> RankShotTargets(GameLocation mine, IReadOnlyList<Point> byYield, int maxTargets = MaxShotTargets)
    {
        int cap = Math.Max(1, maxTargets);
        var result = new List<Point>(Math.Min(byYield.Count, cap));
        if (byYield.Count == 0)
            return result;

        var buildings = mine.Map.GetLayer("Buildings");
        var added = new HashSet<Point>();
        var surfaceRegions = new HashSet<Point>();
        int surfaceLimit = Math.Max(1, cap / 3);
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
        int regionLimit = Math.Max(1, cap / 2);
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
        RouteMap routes, IEnumerable<Point> targets, int rangeTiles, int maxWalk, Func<Point, bool>? isRejectedStand = null,
        int maxTargets = MaxShotTargets, int maxTraces = MaxShotTraces, Func<Point, bool>? worthSecondTrace = null)
    {
        List<(Point Tile, int Distance)> standList = standListBuf;
        standList.Clear();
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
        int bucketCount = bucketWidth * bucketHeight;
        if (bucketArrayBuf.Length < bucketCount)
            Array.Resize(ref bucketArrayBuf, bucketCount);
        List<int>?[] buckets = bucketArrayBuf;
        for (int i = 0; i < bucketCount; i++)
            buckets[i]?.Clear();

        for (int i = 0; i < standList.Count; i++)
        {
            Point tile = standList[i].Tile;
            int idx = ((tile.Y >> BucketShift) - minBy) * bucketWidth + ((tile.X >> BucketShift) - minBx);
            (buckets[idx] ??= new List<int>(8)).Add(i);
        }

        Point farmerTile = farmer.TilePoint;
        if (originCacheBuf.Length < standList.Count)
        {
            originCacheBuf = new Vector2[standList.Count];
            hasOriginBuf = new bool[standList.Count];
        }
        else
        {
            Array.Clear(hasOriginBuf, 0, standList.Count);
        }
        Vector2[] originCache = originCacheBuf;
        bool[] hasOrigin = hasOriginBuf;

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

        int targetCap = Math.Max(1, maxTargets);
        int traceCap = Math.Max(1, maxTraces);
        var options = new List<(Point Tile, ShotApproach[] Stands)>(targetCap);
        List<int> hitBuffer = hitBufferBuf;
        int inspectedTargets = 0;
        int targetLimit = 2 * targetCap;
        foreach (Point tile in targets)
        {
            if (inspectedTargets++ >= targetLimit)
                break;

            ShotApproach[] approaches = ShotApproaches(tile, standList, buckets, minBx, maxBx, minBy, maxBy,
                bucketWidth, rangeTiles, hitBuffer, GetOrigin);
            if (approaches.Length > 0)
            {
                options.Add((tile, approaches));
                if (options.Count >= targetCap)
                    break;
            }
        }

        if (options.Count == 0)
            yield break;

        bool reverse = Game1.options.useLegacySlingshotFiring;
        float multiplier = 1f + farmer.buffs.WeaponSpeedMultiplier;
        if (multiplier <= 0)
            yield break;

        bool hasTerrain = mine.terrainFeatures.Length > 0;
        bool useStaticCache = EnsureStaticCache(mine, reverse, multiplier);
        Rectangle[] characterBoxes = CollectCharacterBoxes(mine);
        HashSet<(Point Stand, int X, int Y)> traced = tracedBuf;
        traced.Clear();

        foreach (var (approach, sample) in AimOrder)
        {
            foreach (var (tile, approaches) in options)
            {
                if (approach >= approaches.Length)
                    continue;
                var (stand, origin, distance) = approaches[approach];
                Point target = ShotTargetPixel(origin, tile, sample);
                var (x, y) = ShotGeometry.Heading(target.X - (int)origin.X, target.Y - (int)origin.Y);
                if ((x == 0 && y == 0) || !traced.Add((stand, x, y)))
                    continue;

                // The camera can move on the way to a different stand. Its actual
                // viewport is checked again at draw start and at release.
                Point? cursor = stand == farmerTile ? VisibleAim(origin, target) : ShotAim(origin, target);
                if (cursor is Point aim && FindImpactCached(mine, farmer, tool, origin, aim, rangeTiles,
                    characterBoxes, reverse, multiplier, hasTerrain, useStaticCache, worthSecondTrace) is { } impact)
                    yield return new ShotOption(stand, target, impact, distance);
                if (traced.Count >= traceCap)
                    yield break;
            }
        }
    }

    private static readonly (int Approach, int Sample)[] AimOrder = BuildAimOrder().ToArray();

    private static IEnumerable<(int Approach, int Sample)> BuildAimOrder()
    {
        // Give every target two center traces before spending the remaining
        // budget on corner offsets, then try the more distant approaches.
        yield return (0, 0);
        yield return (1, 0);
        for (int approach = 0; approach < NearestShotApproaches + 8; approach++)
        for (int sample = approach < 2 ? 1 : 0; sample < ShotGeometry.AimSamples; sample++)
            yield return (approach, sample);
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
                if (bucket is null || bucket.Count == 0)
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

    private static bool EnsureStaticCache(GameLocation mine, bool reverse, float multiplier)
    {
        var back = mine.Map?.GetLayer("Back");
        if (back is null || back.LayerWidth <= 0 || back.LayerHeight <= 0)
            return false;

        int w = back.LayerWidth;
        int h = back.LayerHeight;
        WalkabilityGrid grid = WalkabilityGrid.Shared;
        if (!grid.HasGrid || grid.Width != w || grid.Height != h)
            return false;

        int gridVersion = grid.GridVersion;
        int objectsLength = mine.Objects.Length;
        int clumpsCount = mine.resourceClumps.Count;
        int terrainLength = mine.terrainFeatures.Length;

        bool topologyMatches = ReferenceEquals(mine, cachedLocation)
            && ReferenceEquals(mine.Map, cachedMap)
            && cachedGridVersion == gridVersion
            && cachedGridWidth == w
            && cachedGridHeight == h
            && cachedObjectsLength == objectsLength
            && cachedClumpsCount == clumpsCount
            && cachedTerrainLength == terrainLength;

        if (!topologyMatches)
        {
            int size = w * h;
            if (projectileTileState.Length < size)
                projectileTileState = new byte[size];
            else
                Array.Clear(projectileTileState, 0, size);

            staticRayCache.Clear();
            cachedLocation = mine;
            cachedMap = mine.Map;
            cachedGridVersion = gridVersion;
            cachedGridWidth = w;
            cachedGridHeight = h;
            cachedObjectsLength = objectsLength;
            cachedClumpsCount = clumpsCount;
            cachedTerrainLength = terrainLength;
            cachedRayReverse = reverse;
            cachedRayMultiplier = multiplier;
        }
        else if (cachedRayReverse != reverse || cachedRayMultiplier != multiplier)
        {
            staticRayCache.Clear();
            cachedRayReverse = reverse;
            cachedRayMultiplier = multiplier;
        }

        return true;
    }

    private static bool AnyBoxIntersects(Rectangle[] boxes, in ShotGeometry.PixelBounds bounds)
    {
        for (int i = 0; i < boxes.Length; i++)
        {
            Rectangle b = boxes[i];
            if (ShotGeometry.Intersects(bounds, b.Left, b.Top, b.Right, b.Bottom))
                return true;
        }
        return false;
    }

    private static ShotImpact? FindImpactCached(
        GameLocation mine,
        Farmer farmer,
        Slingshot tool,
        Vector2 origin,
        Point aim,
        int rangeTiles,
        Rectangle[] characterBoxes,
        bool reverse,
        float multiplier,
        bool hasTerrain,
        bool useStaticCache,
        Func<Point, bool>? worthSecondTrace)
    {
        Vector2 target = tool.AdjustForHeight(aim.ToVector2());
        if (!useStaticCache)
            return TracePair(mine, farmer, origin, target, rangeTiles, reverse, multiplier,
                characterBoxes, hasTerrain, useTileCache: false, worthSecondTrace, out _, out _, out _);

        StaticRayKey key = new(origin, aim, rangeTiles);
        if (staticRayCache.TryGetValue(key, out CachedStaticRay cached))
        {
            bool monsterNear = cached.HasBounds && AnyBoxIntersects(characterBoxes, cached.RayBounds);
            if (!monsterNear)
            {
                if (cached.SlowerOnlyCenter is Point sc)
                {
                    if (worthSecondTrace is not null && !worthSecondTrace(sc))
                        return null;

                    ShotImpact? fullImpact = TracePair(mine, farmer, origin, target, rangeTiles, reverse, multiplier,
                        Array.Empty<Rectangle>(), hasTerrain, useTileCache: true, worthSecondTrace: null,
                        out ShotGeometry.PixelBounds fullBounds, out bool hasFullBounds, out _);
                    staticRayCache[key] = new CachedStaticRay(fullImpact, null, fullBounds, hasFullBounds);
                    if (hasFullBounds && AnyBoxIntersects(characterBoxes, fullBounds))
                        return TracePair(mine, farmer, origin, target, rangeTiles, reverse, multiplier,
                            characterBoxes, hasTerrain, useTileCache: true, worthSecondTrace, out _, out _, out _);
                    return fullImpact;
                }

                return cached.Impact;
            }

            return TracePair(mine, farmer, origin, target, rangeTiles, reverse, multiplier,
                characterBoxes, hasTerrain, useTileCache: true, worthSecondTrace, out _, out _, out _);
        }

        ShotImpact? staticImpact = TracePair(mine, farmer, origin, target, rangeTiles, reverse, multiplier,
            Array.Empty<Rectangle>(), hasTerrain, useTileCache: true, worthSecondTrace,
            out ShotGeometry.PixelBounds staticBounds, out bool hasStaticBounds, out Point? slowerRejected);

        if (staticRayCache.Count < MaxStaticRayCacheEntries)
            staticRayCache[key] = new CachedStaticRay(staticImpact, slowerRejected, staticBounds, hasStaticBounds);

        if (hasStaticBounds && AnyBoxIntersects(characterBoxes, staticBounds))
            return TracePair(mine, farmer, origin, target, rangeTiles, reverse, multiplier,
                characterBoxes, hasTerrain, useTileCache: true, worthSecondTrace, out _, out _, out _);

        return staticImpact;
    }

    private static ShotImpact? TracePair(
        GameLocation mine,
        Farmer farmer,
        Vector2 origin,
        Vector2 target,
        int rangeTiles,
        bool reverse,
        float multiplier,
        Rectangle[] boxes,
        bool hasTerrain,
        bool useTileCache,
        Func<Point, bool>? worthSecondTrace,
        out ShotGeometry.PixelBounds bounds,
        out bool hasBounds,
        out Point? slowerRejectedCenter)
    {
        slowerRejectedCenter = null;
        ShotImpact? slowerOpt = TraceCore(mine, farmer, origin, target, rangeTiles, reverse, 19f * multiplier,
            boxes, hasTerrain, useTileCache, out bounds, out hasBounds);
        if (slowerOpt is not { } slower)
            return null;

        if (worthSecondTrace is not null && !worthSecondTrace(slower.Center))
        {
            slowerRejectedCenter = slower.Center;
            return null;
        }

        ShotImpact? fasterOpt = TraceCore(mine, farmer, origin, target, rangeTiles, reverse, 20f * multiplier,
            boxes, hasTerrain, useTileCache, out ShotGeometry.PixelBounds fasterBounds, out bool hasFasterBounds);
        if (hasFasterBounds)
            ShotGeometry.ExpandBounds(ref bounds, ref hasBounds,
                fasterBounds.Left, fasterBounds.Top,
                fasterBounds.Right - fasterBounds.Left, fasterBounds.Bottom - fasterBounds.Top);

        if (fasterOpt is not { } faster)
            return null;

        Point? secondary = null;
        if (slower.Center != faster.Center)
        {
            int chebyshev = Math.Max(Math.Abs(slower.Center.X - faster.Center.X), Math.Abs(slower.Center.Y - faster.Center.Y));
            if (chebyshev != 1)
                return null;
            secondary = faster.Center;
        }

        return new ShotImpact(
            slower.Center,
            FlightUpdates: Math.Max(slower.FlightUpdates, faster.FlightUpdates),
            EarliestFlightUpdates: Math.Min(slower.FlightUpdates, faster.FlightUpdates),
            SecondaryCenter: secondary);
    }

    private static ShotImpact? TraceCore(
        GameLocation mine,
        Farmer farmer,
        Vector2 origin,
        Vector2 target,
        int rangeTiles,
        bool reverse,
        float speed,
        Rectangle[] boxes,
        bool hasTerrain,
        bool useTileCache,
        out ShotGeometry.PixelBounds rayBounds,
        out bool hasBounds)
    {
        rayBounds = default;
        hasBounds = false;

        Vector2 velocity = Utility.getVelocityTowardPoint(origin, target, speed);
        if (velocity == Vector2.Zero)
            return null;
        if (reverse)
            velocity = -velocity;

        Vector2 position = origin - new Vector2(TileSize / 2);
        int updateLimit = ShotGeometry.FlightUpdateLimit(rangeTiles, speed);
        int gridW = cachedGridWidth;
        int mapPixelW = gridW * TileSize;
        int mapPixelH = cachedGridHeight * TileSize;

        for (int tick = 1; tick <= updateLimit; tick++)
        {
            position += velocity;
            if (tick <= GraceUpdates)
                continue;

            Point pixel = position.ToPoint() + new Point(TileSize / 2);
            Rectangle area = new(pixel.X - ProjectileBoxWidth / 2, pixel.Y - ProjectileBoxWidth / 2,
                ProjectileBoxWidth, ProjectileBoxWidth);
            ShotGeometry.ExpandBounds(ref rayBounds, ref hasBounds, area.Left, area.Top, area.Width, area.Height);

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
                bool needsExactCheck = true;
                if (useTileCache
                    && position.X >= 0f && position.Y >= 0f && position.X < mapPixelW && position.Y < mapPixelH
                    && area.Left >= 0 && area.Top >= 0 && area.Right < mapPixelW && area.Bottom < mapPixelH)
                {
                    int leftTile = area.Left >> 6;
                    int rightTile = area.Right >> 6;
                    int topTile = area.Top >> 6;
                    int bottomTile = area.Bottom >> 6;
                    needsExactCheck = false;

                    for (int ty = topTile; ty <= bottomTile && !needsExactCheck; ty++)
                    {
                        int rowOffset = ty * gridW;
                        for (int tx = leftTile; tx <= rightTile; tx++)
                        {
                            int idx = rowOffset + tx;
                            byte state = projectileTileState[idx];
                            if (state == TileUnknown)
                            {
                                Rectangle tileBox = new(tx * TileSize, ty * TileSize, TileSize - 1, TileSize - 1);
                                bool tileBlocked = (hasTerrain && Navigation.HasImpassableBorderTerrain(mine, tileBox))
                                    || !mine.isTileOnMap(new Vector2(tx, ty))
                                    || mine.isCollidingPosition(tileBox, Game1.viewport, isFarmer: false, 0, glider: true,
                                        farmer, pathfinding: false, projectile: true, skipCollisionEffects: true);
                                state = tileBlocked ? TileBlocked : TileClear;
                                projectileTileState[idx] = state;
                            }

                            if (state == TileBlocked)
                            {
                                needsExactCheck = true;
                                break;
                            }
                        }
                    }
                }

                if (needsExactCheck)
                {
                    blocked = (hasTerrain && Navigation.HasImpassableBorderTerrain(mine, area))
                        || !mine.isTileOnMap(position / TileSize)
                        || mine.isCollidingPosition(area, Game1.viewport, isFarmer: false, 0, glider: true,
                            farmer, pathfinding: false, projectile: true, skipCollisionEffects: true);
                }
            }

            if (blocked)
                return new ShotImpact(BlastGeometry.TileAtPixel(pixel), tick);
        }

        return null;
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
        return TracePair(mine, farmer, origin, target, rangeTiles, reverse, multiplier,
            boxes, hasTerrain, useTileCache: false, worthSecondTrace: null, out _, out _, out _);
    }

    internal static int ConservativeDamage(Rectangle box, ShotImpact impact, int radius, int blastDamage)
    {
        if (blastDamage <= 0)
            return 0;

        int damageA = BlastGeometry.BlastDamageArea(impact.Center, radius).Intersects(box) ? blastDamage : 0;
        int damageB = impact.SecondaryCenter is Point alt
            && BlastGeometry.BlastDamageArea(alt, radius).Intersects(box)
            ? blastDamage : 0;
        return Math.Max(damageA, damageB);
    }

    internal static int ConservativeDamageAtTile(Rectangle retreatBaseBox, Point tile, ShotImpact impact, int radius, int blastDamage)
    {
        if (blastDamage <= 0)
            return 0;

        int damageA = BlastGeometry.IsOutsideBlastDamage(retreatBaseBox, tile, BlastGeometry.BlastDamageArea(impact.Center, radius))
            ? 0 : blastDamage;
        int damageB = impact.SecondaryCenter is Point alt
            && !BlastGeometry.IsOutsideBlastDamage(retreatBaseBox, tile, BlastGeometry.BlastDamageArea(alt, radius))
            ? blastDamage : 0;
        return Math.Max(damageA, damageB);
    }

    internal static Point[] ConservativeCoveredStones(
        ShotImpact impact,
        int radius,
        Point[] offsets,
        int mapHeight,
        IReadOnlyDictionary<Point, double> values,
        out double conservativeValue,
        IReadOnlySet<Point>? reservedStones = null)
    {
        List<Point> buffer = stoneBufferBuf;
        CollectConservativeCovered(null, null, impact, radius, offsets, mapHeight, values, buffer,
            out conservativeValue, out _, reservedStones);
        return buffer.Count > 0 ? buffer.ToArray() : [];
    }

    internal static List<ShotCandidate> FindShotCandidates(
        GameLocation mine,
        Farmer farmer,
        Slingshot tool,
        RouteMap routes,
        IReadOnlyDictionary<Point, double> allBreakableStones,
        BlastGeometry.StoneGrid stoneGrid,
        int radius,
        int rangeTiles,
        int maxWalk = int.MaxValue,
        Func<Point, bool>? isRejectedStand = null,
        IReadOnlySet<Point>? reservedStones = null,
        bool includeExitOnlyShots = false,
        int maxApproachesPerImpact = 3,
        int maxShotTargets = MaxShotTargets,
        int maxShotTraces = MaxShotTraces,
        double minUsefulValue = 0.0)
    {
        var results = new List<ShotCandidate>();
        if (maxApproachesPerImpact <= 0 || allBreakableStones.Count == 0)
            return results;

        var back = mine.Map.GetLayer("Back");
        if (back is null)
            return results;

        int mapWidth = back.LayerWidth;
        int mapHeight = back.LayerHeight;
        Point[] offsets = BlastGeometry.BlastOffsets(radius);

        int gridSize = mapWidth * mapHeight;
        if (centerMarkBuf.Length < gridSize)
            centerMarkBuf = new bool[gridSize];
        List<Point> candidateCenters = candidateCentersBuf;
        BlastGeometry.CollectCentersCoveringAnyStone(allBreakableStones, radius, offsets, mapWidth, mapHeight, centerMarkBuf, candidateCenters);
        if (candidateCenters.Count == 0)
            return results;

        int maxY = mapHeight - 1;
        Point origin = routes.Origin;
        List<(Point Center, double Value, int StoneCount, int DistSq)> scoredCenters = scoredCentersBuf;
        scoredCenters.Clear();
        for (int i = 0; i < candidateCenters.Count; i++)
        {
            Point center = candidateCenters[i];
            int startX = Math.Max(0, center.X - radius);
            int startY = Math.Max(0, center.Y - radius);
            double totalValue = 0;
            int stoneCount = 0;
            int lastX = -1;
            int lastY = -1;
            for (int j = 0; j < offsets.Length; j++)
            {
                Point offset = offsets[j];
                int tx = startX + offset.X;
                int ty = startY + offset.Y;
                if (ty > maxY)
                    ty = maxY;
                if (tx == lastX && ty == lastY)
                    continue;
                lastX = tx;
                lastY = ty;

                int sIdx = stoneGrid.GetStoneIndex(tx, ty);
                if (sIdx < 0)
                    continue;

                double value = stoneGrid.GetStoneValue(sIdx);
                if (value > 0.0)
                    totalValue += value;
                stoneCount++;
            }

            if (stoneCount == 0 || (!includeExitOnlyShots && totalValue < minUsefulValue))
                continue;

            int dx = center.X - origin.X;
            int dy = center.Y - origin.Y;
            scoredCenters.Add((center, totalValue, stoneCount, dx * dx + dy * dy));
        }

        if (scoredCenters.Count == 0)
            return results;

        scoredCenters.Sort(static (first, second) =>
        {
            int cmp = second.Value.CompareTo(first.Value);
            if (cmp != 0)
                return cmp;
            cmp = second.StoneCount.CompareTo(first.StoneCount);
            return cmp != 0 ? cmp : first.DistSq.CompareTo(second.DistSq);
        });

        int targetCap = Math.Max(1, maxShotTargets);
        int traceCap = Math.Max(1, maxShotTraces);
        int poolCount = Math.Min(scoredCenters.Count, targetCap * 2);
        var orderedCenters = new Point[poolCount];
        for (int i = 0; i < poolCount; i++)
            orderedCenters[i] = scoredCenters[i].Center;

        List<Point> targetOrder = RankShotTargets(mine, orderedCenters, targetCap);
        int effectiveTraceCap = ShotGeometry.DynamicTraceBudget(targetOrder.Count, traceCap);
        if (effectiveTraceCap <= 0)
            return results;

        if (usefulCenterBuf.Length < gridSize)
            usefulCenterBuf = new bool[gridSize];
        for (int i = 0; i < scoredCenters.Count; i++)
        {
            Point c = scoredCenters[i].Center;
            usefulCenterBuf[c.Y * mapWidth + c.X] = true;
        }

        bool WorthSecondTrace(Point center) =>
            (uint)center.X < (uint)mapWidth
            && (uint)center.Y < (uint)mapHeight
            && usefulCenterBuf[center.Y * mapWidth + center.X];

        var byCenter = new Dictionary<Point, Dictionary<Point, ShotCandidate>>();
        List<Point> stoneBuffer = stoneBufferBuf;

        try
        {
            foreach (var (stand, aim, impact, distance) in FindShotOptions(mine, farmer, tool, routes,
                targetOrder, rangeTiles, maxWalk, isRejectedStand, maxTargets: targetCap, maxTraces: effectiveTraceCap,
                worthSecondTrace: WorthSecondTrace))
            {
                if (!mine.isTileOnMap(impact.Center.ToVector2())
                    || (impact.SecondaryCenter is Point secondaryCenter && !mine.isTileOnMap(secondaryCenter.ToVector2())))
                    continue;

                CollectConservativeCovered(mine, stoneGrid, impact, radius, offsets, mapHeight, allBreakableStones, stoneBuffer,
                    out double conservativeValue, out int exitStoneCount, reservedStones, includeExitOnlyStones: includeExitOnlyShots);
                if (stoneBuffer.Count == 0 && (!includeExitOnlyShots || exitStoneCount == 0))
                    continue;

                if (!byCenter.TryGetValue(impact.Center, out var byStand))
                    byCenter.Add(impact.Center, byStand = []);

                if (byStand.TryGetValue(stand, out ShotCandidate existing)
                    && !IsBetterShotFromSameStand(conservativeValue, exitStoneCount, impact.SecondaryCenter is null, existing))
                    continue;

                byStand[stand] = new ShotCandidate(
                    stand,
                    impact.Center,
                    impact.SecondaryCenter,
                    aim,
                    impact.FlightUpdates,
                    impact.EarliestFlightUpdates,
                    stoneBuffer.Count > 0 ? stoneBuffer.ToArray() : [],
                    conservativeValue,
                    exitStoneCount,
                    distance);
            }
        }
        finally
        {
            for (int i = 0; i < scoredCenters.Count; i++)
            {
                Point c = scoredCenters[i].Center;
                usefulCenterBuf[c.Y * mapWidth + c.X] = false;
            }
        }

        List<ShotCandidate> orderedApproaches = orderedApproachesBuf;
        Span<Point> selectedStands = maxApproachesPerImpact <= 8
            ? stackalloc Point[maxApproachesPerImpact]
            : new Point[maxApproachesPerImpact];

        foreach (var byStand in byCenter.Values)
        {
            orderedApproaches.Clear();
            foreach (ShotCandidate candidate in byStand.Values)
                orderedApproaches.Add(candidate);

            orderedApproaches.Sort(static (first, second) =>
            {
                int cmp = first.Distance.CompareTo(second.Distance);
                if (cmp != 0)
                    return cmp;
                cmp = second.ConservativeValue.CompareTo(first.ConservativeValue);
                if (cmp != 0)
                    return cmp;
                return second.ExitStoneCount.CompareTo(first.ExitStoneCount);
            });

            int count = 0;
            for (int i = 0; i < orderedApproaches.Count; i++)
            {
                ShotCandidate candidate = orderedApproaches[i];
                bool overlaps = false;
                for (int j = 0; j < count; j++)
                {
                    if (Mining.SameApproach(selectedStands[j], candidate.Stand))
                    {
                        overlaps = true;
                        break;
                    }
                }
                if (overlaps)
                    continue;

                results.Add(candidate);
                selectedStands[count++] = candidate.Stand;
                if (count >= maxApproachesPerImpact)
                    break;
            }
        }

        return results;
    }

    private static bool IsBetterShotFromSameStand(double value, int exitStoneCount, bool exactImpact, ShotCandidate existing)
    {
        if (value != existing.ConservativeValue)
            return value > existing.ConservativeValue;
        if (exitStoneCount != existing.ExitStoneCount)
            return exitStoneCount > existing.ExitStoneCount;
        return exactImpact && existing.SecondaryCenter.HasValue;
    }

    private static void CollectConservativeCovered(
        GameLocation? mine,
        BlastGeometry.StoneGrid? stoneGrid,
        ShotImpact impact,
        int radius,
        Point[] offsets,
        int mapHeight,
        IReadOnlyDictionary<Point, double> values,
        List<Point> buffer,
        out double conservativeValue,
        out int exitStoneCount,
        IReadOnlySet<Point>? reservedStones,
        bool includeExitOnlyStones = false)
    {
        buffer.Clear();
        conservativeValue = 0;
        exitStoneCount = 0;

        int maxY = mapHeight - 1;
        bool hasSecondary = impact.SecondaryCenter.HasValue;
        int startBX = 0;
        int startBY = 0;
        int span = 2 * radius + 1;
        ulong maskB = 0;
        HashSet<Point>? setB = null;

        if (hasSecondary)
        {
            Point alt = impact.SecondaryCenter.GetValueOrDefault();
            startBX = Math.Max(0, alt.X - radius);
            startBY = Math.Max(0, alt.Y - radius);
            if (radius <= 3)
            {
                int lastBX = -1;
                int lastBY = -1;
                for (int i = 0; i < offsets.Length; i++)
                {
                    Point offset = offsets[i];
                    int bx = startBX + offset.X;
                    int by = startBY + offset.Y;
                    if (by > maxY)
                        by = maxY;
                    if (bx == lastBX && by == lastBY)
                        continue;
                    lastBX = bx;
                    lastBY = by;

                    int rx = bx - startBX;
                    int ry = by - startBY;
                    if ((uint)rx < (uint)span && (uint)ry < (uint)span)
                        maskB |= 1UL << (ry * span + rx);
                }
            }
            else
            {
                setB = new HashSet<Point>(offsets.Length);
                int lastBX = -1;
                int lastBY = -1;
                for (int i = 0; i < offsets.Length; i++)
                {
                    Point offset = offsets[i];
                    int bx = startBX + offset.X;
                    int by = startBY + offset.Y;
                    if (by > maxY)
                        by = maxY;
                    if (bx == lastBX && by == lastBY)
                        continue;
                    lastBX = bx;
                    lastBY = by;
                    setB.Add(new Point(bx, by));
                }
            }
        }

        int startAX = Math.Max(0, impact.Center.X - radius);
        int startAY = Math.Max(0, impact.Center.Y - radius);
        int lastAX = -1;
        int lastAY = -1;
        for (int i = 0; i < offsets.Length; i++)
        {
            Point offset = offsets[i];
            int tx = startAX + offset.X;
            int ty = startAY + offset.Y;
            if (ty > maxY)
                ty = maxY;
            if (tx == lastAX && ty == lastAY)
                continue;
            lastAX = tx;
            lastAY = ty;

            if (hasSecondary)
            {
                if (setB is null)
                {
                    int rx = tx - startBX;
                    int ry = ty - startBY;
                    if ((uint)rx >= (uint)span || (uint)ry >= (uint)span || (maskB & (1UL << (ry * span + rx))) == 0)
                        continue;
                }
                else if (!setB.Contains(new Point(tx, ty)))
                {
                    continue;
                }
            }

            Point tile = new(tx, ty);
            if (stoneGrid is not null)
            {
                int sIdx = stoneGrid.GetStoneIndex(tx, ty);
                if (sIdx >= 0)
                {
                    double value = stoneGrid.GetStoneValue(sIdx);
                    if (value > 0.0 || includeExitOnlyStones)
                        buffer.Add(tile);
                    if (value > 0.0)
                        conservativeValue += value;
                    exitStoneCount++;
                }
                else if (mine is not null && reservedStones?.Contains(tile) != true
                    && mine.Objects.TryGetValue(tile.ToVector2(), out var obj) && obj.IsBreakableStone())
                {
                    if (includeExitOnlyStones)
                        buffer.Add(tile);
                    exitStoneCount++;
                }
                continue;
            }

            if (reservedStones?.Contains(tile) == true)
                continue;

            if (values.TryGetValue(tile, out double val))
            {
                buffer.Add(tile);
                conservativeValue += val;
                exitStoneCount++;
            }
            else if (mine is not null && mine.Objects.TryGetValue(tile.ToVector2(), out var obj) && obj.IsBreakableStone())
            {
                if (includeExitOnlyStones)
                    buffer.Add(tile);
                exitStoneCount++;
            }
        }
    }
}
