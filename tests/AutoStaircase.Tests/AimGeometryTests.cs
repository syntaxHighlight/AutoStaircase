using System.Linq;
using Xunit;

namespace AutoStaircase.Tests;

public sealed class AimGeometryTests
{
    [Fact]
    public void CursorFitsViewportAndPreservesTheShotHeadingInBothModes()
    {
        Assert.Equal((799, 200), ShotGeometry.VisibleCursor(400, 200, 1400, 200, false, 0, 0, 800, 600));
        Assert.Equal((0, 240), ShotGeometry.VisibleCursor(400, 200, 1400, 200, true, 0, 0, 800, 600));
        Assert.Equal((400, 139), ShotGeometry.VisibleCursor(400, 200, 400, 250, true, 0, 0, 800, 600));
        Assert.Null(ShotGeometry.VisibleCursor(90, 200, 800, 200, true, 0, 0, 800, 600));
        Assert.Null(ShotGeometry.VisibleCursor(400, 200, 400, 200, false, 0, 0, 800, 600));
    }

    [Fact]
    public void AimCursorUsesPureWorldCoordinatesAndEnforcesMinimumLegacyPull()
    {
        // Modern mode returns exact world target even far outside any viewport.
        Assert.Equal((2400, 200), ShotGeometry.AimCursor(400, 200, 2400, 200, legacy: false));
        // Legacy mode reflects across origin without clamping to any viewport.
        Assert.Equal((-1600, 240), ShotGeometry.AimCursor(400, 200, 2400, 200, legacy: true));
        // Close legacy target is stretched to >= 101px from pivot (400, 240).
        Assert.Equal((400, 139), ShotGeometry.AimCursor(400, 200, 400, 250, legacy: true));
        // Coincident target returns null.
        Assert.Null(ShotGeometry.AimCursor(400, 200, 400, 200, legacy: false));
        Assert.Null(ShotGeometry.AimCursor(400, 200, 400, 200, legacy: true));
    }

    [Fact]
    public void MiningAimsAtTheTargetInsteadOfRoundingToAFixedDirection()
    {
        var (x, y) = ShotGeometry.TargetPixel(10 * 64 + 32, 10 * 64 - 8, 24, 15, sample: 0);

        Assert.Equal((24 * 64 + 32, 15 * 64 + 32), (x, y));
        Assert.Equal((112, 45), ShotGeometry.Heading(x - (10 * 64 + 32), y - (10 * 64 - 8)));
    }

    [Theory]
    [InlineData(0, 640, 1, 10, 96, 656, 96, 688)]
    [InlineData(0, 640, 2, 10, 160, 656, 160, 688)]
    [InlineData(640, 0, 10, 11, 656, 736, 688, 736)]
    [InlineData(640, 0, 10, 12, 656, 800, 688, 800)]
    public void EdgeSamplesStayInTheTargetCell(int originX, int originY, int targetX, int targetY,
        int nearX, int nearY, int farX, int farY)
    {
        var first = ShotGeometry.TargetPixel(originX, originY, targetX, targetY, sample: 0);
        var nearEdge = ShotGeometry.TargetPixel(originX, originY, targetX, targetY, sample: 1);
        var farEdge = ShotGeometry.TargetPixel(originX, originY, targetX, targetY, sample: 2);

        Assert.Equal((nearX, nearY), nearEdge);
        Assert.Equal((farX, farY), farEdge);
        Assert.All(new[] { first, nearEdge, farEdge }, sample =>
            Assert.Equal((targetX, targetY), (sample.X / ShotGeometry.TileSize, sample.Y / ShotGeometry.TileSize)));
    }

    [Fact]
    public void NearVerticalRaysSampleEitherSideOfTheTarget()
    {
        Assert.Equal((656, 672), ShotGeometry.TargetPixel(672, 0, 10, 10, sample: 1));
        Assert.Equal((688, 672), ShotGeometry.TargetPixel(672, 0, 10, 10, sample: 2));
    }

    [Theory]
    [InlineData(8, 9, 0, true)]
    [InlineData(8, 10, 0, false)]
    [InlineData(24, 12, 0, true)]
    [InlineData(24, 24, 0, true)]
    [InlineData(24, 16, -16, true)]
    [InlineData(24, -24, 0, true)]
    [InlineData(24, 18, 18, false)]
    [InlineData(24, 26, 0, false)]
    [InlineData(36, 36, 0, true)]
    [InlineData(48, 31, -31, true)]
    [InlineData(48, 50, 0, false)]
    public void ShotStandingTilesUseTheConfiguredRadiusWithLaunchPadding(int rangeTiles, int deltaX, int deltaY, bool inRange) =>
        Assert.Equal(inRange, ShotGeometry.CanReachTile(deltaX, deltaY, rangeTiles));

