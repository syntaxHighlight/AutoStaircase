using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Numerics;

namespace AutoStaircase;

internal sealed partial class TimelinePlanner
{
    // An anytime search is deterministic only when it observes the same deadline checks.
    internal Func<long> Timestamp { get; init; } = Stopwatch.GetTimestamp;

    internal const double DefaultBudgetMilliseconds = 2.0;

    private const int MaxSequenceLength = 8;
    private const int ShortlistLimit = 48;
    private const int MaxAlnsIterations = 240;
    private const int MaxStagnantIterations = 48;
    // Both routes use a ladder and share the floor transition. Placing adds one input
    // update before that interaction. Toolbar selection is priced separately.
    private const double StaircaseActionSeconds = 1d / 60;
    private const double BlastLootPullSeconds = BlastCandidateFilter.PullSeconds;
    private const double PriorityLootTieBreaker = 150.0;

    private enum PlanNodeKind
    {
        Blast,
        Pickaxe,
        Loot,
        Volcano,
        Combat
    }

    private readonly struct StoneMask : IEquatable<StoneMask>
    {
        private readonly ulong lo;
        private readonly ulong hi;
        private readonly ulong[]? extra;

        internal static StoneMask Empty => default;

        internal bool IsEmpty
        {
            get
            {
                if ((lo | hi) != 0)
                    return false;
                if (extra is null)
                    return true;
                for (int i = 0; i < extra.Length; i++)
                {
                    if (extra[i] != 0)
                        return false;
                }
                return true;
            }
        }

        private StoneMask(ulong lo, ulong hi, ulong[]? extra)
        {
            this.lo = lo;
            this.hi = hi;
            this.extra = extra;
        }

        internal static StoneMask FromIndices(int[] indices, int stoneCount)
        {
            ulong lo = 0;
            ulong hi = 0;
            ulong[]? extra = null;
            for (int i = 0; i < indices.Length; i++)
            {
                int id = indices[i];
                if ((uint)id >= (uint)stoneCount)
                    continue;

                if (id < 64)
                    lo |= 1UL << id;
                else if (id < 128)
                    hi |= 1UL << (id - 64);
                else
                {
                    int word = (id - 128) >> 6;
                    if (extra is null)
                        extra = new ulong[word + 1];
                    else if (word >= extra.Length)
                        Array.Resize(ref extra, word + 1);
                    extra[word] |= 1UL << (id & 63);
                }
            }
            return new StoneMask(lo, hi, extra);
        }

        internal static StoneMask FromSingle(int id, int stoneCount)
        {
            if ((uint)id >= (uint)stoneCount)
                return Empty;
            if (id < 64)
                return new StoneMask(1UL << id, 0, null);
            if (id < 128)
                return new StoneMask(0, 1UL << (id - 64), null);

            int word = (id - 128) >> 6;
            var extra = new ulong[word + 1];
            extra[word] = 1UL << (id & 63);
            return new StoneMask(0, 0, extra);
        }

        internal bool Contains(int id)
        {
            if (id < 0)
                return false;
            if (id < 64)
                return (lo & (1UL << id)) != 0;
            if (id < 128)
                return (hi & (1UL << (id - 64))) != 0;

            int word = (id - 128) >> 6;
            return extra is not null && word < extra.Length && (extra[word] & (1UL << (id & 63))) != 0;
        }

        internal bool Overlaps(StoneMask other)
        {
            if (((lo & other.lo) | (hi & other.hi)) != 0)
                return true;
            if (extra is null || other.extra is null)
                return false;
            int len = Math.Min(extra.Length, other.extra.Length);
            for (int i = 0; i < len; i++)
            {
                if ((extra[i] & other.extra[i]) != 0)
                    return true;
            }
            return false;
        }

        internal double UnclaimedValue(ReadOnlySpan<ulong> claimed, double[] stoneValues, out int unclaimedCount)
        {
            double total = 0.0;
            int count = 0;

            ulong claimedLo = claimed.Length > 0 ? claimed[0] : 0UL;
            ulong bits = lo & ~claimedLo;
            if (bits != 0)
            {
                count += BitOperations.PopCount(bits);
                do
                {
                    int bit = BitOperations.TrailingZeroCount(bits);
                    total += stoneValues[bit];
                    bits &= bits - 1;
                } while (bits != 0);
            }

            ulong claimedHi = claimed.Length > 1 ? claimed[1] : 0UL;
            bits = hi & ~claimedHi;
            if (bits != 0)
            {
                count += BitOperations.PopCount(bits);
                do
                {
                    int bit = BitOperations.TrailingZeroCount(bits);
                    total += stoneValues[64 + bit];
                    bits &= bits - 1;
                } while (bits != 0);
            }

            if (extra is not null)
            {
                for (int w = 0; w < extra.Length; w++)
                {
                    int wordIndex = w + 2;
                    ulong claimedWord = wordIndex < claimed.Length ? claimed[wordIndex] : 0UL;
                    bits = extra[w] & ~claimedWord;
                    if (bits != 0)
                    {
                        count += BitOperations.PopCount(bits);
                        int baseIndex = wordIndex << 6;
                        do
                        {
                            int bit = BitOperations.TrailingZeroCount(bits);
                            total += stoneValues[baseIndex + bit];
                            bits &= bits - 1;
                        } while (bits != 0);
                    }
                }
            }

            unclaimedCount = count;
            return total;
        }

        internal void OrInto(Span<ulong> claimed)
        {
            if (claimed.Length > 0)
                claimed[0] |= lo;
            if (claimed.Length > 1)
                claimed[1] |= hi;
            if (extra is not null)
            {
                int count = Math.Min(extra.Length, Math.Max(0, claimed.Length - 2));
                for (int w = 0; w < count; w++)
                    claimed[w + 2] |= extra[w];
            }
        }

        internal static bool ContainsBit(ReadOnlySpan<ulong> claimed, int id)
        {
            if (id < 0)
                return false;
            int word = id >> 6;
            return (uint)word < (uint)claimed.Length && (claimed[word] & (1UL << (id & 63))) != 0;
        }

        internal static void SetBit(Span<ulong> claimed, int id)
        {
            if (id < 0)
                return;
            int word = id >> 6;
            if ((uint)word < (uint)claimed.Length)
                claimed[word] |= 1UL << (id & 63);
        }

        public bool Equals(StoneMask other)
        {
            if (lo != other.lo || hi != other.hi)
                return false;
            if (ReferenceEquals(extra, other.extra))
                return true;
            if (extra is null || other.extra is null || extra.Length != other.extra.Length)
                return false;
            return extra.AsSpan().SequenceEqual(other.extra);
        }

        public override bool Equals(object? obj) => obj is StoneMask other && Equals(other);

        public override int GetHashCode()
        {
            if (extra is null)
                return HashCode.Combine(lo, hi);

            var hc = new HashCode();
            hc.Add(lo);
            hc.Add(hi);
            for (int i = 0; i < extra.Length; i++)
                hc.Add(extra[i]);
            return hc.ToHashCode();
        }
    }

