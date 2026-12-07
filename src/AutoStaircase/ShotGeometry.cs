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

    internal static (int X, int Y) Heading(int deltaX, int deltaY)
    {
        int divisor = Math.Abs(deltaX);
        int remainder = Math.Abs(deltaY);
        while (remainder != 0)
            (divisor, remainder) = (remainder, divisor % remainder);

        return divisor == 0 ? (0, 0) : (deltaX / divisor, deltaY / divisor);
    }

    internal static int ApproachSector(int deltaX, int deltaY)
    {
        int quadrant = (deltaX < 0 ? 2 : 0) + (deltaY < 0 ? 1 : 0);
        return 2 * quadrant + (Math.Abs(deltaX) >= Math.Abs(deltaY) ? 0 : 1);
    }
}
