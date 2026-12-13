using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using Microsoft.Xna.Framework;
using StardewValley;
using StardewValley.Locations;
using xTile;
using xTile.Layers;
using xTile.Tiles;

namespace AutoStaircase;

/// <summary>
/// Single authoritative cached static walkability grid shared by <see cref="LazyThetaStar"/>,
/// <see cref="Navigation"/>/<see cref="RouteMap"/>, and downstream <see cref="LocalDwa"/>.
/// Owns unified topology signature validation, 12-tick cheap-summary throttling, local 3x3 dirty
/// patching for small object changes (e.g. broken rocks), connected-component labeling, and the
/// unified Volcano Dungeon contract (live monsters are never baked into static collision).
/// </summary>
internal sealed class WalkabilityGrid
{
    internal const int TileSize = 64;

    // Direction bitmasks matching Navigation.Directions order: 0=N, 1=E, 2=S, 3=W.
    internal const byte NorthMask = 1 << 0;
    internal const byte EastMask = 1 << 1;
    internal const byte SouthMask = 1 << 2;
    internal const byte WestMask = 1 << 3;

    internal static readonly int[] OrthoDx = [0, 1, 0, -1];
    internal static readonly int[] OrthoDy = [-1, 0, 1, 0];
    internal static readonly byte[] OrthoMask = [NorthMask, EastMask, SouthMask, WestMask];

    internal static readonly int[] DiagDx = [1, 1, -1, -1];
    internal static readonly int[] DiagDy = [-1, 1, 1, -1];

    private const int FullValidationIntervalTicks = 12;
    private const int MaxLocalDirtyTiles = 16;
    // Extra 6px anti-corner-snag margin beyond farmer half-extents prevents 8-way staircase
    // approximations from grazing diagonal obstacle corners and triggering LOS replan loops.
    private const float LosMarginPixels = 6f;
    private const float MinHalfExtentTiles = 0.25f;
    private const float MaxHalfExtentTiles = 0.48f;

    internal static WalkabilityGrid Shared { get; } = new();

    private readonly record struct TopologySignature(
        int ObjectsHash,
        int OverlayHash,
        int TerrainHash,
        int FurnitureHash,
        int ResourceClumpsHash,
        int LargeFeaturesHash,
        int BackHash,
        int BuildingsHash,
        int SpecialHash,
        int FarmerWidth,
        int FarmerHeight,
        int FarmerOffsetX,
        int FarmerOffsetY,
        int TemporaryPassableHash);

    private readonly record struct CheapSummary(
        int ObjectsLength,
        int OverlayCount,
        int TerrainLength,
        int ResourceClumpsCount,
        int FurnitureCount,
        int LargeFeaturesCount,
        int SpecialSummary,
        int FarmerWidth,
        int FarmerHeight,
        int FarmerOffsetX,
        int FarmerOffsetY,
        int TemporaryPassableHash);

    private GameLocation? cachedLocation;
    private Map? cachedMap;
    private TopologySignature cachedSignature;
    private CheapSummary cachedCheapSummary;
    private Point? cachedPermittedWarp;
    private Rectangle[] cachedCharacterObstacles = [];
    private int lastValidatedTick = int.MinValue;
    private int lastFullSignatureTick = int.MinValue;
    private int gridVersion;

    private int width;
    private int height;
    private int permittedWarpIdx = -1;
    private float halfWidthTiles = 0.46875f;  // (48/2 + 6) / 64
    private float halfHeightTiles = 0.34375f; // (32/2 + 6) / 64

    private bool[] walkable = [];
    private byte[] orthoEdges = [];
    private int[] componentId = [];
    private int nextComponentId;

    // Per-tile object hash tracking for automatic local dirty patching on small stone breaks.
    private int[] tileObjectHash = [];
    private int[] tileObjectSeenStamp = [];
    private int objectDiffStamp;
    private readonly List<int> occupiedObjectIndices = new(128);
    private readonly List<int> dirtyTilesScratch = new(MaxLocalDirtyTiles + 1);
    private readonly List<int> affectedTilesScratch = new(144);
    private int[] patchTileStamp = [];
    private int patchStamp;
    private int[] bfsQueue = [];
    private readonly HashSet<Point> volcanoWarpTiles = [];

    internal int Width => width;
    internal int Height => height;
    internal int GridVersion => gridVersion;
    internal bool HasGrid => width > 0 && height > 0;
    internal int PermittedWarpIdx => permittedWarpIdx;
    internal Point? PermittedWarp => cachedPermittedWarp;
    internal float HalfWidthTiles => halfWidthTiles;
    internal float HalfHeightTiles => halfHeightTiles;
    internal Rectangle[] CharacterObstacles => cachedCharacterObstacles;

    internal ReadOnlySpan<bool> WalkableSpan => walkable.AsSpan(0, width * height);
    internal ReadOnlySpan<byte> OrthoEdgesSpan => orthoEdges.AsSpan(0, width * height);
    internal ReadOnlySpan<int> ComponentIdSpan => componentId.AsSpan(0, width * height);