    private readonly struct PlanNode
    {
        internal int NodeId { get; init; }
        internal PlanNodeKind Kind { get; init; }
        internal int SourceIndex { get; init; }
        internal GridPoint Center { get; init; }
        internal GridPoint Stand { get; init; }
        internal GridPoint End { get; init; }
        internal GridPoint LootCenter { get; init; }
        internal GridPoint SafeEdgeTile { get; init; }
        internal double RadiusTiles { get; init; }
        internal double BaseValue { get; init; }
        internal double BonusValue { get; init; }
        internal double UnlocksClusterValue { get; init; }
        internal int UnlockedClusterId { get; init; }
        internal int Cost { get; init; }
        internal int Damage { get; init; }
        internal int ItemTypeIndex { get; init; }
        internal int StoneIndex { get; init; }
        internal double ActionSeconds { get; init; }
        internal double FuseSeconds { get; init; }
        internal double ScatterSweepSeconds { get; init; }
        internal bool NeedsSlot { get; init; }
        internal double ExitProb { get; init; }
        internal bool GuaranteedExit { get; init; }
        internal bool CanOverlapFuse { get; init; }
        internal bool IsSlingshot { get; init; }
        internal bool IsMandatory { get; init; }
        internal bool IsPriority { get; init; }
        internal bool AdvancesMainPath { get; init; }
        internal StoneMask Mask { get; init; }
        internal int StoneCount { get; init; }
        internal double StandaloneScore { get; init; }
    }

