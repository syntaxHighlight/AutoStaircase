using System;
using Microsoft.Xna.Framework;
using StardewValley;
using StardewValley.Locations;
using StardewValley.Objects;

namespace AutoStaircase;

internal sealed partial class Navigation
{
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
            return location.Objects.TryGetValue(position, out var obj)
                && (obj.IsBreakableStone() || obj is BreakableContainer || obj.IsWeeds())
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

        public bool CollidesWithCharacters(Point pixel) =>
            characterObstacles.Length > 0 && CharactersBlock(BoxAt(pixel), characterObstacles);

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

    private static bool VolcanoWarpBlocks(VolcanoDungeon volcano, Farmer farmer, Rectangle box, Point? permittedVolcanoWarp) =>
        volcano.isCollidingWithWarp(box, farmer) is Warp warp && new Point(warp.X, warp.Y) != permittedVolcanoWarp;

    private static bool ProbeCollision(GameLocation location, Farmer farmer, Rectangle box, Rectangle[] obstacles, bool pathfinding) =>
        CharactersBlock(box, obstacles)
        || location.isCollidingPosition(box, Game1.viewport, isFarmer: true, 0, glider: false,
            farmer, pathfinding, skipCollisionEffects: true)
        || (location is VolcanoDungeon volcano && WalkabilityGrid.VolcanoWaterBlocks(volcano, box));

    private static bool CharactersBlock(Rectangle box, Rectangle[] obstacles)
    {
        foreach (Rectangle obstacle in obstacles)
        {
            if (obstacle.Intersects(box))
                return true;
        }

        return false;
    }

    private static bool VolcanoWaterBlocks(VolcanoDungeon volcano, Rectangle box) =>
        WalkabilityGrid.VolcanoWaterBlocks(volcano, box);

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
