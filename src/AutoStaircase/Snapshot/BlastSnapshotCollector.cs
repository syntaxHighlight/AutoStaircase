using System;
using System.Collections.Generic;
using Microsoft.Xna.Framework;
using StardewModdingAPI;
using StardewValley;
using StardewValley.Locations;
using StardewValley.Monsters;
using StardewValley.Objects;
using StardewValley.Tools;
using StardewObject = StardewValley.Object;

namespace AutoStaircase;

internal sealed partial class SnapshotBuilder
{
    private List<ActiveBlastNode> BuildActiveBlasts(
        SnapshotInput input,
        RouteMap routes,
        Rectangle retreatBaseBox,
        Mining.StoneDropEvaluator dropEvaluator,
        Func<Point, Point?> pickupStand,
        double singleStoneExitProb,
        Func<Point, bool>? guaranteedExitPred,
        bool searchingTreasureShaft,
        double magnetRadiusTiles,
        double moveTilesPerSecond)
    {
        var active = input.ActiveBlasts;
        if (active.Count == 0)
            return [];

        var result = new List<ActiveBlastNode>(active.Count);
        Farmer farmer = input.Farmer;
        ModConfig config = input.Config;

        int totalPendingDamage = 0;
        bool hasUndetonated = false;
        for (int i = 0; i < active.Count; i++)
        {
            if (!active[i].HasDetonated)
            {
                hasUndetonated = true;
                totalPendingDamage += active[i].PotentialDamage(farmer);
            }
        }
        bool canTankAll = config.AllowTankBombs
            && DecisionRules.CanAcceptDamage(farmer.health, totalPendingDamage, config.MinimumBombHealth);

        // Single-pass shared safe tile collection when avoiding undetonated active blasts.
        bool builtSharedSafeTiles = false;

        for (int i = 0; i < active.Count; i++)
        {
            Mining.Pending pending = active[i];
            double remaining = Math.Max(0.0, pending.OverlapSeconds);
            int damage = pending.PotentialDamage(farmer);

            // A confirmed miss releases its stones immediately, even during marker settlement.
            PendingCoverage.Claim(pending.Missed ? Array.Empty<Point>() : pending.CoveredStones,
                reservedStones, pendingCoverage);
            Mining.EvaluateCoveredStones(
                input.Mine,
                dropEvaluator,
                pendingCoverage,
                guaranteedExitPred,
                out double expectedValue,
                out double sumX,
                out double sumY,
                out int liveCoveredStones,
                out bool guaranteedExit);

            Point lootCenter = expectedValue > 0.0
                ? new Point((int)Math.Round(sumX / expectedValue), (int)Math.Round(sumY / expectedValue))
                : pending.Center;

            if (expectedValue > 0 && pickupStand(lootCenter) is Point pickup)
                lootCenter = pickup;

            double exitProb = singleStoneExitProb > 0.0 && liveCoveredStones > 0
                ? 1.0 - Math.Pow(1.0 - singleStoneExitProb, liveCoveredStones)
                : 0.0;
            bool mustWait = pending.IsMummyBlast || pending.IsObstacleBlast || searchingTreasureShaft;

            bool canTankThis = pending.HasDetonated
                || (!pending.RequiresRetreat && (damage == 0 || canTankAll));

            Point safeEdge;
            if (!hasUndetonated || (canTankThis && (active.Count == 1 || canTankAll)))
            {
                // No undetonated blast needs avoidance for this target: search locally around lootCenter first.
                safeEdge = FindLocalSafeEdgeTile(routes, farmer.TilePoint, retreatBaseBox, active, pending, lootCenter, canTankThis);
            }
            else if (!canTankThis)
            {
                // Avoids all undetonated blasts: share a single pass over routes.Tiles across all non-tankable blasts.
                if (!builtSharedSafeTiles)
                {
                    CollectAllSafeTiles(routes, retreatBaseBox, active, safeEdgeTilesBuffer);
                    builtSharedSafeTiles = true;
                }
                safeEdge = PickNearestSafeTile(routes, farmer.TilePoint, safeEdgeTilesBuffer, lootCenter);
            }
            else
            {
                safeEdge = FindLocalSafeEdgeTile(routes, farmer.TilePoint, retreatBaseBox, active, pending, lootCenter, canTankThis);
            }

            double scatterSec = 0.0;
            if (expectedValue > 0.0 && pendingCoverage.Count > 1)
            {
                int minX = int.MaxValue, maxX = int.MinValue, minY = int.MaxValue, maxY = int.MinValue;
                for (int c = 0; c < pendingCoverage.Count; c++)
                {
                    Point st = pendingCoverage[c];
                    if (st.X < minX) minX = st.X;
                    if (st.X > maxX) maxX = st.X;
                    if (st.Y < minY) minY = st.Y;
                    if (st.Y > maxY) maxY = st.Y;
                }
                if (minX <= maxX)
                    scatterSec = BlastGeometry.EstimateScatterSweepSeconds(Math.Max(maxX - minX, maxY - minY), magnetRadiusTiles, moveTilesPerSecond);
            }

            result.Add(new ActiveBlastNode(
                ToGrid(pending.Center),
                pending.Radius > 0 ? pending.Radius + 1.0 : 0.0,
                remaining,
                canTankThis ? 0 : damage,
                ToGrid(lootCenter),
                expectedValue,
                ToGrid(safeEdge),
                ExitCreationProbability: exitProb,
                GuaranteedExit: guaranteedExit,
                MustWait: mustWait,
                ScatterSweepSeconds: scatterSec));
        }

        return result;
    }