    internal bool[] WalkableArray => walkable;
    internal byte[] OrthoEdgesArray => orthoEdges;
    internal int[] ComponentIdArray => componentId;

    /// <summary>
    /// Marks validation stale so the next <see cref="EnsureGrid"/> re-checks topology,
    /// while keeping buffers warm so small same-floor object changes can take the local 3x3 patch path.
    /// </summary>
    internal void InvalidateCache()
    {
        lastValidatedTick = int.MinValue;
        lastFullSignatureTick = int.MinValue;
        gridVersion++;
    }

    /// <summary>
    /// Completely clears cached location/map references and forces a full rebuild on next access.
    /// </summary>
    internal void ResetCache()
    {
        cachedLocation = null;
        cachedMap = null;
        cachedSignature = default;
        cachedCheapSummary = default;
        cachedPermittedWarp = null;
        cachedCharacterObstacles = [];
        lastValidatedTick = int.MinValue;
        lastFullSignatureTick = int.MinValue;
        width = 0;
        height = 0;
        permittedWarpIdx = -1;
        nextComponentId = 0;
        occupiedObjectIndices.Clear();
        volcanoWarpTiles.Clear();
        gridVersion++;
    }

    internal bool EnsureGrid(GameLocation location, Farmer farmer, Point? permittedVolcanoWarp = null)
    {
        Layer? back = location.Map?.GetLayer("Back");
        if (back is null || back.LayerWidth <= 0 || back.LayerHeight <= 0)
        {
            width = 0;
            height = 0;
            permittedWarpIdx = -1;
            return false;
        }

        int currentTick = Game1.ticks;
        bool sameCacheTarget = width == back.LayerWidth
            && height == back.LayerHeight
            && width > 0
            && ReferenceEquals(location, cachedLocation)
            && ReferenceEquals(location.Map, cachedMap)
            && permittedVolcanoWarp == cachedPermittedWarp;

        if (sameCacheTarget && lastValidatedTick == currentTick)
        {
            if (ComputeTemporaryPassableHash(farmer) == cachedCheapSummary.TemporaryPassableHash)
                return true;
        }

        CheapSummary cheapSummary = ComputeCheapSummary(location, farmer);
        bool obstaclesMatch = Navigation.MatchesRouteObstacles(location, farmer, cachedCharacterObstacles);

        if (sameCacheTarget && obstaclesMatch)
        {
            bool withinFullInterval = lastFullSignatureTick != int.MinValue
                && unchecked((uint)(currentTick - lastFullSignatureTick)) < FullValidationIntervalTicks;

            if (withinFullInterval && cheapSummary == cachedCheapSummary)
            {
                lastValidatedTick = currentTick;
                return true;
            }

            TopologySignature signature = ComputeTopologySignature(location, farmer, cheapSummary.TemporaryPassableHash);
            if (signature == cachedSignature)
            {
                cachedCheapSummary = cheapSummary;
                lastValidatedTick = currentTick;
                lastFullSignatureTick = currentTick;
                return true;
            }

            if (CanAttemptLocalObjectPatch(signature, cachedSignature)
                && TryCollectDirtyObjectTiles(location, dirtyTilesScratch))
            {
                ApplyLocalDirtyPatch(location, farmer, dirtyTilesScratch, signature, cheapSummary);
                lastValidatedTick = currentTick;
                lastFullSignatureTick = currentTick;
                return true;
            }

            RebuildGrid(location, farmer, back, permittedVolcanoWarp, signature, cheapSummary);
            lastValidatedTick = currentTick;
            lastFullSignatureTick = currentTick;
            return true;
        }

        TopologySignature freshSignature = ComputeTopologySignature(location, farmer, cheapSummary.TemporaryPassableHash);
        RebuildGrid(location, farmer, back, permittedVolcanoWarp, freshSignature, cheapSummary);
        lastValidatedTick = currentTick;
        lastFullSignatureTick = currentTick;
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal bool IsTileWalkable(int x, int y) =>
        (uint)x < (uint)width && (uint)y < (uint)height && walkable[y * width + x];

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal bool IsTileWalkable(Point tile) => IsTileWalkable(tile.X, tile.Y);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal byte GetOrthoEdges(int x, int y) =>
        (uint)x < (uint)width && (uint)y < (uint)height ? orthoEdges[y * width + x] : (byte)0;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal bool HasOrthoEdge(int x, int y, int direction) =>
        (uint)x < (uint)width && (uint)y < (uint)height && (uint)direction < 4u
        && (orthoEdges[y * width + x] & OrthoMask[direction]) != 0;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal int GetComponentId(Point tile) =>
        (uint)tile.X < (uint)width && (uint)tile.Y < (uint)height ? componentId[tile.Y * width + tile.X] : 0;

    /// <summary>
    /// O(1) static walkability check for a pixel bounding box against the cached grid
    /// (tile centers + orthogonal crossing edges). Intended as a fast static filter for LocalDwa.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal bool IsBoxWalkableFast(Rectangle box)
    {
        int w = width;
        int h = height;
        if (w <= 0 || h <= 0 || box.Width <= 0 || box.Height <= 0)
            return false;

        if (box.Left < 0 || box.Top < 0 || box.Right > w * TileSize || box.Bottom > h * TileSize)
            return false;

        int minX = box.Left / TileSize;
        int maxX = (box.Right - 1) / TileSize;
        int minY = box.Top / TileSize;
        int maxY = (box.Bottom - 1) / TileSize;

        for (int y = minY; y <= maxY; y++)
        {
            int row = y * w;
            for (int x = minX; x <= maxX; x++)
            {
                if (!walkable[row + x])
                    return false;
            }
        }

        if (maxX > minX)
        {
            for (int y = minY; y <= maxY; y++)
            {
                int row = y * w;
                for (int x = minX; x < maxX; x++)
                {
                    int idx = row + x;
                    if ((orthoEdges[idx] & EastMask) == 0
                        && !(idx == permittedWarpIdx && (orthoEdges[idx + 1] & WestMask) != 0))
                        return false;
                }
            }
        }

        if (maxY > minY)
        {
            for (int y = minY; y < maxY; y++)
            {
                int row = y * w;
                for (int x = minX; x <= maxX; x++)
                {
                    int idx = row + x;
                    if ((orthoEdges[idx] & SouthMask) == 0
                        && !(idx == permittedWarpIdx && (orthoEdges[idx + w] & NorthMask) != 0))
                        return false;
                }
            }
        }

        return true;
    }

    internal bool IsUnintendedVolcanoWarp(Point tile) =>
        volcanoWarpTiles.Count > 0 && tile != cachedPermittedWarp && volcanoWarpTiles.Contains(tile);

    internal bool CharacterBlocksTileCenter(Farmer farmer, Point tile)
    {
        Rectangle[] obstacles = cachedCharacterObstacles;
        if (obstacles.Length == 0)
            return false;

        Rectangle box = farmer.GetBoundingBox();
        box.Offset(Navigation.TileCenter(tile) - farmer.StandingPixel);
        for (int i = 0; i < obstacles.Length; i++)
        {
            if (obstacles[i].Intersects(box))
                return true;
        }

        return false;
    }

    internal bool AreConnected(Point a, Point b)
    {
        if ((uint)a.X >= (uint)width || (uint)a.Y >= (uint)height
            || (uint)b.X >= (uint)width || (uint)b.Y >= (uint)height)
            return false;

        if (a == b)
            return true;

        int aIdx = a.Y * width + a.X;
        int bIdx = b.Y * width + b.X;

        int aComp = componentId[aIdx];
        int bComp = componentId[bIdx];
        if (aComp != 0 && bComp != 0)
            return aComp == bComp;

        // Handle terminal volcano warp as goal (reachable if any incoming neighbor matches a's component).
        if (bIdx == permittedWarpIdx && walkable[bIdx])
            return HasNeighborInComponent(b.X, b.Y, a, aComp, requireIncomingEdgeToWarp: true);

        // Handle obstructed origin or starting on a terminal warp: reachable if any walkable ortho neighbor shares b's component.
        if (aComp == 0 && bComp != 0)
            return HasNeighborInComponent(a.X, a.Y, b, bComp, requireIncomingEdgeToWarp: false);

        return false;
    }

    /// <summary>
    /// Shared Volcano Dungeon water/lava blocking check (cooled lava is passable; unlocked bridge clears waterTiles).
    /// </summary>
    internal static bool VolcanoWaterBlocks(VolcanoDungeon volcano, Rectangle box)
    {
        int minX = box.Left / TileSize;
        int maxX = (box.Right - 1) / TileSize;
        int minY = box.Top / TileSize;
        int maxY = (box.Bottom - 1) / TileSize;
        for (int y = minY; y <= maxY; y++)
        {
            for (int x = minX; x <= maxX; x++)
            {
                if (volcano.isWaterTile(x, y) && !volcano.IsCooledLava(x, y))
                    return true;
            }
        }

        return false;
    }

    private bool HasNeighborInComponent(int tx, int ty, Point other, int targetComp, bool requireIncomingEdgeToWarp)
    {
        int w = width;
        int h = height;
        for (int d = 0; d < 4; d++)
        {
            int nx = tx + OrthoDx[d];
            int ny = ty + OrthoDy[d];
            if ((uint)nx >= (uint)w || (uint)ny >= (uint)h)
                continue;

            int nbIdx = ny * w + nx;
            if (!walkable[nbIdx])
                continue;

            if (requireIncomingEdgeToWarp)
            {
                byte oppositeMask = OrthoMask[(d + 2) & 3];
                if ((orthoEdges[nbIdx] & oppositeMask) == 0)
                    continue;
            }

            if (nx == other.X && ny == other.Y)
                return true;

            int nbComp = componentId[nbIdx];
            if (nbComp != 0 && targetComp != 0 && nbComp == targetComp)
                return true;

            // Both origin obstructed and target is permitted warp.
            if (requireIncomingEdgeToWarp && targetComp == 0 && !walkable[other.Y * w + other.X])
            {
                if (HasNeighborInComponent(other.X, other.Y, new Point(nx, ny), nbComp, requireIncomingEdgeToWarp: false))
                    return true;
            }
        }

        return false;
    }

    private void RebuildGrid(GameLocation location, Farmer farmer, Layer back, Point? permittedVolcanoWarp,
        TopologySignature signature, CheapSummary cheapSummary)
    {
        int w = back.LayerWidth;
        int h = back.LayerHeight;
        int total = w * h;

        width = w;
        height = h;
        EnsureBufferCapacity(total);
        Array.Clear(walkable, 0, total);
        Array.Clear(orthoEdges, 0, total);
        Array.Clear(componentId, 0, total);

        Rectangle farmerBox = farmer.GetBoundingBox();
        halfWidthTiles = Math.Clamp((farmerBox.Width * 0.5f + LosMarginPixels) / TileSize, MinHalfExtentTiles, MaxHalfExtentTiles);
        halfHeightTiles = Math.Clamp((farmerBox.Height * 0.5f + LosMarginPixels) / TileSize, MinHalfExtentTiles, MaxHalfExtentTiles);

        // Unified contract: static grid models only static terrain + downed mummies (never live volcano monsters).
        Rectangle[] characterObstacles = Navigation.RouteObstaclesArray(location, farmer);
        var collision = new Navigation.LocationCollision(location, farmer, characterObstacles);

        CollectVolcanoWarps(location);
        bool hasVolcanoWarps = volcanoWarpTiles.Count > 0;
        permittedWarpIdx = -1;
        if (permittedVolcanoWarp is Point pw && hasVolcanoWarps && volcanoWarpTiles.Contains(pw)
            && (uint)pw.X < (uint)w && (uint)pw.Y < (uint)h)
        {
            permittedWarpIdx = pw.Y * w + pw.X;
        }

        // Pass 1: tile-center walkability.
        for (int y = 0; y < h; y++)
        {
            int row = y * w;
            for (int x = 0; x < w; x++)
            {
                Point tile = new(x, y);
                if (!collision.HasFloor(tile))
                    continue;

                if (hasVolcanoWarps && tile != permittedVolcanoWarp && volcanoWarpTiles.Contains(tile))
                    continue;

                if (!collision.CollidesAt(Navigation.TileCenter(tile)))
                    walkable[row + x] = true;
            }
        }

        // Pass 2: orthogonal edge-midpoint passability (test East and South only for half the probes).
        for (int y = 0; y < h; y++)
        {
            int row = y * w;
            for (int x = 0; x < w; x++)
            {
                int idx = row + x;
                if (!walkable[idx])
                    continue;

                Point tile = new(x, y);
                Point center = Navigation.TileCenter(tile);
                bool idxIsWarp = idx == permittedWarpIdx;

                if (x + 1 < w)
                {
                    int eastIdx = idx + 1;
                    if (walkable[eastIdx] && !collision.CollidesAt(Navigation.EdgeMidpoint(center, new Point(1, 0))))
                    {
                        if (!idxIsWarp)
                            orthoEdges[idx] |= EastMask;
                        if (eastIdx != permittedWarpIdx)
                            orthoEdges[eastIdx] |= WestMask;
                    }
                }

                if (y + 1 < h)
                {
                    int southIdx = idx + w;
                    if (walkable[southIdx] && !collision.CollidesAt(Navigation.EdgeMidpoint(center, new Point(0, 1))))
                    {
                        if (!idxIsWarp)
                            orthoEdges[idx] |= SouthMask;
                        if (southIdx != permittedWarpIdx)
                            orthoEdges[southIdx] |= NorthMask;
                    }
                }
            }
        }

        // Pass 3: connected components via compact array-queue BFS over orthoEdges.
        RebuildComponents();
        RecordObjectHashes(location);

        gridVersion++;
        cachedLocation = location;
        cachedMap = location.Map;
        cachedSignature = signature;
        cachedCheapSummary = cheapSummary;
        cachedPermittedWarp = permittedVolcanoWarp;
        cachedCharacterObstacles = characterObstacles;
    }

    private void ApplyLocalDirtyPatch(GameLocation location, Farmer farmer, List<int> dirtyTiles,
        TopologySignature signature, CheapSummary cheapSummary)
    {
        int w = width;
        int h = height;
        var collision = new Navigation.LocationCollision(location, farmer, cachedCharacterObstacles);
        bool hasVolcanoWarps = volcanoWarpTiles.Count > 0;

        if (++patchStamp == int.MaxValue)
        {
            Array.Clear(patchTileStamp, 0, patchTileStamp.Length);
            patchStamp = 1;
        }
        int stamp = patchStamp;

        affectedTilesScratch.Clear();
        for (int i = 0; i < dirtyTiles.Count; i++)
        {
            int centerIdx = dirtyTiles[i];
            int cy = centerIdx / w;
            int cx = centerIdx - cy * w;
            int minY = Math.Max(0, cy - 1);
            int maxY = Math.Min(h - 1, cy + 1);
            int minX = Math.Max(0, cx - 1);
            int maxX = Math.Min(w - 1, cx + 1);

            for (int y = minY; y <= maxY; y++)
            {
                int row = y * w;
                for (int x = minX; x <= maxX; x++)
                {
                    int idx = row + x;
                    if (patchTileStamp[idx] != stamp)
                    {
                        patchTileStamp[idx] = stamp;
                        affectedTilesScratch.Add(idx);
                    }
                }
            }
        }

        bool anyRemoved = false;
        bool anyComponentMergeNeeded = false;

        // Re-probe tile walkability in the affected 3x3 neighborhoods.
        for (int i = 0; i < affectedTilesScratch.Count; i++)
        {
            int idx = affectedTilesScratch[i];
            int ty = idx / w;
            int tx = idx - ty * w;
            Point tile = new(tx, ty);

            bool oldWalkable = walkable[idx];
            bool newWalkable = collision.HasFloor(tile)
                && (!hasVolcanoWarps || tile == cachedPermittedWarp || !volcanoWarpTiles.Contains(tile))
                && !collision.CollidesAt(Navigation.TileCenter(tile));

            walkable[idx] = newWalkable;
            if (oldWalkable && !newWalkable)
            {
                anyRemoved = true;
                componentId[idx] = 0;
            }
        }

        // Re-probe all orthogonal edges incident to any tile in the affected neighborhoods.
        for (int i = 0; i < affectedTilesScratch.Count; i++)
        {
            int idx = affectedTilesScratch[i];
            int ty = idx / w;
            int tx = idx - ty * w;

            if (tx + 1 < w)
                UpdateOrthoEdge(idx, idx + 1, tx, ty, 1, 0, EastMask, WestMask, collision, ref anyRemoved, ref anyComponentMergeNeeded);

            if (tx > 0 && patchTileStamp[idx - 1] != stamp)
                UpdateOrthoEdge(idx - 1, idx, tx - 1, ty, 1, 0, EastMask, WestMask, collision, ref anyRemoved, ref anyComponentMergeNeeded);

            if (ty + 1 < h)
                UpdateOrthoEdge(idx, idx + w, tx, ty, 0, 1, SouthMask, NorthMask, collision, ref anyRemoved, ref anyComponentMergeNeeded);

            if (ty > 0 && patchTileStamp[idx - w] != stamp)
                UpdateOrthoEdge(idx - w, idx, tx, ty - 1, 0, 1, SouthMask, NorthMask, collision, ref anyRemoved, ref anyComponentMergeNeeded);
        }

        if (anyRemoved || anyComponentMergeNeeded)
            RebuildComponents();
        else
            UpdateComponentsLocally(affectedTilesScratch);

        RecordObjectHashes(location);
        cachedSignature = signature;
        cachedCheapSummary = cheapSummary;
        gridVersion++;
    }

    private void UpdateOrthoEdge(int u, int v, int ux, int uy, int dx, int dy, byte uMask, byte vMask,
        Navigation.LocationCollision collision, ref bool anyRemoved, ref bool anyComponentMergeNeeded)
    {
        bool oldHasEdge = (orthoEdges[u] & uMask) != 0 || (orthoEdges[v] & vMask) != 0;
        orthoEdges[u] &= (byte)~uMask;
        orthoEdges[v] &= (byte)~vMask;

        bool newHasEdge = walkable[u] && walkable[v]
            && !collision.CollidesAt(Navigation.EdgeMidpoint(Navigation.TileCenter(new Point(ux, uy)), new Point(dx, dy)));

        if (newHasEdge)
        {
            if (u != permittedWarpIdx)
                orthoEdges[u] |= uMask;
            if (v != permittedWarpIdx)
                orthoEdges[v] |= vMask;

            if (!oldHasEdge && u != permittedWarpIdx && v != permittedWarpIdx)
            {
                int cu = componentId[u];
                int cv = componentId[v];
                if (cu != 0 && cv != 0 && cu != cv)
                    anyComponentMergeNeeded = true;
            }
        }
        else if (oldHasEdge)
        {
            anyRemoved = true;
        }
    }

    private void UpdateComponentsLocally(List<int> affectedTiles)
    {
        int w = width;
        int[] queue = bfsQueue;

        for (int i = 0; i < affectedTiles.Count; i++)
        {
            int startIdx = affectedTiles[i];
            if (!walkable[startIdx] || componentId[startIdx] != 0 || startIdx == permittedWarpIdx)
                continue;

            int head = 0;
            int tail = 0;
            componentId[startIdx] = -1;
            queue[tail++] = startIdx;

            int touchedComp = 0;
            bool multipleComps = false;

            while (head < tail)
            {
                int cur = queue[head++];
                byte edges = orthoEdges[cur];
                if (edges == 0)
                    continue;

                if ((edges & NorthMask) != 0)
                    InspectComponentNeighbor(cur - w, queue, ref tail, ref touchedComp, ref multipleComps);
                if ((edges & EastMask) != 0)
                    InspectComponentNeighbor(cur + 1, queue, ref tail, ref touchedComp, ref multipleComps);
                if ((edges & SouthMask) != 0)
                    InspectComponentNeighbor(cur + w, queue, ref tail, ref touchedComp, ref multipleComps);
                if ((edges & WestMask) != 0)
                    InspectComponentNeighbor(cur - 1, queue, ref tail, ref touchedComp, ref multipleComps);
            }

            if (multipleComps)
            {
                // Newly opened tiles bridged two distinct existing components: run clean in-memory relabel.
                RebuildComponents();
                return;
            }

            int assignedComp = touchedComp != 0 ? touchedComp : ++nextComponentId;
            for (int q = 0; q < tail; q++)
                componentId[queue[q]] = assignedComp;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void InspectComponentNeighbor(int nb, int[] queue, ref int tail, ref int touchedComp, ref bool multipleComps)
    {
        if (nb == permittedWarpIdx)
            return;

        int nbComp = componentId[nb];
        if (nbComp == 0)
        {
            componentId[nb] = -1;
            queue[tail++] = nb;
        }
        else if (nbComp > 0)
        {
            if (touchedComp == 0)
                touchedComp = nbComp;
            else if (touchedComp != nbComp)
                multipleComps = true;
        }
    }

    private void RebuildComponents()
    {
        int w = width;
        int total = w * height;
        Array.Clear(componentId, 0, total);
        int[] queue = bfsQueue;
        int nextComp = 0;

        for (int i = 0; i < total; i++)
        {
            if (!walkable[i] || componentId[i] != 0 || i == permittedWarpIdx)
                continue;

            int comp = ++nextComp;
            componentId[i] = comp;
            int head = 0;
            int tail = 0;
            queue[tail++] = i;

            while (head < tail)
            {
                int cur = queue[head++];
                byte edges = orthoEdges[cur];
                if (edges == 0)
                    continue;

                if ((edges & NorthMask) != 0)
                {
                    int nb = cur - w;
                    if (nb != permittedWarpIdx && componentId[nb] == 0)
                    {
                        componentId[nb] = comp;
                        queue[tail++] = nb;
                    }
                }
                if ((edges & EastMask) != 0)
                {
                    int nb = cur + 1;
                    if (nb != permittedWarpIdx && componentId[nb] == 0)
                    {
                        componentId[nb] = comp;
                        queue[tail++] = nb;
                    }
                }
                if ((edges & SouthMask) != 0)
                {
                    int nb = cur + w;
                    if (nb != permittedWarpIdx && componentId[nb] == 0)
                    {
                        componentId[nb] = comp;
                        queue[tail++] = nb;
                    }
                }
                if ((edges & WestMask) != 0)
                {
                    int nb = cur - 1;
                    if (nb != permittedWarpIdx && componentId[nb] == 0)
                    {
                        componentId[nb] = comp;
                        queue[tail++] = nb;
                    }
                }
            }
        }

        nextComponentId = nextComp;
    }

    private void RecordObjectHashes(GameLocation location)
    {
        int w = width;
        int h = height;
        for (int i = 0; i < occupiedObjectIndices.Count; i++)
            tileObjectHash[occupiedObjectIndices[i]] = 0;
        occupiedObjectIndices.Clear();

        foreach (var pair in location.Objects.Pairs)
        {
            int tx = (int)pair.Key.X;
            int ty = (int)pair.Key.Y;
            if ((uint)tx >= (uint)w || (uint)ty >= (uint)h)
                continue;

            int idx = ty * w + tx;
            int hash = ComputeObjectTileHash(pair.Value);
            tileObjectHash[idx] = hash;
            occupiedObjectIndices.Add(idx);
        }
    }

    private bool TryCollectDirtyObjectTiles(GameLocation location, List<int> output)
    {
        output.Clear();
        int w = width;
        int h = height;

        if (++objectDiffStamp == int.MaxValue)
        {
            Array.Clear(tileObjectSeenStamp, 0, tileObjectSeenStamp.Length);
            objectDiffStamp = 1;
        }
        int stamp = objectDiffStamp;

        foreach (var pair in location.Objects.Pairs)
        {
            int tx = (int)pair.Key.X;
            int ty = (int)pair.Key.Y;
            if ((uint)tx >= (uint)w || (uint)ty >= (uint)h)
                return false;

            int idx = ty * w + tx;
            tileObjectSeenStamp[idx] = stamp;
            int hash = ComputeObjectTileHash(pair.Value);
            if (tileObjectHash[idx] != hash)
            {
                output.Add(idx);
                if (output.Count > MaxLocalDirtyTiles)
                    return false;
            }
        }

        for (int i = 0; i < occupiedObjectIndices.Count; i++)
        {
            int idx = occupiedObjectIndices[i];
            if (tileObjectSeenStamp[idx] != stamp)
            {
                output.Add(idx);
                if (output.Count > MaxLocalDirtyTiles)
                    return false;
            }
        }

        return output.Count > 0;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int ComputeObjectTileHash(StardewValley.Object obj)
    {
        int h = HashCode.Combine(RuntimeHelpers.GetHashCode(obj), obj.isPassable());
        return h == 0 ? 1 : h;
    }

    private static bool CanAttemptLocalObjectPatch(in TopologySignature current, in TopologySignature previous) =>
        current.ObjectsHash != previous.ObjectsHash
        && current.OverlayHash == previous.OverlayHash
        && current.TerrainHash == previous.TerrainHash
        && current.FurnitureHash == previous.FurnitureHash
        && current.ResourceClumpsHash == previous.ResourceClumpsHash
        && current.LargeFeaturesHash == previous.LargeFeaturesHash
        && current.BackHash == previous.BackHash
        && current.BuildingsHash == previous.BuildingsHash
        && current.SpecialHash == previous.SpecialHash
        && current.FarmerWidth == previous.FarmerWidth
        && current.FarmerHeight == previous.FarmerHeight
        && current.FarmerOffsetX == previous.FarmerOffsetX
        && current.FarmerOffsetY == previous.FarmerOffsetY
        && current.TemporaryPassableHash == previous.TemporaryPassableHash;

    private void EnsureBufferCapacity(int total)
    {
        if (walkable.Length >= total)
            return;

        walkable = new bool[total];
        orthoEdges = new byte[total];
        componentId = new int[total];
        tileObjectHash = new int[total];
        tileObjectSeenStamp = new int[total];
        patchTileStamp = new int[total];
        bfsQueue = new int[total];
        objectDiffStamp = 0;
        patchStamp = 0;
        occupiedObjectIndices.Clear();
    }

    private void CollectVolcanoWarps(GameLocation location)
    {
        volcanoWarpTiles.Clear();
        if (location is not VolcanoDungeon)
            return;

        var warps = location.warps;
        for (int i = 0; i < warps.Count; i++)
        {
            Warp warp = warps[i];
            if (!warp.npcOnly.Value)
                volcanoWarpTiles.Add(new Point(warp.X, warp.Y));
        }
    }

    private static int ComputeTemporaryPassableHash(Farmer farmer)
    {
        var tiles = farmer.TemporaryPassableTiles;
        if (tiles.IsEmpty())
            return 0;

        int hash = 1;
        Point origin = farmer.TilePoint;
        for (int dy = -2; dy <= 2; dy++)
        {
            int ty = origin.Y + dy;
            int py = ty * TileSize;
            for (int dx = -2; dx <= 2; dx++)
            {
                int tx = origin.X + dx;
                if (tiles.Intersects(new Rectangle(tx * TileSize, py, TileSize, TileSize)))
                    hash = HashCode.Combine(hash, tx, ty);
            }
        }

        return hash;
    }

    private static CheapSummary ComputeCheapSummary(GameLocation location, Farmer farmer)
    {
        int specialSummary = 0;
        if (location is MineShaft mine)
        {
            specialSummary = HashCode.Combine(mine.mineLevel, mine.ladderHasSpawned);
        }
        else if (location is VolcanoDungeon volcano)
        {
            specialSummary = HashCode.Combine(volcano.level.Value, volcano.warps.Count, volcano.dwarfGates.Count);
            for (int i = 0; i < volcano.dwarfGates.Count; i++)
            {
                DwarfGate gate = volcano.dwarfGates[i];
                specialSummary = HashCode.Combine(specialSummary, gate.tilePosition.Value.X, gate.tilePosition.Value.Y,
                    gate.localOpened);
            }
        }

        Rectangle farmerBox = farmer.GetBoundingBox();
        Point standing = farmer.StandingPixel;
        return new CheapSummary(
            location.Objects.Length,
            location.overlayObjects.Count,
            location.terrainFeatures.Length,
            location.resourceClumps.Count,
            location.furniture.Count,
            location.largeTerrainFeatures.Count,
            specialSummary,
            farmerBox.Width,
            farmerBox.Height,
            farmerBox.X - standing.X,
            farmerBox.Y - standing.Y,
            ComputeTemporaryPassableHash(farmer));
    }

    private static TopologySignature ComputeTopologySignature(GameLocation location, Farmer farmer, int temporaryPassableHash)
    {
        int objectsHash = location.Objects.Length;
        foreach (var pair in location.Objects.Pairs)
        {
            objectsHash ^= HashCode.Combine((int)pair.Key.X, (int)pair.Key.Y,
                RuntimeHelpers.GetHashCode(pair.Value), pair.Value.isPassable());
        }

        int overlayHash = location.overlayObjects.Count;
        foreach (var pair in location.overlayObjects)
        {
            overlayHash ^= HashCode.Combine((int)pair.Key.X, (int)pair.Key.Y,
                RuntimeHelpers.GetHashCode(pair.Value), pair.Value.isPassable());
        }

        int terrainHash = location.terrainFeatures.Length;
        foreach (var pair in location.terrainFeatures.Pairs)
        {
            terrainHash ^= HashCode.Combine((int)pair.Key.X, (int)pair.Key.Y,
                RuntimeHelpers.GetHashCode(pair.Value), pair.Value.isPassable());
        }

        int furnitureHash = location.furniture.Count;
        for (int i = 0; i < location.furniture.Count; i++)
        {
            var piece = location.furniture[i];
            Rectangle box = piece.GetBoundingBox();
            furnitureHash = HashCode.Combine(furnitureHash, box.X, box.Y, box.Width, box.Height,
                piece.isPassable());
        }

        int resourceClumpsHash = location.resourceClumps.Count;
        for (int i = 0; i < location.resourceClumps.Count; i++)
        {
            var clump = location.resourceClumps[i];
            Rectangle box = clump.getBoundingBox();
            resourceClumpsHash = HashCode.Combine(resourceClumpsHash, box.X, box.Y, box.Width, box.Height,
                clump.parentSheetIndex.Value);
        }

        int largeFeaturesHash = location.largeTerrainFeatures.Count;
        for (int i = 0; i < location.largeTerrainFeatures.Count; i++)
        {
            var feature = location.largeTerrainFeatures[i];
            Rectangle box = feature.getBoundingBox();
            largeFeaturesHash = HashCode.Combine(largeFeaturesHash, box.X, box.Y, box.Width, box.Height,
                feature.isPassable());
        }

        int backHash = 0;
        int buildingsHash = 0;
        int specialHash = 0;
        Layer? back = location.Map?.GetLayer("Back");
        if (back is not null)
        {
            int w = back.LayerWidth;
            int h = back.LayerHeight;
            var tiles = back.Tiles;
            backHash = HashCode.Combine(w, h);
            for (int y = 0; y < h; y++)
            {
                for (int x = 0; x < w; x++)
                {
                    Tile? tile = tiles[x, y];
                    if (tile is not null)
                    {
                        int tileIndex = tile is StaticTile ? tile.TileIndex : -1;
                        backHash = unchecked(backHash * 31
                            + ((x * 73856093) ^ (y * 19349663) ^ RuntimeHelpers.GetHashCode(tile)
                                ^ (tileIndex * 83492791) ^ tile.Properties.Count));
                    }
                }
            }
        }

        Layer? buildings = location.Map?.GetLayer("Buildings");
        if (buildings is not null)
        {
            int w = buildings.LayerWidth;
            int h = buildings.LayerHeight;
            var tiles = buildings.Tiles;
            buildingsHash = HashCode.Combine(w, h);
            for (int y = 0; y < h; y++)
            {
                for (int x = 0; x < w; x++)
                {
                    Tile? tile = tiles[x, y];
                    if (tile is not null)
                    {
                        int tileIndex = tile is StaticTile ? tile.TileIndex : -1;
                        buildingsHash = unchecked(buildingsHash * 31
                            + ((x * 73856093) ^ (y * 19349663) ^ RuntimeHelpers.GetHashCode(tile)
                                ^ (tileIndex * 83492791) ^ tile.Properties.Count));
                    }
                }
            }
        }

        if (location is MineShaft mine)
        {
            specialHash = HashCode.Combine(mine.mineLevel, mine.ladderHasSpawned);
        }
        else if (location is VolcanoDungeon volcano)
        {
            specialHash = HashCode.Combine(volcano.level.Value, volcano.warps.Count, volcano.dwarfGates.Count);
            for (int i = 0; i < volcano.warps.Count; i++)
            {
                Warp warp = volcano.warps[i];
                if (!warp.npcOnly.Value)
                    specialHash = HashCode.Combine(specialHash, warp.X, warp.Y);
            }
            for (int i = 0; i < volcano.dwarfGates.Count; i++)
            {
                DwarfGate gate = volcano.dwarfGates[i];
                specialHash = HashCode.Combine(specialHash, gate.tilePosition.Value.X, gate.tilePosition.Value.Y,
                    gate.localOpened);
            }
            if (volcano.waterTiles is not null && back is not null)
            {
                int w = back.LayerWidth;
                int h = back.LayerHeight;
                for (int y = 0; y < h; y++)
                {
                    for (int x = 0; x < w; x++)
                    {
                        if (volcano.isWaterTile(x, y))
                        {
                            specialHash = unchecked(specialHash * 31
                                + ((x * 73856093) ^ (y * 19349663) ^ (volcano.IsCooledLava(x, y) ? 1 : 2)));
                        }
                    }
                }
            }
        }

        Rectangle farmerBox = farmer.GetBoundingBox();
        Point standing = farmer.StandingPixel;
        return new TopologySignature(
            objectsHash,
            overlayHash,
            terrainHash,
            furnitureHash,
            resourceClumpsHash,
            largeFeaturesHash,
            backHash,
            buildingsHash,
            specialHash,
            farmerBox.Width,
            farmerBox.Height,
            farmerBox.X - standing.X,
            farmerBox.Y - standing.Y,
            temporaryPassableHash);
    }
}
