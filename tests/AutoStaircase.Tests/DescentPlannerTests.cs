using System.Linq;
using Xunit;

namespace AutoStaircase.Tests;

public sealed class DescentPlannerTests
{
    [Theory]
    [InlineData(20, false)]
    [InlineData(22, false)]
    [InlineData(24, false)]
    [InlineData(25, true)]
    public void PlacementCompetesWithTheActualWalkToBothActions(int ladderWalk, bool place)
    {
        Candidate ladder = new(Place: false, FallLevels: 0, Walk: ladderWalk);
        Candidate staircase = new(Place: true, FallLevels: 0, Walk: 4);

        Assert.Equal(place, Choose(20, staircase, ladder).Place);
        Assert.Equal(place, Choose(20, ladder, staircase).Place);
    }

    [Fact]
    public void FartherLaddersRemainAvailableWhenNoPlacementCanBeUsed()
    {
        Candidate ladder = new(Place: false, FallLevels: 0, Walk: 29);
        Candidate fartherLadder = new(Place: false, FallLevels: 0, Walk: 34);

        Assert.Same(ladder, Choose(20, fartherLadder, ladder));
        Assert.Same(ladder, Choose(20, ladder, fartherLadder));
    }

    [Theory]
    [InlineData(12, true)]
    [InlineData(13, true)]
    [InlineData(14, false)]
    public void PlacementWinsWhenTheWalkExceedsTheShaftsExtraDepthAndThePlacementCost(int shaftWalk, bool jump)
    {
        Candidate staircase = new(Place: true, FallLevels: 0, Walk: 0);
        Candidate shaft = new(Place: false, FallLevels: 5, Walk: shaftWalk);
        Candidate expected = jump ? shaft : staircase;

        Assert.Same(expected, Choose(5, staircase, shaft));
        Assert.Same(expected, Choose(5, shaft, staircase));
    }

    [Theory]
    [InlineData(1, 2, false)]
    [InlineData(5, 0, false)]
    [InlineData(5, 2, true)]
    public void ADetourToAShaftMustEarnItsCostAgainstAnExistingLadder(int fallLevels, int detourPerFloor, bool jump)
    {
        Candidate ladder = new(Place: false, FallLevels: 0, Walk: 2);
        Candidate shaft = new(Place: false, FallLevels: fallLevels, Walk: 6);

        Assert.Same(jump ? shaft : ladder, Choose(5, detourPerFloor, ladder, shaft));
    }

    [Fact]
    public void AOneFloorShaftHasNoAdvantageOverAnAdjacentLadder()
    {
        Candidate ladder = new(Place: false, FallLevels: 0, Walk: 0);
        Candidate shaft = new(Place: false, FallLevels: 1, Walk: 0);

        Assert.Same(ladder, Choose(5, shaft, ladder));
    }

    [Fact]
    public void AHighStaircaseCostCanStillIncludeWalking()
    {
        Candidate ladder = new(Place: false, FallLevels: 0, Walk: 25);
        Candidate staircase = new(Place: true, FallLevels: 0, Walk: 3);

        Assert.Same(ladder, Choose(int.MaxValue, staircase, ladder));
    }

    private sealed record Candidate(bool Place, int FallLevels, int Walk);

    private static Candidate Choose(int staircaseCost, params Candidate[] candidates) =>
        Choose(staircaseCost, 2, candidates);

    private static Candidate Choose(int staircaseCost, int detourPerFloor, params Candidate[] candidates) =>
        candidates.MinBy(candidate => DescentChoice.Rank(candidate.Place, candidate.FallLevels, candidate.Walk,
            staircaseCost, detourPerFloor))!;
}
