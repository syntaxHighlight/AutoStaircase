using System;
using System.Collections.Generic;

namespace AutoStaircase;

internal readonly record struct GridPoint(int X, int Y)
{
    internal double DistanceTo(GridPoint other)
    {
        long dx = (long)X - other.X;
        long dy = (long)Y - other.Y;
        return Math.Sqrt(dx * dx + dy * dy);
    }

    internal int ManhattanTo(GridPoint other) => Math.Abs(X - other.X) + Math.Abs(Y - other.Y);

    internal int ChebyshevTo(GridPoint other) => Math.Max(Math.Abs(X - other.X), Math.Abs(Y - other.Y));
}

internal enum VolcanoActionKind
{
    WaterLava,
    PressButton,
    Forage,
    ExitWarp
}

internal sealed record BlastActionNode(
    int Id,
    GridPoint Center,
    GridPoint Stand,
    GridPoint RetreatTile,
    string ItemId,
    int Cost,
    int Damage,
    double FuseSeconds,
    double ActionSeconds,
    bool IsSlingshot,
    int[] StoneIndices,
    GridPoint WeightedLootCenter,
    double ExitCreationProbability,
    bool GuaranteedExit,
    bool CanOverlapFuse,
    double BonusValue = 0.0,
    bool IsMandatory = false,
    bool CanCollect = true,
    double ScatterSweepSeconds = 0.0);

internal sealed record PickaxeActionNode(
    int Id,
    GridPoint Rock,
    GridPoint Stand,
    int Swings,
    double ActionSeconds,
    double Value,
    int StoneIndex,
    double ExitCreationProbability,
    bool GuaranteedExit,
    double UnlocksClusterValue,
    bool IsObstacleClear,
    bool IsCinderShard,
    int UnlockedClusterId = 0);

// Only competing stacks need tracking. Group keys are local to a floor snapshot.
internal readonly record struct PickupStack(int Group, int Quantity, int ExistingSpace, int Limit)
{
    internal int SlotsFor(int units) => units <= ExistingSpace ? 0 : 1 + (units - ExistingSpace - 1) / Limit;
}

internal sealed record LootClusterNode(
    int Id,
    GridPoint Tile,
    double Value,
    bool Priority,
    bool Required,
    bool Special,
    double PullSeconds,
    bool CanAccept,
    bool CanMakeRoom,
    MenuTiming Menu = default,
    MenuTiming WithRingChange = default,
    PickupStack Stack = default);

internal sealed record ChestNode(
    int Id,
    GridPoint ChestTile,
    GridPoint Stand,
    bool RequiresManualHandoff,
    bool CanAccept,
    bool CanMakeRoom,
    MenuTiming ReceiptTime = default);

internal sealed record ExitNode(
    int Id,
    GridPoint Tile,
    GridPoint Stand,
    bool IsShaft,
    double ExpectedFallLevels,
    bool SafeForHealth,
    int HealthNeeded);

internal sealed record VolcanoNode(
    int Id,
    VolcanoActionKind Kind,
    GridPoint TargetTile,
    GridPoint Stand,
    int Direction,
    int ChargeLevel,
    double ActionSeconds,
    double Value,
    bool AdvancesMainPath,
    bool RequiredForExit);

internal sealed record CombatTargetNode(
    int Id,
    GridPoint Tile,
    GridPoint ApproachTile,
    double EstimatedSeconds,
    bool Priority,
    bool RequiredToAdvance,
    double Value);

internal sealed record ActiveBlastNode(
    GridPoint Center,
    double RadiusTiles,
    double RemainingSeconds,
    int Damage,
    GridPoint ExpectedLootCenter,
    double ExpectedValue,
    GridPoint SafeEdgeTile,
    double ExitCreationProbability = 0.0,
    bool GuaranteedExit = false,
    bool MustWait = false,
    double ScatterSweepSeconds = 0.0);

internal sealed record StaircasePlacementNode(
    GridPoint Tile,
    GridPoint Stand);

internal sealed class FloorSnapshot
{
    private static readonly IReadOnlyDictionary<string, int> EmptyStock = new Dictionary<string, int>();