    private static bool IsSafeFromActiveBlasts(
        Rectangle retreatBaseBox,
        Point tile,
        IReadOnlyList<Mining.Pending> allActive,
        Mining.Pending? ignoredBlast)
    {
        for (int i = 0; i < allActive.Count; i++)
        {
            Mining.Pending b = allActive[i];
            if (b.HasDetonated || ReferenceEquals(b, ignoredBlast))
                continue;
            if (!BlastGeometry.IsOutsideBlastDamage(retreatBaseBox, tile, b.DamageArea)
                || (b.SecondaryDamageArea is Rectangle alt && !BlastGeometry.IsOutsideBlastDamage(retreatBaseBox, tile, alt)))
                return false;
        }
        return true;
    }

    private static void CollectAllSafeTiles(
        RouteMap routes,
        Rectangle retreatBaseBox,
        IReadOnlyList<Mining.Pending> allActive,
        List<Point> output)
    {
        output.Clear();
        foreach (Point tile in routes.Tiles)
        {
            if (routes.OriginNeedsDeparture && tile == routes.Origin)
                continue;
            if (IsSafeFromActiveBlasts(retreatBaseBox, tile, allActive, ignoredBlast: null))
                output.Add(tile);
        }
    }

    private static Point PickNearestSafeTile(
        RouteMap routes,
        Point fallbackTile,
        List<Point> safeTiles,
        Point lootCenter)
    {
        Point best = fallbackTile;
        int bestLootDistSq = int.MaxValue;
        int bestWalk = int.MaxValue;
        bool foundSafe = false;

        for (int i = 0; i < safeTiles.Count; i++)
        {
            Point tile = safeTiles[i];
            int dx = tile.X - lootCenter.X;
            int dy = tile.Y - lootCenter.Y;
            int lootDistSq = dx * dx + dy * dy;
            if (foundSafe && lootDistSq > bestLootDistSq)
                continue;

            int walk = routes.Distance(tile) ?? int.MaxValue;
            if (!foundSafe || lootDistSq < bestLootDistSq || walk < bestWalk)
            {
                foundSafe = true;
                best = tile;
                bestLootDistSq = lootDistSq;
                bestWalk = walk;
            }
        }

        return best;
    }

