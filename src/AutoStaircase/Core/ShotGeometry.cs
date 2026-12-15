using System;

namespace AutoStaircase;

internal static class ShotGeometry
{
    internal const int TileSize = 64;
    internal const int OriginLift = 40;
    private const int MaximumUpdatesPerTile = 5;
    internal const int AimSamples = 3;

    internal static double FlightSeconds(int updates, double frameSeconds) => updates * Math.Max(1d / 60, frameSeconds);

    // Native slingshot projectiles keep traveling. Only the planner limits distance and simulation work.
    internal static int FlightUpdateLimit(int rangeTiles, float pixelsPerUpdate) =>
        (int)Math.Min(rangeTiles * MaximumUpdatesPerTile, Math.Floor((double)rangeTiles * TileSize / pixelsPerUpdate));

    internal static bool CanReachTile(int deltaX, int deltaY, int rangeTiles)
    {
        // Leave a tile of padding for the elevated, occasionally off-center launch position.
        int limit = rangeTiles + 1;
        return deltaX * deltaX + deltaY * deltaY <= limit * limit;
    }

    internal static (int X, int Y) TargetPixel(int originX, int originY, int tileX, int tileY, int sample)
    {
        int x = tileX * TileSize + TileSize / 2;
        int y = tileY * TileSize + TileSize / 2;
        if (sample == 0)
            return (x, y);

        int shift = sample == 1 ? -TileSize / 4 : TileSize / 4;
        return Math.Abs(x - originX) >= Math.Abs(y - originY) ? (x, y + shift) : (x + shift, y);
    }

    internal static (int X, int Y) CursorForTarget(float originX, float originY, int targetX, int targetY, bool legacy) =>
        legacy ? ((int)(2 * originX - targetX), (int)(2 * originY - targetY + OriginLift)) : (targetX, targetY);

    // Pure world-space aim cursor (viewport-independent, immune to camera smoothing/zoom mods).
    // Reverse draw pivots at the standing pixel, 40 pixels below the projectile origin, and needs
    // at least 101 pixels of drag so native GetBackArmDistance > 4 latches reliably.
    internal static (int X, int Y)? AimCursor(float originX, float originY, int targetX, int targetY, bool legacy)
    {
        var (x, y) = CursorForTarget(originX, originY, targetX, targetY, legacy);
        int px = (int)originX, py = (int)originY + (legacy ? OriginLift : 0);
        int dx = x - px, dy = y - py;
        if (dx == 0 && dy == 0)
            return null;

        if (legacy)
        {
            double distSq = (double)dx * dx + (double)dy * dy;
            if (distSq < 101.0 * 101.0)
            {
                double scale = 101.0 / Math.Sqrt(distSq);
                return (px + (int)Math.Round(dx * scale), py + (int)Math.Round(dy * scale));
            }
        }

        return (x, y);
    }

    // The cursor must be reachable in the current world viewport. Reverse draw
    // pivots at the standing pixel, 40 pixels below the projectile origin.
    internal static (int X, int Y)? VisibleCursor(float originX, float originY, int targetX, int targetY,
        bool legacy, int left, int top, int width, int height)
    {
        var (x, y) = CursorForTarget(originX, originY, targetX, targetY, legacy);
        int px = (int)originX, py = (int)originY + (legacy ? OriginLift : 0);
        int dx = x - px, dy = y - py;
        int right = left + width - 1, bottom = top + height - 1;
        if (px < left || px > right || py < top || py > bottom || (dx == 0 && dy == 0))
            return null;

        double distance = Math.Sqrt((double)dx * dx + (double)dy * dy);
        double scale = legacy ? Math.Max(1, 101 / distance) : 1;
        if (dx != 0)
            scale = Math.Min(scale, ((dx > 0 ? right : left) - px) / (double)dx);
        if (dy != 0)
            scale = Math.Min(scale, ((dy > 0 ? bottom : top) - py) / (double)dy);
        if (scale <= 0)
            return null;

        int dragX = (int)Math.Round(dx * scale), dragY = (int)Math.Round(dy * scale);
        if (legacy && dragX * dragX + dragY * dragY < 100 * 100)
            return null;
        return (px + dragX, py + dragY);
    }

    internal static (int X, int Y) Heading(int deltaX, int deltaY)
    {
        int divisor = Math.Abs(deltaX);
        int remainder = Math.Abs(deltaY);
        while (remainder != 0)
            (divisor, remainder) = (remainder, divisor % remainder);

        return divisor == 0 ? (0, 0) : (deltaX / divisor, deltaY / divisor);
    }

    internal readonly record struct PixelBounds(int Left, int Top, int Right, int Bottom);

    internal static int DynamicTraceBudget(int targetCount, int maxTraces)
    {
        if (targetCount <= 0 || maxTraces <= 0)
            return 0;
        return Math.Min(maxTraces, Math.Max(24, targetCount * 4));
    }

    internal static void ExpandBounds(ref PixelBounds bounds, ref bool hasBounds, int left, int top, int width, int height)
    {
        int right = left + width;
        int bottom = top + height;
        if (!hasBounds)
        {
            bounds = new PixelBounds(left, top, right, bottom);
            hasBounds = true;
            return;
        }

        bounds = new PixelBounds(
            Math.Min(bounds.Left, left),
            Math.Min(bounds.Top, top),
            Math.Max(bounds.Right, right),
            Math.Max(bounds.Bottom, bottom));
    }

    internal static bool Intersects(in PixelBounds a, int bLeft, int bTop, int bRight, int bBottom) =>
        a.Left < bRight && a.Right > bLeft && a.Top < bBottom && a.Bottom > bTop;

    internal static int ApproachSector(int deltaX, int deltaY)
    {
        int quadrant = (deltaX < 0 ? 2 : 0) + (deltaY < 0 ? 1 : 0);
        return 2 * quadrant + (Math.Abs(deltaX) >= Math.Abs(deltaY) ? 0 : 1);
    }
}
