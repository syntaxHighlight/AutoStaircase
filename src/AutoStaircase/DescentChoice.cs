namespace AutoStaircase;

internal static class DescentChoice
{
    internal static (long EquivalentWalkTiles, int NegativeExtraFloors, bool Place, bool Jump) Rank(bool place, int fallLevels,
        int walkTiles, int staircaseCost, int shaftDetourPerFloor)
    {
        int extraFloors = System.Math.Max(0, fallLevels - 1);
        long cost = walkTiles + (place ? (long)staircaseCost : 0) - (long)extraFloors * shaftDetourPerFloor;
        return (cost, -extraFloors, place, fallLevels > 0);
    }
}