    private readonly record struct ExitChoice(
        FloorIntent? Intent,
        GridPoint? ExitTile,
        double Score,
        bool HasExit,
        bool IsDirectExit,
        bool IsStaircase,
        bool IsExitNode);

    private struct DetonationEntry
    {
        internal double DetonateAt;
        internal GridPoint Center;
        internal double RadiusTiles;
        internal int Damage;
        internal GridPoint LootCenter;
        internal GridPoint SafeEdgeTile;
        internal double ExpectedValue;
        internal double ScatterSweepSeconds;
        internal double ExitProb;
        internal bool GuaranteedExit;
        internal bool IsInitial;
    }

    private readonly record struct EvalResult(
        bool Feasible,
        double Score,
        double ElapsedSeconds,
        int MandatorySatisfied,
        ExitChoice EndExit);

    private struct XorShift64
    {
        private ulong state;

        internal XorShift64(ulong seed)
        {
            state = seed == 0 ? 0x9E3779B97F4A7C15UL : seed;
        }

        internal ulong NextUInt64()
        {
            ulong x = state;
            x ^= x << 13;
            x ^= x >> 7;
            x ^= x << 17;
            state = x;
            return x;
        }

        internal int NextInt(int maxExclusive) => maxExclusive <= 1 ? 0 : (int)(NextUInt64() % (ulong)maxExclusive);

        internal double NextDouble() => (NextUInt64() >> 11) * (1.0 / (1UL << 53));
    }

    private readonly PlanContext reusableContext = new();
    private readonly int[] bestSeqBuf = new int[MaxSequenceLength];
    private readonly int[] committedSeqBuf = new int[MaxSequenceLength];
    private readonly int[] warmSeqBuf = new int[MaxSequenceLength];
    private readonly int[] greedySeqBuf = new int[MaxSequenceLength];
    private readonly int[] currentSeqBuf = new int[MaxSequenceLength];
    private readonly int[] workSeqBuf = new int[MaxSequenceLength];
    private readonly int[] scratchSeqBuf = new int[MaxSequenceLength];
    private readonly double[] destroyWeightsBuf = new double[3];
    private readonly double[] repairWeightsBuf = new double[3];
    private bool[] usedBuf = new bool[ShortlistLimit];

