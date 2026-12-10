using System;
using System.Runtime.CompilerServices;
using Microsoft.Xna.Framework;
using StardewValley;
using StardewValley.Locations;
using xTile.Tiles;

namespace AutoStaircase;

internal sealed partial class Navigation
{
    private readonly record struct TopologySignature(
        int ObjectsLength,
        int OverlayObjectsCount,
        int TerrainFeaturesLength,
        int FurnitureCount,
        int ResourceClumpsHash,
        int LargeTerrainFeaturesHash,
        int BackHash,
        int BuildingsHash,
        int SpecialHash,
        int FarmerWidth,
        int FarmerHeight,
        int FarmerOffsetX,
        int FarmerOffsetY);

    internal sealed class LocationCollision(GameLocation location, Farmer farmer, Rectangle[] characterObstacles)
    {
        private readonly Rectangle farmerBox = farmer.GetBoundingBox();
        private readonly Point standing = farmer.StandingPixel;
        private readonly xTile.Layers.Layer back = location.Map.GetLayer("Back");
        private readonly Rectangle[] staticTerrain = BuildStaticTerrain(location);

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
            for (int i = 0; i < location.resourceClumps.Count; i++)
            {
                var clump = location.resourceClumps[i];
                if (!ReferenceEquals(clump, obstacle.Source) && clump.occupiesTile(tile.X, tile.Y))
                    return false;
            }
            Rectangle area = new(tile.X * TileSize, tile.Y * TileSize, TileSize, TileSize);
            for (int i = 0; i < location.largeTerrainFeatures.Count; i++)
            {
                var large = location.largeTerrainFeatures[i];
                if (!large.isPassable() && large.getBoundingBox().Intersects(area))
                    return false;
            }
            return true;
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
            return CharactersBlock(box, staticTerrain)
                || ProbeCollision(location, farmer, box, characterObstacles, pathfinding: true);
        }

        internal bool CollidesAtExcluding(Point pixel, object? ignoredA, object? ignoredB)
        {
            Rectangle box = BoxAt(pixel);
            if (box.Left < 0 || box.Top < 0
                || CharactersBlock(box, characterObstacles)
                || (location is VolcanoDungeon volcano && VolcanoWaterBlocks(volcano, box)))
                return true;

            int minX = box.Left / TileSize;
            int maxX = (box.Right - 1) / TileSize;
            int minY = box.Top / TileSize;
            int maxY = (box.Bottom - 1) / TileSize;
            for (int y = minY; y <= maxY; y++)
            {
                for (int x = minX; x <= maxX; x++)
                {
                    Point tile = new(x, y);
                    if (!HasFloor(tile))
                        return true;

                    Vector2 position = tile.ToVector2();
                    if (!location.isTilePassable(position)
                        || HasPersistentBlock(tile, CollisionMask.Objects | CollisionMask.TerrainFeatures))
                        return true;

                    if (location.Objects.TryGetValue(position, out var obj)
                        && !ReferenceEquals(obj, ignoredA) && !ReferenceEquals(obj, ignoredB)
                        && !obj.isPassable())
                        return true;

                    if (location.overlayObjects.TryGetValue(position, out var overlay)
                        && !ReferenceEquals(overlay, ignoredA) && !ReferenceEquals(overlay, ignoredB)
                        && !overlay.isPassable())
                        return true;

                    if (location.terrainFeatures.TryGetValue(position, out var feature)
                        && !ReferenceEquals(feature, ignoredA) && !ReferenceEquals(feature, ignoredB)
                        && !feature.isPassable() && feature.getBoundingBox().Intersects(box))
                        return true;
                }
            }

            for (int i = 0; i < location.resourceClumps.Count; i++)
            {
                var clump = location.resourceClumps[i];
                if (!ReferenceEquals(clump, ignoredA) && !ReferenceEquals(clump, ignoredB)
                    && clump.getBoundingBox().Intersects(box))
                    return true;
            }

            for (int i = 0; i < location.largeTerrainFeatures.Count; i++)
            {
                var large = location.largeTerrainFeatures[i];
                if (!ReferenceEquals(large, ignoredA) && !ReferenceEquals(large, ignoredB)
                    && !large.isPassable() && large.getBoundingBox().Intersects(box))
                    return true;
            }

            return false;
        }

        public bool CharacterBlocksAt(Point pixel) => CharactersBlock(BoxAt(pixel), characterObstacles);

        private Rectangle BoxAt(Point pixel)
        {
            Rectangle box = farmerBox;
            box.Offset(pixel - standing);
            return box;
        }

        private static Rectangle[] BuildStaticTerrain(GameLocation location)
        {
            int clumpCount = location.resourceClumps.Count;
            int largeCount = location.largeTerrainFeatures.Count;
            if (clumpCount == 0 && largeCount == 0)
                return [];

            int impassableLarge = 0;
            for (int i = 0; i < largeCount; i++)
            {
                if (!location.largeTerrainFeatures[i].isPassable())
                    impassableLarge++;
            }

            int total = clumpCount + impassableLarge;
            if (total == 0)
                return [];

            var boxes = new Rectangle[total];
            int index = 0;
            for (int i = 0; i < clumpCount; i++)
                boxes[index++] = location.resourceClumps[i].getBoundingBox();
            for (int i = 0; i < largeCount; i++)
            {
                var feature = location.largeTerrainFeatures[i];
                if (!feature.isPassable())
                    boxes[index++] = feature.getBoundingBox();
            }
            return boxes;
        }
    }

    private static TopologySignature ComputeTopologySignature(GameLocation location, Farmer farmer)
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
        var back = location.Map?.GetLayer("Back");
        if (back is not null)
        {
            int width = back.LayerWidth;
            int height = back.LayerHeight;
            var tiles = back.Tiles;
            backHash = HashCode.Combine(width, height);
            for (int y = 0; y < height; y++)
            {
                for (int x = 0; x < width; x++)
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

        var buildings = location.Map?.GetLayer("Buildings");
        if (buildings is not null)
        {
            int width = buildings.LayerWidth;
            int height = buildings.LayerHeight;
            var tiles = buildings.Tiles;
            buildingsHash = HashCode.Combine(width, height);
            for (int y = 0; y < height; y++)
            {
                for (int x = 0; x < width; x++)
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
                int width = back.LayerWidth;
                int height = back.LayerHeight;
                for (int y = 0; y < height; y++)
                {
                    for (int x = 0; x < width; x++)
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
            farmerBox.Y - standing.Y);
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

    internal static bool HasImpassableBorderTerrain(GameLocation location, Rectangle area)
    {
        if (location.terrainFeatures.Length == 0)
            return false;

        int left = area.Left / TileSize;
        int right = area.Right / TileSize;
        int top = area.Top / TileSize;
        int bottom = area.Bottom / TileSize;
        for (int y = top; y <= bottom; y++)
        for (int x = left; x <= right; x++)
        {
            if (x != left && x != right && y != top && y != bottom)
                continue;
            if (location.terrainFeatures.TryGetValue(new Vector2(x, y), out var terrain) && !terrain.isPassable())
                return true;
        }

        return false;
    }
}