    public IReadOnlyList<BlastActionNode> Blasts { get; init; } = Array.Empty<BlastActionNode>();
    public IReadOnlyList<PickaxeActionNode> Pickaxes { get; init; } = Array.Empty<PickaxeActionNode>();
    public IReadOnlyList<LootClusterNode> Loot { get; init; } = Array.Empty<LootClusterNode>();
    public IReadOnlyList<ChestNode> Chests { get; init; } = Array.Empty<ChestNode>();
    public IReadOnlyList<ExitNode> Exits { get; init; } = Array.Empty<ExitNode>();
    public IReadOnlyList<VolcanoNode> VolcanoActions { get; init; } = Array.Empty<VolcanoNode>();
    public IReadOnlyList<CombatTargetNode> CombatTargets { get; init; } = Array.Empty<CombatTargetNode>();
    public IReadOnlyList<ActiveBlastNode> ActiveBlasts { get; init; } = Array.Empty<ActiveBlastNode>();
    public IReadOnlyList<StaircasePlacementNode> StaircasePlacements { get; init; } = Array.Empty<StaircasePlacementNode>();
    public double[] StoneValues { get; init; } = Array.Empty<double>();

    public MenuTiming ShaftDelay { get; init; } = VanillaActionTiming.InitialShaftDelay;
    public double StaircaseSelectionSeconds { get; init; }
    public MenuTiming RingChange { get; init; }
    public int TimePreference { get; init; }
    public int FreeSlots { get; init; }
    public bool PickupTilesResolved { get; init; }
    public GridPoint PlayerTile { get; init; }
    public double MoveTilesPerSecond { get; init; } = 5.5;
    public int Health { get; init; } = 100;
    public int MinimumRemainingHealth { get; init; } = 45;
    public double MagnetRadiusTiles { get; init; } = 2.0;
    public IReadOnlyDictionary<string, int> Stock { get; init; } = EmptyStock;
    public int MaxPendingBlasts { get; init; } = 6;
    public int RemainingFloorBlasts { get; init; } = 24;
    public int BombsUsedOnFloor { get; init; }
    public bool RecentBlastSettling { get; init; }

    public DungeonKind Dungeon { get; init; } = DungeonKind.SkullCavern;
    public int Floor { get; init; } = 1;
    public bool MustClearMonsters { get; init; }
    public bool HasExistingExit { get; init; }
    public bool AutoCollectTreasure { get; init; } = true;
    public bool SkipInfestedWithStaircase { get; init; } = true;
    public bool SearchTreasureShafts { get; init; } = true;
    public bool IsRewardFloor { get; init; }
    public bool IsInfested { get; init; }

    public Func<GridPoint, GridPoint, double?>? DistanceSecondsProvider { get; init; }

    internal int HealthMargin => Math.Max(0, Health - Math.Max(1, MinimumRemainingHealth));

    internal double? DistanceSeconds(GridPoint from, GridPoint to)
    {
        if (from == to)
            return 0.0;

        if (DistanceSecondsProvider is not null)
            return DistanceSecondsProvider(from, to);

        return from.DistanceTo(to) / Math.Max(0.1, MoveTilesPerSecond);
    }
}

internal readonly record struct BlastCandidateMeta(
    GridPoint Center,
    double RankScore,
    int StoneCount,
    bool GuaranteedExit,
    ulong StoneSetHash);

internal static class PendingCoverage
{
    internal static void Claim<T>(IReadOnlyList<T> covered, HashSet<T> reserved, List<T> newlyCovered)
    {
        newlyCovered.Clear();
        for (int i = 0; i < covered.Count; i++)
        {
            if (reserved.Add(covered[i]))
                newlyCovered.Add(covered[i]);
        }
    }
}

internal static class BlastCandidateFilter
{
    private const int SpatialBucketSize = 5;

    internal const double PullSeconds = 0.3;