    internal TimelinePlan Plan(
        FloorSnapshot snapshot,
        ShadowPrices prices,
        IReadOnlyList<int>? previousPlannedNodeIds = null,
        double budgetMilliseconds = DefaultBudgetMilliseconds)
    {
        long startTicks = Timestamp();
        double effectiveBudgetMs = Math.Max(0.05, budgetMilliseconds);
        long deadlineTicks = startTicks + (long)(effectiveBudgetMs * Stopwatch.Frequency / 1000.0);

        PlanContext ctx = reusableContext;
        ctx.Reset(snapshot, prices, previousPlannedNodeIds);

        // Hard Rule 1: Unopened treasure chests.
        if (snapshot.Chests.Count > 0)
        {
            if (!snapshot.AutoCollectTreasure || HasManualHandoffChest(snapshot.Chests))
                return Handoff("status.treasure-unopened", ctx.BaselineExit.Score);

            ChestNode? bestChest = null;
            double bestWalk = double.PositiveInfinity;
            for (int i = 0; i < snapshot.Chests.Count; i++)
            {
                ChestNode chest = snapshot.Chests[i];
                if (ctx.Distance(snapshot.PlayerTile, chest.Stand) is double walk && walk < bestWalk)
                {
                    bestWalk = walk;
                    bestChest = chest;
                }
            }

            if (bestChest is null)
                return Handoff("status.treasure-unreachable", ctx.BaselineExit.Score);

            if (!bestChest.CanAccept && !bestChest.CanMakeRoom)
                return Handoff("status.inventory-full", ctx.BaselineExit.Score);

            var intent = new OpenChestIntent(bestChest);
            MenuTiming receipt = bestChest.ReceiptTime;
            double wait = TimeCost.Seconds(receipt.Game, receipt.Real, snapshot.TimePreference);
            return new TimelinePlan(
                intent,
                new[] { bestChest.Id },
                ctx.BaselineExit.Score + 5000.0 - (bestWalk + wait) * prices.ValuePerSecond,
                ctx.BaselineExit.Score,
                intent.IsMiningActivity);
        }

        // Hard Rule 2: Required loot that cannot fit in inventory and cannot make room.
        for (int i = 0; i < snapshot.Loot.Count; i++)
        {
            LootClusterNode loot = snapshot.Loot[i];
            if (loot.Required && !loot.CanAccept && !loot.CanMakeRoom)
                return Handoff("status.inventory-full", ctx.BaselineExit.Score);
        }

        // Build candidate action nodes for timeline scheduling.
        PlanNode[] nodes = ctx.BuildCandidates(previousPlannedNodeIds);

        // Fast path: nothing to schedule and no active blasts.
        if (nodes.Length == 0 && snapshot.ActiveBlasts.Count == 0)
        {
            if (ctx.BaselineExit.Intent is not null)
            {
                return new TimelinePlan(
                    ctx.BaselineExit.Intent,
                    Array.Empty<int>(),
                    ctx.BaselineExit.Score,
                    ctx.BaselineExit.Score,
                    ctx.BaselineExit.Intent.IsMiningActivity);
            }

            return Handoff("status.no-exit-found", double.NegativeInfinity);
        }

        // Evaluate initial feasible solutions:
        // (A) Wait/collect active blasts only (empty sequence) if active blasts exist.
        int[] bestSeq = bestSeqBuf;
        int bestLen = 0;
        EvalResult bestEval = new(false, double.NegativeInfinity, 0.0, 0, default);

        int[] committedSeq = committedSeqBuf;
        int committedLen = 0;
        EvalResult committedEval = new(false, double.NegativeInfinity, 0.0, 0, default);
        int prevPrimaryId = ctx.PreviousPrimaryNodeId;

        if (snapshot.ActiveBlasts.Count > 0)
        {
            EvalResult waitEval = ctx.EvaluateTimeline(Array.Empty<int>(), 0, nodes);
            if (waitEval.Feasible)
            {
                bestEval = waitEval;
            }
        }

        // (B) Warm start from previousPlannedNodeIds.
        if (previousPlannedNodeIds is { Count: > 0 } && nodes.Length > 0)
        {
            int warmLen = MapPreviousIds(previousPlannedNodeIds, nodes, warmSeqBuf);
            if (warmLen > 0)
            {
                EvalResult warmEval = ctx.EvaluateTimeline(warmSeqBuf, warmLen, nodes);
                TryRecordCommitted(warmSeqBuf, warmLen, warmEval, nodes, prevPrimaryId,
                    committedSeq, ref committedLen, ref committedEval);
                if (IsBetter(warmEval, bestEval))
                {
                    Array.Copy(warmSeqBuf, bestSeq, warmLen);
                    bestLen = warmLen;
                    bestEval = warmEval;
                }
                else if (!warmEval.Feasible && warmLen > 1)
                {
                    EvalResult singleWarmEval = ctx.EvaluateTimeline(warmSeqBuf, 1, nodes);
                    TryRecordCommitted(warmSeqBuf, 1, singleWarmEval, nodes, prevPrimaryId,
                        committedSeq, ref committedLen, ref committedEval);
                    if (IsBetter(singleWarmEval, bestEval))
                    {
                        bestSeq[0] = warmSeqBuf[0];
                        bestLen = 1;
                        bestEval = singleWarmEval;
                    }
                }
            }
        }

        // (C) Greedy marginal-gain construction (includes mandatory nodes first).
        // Cap greedy's optional-node phase to 40% of total budget so ALNS receives the majority of the 2ms window.
        if (nodes.Length > 0)
        {
            EnsureNodeWorkBuffers(nodes.Length);
            long greedyDeadlineTicks = startTicks + Math.Max(1L, (long)((deadlineTicks - startTicks) * 0.40));
            int greedyLen = ConstructGreedy(ctx, nodes, greedySeqBuf, usedBuf, scratchSeqBuf,
                deadlineTicks, greedyDeadlineTicks, out EvalResult greedyEval);
            TryRecordCommitted(greedySeqBuf, greedyLen, greedyEval, nodes, prevPrimaryId,
                committedSeq, ref committedLen, ref committedEval);
            if (IsBetter(greedyEval, bestEval))
            {
                Array.Copy(greedySeqBuf, bestSeq, greedyLen);
                bestLen = greedyLen;
                bestEval = greedyEval;
            }
        }

        // Anytime ALNS refinement within strict time budget.
        if (nodes.Length > 1 && Timestamp() < deadlineTicks)
        {
            RunAlns(ctx, nodes, bestSeq, ref bestLen, ref bestEval,
                committedSeq, ref committedLen, ref committedEval, deadlineTicks);
        }

        return FinalizeDecision(ctx, snapshot, prices, nodes, bestSeq, bestLen, bestEval,
            committedSeq, committedLen, committedEval, previousPlannedNodeIds);
    }

