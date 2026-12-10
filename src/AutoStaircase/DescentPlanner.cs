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
        (long EquivalentWalkTiles, int NegativeExtraFloors, bool Place, bool Jump) bestRank = default;
        foreach (MineExit exit in exits)
        {
            if (!Allows(exit) || !Stairs.IsWithinReach(farmer, exit.Tile))
                continue;

            var rank = Rank(place: false, shaft: exit.IsShaft, walkTiles: 0);
            if (!IsBetter(rank))
                continue;

            best = new Action(origin, exit.Tile, Place: false, Shaft: exit.IsShaft, WalkTiles: 0);
            bestRank = rank;
        }

        bool canPlace = allowPlacement && avoidStanding is null;
        if (canPlace)
        {
            var placeHereRank = Rank(place: true, shaft: false, walkTiles: 0);
            if (IsBetter(placeHereRank)
                && FindPlacementBeside(mine, farmer, origin, hasRejectedPlacement, requirePlaceable: true) is Point nearby)
            {
                best = new Action(origin, nearby, Place: true, Shaft: false, WalkTiles: 0);
                bestRank = placeHereRank;
            }
        }

        RouteMap? map = null;
        foreach (MineExit exit in exits)
        {
            if (!Allows(exit) || Stairs.IsWithinReach(farmer, exit.Tile))
                continue;

            // An exit can be used from any neighbor, even diagonally, but route steps are orthogonal.
            Point delta = exit.Tile - origin;
            int lowerBound = Math.Max(0, Math.Abs(delta.X) - 1) + Math.Max(0, Math.Abs(delta.Y) - 1);
            if (!IsBetter(Rank(place: false, shaft: exit.IsShaft, walkTiles: lowerBound)))
                continue;

            map ??= getMap();
            foreach (Point offset in Adjacent)
            {
                Point stand = exit.Tile + offset;
                if (stand == avoidStanding || map.Distance(stand) is not int walkTiles)
                    continue;

                var rank = Rank(place: false, shaft: exit.IsShaft, walkTiles);
                if (!IsBetter(rank) || isRejectedWalk(map, stand))
                    continue;

                best = new Action(stand, exit.Tile, Place: false, Shaft: exit.IsShaft, WalkTiles: walkTiles);
                bestRank = rank;
            }
        }

        if (!canPlace || !IsBetter(Rank(place: true, shaft: false, walkTiles: 0)))
            return best;

        map ??= getMap();
        // The breadth-first route map lists stands in distance order.
        foreach (Point stand in map.Tiles)
        {
            int walkTiles = map.Distance(stand)!.Value;
            if (!IsBetter(Rank(place: true, shaft: false, walkTiles)))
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

        (long EquivalentWalkTiles, int NegativeExtraFloors, bool Place, bool Jump) Rank(bool place, bool shaft, int walkTiles) =>
            DescentChoice.Rank(place, shaft ? ShaftFallLevels() : 0, walkTiles, config.StairDetourLimit, config.ShaftDetourPerFloor);

        bool IsBetter((long EquivalentWalkTiles, int NegativeExtraFloors, bool Place, bool Jump) candidate) =>
            best is null || candidate.CompareTo(bestRank) < 0;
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