    [Theory]
    [InlineData(8, 19, 26)]
    [InlineData(24, 19, 80)]
    [InlineData(24, 20, 76)]
    [InlineData(36, 19, 121)]
    [InlineData(48, 19, 161)]
    [InlineData(48, 20, 153)]
    public void TheLastPredictedUpdateFitsTheConfiguredPhysicalRange(int rangeTiles, float speed, int expected)
    {
        int updates = ShotGeometry.FlightUpdateLimit(rangeTiles, speed);
        int rangePixels = rangeTiles * ShotGeometry.TileSize;

        Assert.Equal(expected, updates);
        Assert.True(updates * speed <= rangePixels);
        Assert.True((updates + 1) * speed > rangePixels);
    }

    [Theory]
    [InlineData(8, 40)]
    [InlineData(24, 120)]
    [InlineData(36, 180)]
    [InlineData(48, 240)]
    public void VerySlowShotsAreStillBoundedByTheSimulationBudget(int rangeTiles, int expected) =>
        Assert.Equal(expected, ShotGeometry.FlightUpdateLimit(rangeTiles, pixelsPerUpdate: 1));

    [Theory]
    [InlineData(0.008, 1)]
    [InlineData(0.016, 1)]
    [InlineData(0.033, 1.98)]
    public void FlightTimeUsesTheObservedUpdateIntervalWithoutAssumingMoreThanSixtyUpdatesPerSecond(
        double frameSeconds, double flightSeconds) =>
        Assert.Equal(flightSeconds, ShotGeometry.FlightSeconds(60, frameSeconds), precision: 6);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ReaimAtTheSameWorldTargetFromTheActualStandingPosition(bool legacy)
    {
        const int targetX = 878;
        const int targetY = 599;
        foreach (var (originX, originY) in new[] { (100, 90), (107, 84) })
        {
            var (cursorX, cursorY) = ShotGeometry.CursorForTarget(originX, originY, targetX, targetY, legacy);
            int direction = legacy ? -1 : 1;
            int adjustedY = legacy ? cursorY - ShotGeometry.OriginLift : cursorY;

            Assert.Equal((targetX - originX, targetY - originY), (direction * (cursorX - originX), direction * (adjustedY - originY)));
        }
    }

    [Fact]
    public void CoLinearRaysShareTheirTraceButOppositeOrNearbyRaysDoNot()
    {
        Assert.Equal(ShotGeometry.Heading(80, 20), ShotGeometry.Heading(16, 4));
        Assert.NotEqual(ShotGeometry.Heading(80, 20), ShotGeometry.Heading(-80, -20));
        Assert.NotEqual(ShotGeometry.Heading(80, 20), ShotGeometry.Heading(80, 21));
        Assert.Equal((0, -1), ShotGeometry.Heading(0, -24));
        Assert.Equal((0, 0), ShotGeometry.Heading(0, 0));
    }

    [Fact]
    public void WalkingApproachesCanRepresentEverySideOfTheTarget()
    {
        var deltas = new[] { (2, 1), (1, 2), (2, -1), (1, -2), (-2, 1), (-1, 2), (-2, -1), (-1, -2) };

        Assert.Equal(Enumerable.Range(0, 8), deltas.Select(delta => ShotGeometry.ApproachSector(delta.Item1, delta.Item2)));
    }

    [Theory]
    [InlineData(0, 160, 0)]
    [InlineData(1, 160, 24)]
    [InlineData(5, 160, 24)]
    [InlineData(10, 160, 40)]
    [InlineData(40, 160, 160)]
    [InlineData(80, 160, 160)]
    [InlineData(10, 16, 16)]
    [InlineData(5, 0, 0)]
    public void DynamicTraceBudgetScalesWithTargetCountAndClampsToMax(int targetCount, int maxTraces, int expected) =>
        Assert.Equal(expected, ShotGeometry.DynamicTraceBudget(targetCount, maxTraces));

    [Fact]
    public void PixelBoundsExpansionAndIntersectionMatchRectangleSemantics()
    {
        ShotGeometry.PixelBounds bounds = default;
        bool hasBounds = false;

        ShotGeometry.ExpandBounds(ref bounds, ref hasBounds, 100, 200, 29, 29);
        Assert.True(hasBounds);
        Assert.Equal(new ShotGeometry.PixelBounds(100, 200, 129, 229), bounds);

        ShotGeometry.ExpandBounds(ref bounds, ref hasBounds, 80, 220, 29, 29);
        Assert.Equal(new ShotGeometry.PixelBounds(80, 200, 129, 249), bounds);

        // Interior overlap.
        Assert.True(ShotGeometry.Intersects(bounds, 120, 240, 150, 270));
        // Touching edges do not intersect under half-open Rectangle semantics.
        Assert.False(ShotGeometry.Intersects(bounds, 129, 200, 160, 249));
        Assert.False(ShotGeometry.Intersects(bounds, 80, 249, 129, 280));
        // Fully disjoint.
        Assert.False(ShotGeometry.Intersects(bounds, 200, 300, 240, 340));
    }
}