    private static Point FindLocalSafeEdgeTile(
        RouteMap routes,
        Point farmerTile,
        Rectangle retreatBaseBox,
        IReadOnlyList<Mining.Pending> allActive,
        Mining.Pending targetBlast,
        Point lootCenter,
        bool canTankTarget)
    {
        Mining.Pending? ignored = canTankTarget ? targetBlast : null;
        const int localRadius = 6;
        Point best = farmerTile;
        int bestLootDistSq = int.MaxValue;
        int bestWalk = int.MaxValue;
        bool foundSafe = false;

        for (int dy = -localRadius; dy <= localRadius; dy++)
        {
            int dySq = dy * dy;
            for (int dx = -localRadius; dx <= localRadius; dx++)
            {
                int lootDistSq = dx * dx + dySq;
                if (foundSafe && lootDistSq > bestLootDistSq)
                    continue;

                Point tile = new(lootCenter.X + dx, lootCenter.Y + dy);
                if (routes.OriginNeedsDeparture && tile == routes.Origin)
                    continue;
                if (routes.Distance(tile) is not int walk)
                    continue;
                if (!IsSafeFromActiveBlasts(retreatBaseBox, tile, allActive, ignored))
                    continue;

                if (!foundSafe || lootDistSq < bestLootDistSq || walk < bestWalk)
                {
                    foundSafe = true;
                    best = tile;
                    bestLootDistSq = lootDistSq;
                    bestWalk = walk;
                }
            }
        }

        if (foundSafe)
            return best;

        // Fallback to full scan only if no safe tile exists within localRadius of lootCenter.
        foreach (Point tile in routes.Tiles)
        {
            if (routes.OriginNeedsDeparture && tile == routes.Origin)
                continue;
            if (!IsSafeFromActiveBlasts(retreatBaseBox, tile, allActive, ignored))
                continue;

            int dx = tile.X - lootCenter.X;
            int dy = tile.Y - lootCenter.Y;
            int lootDistSq = dx * dx + dy * dy;
            if (foundSafe && lootDistSq > bestLootDistSq)
                continue;

            int walk = routes.Distance(tile) ?? int.MaxValue;
            if (!foundSafe || lootDistSq < bestLootDistSq || walk < bestWalk)
            {
                foundSafe = true;
                best = tile;
                bestLootDistSq = lootDistSq;
                bestWalk = walk;
            }
        }

        return best;
    }

    private void CollectStaircasePlacements(
        MineShaft shaft,
        Farmer farmer,
        RouteMap routes,
        Func<Point, bool> isRejectedStand,
        Func<Point, bool> isRejectedPlacement,
        List<StaircasePlacementNode> output)
    {
        const int maxPlacements = 12;
        var seenBuckets = new HashSet<long>();

        static long StairBucketKey(Point p) => ((long)(p.X >> 3) << 32) | (uint)(p.Y >> 3);

        // Prefer tiles reachable from the current position first for immediate baseline exit.
        Point farmerTile = farmer.TilePoint;
        if (!isRejectedStand(farmerTile) && FindPlacementBeside(shaft, farmer, farmerTile, isRejectedPlacement) is Point localTile)
        {
            output.Add(new StaircasePlacementNode(ToGrid(localTile), ToGrid(farmerTile)));
            seenBuckets.Add(StairBucketKey(farmerTile));
        }

        // Also sample spatially distributed placements across reachable regions so remote clusters
        // are not penalized with a fake return trip back to the initial tile.
        foreach (Point stand in routes.Tiles)
        {
            if (isRejectedStand(stand))
                continue;
            if (routes.Distance(stand) is null)
                continue;

            long bucket = StairBucketKey(stand);
            if (output.Count > 0 && seenBuckets.Contains(bucket))
                continue;

            if (FindPlacementBeside(shaft, farmer, stand, isRejectedPlacement) is Point tile)
            {
                output.Add(new StaircasePlacementNode(ToGrid(tile), ToGrid(stand)));
                seenBuckets.Add(bucket);
                if (output.Count >= maxPlacements)
                    return;
            }
        }
    }

