using Microsoft.Xna.Framework;
using StardewValley;
using StardewValley.Locations;

namespace AutoStaircase;

internal static class DescentPlanner
{
    internal sealed record Action(Point Stand, Point Tile, bool Place, bool Shaft, int WalkTiles,
        VolcanoTraversal.Action? Volcano = null);

    internal static readonly Point[] Adjacent =
        [new(0, 1), new(1, 0), new(-1, 0), new(0, -1), new(1, 1), new(-1, 1), new(1, -1), new(-1, -1)];

    internal static Action? Plan(MineShaft mine, Farmer farmer, Func<RouteMap> getMap, ModConfig config,
        Func<int> getUsableShaftFallLevels, bool allowPlacement, Func<Point, bool> hasRejectedPlacement,
        Func<RouteMap, Point, bool> isRejectedWalk, Point? avoidStanding = null,
        IReadOnlyList<MineExit>? knownExits = null)
    {
        Point origin = farmer.TilePoint;
        var exits = knownExits ?? Stairs.GetExits(mine);
        int? shaftFallLevels = null;
        Action? best = null;
        foreach (MineExit exit in exits)
        {
            if (!Allows(exit) || !Stairs.IsWithinReach(farmer, exit.Tile)
                || !Improves(place: false, shaft: exit.IsShaft, walkTiles: 0))
                continue;

            best = new Action(origin, exit.Tile, Place: false, Shaft: exit.IsShaft, WalkTiles: 0);
        }

        bool canPlace = allowPlacement && avoidStanding is null;
        if (canPlace && Improves(place: true, shaft: false, walkTiles: 0)
            && FindPlacementBeside(mine, farmer, origin, hasRejectedPlacement, requirePlaceable: true) is Point nearby)
            best = new Action(origin, nearby, Place: true, Shaft: false, WalkTiles: 0);

        RouteMap? map = null;
        foreach (MineExit exit in exits)
        {
            if (!Allows(exit) || Stairs.IsWithinReach(farmer, exit.Tile))
                continue;

            // An exit can be used from any neighbor, even diagonally, but route steps are orthogonal.
            Point delta = exit.Tile - origin;
            int lowerBound = Math.Max(0, Math.Abs(delta.X) - 1) + Math.Max(0, Math.Abs(delta.Y) - 1);
            if (!Improves(place: false, shaft: exit.IsShaft, walkTiles: lowerBound))
                continue;

            map ??= getMap();
            foreach (Point offset in Adjacent)
            {
                Point stand = exit.Tile + offset;
                if (stand == avoidStanding || map.Distance(stand) is not int walkTiles
                    || !Improves(place: false, shaft: exit.IsShaft, walkTiles) || isRejectedWalk(map, stand))
                    continue;

                best = new Action(stand, exit.Tile, Place: false, Shaft: exit.IsShaft, WalkTiles: walkTiles);
            }
        }

        if (!canPlace || !Improves(place: true, shaft: false, walkTiles: 0))
            return best;

        map ??= getMap();
        // The breadth-first route map lists stands in distance order.
        foreach (Point stand in map.Tiles)
        {
            int walkTiles = map.Distance(stand)!.Value;
            if (!Improves(place: true, shaft: false, walkTiles))
                break;

            if (isRejectedWalk(map, stand) || (stand == origin
                    && (Navigation.IsCentered(farmer.StandingPixel, origin) || !Navigation.CanCenter(mine, farmer))))
                continue;

            if (FindPlacementBeside(mine, farmer, stand, hasRejectedPlacement) is Point tile)
                return new Action(stand, tile, Place: true, Shaft: false, WalkTiles: walkTiles);
        }

        return best;

        bool Allows(MineExit exit) => !exit.IsShaft || ShaftFallLevels() > 0;

        int ShaftFallLevels() => shaftFallLevels ??= getUsableShaftFallLevels();

        bool Improves(bool place, bool shaft, int walkTiles) => best is null
            || DescentChoice.Rank(place, shaft ? ShaftFallLevels() : 0, walkTiles, config.StairDetourLimit, config.ShaftDetourPerFloor)
                .CompareTo(DescentChoice.Rank(best.Place, best.Shaft ? ShaftFallLevels() : 0, best.WalkTiles,
                    config.StairDetourLimit, config.ShaftDetourPerFloor)) < 0;
    }

    internal static Point? FindPlacementBeside(MineShaft mine, Farmer farmer, Point stand,
        Func<Point, bool> hasRejectedPlacement, bool requirePlaceable = false)
    {
        foreach (Point offset in Adjacent)
        {
            Point tile = stand + offset;
            if (!hasRejectedPlacement(tile) && Stairs.IsCandidateTile(mine, tile)
                && (!requirePlaceable || Stairs.CanPlace(mine, farmer, tile)))
                return tile;
        }

        return null;
    }
}