    private void EnsureNodeWorkBuffers(int nodeCount)
    {
        if (usedBuf.Length < nodeCount)
            usedBuf = new bool[nodeCount];
    }

    private static void TryRecordCommitted(
        int[] seq,
        int len,
        EvalResult eval,
        PlanNode[] nodes,
        int prevPrimaryId,
        int[] committedSeq,
        ref int committedLen,
        ref EvalResult committedEval)
    {
        if (prevPrimaryId < 0 || len <= 0 || !eval.Feasible)
            return;
        if (nodes[seq[0]].NodeId != prevPrimaryId)
            return;
        if (IsBetter(eval, committedEval))
        {
            Array.Copy(seq, committedSeq, len);
            committedLen = len;
            committedEval = eval;
        }
    }

    private static TimelinePlan FinalizeDecision(
        PlanContext ctx,
        FloorSnapshot snapshot,
        ShadowPrices prices,
        PlanNode[] nodes,
        int[] bestSeq,
        int bestLen,
        EvalResult bestEval,
        int[] committedSeq,
        int committedLen,
        EvalResult committedEval,
        IReadOnlyList<int>? previousPlannedNodeIds)
    {
        ExitChoice baseline = ctx.BaselineExit;
        bool hasDirectExit = baseline.IsDirectExit;
        bool hasMustWaitBlast = HasMustWaitActiveBlast(snapshot.ActiveBlasts);

        bool hasMandatoryWork = ctx.TotalMandatoryCount > 0 || !hasDirectExit || hasMustWaitBlast;
        bool firstIsLoot = bestLen > 0 && nodes[bestSeq[0]].Kind == PlanNodeKind.Loot;
        bool floorAlreadyCommitted = snapshot.ActiveBlasts.Count > 0
            || snapshot.BombsUsedOnFloor > 0
            || snapshot.RecentBlastSettling;

        // FloorEntryThreshold screens whether to start fresh mining on a barren floor.
        // Never charge it against already-dropped ground loot or a floor where blasts were already spent.
        double entryThreshold;
        if (floorAlreadyCommitted || firstIsLoot || hasMandatoryWork)
            entryThreshold = 0.0;
        else if (previousPlannedNodeIds is { Count: > 0 })
            entryThreshold = prices.FloorEntryThreshold * 0.25;
        else
            entryThreshold = prices.FloorEntryThreshold;

        // Stay-vs-leave decision strictly uses pure net score (never polluted by activeCommitmentBonus).
        bool stayAndAct = false;
        if (bestEval.Feasible)
        {
            if (hasMandatoryWork && (bestLen > 0 || snapshot.ActiveBlasts.Count > 0))
            {
                // If infested with staircase skip enabled, hasMandatoryWork is false; otherwise mandatory work wins.
                stayAndAct = true;
            }
            else if (baseline.Intent is null)
            {
                stayAndAct = bestLen > 0 || snapshot.ActiveBlasts.Count > 0;
            }
            else
            {
                stayAndAct = bestEval.Score > baseline.Score + entryThreshold;
            }
        }
        else if (hasMustWaitBlast)
        {
            stayAndAct = true;
        }

        if (!stayAndAct || (bestLen == 0 && snapshot.ActiveBlasts.Count == 0))
        {
            if (baseline.Intent is not null)
            {
                return new TimelinePlan(
                    baseline.Intent,
                    Array.Empty<int>(),
                    baseline.Score,
                    baseline.Score,
                    baseline.Intent.IsMiningActivity);
            }

            return Handoff("status.no-exit-found", baseline.Score);
        }

        if (bestLen == 0)
        {
            // Active blasts exist and waiting/prepositioning beats abandoning (or is mandatory via MustWait).
            int soonestIdx = 0;
            ActiveBlastNode soonest = snapshot.ActiveBlasts[0];
            for (int i = 1; i < snapshot.ActiveBlasts.Count; i++)
            {
                if (snapshot.ActiveBlasts[i].RemainingSeconds < soonest.RemainingSeconds)
                {
                    soonest = snapshot.ActiveBlasts[i];
                    soonestIdx = i;
                }
            }

            double remaining = Math.Max(0.0, soonest.RemainingSeconds);
            GridPoint? chosenEdge = SelectSafePrepositionTile(ctx, snapshot, soonestIdx);
            FloorIntent waitIntent = chosenEdge is GridPoint edge && snapshot.PlayerTile != edge
                ? new PrepositionForBlastIntent(edge, remaining)
                : new WaitForActiveBlastsIntent(remaining);

            return new TimelinePlan(
                waitIntent,
                Array.Empty<int>(),
                bestEval.Feasible ? bestEval.Score : baseline.Score,
                baseline.Score,
                waitIntent.IsMiningActivity);
        }

        // First-step debounce only: if we already decided to stay on the floor and a profitable
        // plan preserving the previous primary intent is within activeCommitmentBonus, keep it.
        int[] chosenSeq = bestSeq;
        int chosenLen = bestLen;
        EvalResult chosenEval = bestEval;
        int prevPrimaryId = ctx.PreviousPrimaryNodeId;
        if (prevPrimaryId >= 0
            && nodes[bestSeq[0]].NodeId != prevPrimaryId
            && committedLen > 0
            && committedEval.Feasible
            && committedEval.MandatorySatisfied >= bestEval.MandatorySatisfied)
        {
            bool committedValidToStay = hasMandatoryWork
                || baseline.Intent is null
                || committedEval.Score > baseline.Score + entryThreshold;
            if (committedValidToStay && bestEval.Score <= committedEval.Score + ctx.ActiveCommitmentBonus)
            {
                chosenSeq = committedSeq;
                chosenLen = committedLen;
                chosenEval = committedEval;
            }
        }

        FloorIntent primary = CreateIntentForFirstStep(snapshot, nodes, chosenSeq, chosenLen, chosenEval.EndExit);
        var plannedIds = new int[chosenLen];
        for (int i = 0; i < chosenLen; i++)
            plannedIds[i] = nodes[chosenSeq[i]].NodeId;

        return new TimelinePlan(
            primary,
            plannedIds,
            chosenEval.Score,
            baseline.Score,
            primary.IsMiningActivity);
    }