    internal static Point? FindPlacementBeside(MineShaft mine, Farmer farmer, Point stand, Func<Point, bool>? isRejected = null)
    {
        // Check orthogonal neighbors first, then diagonals, then stand itself (staircase can be placed under or adjacent).
        for (int i = 0; i < Adjacent8.Length; i++)
        {
            Point tile = stand + Adjacent8[i];
            if (isRejected?.Invoke(tile) == true)
                continue;
            if (IsValidPlacementFrom(mine, farmer, stand, tile))
                return tile;
        }

        if (isRejected?.Invoke(stand) != true && IsValidPlacementFrom(mine, farmer, stand, stand))
            return stand;

        return null;
    }

    private static bool IsValidPlacementFrom(MineShaft mine, Farmer farmer, Point stand, Point tile)
    {
        if (!Stairs.IsCandidateTile(mine, tile))
            return false;

        if (stand == farmer.TilePoint)
            return Stairs.CanPlace(mine, farmer, tile);

        // Ensure tile is within Chebyshev radius 1 of stand and not blocked by temporary objects/warps.
        return Math.Abs(tile.X - stand.X) <= 1 && Math.Abs(tile.Y - stand.Y) <= 1;
    }

    private void CollectPlacedBlastCandidates(
        SnapshotInput input,
        RouteMap routes,
        Mining.InventoryStock inventoryStock,
        BlastGeometry.StoneGrid stoneGrid,
        int mapWidth,
        int mapHeight,
        int effectiveHealth,
        double singleStoneExitProb,
        Func<Point, bool>? guaranteedExitPred,
        bool seekingExit,
        double magnetRadiusTiles,
        double moveTilesPerSecond,
        Func<BlastActionNode, double, double, (BlastActionNode Node, double Score)> rankBlast,
        List<BlastActionNode> output)
    {
        GameLocation mine = input.Mine;
        Farmer farmer = input.Farmer;
        ModConfig config = input.Config;
        if (!Mining.CanPlaceBomb(mine, farmer))
            return;

        StardewObject? sampleBomb = inventoryStock.FirstPlacedBomb;
        if (sampleBomb is null)
            return;

        int gridSize = mapWidth * mapHeight;
        bool hasOccupied = Mining.BuildOccupiedGrid(mine, mapWidth, mapHeight, ref occupiedGridBuffer);
        if (placeableMaskBuffer.Length < gridSize)
            placeableMaskBuffer = new bool[gridSize];
        Mining.BuildPlaceableCenters(mine, routes, mapWidth, mapHeight,
            input.ActiveBlasts, input.IsRejectedStand,
            hasOccupied ? occupiedGridBuffer : null, placeableMaskBuffer, sampleBomb, placeableCentersBuffer);
        if (placeableCentersBuffer.Count == 0)
            return;

        var rawCandidates = new List<(Point Center, Point Stand, Point? Retreat, string ItemId, int ItemCode, int Radius, int Cost, int EffectiveDamage, double PlacementSeconds, double GrossValue, Point LootCenter, double ExitProb, bool GuaranteedExit, bool CanOverlap, double WalkSeconds)>(64);
        var candidateMetas = new List<BlastCandidateMeta>(64);
        Span<(Point Stand, int Distance)> validStands = stackalloc (Point, int)[Mining.PlacementOffsets.Length];
        bool hasActiveBlasts = input.ActiveBlasts.Count > 0;

        for (int b = 0; b < Mining.BlastTypes.Length; b++)
        {
            var (itemId, radius) = Mining.BlastTypes[b];
            if (itemId == Mining.ExplosiveAmmo)
                continue;

            int stock = inventoryStock.GetBombCount(itemId, out StardewObject? bomb);
            if (stock <= 0 || bomb is null)
                continue;

            int cost = (int)Math.Round(config.BombCost(itemId) * input.ExplosiveCostMultiplier);
            double placementSeconds = 0.18 + ToolControls.SelectionSeconds(farmer, bomb);
            int damage = Mining.BlastDamage(farmer, radius);
            bool canTank = (damage == 0) || (config.AllowTankBombs
                && DecisionRules.CanAcceptDamage(effectiveHealth, damage, config.MinimumBombHealth));
            Point[] offsets = BlastGeometry.BlastOffsets(radius);
            int itemCode = itemId == Mining.CherryBombId ? 1 : itemId == Mining.BombId ? 2 : 3;

            for (int i = 0; i < placeableCentersBuffer.Count; i++)
            {
                Point center = placeableCentersBuffer[i];
                if (!stoneGrid.TryCollectCovered(center, radius, offsets, mapHeight, coveredIndexBuffer,
                    out double grossValue, out double sumX, out double sumY, guaranteedExitPred, out bool guaranteedExit))
                    continue;

                int coveredCount = coveredIndexBuffer.Count;
                if (!seekingExit && !guaranteedExit && grossValue < cost * 0.35)
                    continue;
                if (seekingExit && !guaranteedExit && grossValue <= 0.0 && coveredCount < 3)
                    continue;

                int standCount = Mining.CollectSortedStands(routes, center, int.MaxValue, input.IsRejectedStand, validStands);
                if (standCount == 0)
                    continue;

                double exitProb = singleStoneExitProb > 0.0
                    ? 1.0 - Math.Pow(1.0 - singleStoneExitProb, coveredCount)
                    : 0.0;

                int added = 0;
                Point firstStand = default;
                ulong stoneSetHash = 0;
                Point lootCenter = default;

                for (int s = 0; s < standCount && added < 2; s++)
                {
                    var (stand, dist) = validStands[s];
                    if (added > 0 && Mining.SameApproach(firstStand, stand))
                        continue;

                    if (hasActiveBlasts && !Mining.IsSafeFromPending(farmer, stand, input.ActiveBlasts))
                        continue;

                    Point? retreat = null;
                    int effectiveDamage;
                    bool canOverlap;

                    if (canTank)
                    {
                        effectiveDamage = damage;
                        canOverlap = true;
                    }
                    else
                    {
                        retreat = Mining.FindRetreat(routes, farmer, stand, center, radius);
                        if (retreat is null)
                            continue;
                        effectiveDamage = 0;
                        canOverlap = false;
                    }

                    // Pre-filter with zero int[] / BlastActionNode allocation and cheap Euclidean score.
                    if (stoneSetHash == 0)
                    {
                        stoneSetHash = BlastCandidateFilter.ComputeStoneSetHash(coveredIndexBuffer);
                        lootCenter = grossValue > 0.0
                            ? new Point((int)Math.Round(sumX / grossValue), (int)Math.Round(sumY / grossValue))
                            : center;
                    }

                    double walkSec = dist / moveTilesPerSecond;
                    Point retreatTile = retreat ?? stand;
                    double estRetreat = retreat.HasValue ? ToGrid(stand).DistanceTo(ToGrid(retreatTile)) / moveTilesPerSecond : 0.0;
                    double estPickup = grossValue > 0.0 ? ToGrid(retreatTile).DistanceTo(ToGrid(lootCenter)) / moveTilesPerSecond : 0.0;
                    double approxScore = grossValue - cost - (walkSec + placementSeconds + estRetreat + estPickup) * input.ValuePerSecond
                        + (guaranteedExit ? 5000.0 : exitProb * (seekingExit ? Math.Max(500.0, input.ValuePerSecond * 10.0) : 0.0));

                    rawCandidates.Add((center, stand, retreat, itemId, itemCode, radius, cost, effectiveDamage,
                        placementSeconds, grossValue, lootCenter, exitProb, guaranteedExit, canOverlap, walkSec));
                    candidateMetas.Add(new BlastCandidateMeta(
                        ToGrid(center),
                        approxScore,
                        coveredCount,
                        guaranteedExit,
                        stoneSetHash));
                    firstStand = stand;
                    added++;
                }
            }
        }

        if (rawCandidates.Count == 0)
            return;

        // Pre-filter to top MaxPlacedBlastCandidates with spatial-bucket and stone-set diversity before allocating int[] or calling DistanceSeconds.
        List<int> keptOrder = BlastCandidateFilter.SelectIndices(
            candidateMetas,
            MaxPlacedBlastCandidates,
            seekingExit,
            exitReserve: 8);

        for (int i = 0; i < keptOrder.Count; i++)
        {
            var e = rawCandidates[keptOrder[i]];
            Point[] keptOffsets = BlastGeometry.BlastOffsets(e.Radius);
            if (!stoneGrid.TryCollectCovered(e.Center, e.Radius, keptOffsets, mapHeight, coveredIndexBuffer,
                out _, out _, out _, out int scatterSpanTiles, guaranteedExitPred, out _))
                continue;

            int[] indices = coveredIndexBuffer.ToArray();
            double scatterSec = BlastGeometry.EstimateScatterSweepSeconds(scatterSpanTiles, magnetRadiusTiles, moveTilesPerSecond);
            var node = new BlastActionNode(
                Id: 0,
                ToGrid(e.Center),
                ToGrid(e.Stand),
                ToGrid(e.Retreat ?? e.Stand),
                e.ItemId,
                e.Cost,
                e.EffectiveDamage,
                Mining.BombFuseSeconds,
                ActionSeconds: e.PlacementSeconds,
                IsSlingshot: false,
                indices,
                ToGrid(e.LootCenter),
                e.ExitProb,
                e.GuaranteedExit,
                e.CanOverlap,
                ScatterSweepSeconds: scatterSec);

            (node, _) = rankBlast(node, e.GrossValue, e.WalkSeconds);
            if (!node.CanCollect && !seekingExit && !e.GuaranteedExit)
                continue;
            bool isFindExit = seekingExit && (!node.CanCollect || e.GrossValue < e.Cost);
            int id = AllocateId(MakeBlastId(e.Center, e.Stand, e.ItemCode));
            output.Add(node with { Id = id });
            bindings.Blasts[id] = new BlastBinding(new Mining.Candidate(e.Stand, e.Center, e.Retreat, e.ItemId), isFindExit);
        }
    }