    internal static double PickupNet(double value, double? walk, double magnetSlack, double valuePerSecond, double ringSeconds = 0)
    {
        if (walk is not double seconds || value <= 0)
            return 0;
        return Math.Max(0, value - (Math.Max(0, seconds - magnetSlack) + PullSeconds + ringSeconds) * valuePerSecond);
    }

    internal static double Estimate(BlastActionNode blast, double pickupNet, double walk, double retreat,
        double activeFuse, double valuePerSecond, double exitBonus)
    {
        double elapsed = walk + blast.ActionSeconds + Math.Max(retreat, blast.FuseSeconds);
        if (blast.CanOverlapFuse)
            elapsed = Math.Max(0, elapsed - activeFuse);
        return ComputeRankScore(pickupNet + blast.BonusValue, blast.Cost, elapsed, valuePerSecond,
            blast.GuaranteedExit, exitBonus);
    }

    internal static double ComputeRankScore(
        double grossValue,
        int cost,
        double walkSeconds,
        double valuePerSecond,
        bool guaranteedExit,
        double exitBonus = 5000.0)
    {
        return grossValue - cost - walkSeconds * valuePerSecond + (guaranteedExit ? exitBonus : 0.0);
    }

    internal static ulong ComputeStoneSetHash(IReadOnlyList<int> stoneIndices)
    {
        ulong hash = 0;
        for (int i = 0; i < stoneIndices.Count; i++)
        {
            ulong x = (ulong)(uint)stoneIndices[i] + 0x9E3779B97F4A7C15UL;
            x = (x ^ (x >> 30)) * 0xBF58476D1CE4E5B9UL;
            x = (x ^ (x >> 27)) * 0x94D049BB133111EBUL;
            x ^= x >> 31;
            hash ^= x;
        }
        return hash;
    }

    internal static List<int> SelectIndices(
        IReadOnlyList<BlastCandidateMeta> candidates,
        int limit,
        bool seekingExit,
        int exitReserve)
    {
        var keptOrder = new List<int>(Math.Min(limit, candidates.Count));
        if (candidates.Count == 0 || limit <= 0)
            return keptOrder;

        if (candidates.Count <= limit)
        {
            for (int i = 0; i < candidates.Count; i++)
                keptOrder.Add(i);
            return keptOrder;
        }

        var keptIndices = new HashSet<int>();
        var seenBuckets = new HashSet<long>();
        var seenStoneSets = new HashSet<ulong>();

        static long BucketKey(GridPoint p)
        {
            int bx = p.X >= 0 ? p.X / SpatialBucketSize : (p.X - SpatialBucketSize + 1) / SpatialBucketSize;
            int by = p.Y >= 0 ? p.Y / SpatialBucketSize : (p.Y - SpatialBucketSize + 1) / SpatialBucketSize;
            return ((long)bx << 32) | (uint)by;
        }

        // Pass 0: Guaranteed exit candidates first.
        for (int i = 0; i < candidates.Count && keptIndices.Count < limit; i++)
        {
            BlastCandidateMeta c = candidates[i];
            if (c.GuaranteedExit && keptIndices.Add(i))
            {
                keptOrder.Add(i);
                seenBuckets.Add(BucketKey(c.Center));
                if (c.StoneSetHash != 0)
                    seenStoneSets.Add(c.StoneSetHash);
            }
        }

        var byScore = new int[candidates.Count];
        for (int i = 0; i < byScore.Length; i++)
            byScore[i] = i;
        Array.Sort(byScore, (a, b) => candidates[b].RankScore.CompareTo(candidates[a].RankScore));

        int profitLimit = seekingExit ? Math.Max(0, limit - exitReserve) : limit;

        // Pass 1: Spatial bucket diversity — retain best representative per spatial cluster.
        for (int i = 0; i < byScore.Length && keptIndices.Count < profitLimit; i++)
        {
            int idx = byScore[i];
            if (keptIndices.Contains(idx))
                continue;
            BlastCandidateMeta c = candidates[idx];
            if (seenBuckets.Add(BucketKey(c.Center)))
            {
                keptIndices.Add(idx);
                keptOrder.Add(idx);
                if (c.StoneSetHash != 0)
                    seenStoneSets.Add(c.StoneSetHash);
            }
        }

        // Pass 2: Stone-coverage diversity — retain distinct stone-set variants.
        for (int i = 0; i < byScore.Length && keptIndices.Count < profitLimit; i++)
        {
            int idx = byScore[i];
            if (keptIndices.Contains(idx))
                continue;
            BlastCandidateMeta c = candidates[idx];
            if (c.StoneSetHash != 0 && seenStoneSets.Add(c.StoneSetHash))
            {
                keptIndices.Add(idx);
                keptOrder.Add(idx);
            }
        }

        // Pass 3: Fill remaining profit slots by rank score.
        for (int i = 0; i < byScore.Length && keptIndices.Count < profitLimit; i++)
        {
            int idx = byScore[i];
            if (keptIndices.Add(idx))
                keptOrder.Add(idx);
        }

        // Pass 4: Exit-seeking stone count reserve (prefer unseen spatial buckets first).
        if (seekingExit && keptIndices.Count < limit)
        {
            Array.Sort(byScore, (a, b) => candidates[b].StoneCount.CompareTo(candidates[a].StoneCount));
            for (int i = 0; i < byScore.Length && keptIndices.Count < limit; i++)
            {
                int idx = byScore[i];
                if (keptIndices.Contains(idx))
                    continue;
                if (seenBuckets.Add(BucketKey(candidates[idx].Center)))
                {
                    keptIndices.Add(idx);
                    keptOrder.Add(idx);
                }
            }
            for (int i = 0; i < byScore.Length && keptIndices.Count < limit; i++)
            {
                int idx = byScore[i];
                if (keptIndices.Add(idx))
                    keptOrder.Add(idx);
            }
        }

        return keptOrder;
    }
}