    private static GridPoint? SelectSafePrepositionTile(PlanContext ctx, FloorSnapshot snapshot, int soonestIdx)
    {
        IReadOnlyList<ActiveBlastNode> blasts = snapshot.ActiveBlasts;
        ActiveBlastNode soonest = blasts[soonestIdx];
        if (IsTileSafeFromOtherActiveBlasts(soonest.SafeEdgeTile, soonestIdx, blasts)
            && ctx.Distance(snapshot.PlayerTile, soonest.SafeEdgeTile) is not null)
        {
            return soonest.SafeEdgeTile;
        }

        // Soonest blast's SafeEdgeTile falls inside another active blast's radius (or is unreachable).
        // Pick the earliest-detonating blast whose SafeEdgeTile is reachable and outside all other blast radii.
        GridPoint? bestTile = null;
        double bestRemaining = double.PositiveInfinity;
        for (int i = 0; i < blasts.Count; i++)
        {
            if (i == soonestIdx)
                continue;

            ActiveBlastNode candidate = blasts[i];
            if (candidate.RemainingSeconds >= bestRemaining)
                continue;
            if (!IsTileSafeFromOtherActiveBlasts(candidate.SafeEdgeTile, i, blasts))
                continue;
            if (ctx.Distance(snapshot.PlayerTile, candidate.SafeEdgeTile) is null)
                continue;

            bestTile = candidate.SafeEdgeTile;
            bestRemaining = candidate.RemainingSeconds;
        }

        return bestTile;
    }