    private void CollectSlingshotCandidates(
        SnapshotInput input,
        Slingshot shotTool,
        RouteMap routes,
        Dictionary<Point, double> allBreakableStones,
        BlastGeometry.StoneGrid stoneGrid,
        Rectangle retreatBaseBox,
        int effectiveHealth,
        double singleStoneExitProb,
        Func<Point, bool>? guaranteedExitPred,
        bool seekingExit,
        double magnetRadiusTiles,
        double moveTilesPerSecond,
        Func<BlastActionNode, double, double, (BlastActionNode Node, double Score)> rankBlast,
        List<BlastActionNode> output)
    {
        Farmer farmer = input.Farmer;
        ModConfig config = input.Config;
        int cost = (int)Math.Round(config.BombCost(Mining.ExplosiveAmmo) * input.ExplosiveCostMultiplier);
        double minUsefulValue = (!seekingExit && guaranteedExitPred is null) ? cost * 0.35 : 0.0;
        if (minUsefulValue > 0.0)
        {
            double floorValue = 0.0;
            foreach (double value in allBreakableStones.Values)
            {
                if (value > 0.0)
                {
                    floorValue += value;
                    if (floorValue >= minUsefulValue)
                        break;
                }
            }
            if (floorValue < minUsefulValue)
                return;
        }

        List<ExplosiveShotPlanner.ShotCandidate> shots = ExplosiveShotPlanner.FindShotCandidates(
            input.Mine,
            farmer,
            shotTool,
            routes,
            allBreakableStones,
            stoneGrid,
            Mining.ExplosiveAmmoRadius,
            SlingshotFire.RangeTiles,
            maxWalk: int.MaxValue,
            isRejectedStand: input.IsRejectedStand,
            reservedStones: reservedStones,
            includeExitOnlyShots: seekingExit,
            maxApproachesPerImpact: 2,
            minUsefulValue: minUsefulValue);

        if (shots.Count == 0)
            return;

        int fullDamage = Mining.BlastDamage(farmer, Mining.ExplosiveAmmoRadius);
        double actionSec = Mining.ShotActionSeconds(farmer, shotTool, config);
        bool hasActiveBlasts = input.ActiveBlasts.Count > 0;

        var rawCandidates = new List<(BlastActionNode Node, Mining.Candidate Cand, bool IsFindExit)>(shots.Count);
        var candidateMetas = new List<BlastCandidateMeta>(shots.Count);

        for (int i = 0; i < shots.Count; i++)
        {
            ExplosiveShotPlanner.ShotCandidate shot = shots[i];
            if (hasActiveBlasts && (Mining.IsPendingCenter(input.ActiveBlasts, shot.Center)
                || !Mining.IsSafeFromPending(farmer, shot.Stand, input.ActiveBlasts)))
                continue;

            int selfDamage = ExplosiveShotPlanner.ConservativeDamageAtTile(
                retreatBaseBox, shot.Stand, shot.Impact, Mining.ExplosiveAmmoRadius, fullDamage);

            if (selfDamage > 0 && (!config.AllowTankBombs
                || !DecisionRules.CanAcceptDamage(effectiveHealth, selfDamage, config.MinimumBombHealth)))
                continue;

            double grossValue = 0.0;
            double sumX = 0.0;
            double sumY = 0.0;
            int minValX = int.MaxValue, maxValX = int.MinValue, minValY = int.MaxValue, maxValY = int.MinValue;
            bool guaranteedExit = false;
            coveredIndexBuffer.Clear();

            for (int c = 0; c < shot.Stones.Length; c++)
            {
                Point st = shot.Stones[c];
                int sIdx = stoneGrid.GetStoneIndex(st.X, st.Y);
                if (sIdx >= 0)
                {
                    coveredIndexBuffer.Add(sIdx);
                    double val = stoneGrid.GetStoneValue(sIdx);
                    if (val > 0.0)
                    {
                        grossValue += val;
                        sumX += st.X * val;
                        sumY += st.Y * val;
                        if (st.X < minValX) minValX = st.X;
                        if (st.X > maxValX) maxValX = st.X;
                        if (st.Y < minValY) minValY = st.Y;
                        if (st.Y > maxValY) maxValY = st.Y;
                    }
                }
                if (!guaranteedExit && guaranteedExitPred is not null && guaranteedExitPred(st))
                    guaranteedExit = true;
            }

            if (!seekingExit && !guaranteedExit && grossValue < cost * 0.35)
                continue;

            int stoneCount = coveredIndexBuffer.Count;
            if (stoneCount == 0)
                continue;
            double exitProb = singleStoneExitProb > 0.0 && stoneCount > 0
                ? 1.0 - Math.Pow(1.0 - singleStoneExitProb, stoneCount)
                : 0.0;

            Point lootCenter = grossValue > 0.0
                ? new Point((int)Math.Round(sumX / grossValue), (int)Math.Round(sumY / grossValue))
                : shot.Center;

            int[] finalIndices = coveredIndexBuffer.Count > 0 ? coveredIndexBuffer.ToArray() : Array.Empty<int>();
            int scatterSpanTiles = minValX <= maxValX ? Math.Max(maxValX - minValX, maxValY - minValY) : 0;
            double scatterSec = BlastGeometry.EstimateScatterSweepSeconds(scatterSpanTiles, magnetRadiusTiles, moveTilesPerSecond);

            double fuseSec = shot.FlightUpdates * ExplosiveShotPlanner.FixedFrameSeconds;

            var node = new BlastActionNode(
                Id: 0,
                ToGrid(shot.Center),
                ToGrid(shot.Stand),
                ToGrid(shot.Stand),
                Mining.ExplosiveAmmo,
                cost,
                selfDamage,
                fuseSec,
                actionSec,
                IsSlingshot: true,
                finalIndices,
                ToGrid(lootCenter),
                exitProb,
                guaranteedExit,
                CanOverlapFuse: true,
                ScatterSweepSeconds: scatterSec);

            var cand = new Mining.Candidate(shot.Stand, shot.Center, Retreat: null, Mining.ExplosiveAmmo,
                ShotTarget: shot.Aim, ShootingTool: shotTool, Impact: shot.Impact, ShotStones: shot.Stones);
            (node, double rankScore) = rankBlast(node, grossValue, shot.Distance / moveTilesPerSecond);
            if (!node.CanCollect && !seekingExit && !guaranteedExit)
                continue;
            bool isFindExit = seekingExit && (!node.CanCollect || grossValue < cost);
            rawCandidates.Add((node, cand, isFindExit));
            candidateMetas.Add(new BlastCandidateMeta(
                ToGrid(shot.Center),
                rankScore,
                stoneCount,
                guaranteedExit,
                BlastCandidateFilter.ComputeStoneSetHash(finalIndices)));
        }

        if (rawCandidates.Count == 0)
            return;

        List<int> keptOrder = BlastCandidateFilter.SelectIndices(
            candidateMetas,
            MaxSlingshotCandidates,
            seekingExit,
            exitReserve: 6);

        for (int i = 0; i < keptOrder.Count; i++)
        {
            var entry = rawCandidates[keptOrder[i]];
            int id = AllocateId(MakeBlastId(entry.Cand.Center, entry.Cand.Stand, itemCode: 4));
            BlastActionNode finalNode = entry.Node with { Id = id };
            output.Add(finalNode);
            bindings.Blasts[id] = new BlastBinding(entry.Cand, entry.IsFindExit);
        }
    }