internal static class ObstacleClearScanner
{
    private static readonly GridPoint[] Ortho4 =
    [
        new(0, -1), new(1, 0), new(0, 1), new(-1, 0)
    ];

    internal static List<GridPoint> FindBoundaryObstacles(
        IReadOnlyDictionary<GridPoint, double> valuableStones,
        Func<GridPoint, bool> isReachable,
        Func<GridPoint, bool> isBreakableStone,
        Func<GridPoint, bool> isPassableUnreachable,
        int mapWidth,
        int mapHeight,
        double minValuableStone = 400.0,
        int maxFloodPerSeed = 16)
    {
        var result = new List<GridPoint>();
        var added = new HashSet<GridPoint>();
        var queue = new Queue<GridPoint>(maxFloodPerSeed);
        var visited = new HashSet<GridPoint>();

        bool HasReachableNeighbor(GridPoint tile)
        {
            for (int d = 0; d < Ortho4.Length; d++)
            {
                var nb = new GridPoint(tile.X + Ortho4[d].X, tile.Y + Ortho4[d].Y);
                if (isReachable(nb))
                    return true;
            }
            return false;
        }

        foreach (var (stoneTile, val) in valuableStones)
        {
            if (val < minValuableStone || HasReachableNeighbor(stoneTile))
                continue;

            queue.Clear();
            visited.Clear();
            visited.Add(stoneTile);
            queue.Enqueue(stoneTile);
            int expanded = 0;

            while (queue.Count > 0 && expanded < maxFloodPerSeed)
            {
                GridPoint cur = queue.Dequeue();
                expanded++;

                for (int d = 0; d < Ortho4.Length; d++)
                {
                    var nb = new GridPoint(cur.X + Ortho4[d].X, cur.Y + Ortho4[d].Y);
                    if ((uint)nb.X >= (uint)mapWidth || (uint)nb.Y >= (uint)mapHeight)
                        continue;
                    if (!visited.Add(nb))
                        continue;
                    if (isReachable(nb))
                        continue;

                    if (isBreakableStone(nb))
                    {
                        if (HasReachableNeighbor(nb) && added.Add(nb))
                            result.Add(nb);
                        continue;
                    }

                    if (isPassableUnreachable(nb))
                        queue.Enqueue(nb);
                }
            }
        }

        return result;
    }
}