    private static bool IsInsideBlastSquare(GridPoint tile, GridPoint center, double radiusTiles) =>
        radiusTiles > 0.0 && tile.ChebyshevTo(center) < radiusTiles - 1e-6;

    private static bool IsTileSafeFromOtherActiveBlasts(
        GridPoint tile,
        int excludeIdx,
        IReadOnlyList<ActiveBlastNode> blasts)
    {
        for (int j = 0; j < blasts.Count; j++)
        {
            if (j == excludeIdx)
                continue;

            ActiveBlastNode other = blasts[j];
            if (other.RemainingSeconds <= 0.0)
                continue;
            if (IsInsideBlastSquare(tile, other.Center, other.RadiusTiles))
                return false;
        }
        return true;
    }

    private static bool SharesSweep(in PlanNode a, in PlanNode b) =>
        a.Kind == PlanNodeKind.Loot && b.Kind == PlanNodeKind.Loot
        && a.Stand == b.Stand && !a.NeedsSlot && !b.NeedsSlot;

    private static FloorIntent CreateIntentForFirstStep(
        FloorSnapshot snapshot,
        PlanNode[] nodes,
        int[] seq,
        int len,
        ExitChoice endExit)
    {
        PlanNode first = nodes[seq[0]];
        switch (first.Kind)
        {
            case PlanNodeKind.Blast:
                BlastActionNode blast = snapshot.Blasts[first.SourceIndex];
                return blast.IsSlingshot
                    ? new ShootExplosiveIntent(blast)
                    : new PlaceBombIntent(blast);

            case PlanNodeKind.Pickaxe:
                return new SwingPickaxeIntent(snapshot.Pickaxes[first.SourceIndex]);

            case PlanNodeKind.Loot:
            {
                // The runner walks to a single stand. Leave later stops in the plan
                // so an out-of-range drop cannot time out at the first stop.
                int lootRun = 1;
                while (lootRun < len && SharesSweep(first, nodes[seq[lootRun]]))
                    lootRun++;

                var ids = new int[lootRun];
                for (int i = 0; i < lootRun; i++)
                    ids[i] = nodes[seq[i]].NodeId;

                LootClusterNode loot = snapshot.Loot[first.SourceIndex];
                // Walk toward the next stand while collecting, without starting its action.
                GridPoint? lead = lootRun < len ? nodes[seq[lootRun]].Stand
                    : endExit.IsExitNode ? endExit.ExitTile : null;
                return new SweepLootIntent(loot.Tile, ids, lead);
            }

            case PlanNodeKind.Volcano:
                return new VolcanoActionIntent(snapshot.VolcanoActions[first.SourceIndex]);

            case PlanNodeKind.Combat:
                return new FightTargetIntent(snapshot.CombatTargets[first.SourceIndex]);

            default:
                return new HandoffIntent("status.no-exit-found");
        }
    }

}