    private void CollectDownedMummyBlasts(
        SnapshotInput input,
        RouteMap routes,
        int planningHealth,
        Slingshot? shotTool,
        bool required,
        List<BlastActionNode> output)
    {
        var characters = input.Mine.characters;
        for (int i = 0; i < characters.Count; i++)
        {
            if (characters[i] is not Mummy { Health: > 0, IsInvisible: false } mummy || mummy.reviveTimer.Value <= 0)
                continue;
            if (!DecisionRules.ShouldFinishMummy(required, FloorCombat.Priority(mummy, input.Config) > 0,
                input.AttemptedMonsters.Contains(mummy), input.ActiveBlasts.Count))
                continue;

            if (Mining.PlanMummyBlast(input.Mine, input.Farmer, routes, input.Config, mummy, planningHealth, shotTool) is not { } cand)
                continue;

            bool isShot = cand.ItemId == Mining.ExplosiveAmmo;
            int cost = input.Config.BombCost(cand.ItemId);
            int damage = cand.EstimatedDamage(input.Farmer);
            int id = AllocateId(MakeBlastId(cand.Center, cand.Stand, itemCode: 9));

            output.Add(new BlastActionNode(
                id,
                ToGrid(cand.Center),
                ToGrid(cand.Stand),
                ToGrid(cand.Retreat ?? cand.Stand),
                cand.ItemId,
                cost,
                damage,
                cand.Impact?.FlightUpdates * ExplosiveShotPlanner.FixedFrameSeconds ?? Mining.BombFuseSeconds,
                ActionSeconds: isShot
                    ? Mining.ShotActionSeconds(input.Farmer, cand.ShootingTool!, input.Config)
                    : 0.18 + ToolControls.SelectionSeconds(input.Farmer, Mining.FindBomb(input.Farmer, cand.ItemId)),
                IsSlingshot: isShot,
                StoneIndices: Array.Empty<int>(),
                ToGrid(cand.Center),
                ExitCreationProbability: 0.0,
                GuaranteedExit: false,
                CanOverlapFuse: isShot || cand.Retreat is null,
                BonusValue: required ? 0 : 3500.0,
                IsMandatory: required));
            bindings.Blasts[id] = new BlastBinding(cand, IsFindExit: false);
            break;
        }
    }
}
