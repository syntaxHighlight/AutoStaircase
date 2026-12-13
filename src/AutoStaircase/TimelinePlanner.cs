using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Numerics;

namespace AutoStaircase;

internal sealed class TimelinePlanner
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
        internal int Cost { get; init; }
        internal int Damage { get; init; }
        internal int ItemTypeIndex { get; init; }
        internal int StoneIndex { get; init; }
        internal double ActionSeconds { get; init; }
        internal double FuseSeconds { get; init; }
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
        bool firstIsPriorityLoot = bestLen > 0
            && nodes[bestSeq[0]].Kind == PlanNodeKind.Loot
            && nodes[bestSeq[0]].IsPriority;

        // Hysteresis when already executing a plan on this floor to avoid tick-to-tick chatter.
        double entryThreshold;
        if (snapshot.ActiveBlasts.Count > 0 || firstIsPriorityLoot || hasMandatoryWork)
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
            if (other.RadiusTiles > 0.0 && tile.DistanceTo(other.Center) < other.RadiusTiles - 1e-6)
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
                bool moveThroughToExit = lootRun == len && endExit.IsExitNode && endExit.ExitTile.HasValue;
                return new SweepLootIntent(
                    loot.Tile,
                    ids,
                    moveThroughToExit,
                    moveThroughToExit ? endExit.ExitTile : null);
            }

            case PlanNodeKind.Volcano:
                return new VolcanoActionIntent(snapshot.VolcanoActions[first.SourceIndex]);

            case PlanNodeKind.Combat:
                return new FightTargetIntent(snapshot.CombatTargets[first.SourceIndex]);

            default:
                return new HandoffIntent("status.no-exit-found");
        }
    }

    private int ConstructGreedy(
        PlanContext ctx,
        PlanNode[] nodes,
        int[] seq,
        bool[] used,
        int[] scratch,
        long deadlineTicks,
        long greedyDeadlineTicks,
        out EvalResult bestEval)
    {
        int len = 0;
        Array.Clear(used, 0, nodes.Length);
        bestEval = ctx.EvaluateTimeline(seq, 0, nodes);
        int evals = 0;
        bool timedOut = false;

        // Phase 1: insert mandatory nodes first in best feasible position (uses full deadlineTicks).
        for (int pass = 0; pass < nodes.Length && len < MaxSequenceLength && !timedOut; pass++)
        {
            int bestNode = -1;
            int bestPos = -1;
            EvalResult candidateBest = new(false, double.NegativeInfinity, 0.0, 0, default);

            for (int i = 0; i < nodes.Length && !timedOut; i++)
            {
                if (used[i] || !nodes[i].IsMandatory)
                    continue;

                for (int pos = 0; pos <= len; pos++)
                {
                    if ((++evals & 15) == 0 && Timestamp() >= deadlineTicks)
                    {
                        timedOut = true;
                        break;
                    }

                    InsertInto(seq, len, pos, i, scratch);
                    EvalResult eval = ctx.EvaluateTimeline(scratch, len + 1, nodes);
                    if (IsBetter(eval, candidateBest))
                    {
                        candidateBest = eval;
                        bestNode = i;
                        bestPos = pos;
                    }
                }
            }

            if (bestNode < 0)
                break;

            InsertInPlace(seq, ref len, bestPos, bestNode);
            used[bestNode] = true;
            bestEval = candidateBest;
        }

        // Phase 2: greedily add best marginal deltaScore improvement (no double time penalty;
        // EvalResult.Score already accounts for -t * ValuePerSecond). Bounded to greedyDeadlineTicks
        // so ALNS keeps the majority of the 2ms planning budget.
        while (len < MaxSequenceLength && !timedOut)
        {
            int bestNode = -1;
            int bestPos = -1;
            double bestDelta = 0.0;
            EvalResult bestAfter = bestEval;

            for (int i = 0; i < nodes.Length && !timedOut; i++)
            {
                if (used[i])
                    continue;

                for (int pos = 0; pos <= len; pos++)
                {
                    if ((++evals & 15) == 0 && len > 0 && Timestamp() >= greedyDeadlineTicks)
                    {
                        timedOut = true;
                        break;
                    }

                    InsertInto(seq, len, pos, i, scratch);
                    EvalResult eval = ctx.EvaluateTimeline(scratch, len + 1, nodes);
                    if (!eval.Feasible)
                        continue;

                    double deltaScore = bestEval.Feasible
                        ? eval.Score - bestEval.Score
                        : (double.IsFinite(ctx.BaselineExit.Score) ? eval.Score - ctx.BaselineExit.Score : eval.Score);
                    if (deltaScore <= 0.0 && (bestEval.Feasible || len > 0))
                        continue;

                    if (bestNode < 0
                        || deltaScore > bestDelta
                        || (deltaScore == bestDelta && IsBetter(eval, bestAfter)))
                    {
                        bestNode = i;
                        bestPos = pos;
                        bestDelta = deltaScore;
                        bestAfter = eval;
                    }
                }
            }

            if (bestNode < 0)
                break;

            InsertInPlace(seq, ref len, bestPos, bestNode);
            used[bestNode] = true;
            bestEval = bestAfter;
        }

        return len;
    }

    private void RunAlns(
        PlanContext ctx,
        PlanNode[] nodes,
        int[] bestSeq,
        ref int bestLen,
        ref EvalResult bestEval,
        int[] committedSeq,
        ref int committedLen,
        ref EvalResult committedEval,
        long deadlineTicks)
    {
        ulong seed = HashSeed(ctx.Snapshot, nodes.Length);
        var rng = new XorShift64(seed);

        int[] currentSeq = currentSeqBuf;
        Array.Copy(bestSeq, currentSeq, bestLen);
        int currentLen = bestLen;
        EvalResult currentEval = bestEval;

        int[] workSeq = workSeqBuf;
        int[] scratch = scratchSeqBuf;
        bool[] inWork = usedBuf;
        int prevPrimaryId = ctx.PreviousPrimaryNodeId;

        // Adaptive weights for 3 destroy operators and 3 repair operators (with exponential decay).
        double[] destroyWeights = destroyWeightsBuf;
        double[] repairWeights = repairWeightsBuf;
        destroyWeights[0] = 1.0;
        destroyWeights[1] = 1.0;
        destroyWeights[2] = 1.0;
        repairWeights[0] = 1.0;
        repairWeights[1] = 1.0;
        repairWeights[2] = 1.0;

        double temperature = Math.Max(50.0, Math.Abs(bestEval.Feasible ? bestEval.Score : 500.0) * 0.08);
        int stagnant = 0;

        for (int iter = 0; iter < MaxAlnsIterations && stagnant < MaxStagnantIterations; iter++)
        {
            if (Timestamp() >= deadlineTicks)
                break;

            Array.Copy(currentSeq, workSeq, currentLen);
            int workLen = currentLen;

            int destroyOp = PickWeighted(destroyWeights, ref rng);
            int repairOp = PickWeighted(repairWeights, ref rng);

            // Destroy step
            int removedSeedNode = -1;
            if (workLen > 0)
            {
                switch (destroyOp)
                {
                    case 0:
                        removedSeedNode = DestroyWorstMarginal(ctx, nodes, workSeq, ref workLen, scratch);
                        break;
                    case 1:
                        removedSeedNode = DestroyRandom(nodes, workSeq, ref workLen, ref rng);
                        break;
                    default:
                        removedSeedNode = DestroyOverlapOrRelated(nodes, workSeq, ref workLen, ref rng);
                        break;
                }
            }

            // Repair step
            Array.Clear(inWork, 0, nodes.Length);
            for (int i = 0; i < workLen; i++)
                inWork[workSeq[i]] = true;

            // Diversification for short sequences: periodically tabu the primary removed node during repair
            // so ALNS explores alternative combinations instead of spinning by removing and re-inserting the same node.
            bool tabuRemoved = removedSeedNode >= 0
                && !nodes[removedSeedNode].IsMandatory
                && nodes.Length > currentLen
                && (currentLen <= 2 ? (iter & 1) == 0 : rng.NextDouble() < 0.35);
            if (tabuRemoved)
                inWork[removedSeedNode] = true;

            EvalResult workEval = ctx.EvaluateTimeline(workSeq, workLen, nodes);
            switch (repairOp)
            {
                case 0:
                    RepairRegret2(ctx, nodes, workSeq, ref workLen, inWork, scratch, deadlineTicks, ref workEval);
                    break;
                case 1:
                    RepairGreedyInsert(ctx, nodes, workSeq, ref workLen, inWork, scratch, deadlineTicks, ref workEval);
                    break;
                default:
                    RepairGreedyInsert(ctx, nodes, workSeq, ref workLen, inWork, scratch, deadlineTicks, ref workEval);
                    if (workLen >= 2 && Timestamp() < deadlineTicks)
                        LocalRelocateAndSwap(ctx, nodes, workSeq, workLen, scratch, deadlineTicks, ref workEval);
                    break;
            }

            if (workLen >= 2 && repairOp != 2 && (iter & 3) == 1 && Timestamp() < deadlineTicks)
                LocalRelocateAndSwap(ctx, nodes, workSeq, workLen, scratch, deadlineTicks, ref workEval);

            TryRecordCommitted(workSeq, workLen, workEval, nodes, prevPrimaryId,
                committedSeq, ref committedLen, ref committedEval);

            // Decay operator weights each iteration so stale early winners do not dominate forever.
            for (int w = 0; w < destroyWeights.Length; w++)
                destroyWeights[w] = Math.Max(0.2, destroyWeights[w] * 0.985);
            for (int w = 0; w < repairWeights.Length; w++)
                repairWeights[w] = Math.Max(0.2, repairWeights[w] * 0.985);

            if (IsBetter(workEval, bestEval))
            {
                Array.Copy(workSeq, bestSeq, workLen);
                bestLen = workLen;
                bestEval = workEval;
                Array.Copy(workSeq, currentSeq, workLen);
                currentLen = workLen;
                currentEval = workEval;
                destroyWeights[destroyOp] = Math.Min(10.0, destroyWeights[destroyOp] + 0.6);
                repairWeights[repairOp] = Math.Min(10.0, repairWeights[repairOp] + 0.6);
                stagnant = 0;
            }
            else if (workEval.Feasible
                && workEval.MandatorySatisfied >= currentEval.MandatorySatisfied
                && (!currentEval.Feasible
                    || workEval.Score >= currentEval.Score
                    || rng.NextDouble() < Math.Exp((workEval.Score - currentEval.Score) / Math.Max(1.0, temperature))))
            {
                bool improvedCurrent = currentEval.Feasible && workEval.Score > currentEval.Score;
                Array.Copy(workSeq, currentSeq, workLen);
                currentLen = workLen;
                currentEval = workEval;
                if (improvedCurrent)
                {
                    destroyWeights[destroyOp] = Math.Min(10.0, destroyWeights[destroyOp] + 0.2);
                    repairWeights[repairOp] = Math.Min(10.0, repairWeights[repairOp] + 0.2);
                }
                stagnant++;
            }
            else
            {
                stagnant++;
            }

            temperature *= 0.965;
        }
    }

    private static int DestroyWorstMarginal(
        PlanContext ctx,
        PlanNode[] nodes,
        int[] seq,
        ref int len,
        int[] scratch)
    {
        if (len <= 0)
            return -1;

        int worstPos = -1;
        double bestAfterScore = double.NegativeInfinity;

        for (int i = 0; i < len; i++)
        {
            if (nodes[seq[i]].IsMandatory)
                continue;

            RemoveAtCopy(seq, len, i, scratch);
            EvalResult eval = ctx.EvaluateTimeline(scratch, len - 1, nodes);
            double score = eval.Feasible ? eval.Score : double.NegativeInfinity;
            if (worstPos < 0 || score > bestAfterScore)
            {
                worstPos = i;
                bestAfterScore = score;
            }
        }

        if (worstPos < 0)
            return -1;

        int removedNode = seq[worstPos];
        RemoveAtInPlace(seq, ref len, worstPos);
        return removedNode;
    }

    private static int DestroyRandom(PlanNode[] nodes, int[] seq, ref int len, ref XorShift64 rng)
    {
        int toRemove = len >= 4 ? 2 : 1;
        int firstRemoved = -1;
        for (int r = 0; r < toRemove && len > 0; r++)
        {
            int pos = rng.NextInt(len);
            if (nodes[seq[pos]].IsMandatory)
            {
                int alt = -1;
                for (int i = 0; i < len; i++)
                {
                    if (!nodes[seq[i]].IsMandatory)
                    {
                        alt = i;
                        break;
                    }
                }
                if (alt < 0)
                    return firstRemoved;
                pos = alt;
            }
            if (firstRemoved < 0)
                firstRemoved = seq[pos];
            RemoveAtInPlace(seq, ref len, pos);
        }
        return firstRemoved;
    }

    private static int DestroyOverlapOrRelated(PlanNode[] nodes, int[] seq, ref int len, ref XorShift64 rng)
    {
        if (len <= 0)
            return -1;

        // Pick a non-mandatory seed node, preferring a node with a stone mask (blast/pickaxe).
        int maskCount = 0;
        for (int i = 0; i < len; i++)
        {
            if (!nodes[seq[i]].IsMandatory && !nodes[seq[i]].Mask.IsEmpty)
                maskCount++;
        }

        int seedPos = -1;
        if (maskCount > 0)
        {
            int pick = rng.NextInt(maskCount);
            for (int i = 0; i < len; i++)
            {
                if (!nodes[seq[i]].IsMandatory && !nodes[seq[i]].Mask.IsEmpty)
                {
                    if (pick-- == 0)
                    {
                        seedPos = i;
                        break;
                    }
                }
            }
        }
        else
        {
            return DestroyRandom(nodes, seq, ref len, ref rng);
        }

        if (seedPos < 0)
            return -1;

        int seedNodeIdx = seq[seedPos];
        PlanNode seedNode = nodes[seedNodeIdx];
        RemoveAtInPlace(seq, ref len, seedPos);

        // Remove related nodes whose stone masks overlap with the seed (or are spatially adjacent),
        // enabling repair to swap an entire conflicting cluster for an alternative explosive/order.
        int maxExtraRemove = Math.Max(1, len / 2);
        int extraRemoved = 0;
        for (int i = len - 1; i >= 0 && extraRemoved < maxExtraRemove; i--)
        {
            PlanNode candidate = nodes[seq[i]];
            if (candidate.IsMandatory)
                continue;

            bool related = (!seedNode.Mask.IsEmpty && !candidate.Mask.IsEmpty && seedNode.Mask.Overlaps(candidate.Mask))
                || seedNode.Stand.DistanceTo(candidate.Stand) <= 4.0;
            if (related)
            {
                RemoveAtInPlace(seq, ref len, i);
                extraRemoved++;
            }
        }

        return seedNodeIdx;
    }

    private void RepairRegret2(
        PlanContext ctx,
        PlanNode[] nodes,
        int[] seq,
        ref int len,
        bool[] inWork,
        int[] scratch,
        long deadlineTicks,
        ref EvalResult currentEval)
    {
        int evals = 0;
        bool timedOut = false;

        while (len < MaxSequenceLength && !timedOut)
        {
            int chosenNode = -1;
            int chosenPos = -1;
            double chosenPriority = double.NegativeInfinity;
            EvalResult chosenEval = currentEval;

            for (int i = 0; i < nodes.Length && !timedOut; i++)
            {
                if (inWork[i])
                    continue;

                double best1 = double.NegativeInfinity;
                double best2 = double.NegativeInfinity;
                int best1Pos = -1;
                EvalResult best1Eval = default;

                for (int pos = 0; pos <= len; pos++)
                {
                    if ((++evals & 15) == 0 && Timestamp() >= deadlineTicks)
                    {
                        timedOut = true;
                        break;
                    }

                    InsertInto(seq, len, pos, i, scratch);
                    EvalResult eval = ctx.EvaluateTimeline(scratch, len + 1, nodes);
                    if (!eval.Feasible)
                        continue;

                    if (eval.Score > best1)
                    {
                        best2 = best1;
                        best1 = eval.Score;
                        best1Pos = pos;
                        best1Eval = eval;
                    }
                    else if (eval.Score > best2)
                    {
                        best2 = eval.Score;
                    }
                }

                if (timedOut || best1Pos < 0)
                    continue;

                bool hasBaseline = currentEval.Feasible || double.IsFinite(ctx.BaselineExit.Score);
                double baseScore = currentEval.Feasible ? currentEval.Score : (hasBaseline ? ctx.BaselineExit.Score : 0.0);
                double gain = best1 - baseScore;
                if (!nodes[i].IsMandatory && hasBaseline && gain <= 0.0)
                    continue;

                double regret = double.IsNegativeInfinity(best2) ? gain : (best1 - best2);
                double priority = (nodes[i].IsMandatory ? 1e9 : 0.0) + gain + 0.5 * regret;
                if (priority > chosenPriority)
                {
                    chosenPriority = priority;
                    chosenNode = i;
                    chosenPos = best1Pos;
                    chosenEval = best1Eval;
                }
            }

            if (chosenNode < 0)
                break;

            InsertInPlace(seq, ref len, chosenPos, chosenNode);
            inWork[chosenNode] = true;
            currentEval = chosenEval;
        }
    }

    private void RepairGreedyInsert(
        PlanContext ctx,
        PlanNode[] nodes,
        int[] seq,
        ref int len,
        bool[] inWork,
        int[] scratch,
        long deadlineTicks,
        ref EvalResult currentEval)
    {
        int evals = 0;
        bool timedOut = false;

        while (len < MaxSequenceLength && !timedOut)
        {
            int bestNode = -1;
            int bestPos = -1;
            EvalResult bestAfter = currentEval;

            for (int i = 0; i < nodes.Length && !timedOut; i++)
            {
                if (inWork[i])
                    continue;

                for (int pos = 0; pos <= len; pos++)
                {
                    if ((++evals & 15) == 0 && Timestamp() >= deadlineTicks)
                    {
                        timedOut = true;
                        break;
                    }

                    InsertInto(seq, len, pos, i, scratch);
                    EvalResult eval = ctx.EvaluateTimeline(scratch, len + 1, nodes);
                    if (!eval.Feasible)
                        continue;

                    if (nodes[i].IsMandatory)
                    {
                        if (bestNode < 0 || !nodes[bestNode].IsMandatory || eval.Score > bestAfter.Score)
                        {
                            bestNode = i;
                            bestPos = pos;
                            bestAfter = eval;
                        }
                    }
                    else if (bestNode < 0 || !nodes[bestNode].IsMandatory)
                    {
                        bool hasBaseline = currentEval.Feasible || double.IsFinite(ctx.BaselineExit.Score);
                        double baseScore = currentEval.Feasible ? currentEval.Score : (hasBaseline ? ctx.BaselineExit.Score : 0.0);
                        if ((!hasBaseline || eval.Score > baseScore) && (bestNode < 0 || eval.Score > bestAfter.Score))
                        {
                            bestNode = i;
                            bestPos = pos;
                            bestAfter = eval;
                        }
                    }
                }
            }

            if (bestNode < 0)
                break;

            InsertInPlace(seq, ref len, bestPos, bestNode);
            inWork[bestNode] = true;
            currentEval = bestAfter;
        }
    }

    private void LocalRelocateAndSwap(
        PlanContext ctx,
        PlanNode[] nodes,
        int[] seq,
        int len,
        int[] scratch,
        long deadlineTicks,
        ref EvalResult currentEval)
    {
        if (len < 2)
            return;

        int evals = 0;
        bool improved = true;
        int passes = 0;
        while (improved && passes++ < 3)
        {
            improved = false;

            // 1. Relocate: move element at i to position j.
            for (int i = 0; i < len; i++)
            {
                for (int j = 0; j < len; j++)
                {
                    if (i == j)
                        continue;
                    if ((++evals & 15) == 0 && Timestamp() >= deadlineTicks)
                        return;

                    int moved = seq[i];
                    if (i < j)
                    {
                        for (int k = 0; k < i; k++)
                            scratch[k] = seq[k];
                        for (int k = i; k < j; k++)
                            scratch[k] = seq[k + 1];
                        scratch[j] = moved;
                        for (int k = j + 1; k < len; k++)
                            scratch[k] = seq[k];
                    }
                    else
                    {
                        for (int k = 0; k < j; k++)
                            scratch[k] = seq[k];
                        scratch[j] = moved;
                        for (int k = j; k < i; k++)
                            scratch[k + 1] = seq[k];
                        for (int k = i + 1; k < len; k++)
                            scratch[k] = seq[k];
                    }

                    EvalResult eval = ctx.EvaluateTimeline(scratch, len, nodes);
                    if (IsBetter(eval, currentEval))
                    {
                        Array.Copy(scratch, seq, len);
                        currentEval = eval;
                        improved = true;
                    }
                }
            }

            // 2. Non-adjacent Swap (adjacent swap is already covered by Relocate).
            for (int i = 0; i < len - 2; i++)
            {
                for (int j = i + 2; j < len; j++)
                {
                    if ((++evals & 15) == 0 && Timestamp() >= deadlineTicks)
                        return;

                    Array.Copy(seq, scratch, len);
                    (scratch[i], scratch[j]) = (scratch[j], scratch[i]);

                    EvalResult eval = ctx.EvaluateTimeline(scratch, len, nodes);
                    if (IsBetter(eval, currentEval))
                    {
                        Array.Copy(scratch, seq, len);
                        currentEval = eval;
                        improved = true;
                    }
                }
            }
        }
    }

    private static bool IsBetter(EvalResult candidate, EvalResult current)
    {
        if (!candidate.Feasible)
            return false;
        if (!current.Feasible)
            return true;
        if (candidate.MandatorySatisfied != current.MandatorySatisfied)
            return candidate.MandatorySatisfied > current.MandatorySatisfied;
        if (candidate.Score != current.Score)
            return candidate.Score > current.Score;
        return candidate.ElapsedSeconds < current.ElapsedSeconds;
    }

    private static int MapPreviousIds(IReadOnlyList<int> prevIds, PlanNode[] nodes, int[] dest)
    {
        int len = 0;
        for (int p = 0; p < prevIds.Count && len < dest.Length; p++)
        {
            int targetId = prevIds[p];
            for (int i = 0; i < nodes.Length; i++)
            {
                if (nodes[i].NodeId != targetId)
                    continue;

                bool duplicate = false;
                for (int k = 0; k < len; k++)
                {
                    if (dest[k] == i)
                    {
                        duplicate = true;
                        break;
                    }
                }
                if (!duplicate)
                    dest[len++] = i;
                break;
            }
        }
        return len;
    }

    private static int PickWeighted(double[] weights, ref XorShift64 rng)
    {
        double total = 0.0;
        for (int i = 0; i < weights.Length; i++)
            total += weights[i];
        double pick = rng.NextDouble() * total;
        double acc = 0.0;
        for (int i = 0; i < weights.Length; i++)
        {
            acc += weights[i];
            if (pick <= acc)
                return i;
        }
        return weights.Length - 1;
    }

    private static ulong HashSeed(FloorSnapshot snapshot, int nodeCount)
    {
        // Deliberately exclude per-tile PlayerTile coordinates so walking tile-by-tile does not
        // scramble ALNS tie-breaking and cause cross-frame plan jitter.
        ulong h = 14695981039346656037UL;
        Mix(ref h, (ulong)snapshot.Floor);
        Mix(ref h, (ulong)snapshot.Dungeon);
        Mix(ref h, (ulong)nodeCount);
        Mix(ref h, (ulong)snapshot.StoneValues.Length);
        Mix(ref h, (ulong)snapshot.ActiveBlasts.Count);
        return h;

        static void Mix(ref ulong hash, ulong v)
        {
            hash ^= v;
            hash *= 1099511628211UL;
        }
    }

    private static void InsertInto(int[] src, int len, int pos, int value, int[] dest)
    {
        for (int i = 0; i < pos; i++)
            dest[i] = src[i];
        dest[pos] = value;
        for (int i = pos; i < len; i++)
            dest[i + 1] = src[i];
    }

    private static void InsertInPlace(int[] arr, ref int len, int pos, int value)
    {
        for (int i = len; i > pos; i--)
            arr[i] = arr[i - 1];
        arr[pos] = value;
        len++;
    }

    private static void RemoveAtCopy(int[] src, int len, int pos, int[] dest)
    {
        for (int i = 0; i < pos; i++)
            dest[i] = src[i];
        for (int i = pos + 1; i < len; i++)
            dest[i - 1] = src[i];
    }

    private static void RemoveAtInPlace(int[] arr, ref int len, int pos)
    {
        for (int i = pos + 1; i < len; i++)
            arr[i - 1] = arr[i];
        len--;
    }

    private static bool HasManualHandoffChest(IReadOnlyList<ChestNode> chests)
    {
        for (int i = 0; i < chests.Count; i++)
        {
            if (chests[i].RequiresManualHandoff)
                return true;
        }
        return false;
    }

    private static bool HasMustWaitActiveBlast(IReadOnlyList<ActiveBlastNode> activeBlasts)
    {
        for (int i = 0; i < activeBlasts.Count; i++)
        {
            if (activeBlasts[i].MustWait)
                return true;
        }
        return false;
    }

    private static TimelinePlan Handoff(string reasonKey, double baselineExitScore)
    {
        var intent = new HandoffIntent(reasonKey);
        return new TimelinePlan(intent, Array.Empty<int>(), baselineExitScore, baselineExitScore, false);
    }

    private sealed class PlanContext
    {
        private enum BestExitKind : byte
        {
            None,
            Exit,
            Staircase,
            Volcano
        }

        private readonly Dictionary<(GridPoint A, GridPoint B), double?> distCache = new();
        private readonly Dictionary<GridPoint, ExitChoice> exitCache = new();
        private readonly Dictionary<string, int> itemTypeMap = new(StringComparer.Ordinal);
        private readonly List<int> stockLimits = new();
        private readonly List<PlanNode> allNodesBuf = new(64);
        private readonly List<PlanNode> keptNodesBuf = new(ShortlistLimit);
        private readonly HashSet<int> keptIndexBuf = new();
        private readonly HashSet<int> prevIdSetBuf = new();
        private readonly List<int> remainingIdxBuf = new(64);
        private readonly HashSet<(StoneMask Mask, bool IsSlingshot)> seenMasksBuf = new();
        private DetonationEntry[] detBuffer = new DetonationEntry[16];
        private ulong[] claimedOverflowBuf = Array.Empty<ulong>();
        private int[] usedStockOverflowBuf = Array.Empty<int>();
        private bool[] detSettledOverflowBuf = Array.Empty<bool>();
        private double magnetSlackSeconds;
        private bool pickupRingsSelected;
        private double ringSeconds;
        private double shaftDelaySeconds;
        private double pausedSeconds;
        private double exitCreationBonus;
        private double activeCommitmentBonus;
        private int previousPrimaryNodeId;
        private bool canSkipInfested;

        internal FloorSnapshot Snapshot { get; private set; } = null!;
        internal ShadowPrices Prices { get; private set; }
        internal ExitChoice BaselineExit { get; private set; }
        internal int TotalMandatoryCount { get; private set; }
        internal double ActiveCommitmentBonus => activeCommitmentBonus;
        internal int PreviousPrimaryNodeId => previousPrimaryNodeId;

        internal void Reset(FloorSnapshot snapshot, ShadowPrices prices, IReadOnlyList<int>? previousPlannedNodeIds)
        {
            distCache.Clear();
            exitCache.Clear();
            itemTypeMap.Clear();
            stockLimits.Clear();

            Snapshot = snapshot;
            Prices = prices;
            TotalMandatoryCount = 0;
            previousPrimaryNodeId = previousPlannedNodeIds is { Count: > 0 } ? previousPlannedNodeIds[0] : -1;
            activeCommitmentBonus = previousPrimaryNodeId >= 0
                ? Math.Max(120.0, prices.ValuePerSecond * 1.25)
                : 0.0;
            shaftDelaySeconds = TimeCost.Seconds(snapshot.ShaftDelay.Game, snapshot.ShaftDelay.Real, snapshot.TimePreference);
            ringSeconds = TimeCost.Seconds(snapshot.RingChange.Game, snapshot.RingChange.Real, snapshot.TimePreference);
            magnetSlackSeconds = snapshot.PickupTilesResolved ? 0 : (snapshot.MagnetRadiusTiles * 0.75) / Math.Max(1.0, snapshot.MoveTilesPerSecond);
            canSkipInfested = snapshot.IsInfested
                && snapshot.SkipInfestedWithStaircase
                && snapshot.Dungeon != DungeonKind.Volcano
                && snapshot.StaircasePlacements.Count > 0;

            int neededDet = snapshot.ActiveBlasts.Count + MaxSequenceLength + 2;
            if (detBuffer.Length < neededDet)
                detBuffer = new DetonationEntry[neededDet];

            BaselineExit = EvaluateExitFrom(snapshot.PlayerTile, materializeIntent: true);
            exitCreationBonus = ComputeExitCreationBonus(snapshot, prices);
        }

        private static (GridPoint A, GridPoint B) NormalizePair(GridPoint from, GridPoint to) =>
            from.X < to.X || (from.X == to.X && from.Y <= to.Y)
                ? (from, to)
                : (to, from);

        internal double? Distance(GridPoint from, GridPoint to)
        {
            if (from == to)
                return 0.0;

            var key = NormalizePair(from, to);
            if (distCache.TryGetValue(key, out double? cached))
                return cached;

            double? computed = Snapshot.DistanceSeconds(from, to);
            distCache[key] = computed;
            return computed;
        }

        internal ExitChoice EvaluateExitFrom(GridPoint pos, bool materializeIntent = false)
        {
            if (exitCache.TryGetValue(pos, out ExitChoice cached) && (!materializeIntent || !cached.HasExit || cached.Intent is not null))
                return cached;

            BestExitKind bestKind = BestExitKind.None;
            ExitNode? bestExitNode = null;
            StaircasePlacementNode? bestStairNode = null;
            VolcanoNode? bestVolcanoNode = null;
            GridPoint? bestExitTile = null;
            double bestScore = double.NegativeInfinity;
            bool bestIsDirect = false;
            bool bestIsStair = false;
            bool bestIsExitNode = false;

            // 1. Existing exits (ladders, safe shafts, volcano exit warps).
            for (int i = 0; i < Snapshot.Exits.Count; i++)
            {
                ExitNode exit = Snapshot.Exits[i];
                if (exit.IsShaft && !exit.SafeForHealth)
                    continue;
                if (Distance(pos, exit.Stand) is not double walk)
                    continue;

                double fallLevels = exit.ExpectedFallLevels > 0.0 ? exit.ExpectedFallLevels : 1.0;
                double extraFloors = Math.Max(0.0, fallLevels - 1.0);
                double delay = exit.IsShaft ? shaftDelaySeconds : 0;
                double score = extraFloors * Prices.ExtraFloorBonus - (walk + delay) * Prices.ValuePerSecond;

                if (!bestIsDirect || score > bestScore)
                {
                    bestKind = BestExitKind.Exit;
                    bestExitNode = exit;
                    bestStairNode = null;
                    bestVolcanoNode = null;
                    bestExitTile = exit.Stand;
                    bestScore = score;
                    bestIsDirect = true;
                    bestIsStair = false;
                    bestIsExitNode = true;
                }
            }

            // 2. Backpack staircases (Skull Cavern & Mines).
            if (Snapshot.Dungeon != DungeonKind.Volcano && Snapshot.StaircasePlacements.Count > 0)
            {
                StaircasePlacementNode? bestStair = null;
                double bestStairWalk = double.PositiveInfinity;
                for (int i = 0; i < Snapshot.StaircasePlacements.Count; i++)
                {
                    StaircasePlacementNode p = Snapshot.StaircasePlacements[i];
                    if (Distance(pos, p.Stand) is double walk && walk < bestStairWalk)
                    {
                        bestStairWalk = walk;
                        bestStair = p;
                    }
                }

                if (bestStair is not null)
                {
                    // At remote sequence endpoints, a staircase can be placed locally near pos rather than
                    // walking back to an initial-position placement sample.
                    double remoteWalkCap = 1.0 / Math.Max(1.0, Snapshot.MoveTilesPerSecond);
                    double effectiveStairWalk = pos == Snapshot.PlayerTile
                        ? bestStairWalk
                        : Math.Min(bestStairWalk, remoteWalkCap);
                    double score = -(effectiveStairWalk + StaircaseActionSeconds + Snapshot.StaircaseSelectionSeconds) * Prices.ValuePerSecond
                        - Prices.StaircaseShadowCost;
                    if (!bestIsDirect || score > bestScore)
                    {
                        bestKind = BestExitKind.Staircase;
                        bestExitNode = null;
                        bestStairNode = bestStair;
                        bestVolcanoNode = null;
                        bestExitTile = bestStair.Stand;
                        bestScore = score;
                        bestIsDirect = true;
                        bestIsStair = true;
                        bestIsExitNode = false;
                    }
                }
            }

            // 3. Volcano exit warp or mandatory main-path progression (button / watering lava).
            if (Snapshot.Dungeon == DungeonKind.Volcano && Snapshot.VolcanoActions.Count > 0)
            {
                for (int i = 0; i < Snapshot.VolcanoActions.Count; i++)
                {
                    VolcanoNode action = Snapshot.VolcanoActions[i];
                    if (action.Kind == VolcanoActionKind.ExitWarp)
                    {
                        if (Distance(pos, action.Stand) is not double walk)
                            continue;
                        double score = action.Value - (walk + action.ActionSeconds) * Prices.ValuePerSecond;
                        if (!bestIsDirect || score > bestScore)
                        {
                            bestKind = BestExitKind.Volcano;
                            bestExitNode = null;
                            bestStairNode = null;
                            bestVolcanoNode = action;
                            bestExitTile = action.Stand;
                            bestScore = score;
                            bestIsDirect = true;
                            bestIsStair = false;
                            bestIsExitNode = true;
                        }
                    }
                    else if (!bestIsDirect && (action.RequiredForExit || action.AdvancesMainPath))
                    {
                        if (Distance(pos, action.Stand) is not double walk)
                            continue;
                        double progressBonus = action.AdvancesMainPath ? Prices.ExtraFloorBonus * 0.25 : 0.0;
                        double score = action.Value + progressBonus
                            - (walk + action.ActionSeconds) * Prices.ValuePerSecond;
                        if (bestKind == BestExitKind.None || score > bestScore)
                        {
                            bestKind = BestExitKind.Volcano;
                            bestExitNode = null;
                            bestStairNode = null;
                            bestVolcanoNode = action;
                            bestExitTile = action.Stand;
                            bestScore = score;
                            bestIsDirect = false;
                            bestIsStair = false;
                            bestIsExitNode = false;
                        }
                    }
                }
            }

            bool hasExit = bestKind != BestExitKind.None;
            FloorIntent? intent = materializeIntent
                ? bestKind switch
                {
                    BestExitKind.Exit => new TakeExitIntent(bestExitNode!),
                    BestExitKind.Staircase => new PlaceStaircaseIntent(bestStairNode!.Tile, bestStairNode.Stand),
                    BestExitKind.Volcano => new VolcanoActionIntent(bestVolcanoNode!),
                    _ => null
                }
                : null;

            var best = new ExitChoice(intent, bestExitTile, bestScore, hasExit, bestIsDirect, bestIsStair, bestIsExitNode);
            exitCache[pos] = best;
            return best;
        }

        private static double EstimateBlastRadiusTiles(BlastActionNode blast)
        {
            if (blast.IsSlingshot)
                return 2.0;

            double itemRadius = blast.ItemId switch
            {
                "(O)286" or "286" => 3.0,
                "(O)287" or "287" => 5.0,
                "(O)288" or "288" => 7.0,
                _ => 5.0
            };

            if (blast.RetreatTile != blast.Stand)
            {
                double retreatDist = blast.Center.DistanceTo(blast.RetreatTile);
                if (retreatDist > 0.0 && retreatDist < itemRadius)
                    return Math.Max(1.0, retreatDist - 0.05);
            }

            return itemRadius;
        }

        internal PlanNode[] BuildCandidates(IReadOnlyList<int>? previousPlannedNodeIds)
        {
            List<PlanNode> all = allNodesBuf;
            all.Clear();
            int stoneCount = Snapshot.StoneValues.Length;
            int healthMargin = Snapshot.HealthMargin;

            // Blasts (bombs & slingshot explosive ammo).
            double maxActiveFuseSeconds = 0.0;
            for (int i = 0; i < Snapshot.ActiveBlasts.Count; i++)
            {
                double rem = Snapshot.ActiveBlasts[i].RemainingSeconds;
                if (rem > maxActiveFuseSeconds)
                    maxActiveFuseSeconds = rem;
            }

            if (Snapshot.RemainingFloorBlasts > 0)
            {
                for (int i = 0; i < Snapshot.Blasts.Count; i++)
                {
                    BlastActionNode blast = Snapshot.Blasts[i];
                    if (blast.Damage > healthMargin)
                        continue;

                    int stock = Snapshot.Stock.TryGetValue(blast.ItemId, out int s) ? s : 0;
                    if (stock <= 0)
                        continue;
                    if (Distance(Snapshot.PlayerTile, blast.Stand) is not double fromPlayer)
                        continue;

                    int itemTypeIdx = RegisterItemType(blast.ItemId, stock);
                    StoneMask mask = StoneMask.FromIndices(blast.StoneIndices, stoneCount);
                    double rawValue = mask.UnclaimedValue(ReadOnlySpan<ulong>.Empty, Snapshot.StoneValues, out int totalStones);
                    double bonusValue = Math.Max(0.0, blast.BonusValue);
                    if (totalStones == 0 && blast.ExitCreationProbability <= 0.0 && !blast.GuaranteedExit
                        && bonusValue <= 0.0 && !blast.IsMandatory)
                        continue;

                    double exitProb = blast.GuaranteedExit ? 1.0 : Math.Clamp(blast.ExitCreationProbability, 0.0, 1.0);
                    if (Distance(blast.Stand, blast.RetreatTile) is not double retreat)
                        continue;
                    double pickupNet = blast.CanCollect ? BlastCandidateFilter.PickupNet(rawValue,
                        Distance(blast.RetreatTile, blast.WeightedLootCenter), magnetSlackSeconds, Prices.ValuePerSecond, ringSeconds) : 0;
                    if (pickupNet <= 0 && bonusValue <= 0 && !blast.IsMandatory && exitProb * exitCreationBonus <= 0)
                        continue;

                    double standalone = BlastCandidateFilter.Estimate(blast, pickupNet, fromPlayer, retreat,
                        maxActiveFuseSeconds, Prices.ValuePerSecond, exitCreationBonus);
                    if (!blast.GuaranteedExit)
                        standalone += exitProb * exitCreationBonus;

                    all.Add(new PlanNode
                    {
                        NodeId = blast.Id,
                        Kind = PlanNodeKind.Blast,
                        SourceIndex = i,
                        Center = blast.Center,
                        Stand = blast.Stand,
                        End = blast.RetreatTile,
                        LootCenter = blast.WeightedLootCenter,
                        SafeEdgeTile = blast.RetreatTile,
                        RadiusTiles = EstimateBlastRadiusTiles(blast),
                        BaseValue = pickupNet > 0 ? rawValue : 0,
                        BonusValue = bonusValue,
                        Cost = blast.Cost,
                        Damage = blast.Damage,
                        ItemTypeIndex = itemTypeIdx,
                        StoneIndex = -1,
                        ActionSeconds = Math.Max(0.0, blast.ActionSeconds),
                        FuseSeconds = Math.Max(0.0, blast.FuseSeconds),
                        ExitProb = exitProb,
                        GuaranteedExit = blast.GuaranteedExit,
                        CanOverlapFuse = blast.CanOverlapFuse,
                        IsSlingshot = blast.IsSlingshot,
                        IsMandatory = blast.IsMandatory,
                        IsPriority = blast.IsMandatory || bonusValue > 0.0,
                        Mask = mask,
                        StoneCount = totalStones,
                        StandaloneScore = standalone
                    });
                }
            }

            // Pickaxe actions (ore swings, cinder shards, 1-tile obstacle clears unlocking rich clusters).
            for (int i = 0; i < Snapshot.Pickaxes.Count; i++)
            {
                PickaxeActionNode pick = Snapshot.Pickaxes[i];
                if (Distance(Snapshot.PlayerTile, pick.Stand) is not double fromPlayer)
                    continue;

                StoneMask mask = StoneMask.FromSingle(pick.StoneIndex, stoneCount);
                double stoneVal = pick.StoneIndex >= 0 && pick.StoneIndex < stoneCount
                    ? Math.Max(pick.Value, Snapshot.StoneValues[pick.StoneIndex])
                    : pick.Value;
                double unlockVal = Math.Max(0.0, pick.UnlocksClusterValue);
                double exitProb = pick.GuaranteedExit ? 1.0 : Math.Clamp(pick.ExitCreationProbability, 0.0, 1.0);
                double pullSeconds = stoneVal > 0 ? BlastLootPullSeconds : 0;
                if (stoneVal <= pullSeconds * Prices.ValuePerSecond)
                {
                    stoneVal = 0;
                    pullSeconds = 0;
                }
                if (stoneVal <= 0 && unlockVal <= 0 && exitProb * exitCreationBonus <= 0 && !pick.IsObstacleClear)
                    continue;
                double standalone = stoneVal + unlockVal + exitProb * exitCreationBonus
                    - (fromPlayer + pick.ActionSeconds + pullSeconds) * Prices.ValuePerSecond;

                all.Add(new PlanNode
                {
                    NodeId = pick.Id,
                    Kind = PlanNodeKind.Pickaxe,
                    SourceIndex = i,
                    Stand = pick.Stand,
                    End = pick.Stand,
                    LootCenter = pick.Rock,
                    SafeEdgeTile = pick.Stand,
                    BaseValue = stoneVal,
                    UnlocksClusterValue = unlockVal,
                    ItemTypeIndex = -1,
                    StoneIndex = pick.StoneIndex,
                    ActionSeconds = Math.Max(0.0, pick.ActionSeconds) + pullSeconds,
                    ExitProb = exitProb,
                    GuaranteedExit = pick.GuaranteedExit,
                    Mask = mask,
                    StandaloneScore = standalone
                });
            }

            // Ground loot clusters.
            for (int i = 0; i < Snapshot.Loot.Count; i++)
            {
                LootClusterNode loot = Snapshot.Loot[i];
                if (!loot.CanAccept && !loot.CanMakeRoom)
                    continue;
                if (Distance(Snapshot.PlayerTile, loot.Tile) is not double fromPlayer)
                    continue;

                double effectiveWalk = Math.Max(0.0, fromPlayer - magnetSlackSeconds);
                bool priority = loot.Priority || loot.Special || loot.Required;
                MenuTiming menu = Snapshot.RingChange == default ? loot.Menu : loot.WithRingChange;
                double pricedSeconds = loot.PullSeconds + TimeCost.Seconds(menu.Game, menu.Real, Snapshot.TimePreference);
                double standalone = loot.Value + (priority ? PriorityLootTieBreaker : 0.0)
                    - (effectiveWalk + pricedSeconds) * Prices.ValuePerSecond;

                if (!priority && !BaselineExit.IsDirectExit && standalone <= 0)
                    continue;

                all.Add(new PlanNode
                {
                    NodeId = loot.Id,
                    Kind = PlanNodeKind.Loot,
                    SourceIndex = i,
                    Stand = loot.Tile,
                    End = loot.Tile,
                    LootCenter = loot.Tile,
                    SafeEdgeTile = loot.Tile,
                    BaseValue = loot.Value,
                    ItemTypeIndex = -1,
                    StoneIndex = -1,
                    ActionSeconds = loot.PullSeconds,
                    NeedsSlot = !loot.CanAccept,
                    IsMandatory = loot.Required,
                    IsPriority = priority,
                    StandaloneScore = standalone
                });
            }

            // Volcano actions (forage, lava watering, gate buttons; ExitWarp handled by EvaluateExitFrom).
            for (int i = 0; i < Snapshot.VolcanoActions.Count; i++)
            {
                VolcanoNode action = Snapshot.VolcanoActions[i];
                if (action.Kind == VolcanoActionKind.ExitWarp)
                    continue;
                if (Distance(Snapshot.PlayerTile, action.Stand) is not double fromPlayer)
                    continue;

                bool mandatory = action.RequiredForExit && (!BaselineExit.IsDirectExit || action.Value >= 4000.0);
                if (action.Kind != VolcanoActionKind.Forage && !mandatory && action.Value <= 0.0 && BaselineExit.IsDirectExit)
                    continue;

                double standalone = action.Value
                    + (action.AdvancesMainPath ? Prices.ExtraFloorBonus * 0.2 : 0.0)
                    - (fromPlayer + action.ActionSeconds) * Prices.ValuePerSecond;

                all.Add(new PlanNode
                {
                    NodeId = action.Id,
                    Kind = PlanNodeKind.Volcano,
                    SourceIndex = i,
                    Stand = action.Stand,
                    End = action.Stand,
                    LootCenter = action.TargetTile,
                    SafeEdgeTile = action.Stand,
                    BaseValue = action.Value,
                    ItemTypeIndex = -1,
                    StoneIndex = -1,
                    ActionSeconds = Math.Max(0.0, action.ActionSeconds),
                    IsMandatory = mandatory,
                    AdvancesMainPath = action.AdvancesMainPath,
                    StandaloneScore = standalone
                });
            }

            // Combat targets (priority/special monsters or mandatory clear on infested floors without staircase).
            bool mustClearToAdvance = Snapshot.MustClearMonsters && !Snapshot.HasExistingExit && !canSkipInfested;
            for (int i = 0; i < Snapshot.CombatTargets.Count; i++)
            {
                CombatTargetNode target = Snapshot.CombatTargets[i];
                if (Distance(Snapshot.PlayerTile, target.ApproachTile) is not double fromPlayer)
                    continue;

                bool mandatory = target.RequiredToAdvance && mustClearToAdvance;
                double standalone = target.Value
                    + (target.Priority ? PriorityLootTieBreaker : 0.0)
                    - (fromPlayer + target.EstimatedSeconds) * Prices.ValuePerSecond;

                all.Add(new PlanNode
                {
                    NodeId = target.Id,
                    Kind = PlanNodeKind.Combat,
                    SourceIndex = i,
                    Stand = target.ApproachTile,
                    End = target.ApproachTile,
                    LootCenter = target.Tile,
                    SafeEdgeTile = target.ApproachTile,
                    BaseValue = target.Value,
                    ItemTypeIndex = -1,
                    StoneIndex = -1,
                    ActionSeconds = Math.Max(0.0, target.EstimatedSeconds),
                    IsMandatory = mandatory,
                    IsPriority = target.Priority || mandatory,
                    StandaloneScore = standalone
                });
            }

            PlanNode[] result = Shortlist(all, previousPlannedNodeIds);
            int mandatoryTotal = 0;
            for (int i = 0; i < result.Length; i++)
            {
                if (result[i].IsMandatory)
                    mandatoryTotal++;
            }
            TotalMandatoryCount = mandatoryTotal;
            return result;
        }

        private Span<ulong> RentClaimedBuffer(int wordCount)
        {
            if (claimedOverflowBuf.Length < wordCount)
                claimedOverflowBuf = new ulong[wordCount];
            return claimedOverflowBuf.AsSpan(0, wordCount);
        }

        private Span<int> RentUsedStockBuffer(int count)
        {
            if (usedStockOverflowBuf.Length < count)
                usedStockOverflowBuf = new int[count];
            return usedStockOverflowBuf.AsSpan(0, count);
        }

        private Span<bool> RentDetSettledBuffer(int count)
        {
            if (detSettledOverflowBuf.Length < count)
                detSettledOverflowBuf = new bool[count];
            return detSettledOverflowBuf.AsSpan(0, count);
        }

        private double WalkOrFallback(GridPoint from, GridPoint to) =>
            Distance(from, to) ?? from.DistanceTo(to) / Math.Max(1.0, Snapshot.MoveTilesPerSecond);

        private bool IsTileThreatenedByPending(
            GridPoint tile,
            double atTime,
            int excludeIndex,
            int detCount,
            ReadOnlySpan<bool> detSettled)
        {
            for (int j = 0; j < detCount; j++)
            {
                if (j == excludeIndex || detSettled[j])
                    continue;
                ref readonly DetonationEntry other = ref detBuffer[j];
                if (other.DetonateAt <= atTime)
                    continue;
                if (other.RadiusTiles > 0.0 && tile.DistanceTo(other.Center) < other.RadiusTiles - 1e-6)
                    return true;
            }
            return false;
        }

        // Menu pauses consume real time but never advance a pending fuse.
        private void ApplyPickupMenu(ref double t, MenuTiming menu)
        {
            t += menu.Game;
            pausedSeconds += menu.Real - menu.Game;
            pickupRingsSelected = true;
        }

        private void ApplyDetonationLoot(
            int idx,
            ref GridPoint pos,
            ref double t,
            ref double grossValue,
            ref double exitProb,
            Span<bool> detSettled)
        {
            ref readonly DetonationEntry det = ref detBuffer[idx];
            detSettled[idx] = true;

            if (det.IsInitial)
            {
                // Only waiting for the initial blast earns its exit chance.
                if (det.GuaranteedExit)
                    exitProb = 1.0;
                else if (det.ExitProb > 0.0)
                    exitProb = 1.0 - (1.0 - exitProb) * (1.0 - det.ExitProb);
            }

            if (det.ExpectedValue > 0.0)
            {
                if (Distance(pos, det.LootCenter) is not double lootWalk
                    || BlastCandidateFilter.PickupNet(det.ExpectedValue, lootWalk, magnetSlackSeconds,
                        Prices.ValuePerSecond, pickupRingsSelected ? 0 : ringSeconds) <= 0)
                    return;
                if (!pickupRingsSelected)
                    ApplyPickupMenu(ref t, Snapshot.RingChange);
                grossValue += det.ExpectedValue;
                double effectiveSweep = Math.Max(0.0, lootWalk - magnetSlackSeconds);
                t += effectiveSweep + BlastLootPullSeconds;
                pos = det.LootCenter;
            }
        }

        private void SettleBeforeStep(
            ref GridPoint pos,
            ref double t,
            ref double grossValue,
            ref double exitProb,
            int detCount,
            Span<bool> detSettled,
            GridPoint nextStand)
        {
            if (detCount == 0)
                return;

            // Loop until no more detonations should be settled before heading to nextStand.
            while (true)
            {
                // 1. Settle any already-detonated, unthreatened detonation that is zero-value or closer to pos than nextStand.
                int bestReadyIdx = -1;
                double bestReadyWalk = double.PositiveInfinity;
                for (int d = 0; d < detCount; d++)
                {
                    if (detSettled[d])
                        continue;
                    ref readonly DetonationEntry det = ref detBuffer[d];
                    if (det.DetonateAt > t)
                        continue;

                    if (det.ExpectedValue <= 0.0)
                    {
                        bestReadyIdx = d;
                        bestReadyWalk = -1.0;
                        break;
                    }

                    if (IsTileThreatenedByPending(det.LootCenter, t, d, detCount, detSettled))
                        continue;

                    double fromPos = WalkOrFallback(pos, det.LootCenter);
                    double fromNext = WalkOrFallback(nextStand, det.LootCenter);
                    if (fromPos <= fromNext + 0.25 && fromPos < bestReadyWalk)
                    {
                        bestReadyWalk = fromPos;
                        bestReadyIdx = d;
                    }
                }

                if (bestReadyIdx >= 0)
                {
                    ApplyDetonationLoot(bestReadyIdx, ref pos, ref t, ref grossValue, ref exitProb, detSettled);
                    continue;
                }

                // 2. If walking to a distant nextStand would cross an upcoming detonation that is closer to pos
                //    than to nextStand, check whether waiting & looting locally beats walking there and backtracking later.
                double walkToNext = WalkOrFallback(pos, nextStand);
                if (walkToNext <= 0.0)
                    break;

                double arrivalAtNext = t + walkToNext;
                int bestLocalWaitIdx = -1;
                double bestLocalDetAt = double.PositiveInfinity;
                for (int d = 0; d < detCount; d++)
                {
                    if (detSettled[d])
                        continue;
                    ref readonly DetonationEntry det = ref detBuffer[d];
                    if (det.ExpectedValue <= 0.0 || det.DetonateAt <= t || det.DetonateAt > arrivalAtNext)
                        continue;
                    if (IsTileThreatenedByPending(det.LootCenter, det.DetonateAt, d, detCount, detSettled))
                        continue;

                    double fromPos = WalkOrFallback(pos, det.LootCenter);
                    double fromNext = WalkOrFallback(nextStand, det.LootCenter);
                    if (fromPos >= fromNext)
                        continue;

                    bool safeEdgeThreatened = IsTileThreatenedByPending(det.SafeEdgeTile, t, d, detCount, detSettled);
                    double afterWaitTime;
                    GridPoint afterWaitPos;
                    if (!safeEdgeThreatened)
                    {
                        double edgeWalk = WalkOrFallback(pos, det.SafeEdgeTile);
                        afterWaitTime = Math.Max(t + edgeWalk, det.DetonateAt);
                        afterWaitPos = det.SafeEdgeTile;
                    }
                    else
                    {
                        afterWaitTime = det.DetonateAt;
                        afterWaitPos = pos;
                    }

                    double sweepWalk = Math.Max(0.0, WalkOrFallback(afterWaitPos, det.LootCenter) - magnetSlackSeconds);
                    double waitAndLootThenGo = afterWaitTime + sweepWalk + BlastLootPullSeconds + fromNext;
                    double skipAndBacktrack = arrivalAtNext + Math.Max(0.0, fromNext - magnetSlackSeconds) + BlastLootPullSeconds;
                    if (waitAndLootThenGo < skipAndBacktrack && det.DetonateAt < bestLocalDetAt)
                    {
                        bestLocalDetAt = det.DetonateAt;
                        bestLocalWaitIdx = d;
                    }
                }

                if (bestLocalWaitIdx < 0)
                    break;

                ref readonly DetonationEntry chosen = ref detBuffer[bestLocalWaitIdx];
                if (!IsTileThreatenedByPending(chosen.SafeEdgeTile, t, bestLocalWaitIdx, detCount, detSettled))
                {
                    double edgeWalk = WalkOrFallback(pos, chosen.SafeEdgeTile);
                    t = Math.Max(t + edgeWalk, chosen.DetonateAt);
                    pos = chosen.SafeEdgeTile;
                }
                else
                {
                    t = chosen.DetonateAt;
                }

                ApplyDetonationLoot(bestLocalWaitIdx, ref pos, ref t, ref grossValue, ref exitProb, detSettled);
            }
        }

        private void SettleAllUnsettledDetonations(
            ref GridPoint pos,
            ref double t,
            ref double grossValue,
            ref double exitProb,
            int detCount,
            Span<bool> detSettled)
        {
            int unsettled = 0;
            for (int d = 0; d < detCount; d++)
            {
                if (!detSettled[d])
                    unsettled++;
            }

            while (unsettled > 0)
            {
                // 1. Settle any already-detonated entry that is safe to sweep (nearest-first).
                int bestReadyIdx = -1;
                double bestReadyWalk = double.PositiveInfinity;
                for (int d = 0; d < detCount; d++)
                {
                    if (detSettled[d])
                        continue;
                    ref readonly DetonationEntry det = ref detBuffer[d];
                    if (det.DetonateAt > t)
                        continue;

                    if (det.ExpectedValue <= 0.0)
                    {
                        bestReadyIdx = d;
                        bestReadyWalk = -1.0;
                        break;
                    }

                    if (IsTileThreatenedByPending(det.LootCenter, t, d, detCount, detSettled))
                        continue;

                    double walk = WalkOrFallback(pos, det.LootCenter);
                    if (walk < bestReadyWalk)
                    {
                        bestReadyWalk = walk;
                        bestReadyIdx = d;
                    }
                }

                if (bestReadyIdx >= 0)
                {
                    ApplyDetonationLoot(bestReadyIdx, ref pos, ref t, ref grossValue, ref exitProb, detSettled);
                    unsettled--;
                    continue;
                }

                // 2. No already-detonated entry is currently safe to sweep; advance time to the earliest pending detonation.
                int earliestIdx = -1;
                double earliestTime = double.PositiveInfinity;
                for (int d = 0; d < detCount; d++)
                {
                    if (detSettled[d])
                        continue;
                    double detAt = detBuffer[d].DetonateAt;
                    if (detAt > t && detAt < earliestTime)
                    {
                        earliestTime = detAt;
                        earliestIdx = d;
                    }
                }

                if (earliestIdx < 0)
                {
                    // Defensive fallback: all remaining entries have DetonateAt <= t (should not happen since no pending remain).
                    for (int d = 0; d < detCount; d++)
                    {
                        if (!detSettled[d])
                        {
                            ApplyDetonationLoot(d, ref pos, ref t, ref grossValue, ref exitProb, detSettled);
                            unsettled--;
                        }
                    }
                    break;
                }

                ref readonly DetonationEntry earliest = ref detBuffer[earliestIdx];
                bool safeEdgeThreatened = IsTileThreatenedByPending(earliest.SafeEdgeTile, t, earliestIdx, detCount, detSettled);
                bool posAlreadyOutside = earliest.RadiusTiles <= 0.0
                    || pos.DistanceTo(earliest.Center) >= earliest.RadiusTiles - 1e-6;
                if (!safeEdgeThreatened)
                {
                    double edgeWalk = WalkOrFallback(pos, earliest.SafeEdgeTile);
                    double viaEdgeAt = Math.Max(t + edgeWalk, earliest.DetonateAt);
                    double viaEdgeFinish = viaEdgeAt + (earliest.ExpectedValue > 0.0
                        ? Math.Max(0.0, WalkOrFallback(earliest.SafeEdgeTile, earliest.LootCenter) - magnetSlackSeconds)
                        : 0.0);
                    double stayFinish = earliest.DetonateAt + (earliest.ExpectedValue > 0.0
                        ? Math.Max(0.0, WalkOrFallback(pos, earliest.LootCenter) - magnetSlackSeconds)
                        : 0.0);

                    if (posAlreadyOutside && stayFinish <= viaEdgeFinish)
                    {
                        t = earliest.DetonateAt;
                    }
                    else
                    {
                        t = viaEdgeAt;
                        pos = earliest.SafeEdgeTile;
                    }
                }
                else
                {
                    // SafeEdgeTile lies inside another pending bomb's radius; wait in place until detonation advances.
                    t = earliest.DetonateAt;
                }
            }
        }

        internal EvalResult EvaluateTimeline(int[] seq, int len, PlanNode[] nodes)
        {
            if (len == 0 && Snapshot.ActiveBlasts.Count == 0)
                return new EvalResult(false, double.NegativeInfinity, 0.0, 0, default);

            GridPoint pos = Snapshot.PlayerTile;
            double t = 0.0;
            pausedSeconds = 0;
            pickupRingsSelected = Snapshot.RingChange == default;
            bool slotReplaced = false;
            int freeSlots = Snapshot.FreeSlots;
            double sweepSeconds = 0;
            int healthMargin = Snapshot.HealthMargin;
            int stoneWordCount = (Snapshot.StoneValues.Length + 63) >> 6;
            Span<ulong> claimed = stoneWordCount <= 32
                ? stackalloc ulong[stoneWordCount]
                : RentClaimedBuffer(stoneWordCount);
            claimed.Clear();
            double grossValue = 0.0;
            double consumableCost = 0.0;
            double priorityBonus = 0.0;
            double exitProb = 0.0;
            int floorBlastsUsed = 0;
            int mandatorySatisfied = 0;
            bool executedMainPathVolcano = false;

            Span<int> usedStock = stockLimits.Count <= 16
                ? stackalloc int[stockLimits.Count]
                : RentUsedStockBuffer(stockLimits.Count);
            usedStock.Clear();

            int maxDetCount = Snapshot.ActiveBlasts.Count + len;
            Span<bool> detSettled = maxDetCount <= 32
                ? stackalloc bool[maxDetCount]
                : RentDetSettledBuffer(maxDetCount);
            detSettled.Clear();

            int detCount = 0;
            for (int i = 0; i < Snapshot.ActiveBlasts.Count; i++)
            {
                ActiveBlastNode ab = Snapshot.ActiveBlasts[i];
                detBuffer[detCount++] = new DetonationEntry
                {
                    DetonateAt = Math.Max(0.0, ab.RemainingSeconds),
                    Center = ab.Center,
                    RadiusTiles = ab.RadiusTiles,
                    Damage = ab.Damage,
                    LootCenter = ab.ExpectedLootCenter,
                    SafeEdgeTile = ab.SafeEdgeTile,
                    ExpectedValue = Math.Max(0.0, ab.ExpectedValue),
                    ExitProb = ab.GuaranteedExit ? 1.0 : Math.Clamp(ab.ExitCreationProbability, 0.0, 1.0),
                    GuaranteedExit = ab.GuaranteedExit,
                    IsInitial = true
                };
            }

            for (int k = 0; k < len; k++)
            {
                PlanNode node = nodes[seq[k]];

                if (node.Kind == PlanNodeKind.Blast)
                {
                    if (floorBlastsUsed >= Snapshot.RemainingFloorBlasts)
                        return new EvalResult(false, double.NegativeInfinity, t, mandatorySatisfied, default);
                    if (node.Damage > healthMargin)
                        return new EvalResult(false, double.NegativeInfinity, t, mandatorySatisfied, default);
                    if (usedStock[node.ItemTypeIndex] >= stockLimits[node.ItemTypeIndex])
                        return new EvalResult(false, double.NegativeInfinity, t, mandatorySatisfied, default);

                    // Never emit an immediate step-0 blast when active blasts forbid overlap or already saturate concurrency.
                    if (k == 0 && Snapshot.ActiveBlasts.Count > 0
                        && (!node.CanOverlapFuse || Snapshot.ActiveBlasts.Count >= Snapshot.MaxPendingBlasts))
                    {
                        return new EvalResult(false, double.NegativeInfinity, t, mandatorySatisfied, default);
                    }

                    // When fuse overlap is forbidden, settle pending detonations in place before walking to the next blast.
                    if (!node.CanOverlapFuse && detCount > 0)
                    {
                        bool hasPending = false;
                        for (int d = 0; d < detCount; d++)
                        {
                            if (!detSettled[d] && detBuffer[d].DetonateAt > t)
                            {
                                hasPending = true;
                                break;
                            }
                        }

                        if (hasPending)
                        {
                            SettleAllUnsettledDetonations(ref pos, ref t, ref grossValue, ref exitProb, detCount, detSettled);
                        }
                    }
                }

                // Event-driven settlement of already-detonated or locally completing blasts before moving to node.Stand.
                if (detCount > 0)
                {
                    SettleBeforeStep(ref pos, ref t, ref grossValue, ref exitProb, detCount, detSettled, node.Stand);
                }

                double? rawWalk = Distance(pos, node.Stand);
                if (rawWalk is not double walkSec)
                    return new EvalResult(false, double.NegativeInfinity, t, mandatorySatisfied, default);

                if (node.Kind == PlanNodeKind.Loot)
                    walkSec = Math.Max(0.0, walkSec - magnetSlackSeconds);

                t += walkSec;

                switch (node.Kind)
                {
                    case PlanNodeKind.Blast:
                    {
                        int pendingCount = 0;
                        for (int d = 0; d < detCount; d++)
                        {
                            if (!detSettled[d] && detBuffer[d].DetonateAt > t)
                                pendingCount++;
                        }

                        if (pendingCount >= Snapshot.MaxPendingBlasts)
                            return new EvalResult(false, double.NegativeInfinity, t, mandatorySatisfied, default);

                        double unclaimed = node.Mask.UnclaimedValue(claimed, Snapshot.StoneValues, out int unclaimedCount);
                        if (!node.Mask.IsEmpty)
                        {
                            if (unclaimedCount == 0 && node.BonusValue <= 0.0 && !node.IsMandatory)
                                return new EvalResult(false, double.NegativeInfinity, t, mandatorySatisfied, default);
                        }
                        else if (node.ExitProb <= 0.0 && !node.GuaranteedExit && node.BonusValue <= 0.0 && !node.IsMandatory)
                        {
                            return new EvalResult(false, double.NegativeInfinity, t, mandatorySatisfied, default);
                        }

                        double marginalExitProb;
                        bool marginalGuaranteedExit;
                        if (!node.Mask.IsEmpty && node.StoneCount > 0)
                        {
                            double ratio = (double)unclaimedCount / node.StoneCount;
                            marginalExitProb = node.ExitProb * ratio;
                            marginalGuaranteedExit = node.GuaranteedExit && unclaimedCount == node.StoneCount;
                        }
                        else
                        {
                            marginalExitProb = node.ExitProb;
                            marginalGuaranteedExit = node.GuaranteedExit;
                        }

                        node.Mask.OrInto(claimed);
                        if (node.BaseValue <= 0)
                            unclaimed = 0;
                        if (unclaimed <= 0 && node.BonusValue <= 0 && !node.IsMandatory && marginalExitProb * exitCreationBonus <= 0)
                            return new EvalResult(false, double.NegativeInfinity, t, mandatorySatisfied, default);
                        grossValue += node.BonusValue;
                        if (node.IsMandatory)
                            mandatorySatisfied++;
                        consumableCost += node.Cost;
                        healthMargin -= node.Damage;
                        usedStock[node.ItemTypeIndex]++;
                        floorBlastsUsed++;

                        t += node.ActionSeconds;
                        double detonateAt = t + node.FuseSeconds;
                        detBuffer[detCount++] = new DetonationEntry
                        {
                            DetonateAt = detonateAt,
                            Center = node.Center,
                            RadiusTiles = node.RadiusTiles,
                            Damage = node.Damage,
                            LootCenter = node.LootCenter,
                            SafeEdgeTile = node.SafeEdgeTile,
                            ExpectedValue = unclaimed,
                            IsInitial = false
                        };

                        // Skip forced detour to RetreatTile when the next action's Stand is already outside
                        // this bomb's safe radius (and does not forbid fuse overlap).
                        bool skipRetreat = false;
                        if (node.End != node.Stand && k + 1 < len)
                        {
                            PlanNode nextNode = nodes[seq[k + 1]];
                            bool nextForbidsOverlap = nextNode.Kind == PlanNodeKind.Blast && !nextNode.CanOverlapFuse;
                            if (!nextForbidsOverlap && nextNode.Stand.DistanceTo(node.Center) >= node.RadiusTiles)
                                skipRetreat = true;
                        }

                        if (!skipRetreat && node.End != node.Stand)
                        {
                            if (Distance(node.Stand, node.End) is not double retreatSec)
                                return new EvalResult(false, double.NegativeInfinity, t, mandatorySatisfied, default);
                            t += retreatSec;
                            pos = node.End;
                        }
                        else
                        {
                            pos = node.Stand;
                        }

                        exitProb = marginalGuaranteedExit
                            ? 1.0
                            : 1.0 - (1.0 - exitProb) * (1.0 - marginalExitProb);
                        break;
                    }

                    case PlanNodeKind.Pickaxe:
                    {
                        if (node.StoneIndex >= 0 && StoneMask.ContainsBit(claimed, node.StoneIndex))
                            return new EvalResult(false, double.NegativeInfinity, t, mandatorySatisfied, default);

                        t += node.ActionSeconds;
                        pos = node.End;
                        if (node.StoneIndex >= 0)
                            StoneMask.SetBit(claimed, node.StoneIndex);

                        grossValue += node.BaseValue + node.UnlocksClusterValue;
                        exitProb = node.GuaranteedExit ? 1.0 : 1.0 - (1.0 - exitProb) * (1.0 - node.ExitProb);
                        break;
                    }

                    case PlanNodeKind.Loot:
                    {
                        if (node.NeedsSlot && slotReplaced)
                            return new EvalResult(false, double.NegativeInfinity, t, mandatorySatisfied, default);
                        slotReplaced |= node.NeedsSlot;
                        LootClusterNode loot = Snapshot.Loot[node.SourceIndex];
                        if (loot.Stack is { Quantity: > 0 } stack)
                        {
                            // The horizon is at most eight stops. Reuse the chosen prefix
                            // instead of allocating a per-evaluation inventory dictionary.
                            int prior = 0;
                            for (int j = 0; j < k; j++)
                            {
                                PlanNode previous = nodes[seq[j]];
                                if (previous.Kind != PlanNodeKind.Loot)
                                    continue;
                                PickupStack earlier = Snapshot.Loot[previous.SourceIndex].Stack;
                                if (earlier.Group == stack.Group)
                                    prior += earlier.Quantity;
                            }
                            freeSlots -= stack.SlotsFor(prior + stack.Quantity) - stack.SlotsFor(prior);
                            if (freeSlots < 0)
                                return new EvalResult(false, double.NegativeInfinity, t, mandatorySatisfied, default);
                        }
                        ApplyPickupMenu(ref t, pickupRingsSelected ? loot.Menu : loot.WithRingChange);
                        if (k == 0 || walkSec > 0 || !SharesSweep(nodes[seq[k - 1]], node))
                            sweepSeconds = 0;
                        t += Math.Max(0, node.ActionSeconds - sweepSeconds);
                        sweepSeconds = Math.Max(sweepSeconds, node.ActionSeconds);
                        pos = node.End;
                        grossValue += node.BaseValue;
                        if (node.IsMandatory)
                            mandatorySatisfied++;
                        if (node.IsPriority)
                            priorityBonus += PriorityLootTieBreaker;
                        break;
                    }

                    case PlanNodeKind.Volcano:
                    {
                        t += node.ActionSeconds;
                        pos = node.End;
                        grossValue += node.BaseValue;
                        if (node.AdvancesMainPath)
                        {
                            priorityBonus += Prices.ExtraFloorBonus * 0.15;
                            if (node.IsMandatory)
                                executedMainPathVolcano = true;
                        }
                        if (node.IsMandatory)
                            mandatorySatisfied++;
                        break;
                    }

                    case PlanNodeKind.Combat:
                    {
                        t += node.ActionSeconds;
                        pos = node.End;
                        grossValue += node.BaseValue;
                        if (node.IsMandatory)
                            mandatorySatisfied++;
                        if (node.IsPriority)
                            priorityBonus += PriorityLootTieBreaker;
                        break;
                    }
                }
            }

            // Settle any remaining unsettled detonations while respecting unexploded minefields.
            if (detCount > 0)
            {
                SettleAllUnsettledDetonations(ref pos, ref t, ref grossValue, ref exitProb, detCount, detSettled);
            }

            ExitChoice endExit = EvaluateExitFrom(pos, materializeIntent: false);
            double endExitScore;
            if (executedMainPathVolcano && !endExit.IsDirectExit)
            {
                // Avoid double-counting the same non-direct Volcano main-path step in EvaluateExitFrom
                // (which otherwise biases scheduling back-of-floor optional nodes before the main path).
                endExitScore = 0.0;
            }
            else if (endExit.HasExit)
            {
                endExitScore = endExit.Score;
            }
            else if (!BaselineExit.IsDirectExit)
            {
                // No direct exit on the floor yet; breaking stones/clearing path is how we create one.
                endExitScore = 0.0;
            }
            else
            {
                return new EvalResult(false, double.NegativeInfinity, t, mandatorySatisfied, default);
            }

            // Pure net score (activeCommitmentBonus is strictly excluded and applied only as final first-step debounce).
            double totalScore = grossValue
                - consumableCost
                - TimeCost.Seconds(t, t + pausedSeconds, Snapshot.TimePreference) * Prices.ValuePerSecond
                + exitProb * exitCreationBonus
                + endExitScore
                + priorityBonus;

            return new EvalResult(true, totalScore, t, mandatorySatisfied, endExit);
        }

        private PlanNode[] Shortlist(List<PlanNode> all, IReadOnlyList<int>? previousPlannedNodeIds)
        {
            if (all.Count <= ShortlistLimit)
                return all.ToArray();

            List<PlanNode> kept = keptNodesBuf;
            kept.Clear();
            HashSet<int> keptIndex = keptIndexBuf;
            keptIndex.Clear();
            HashSet<int>? prevSet = null;
            if (previousPlannedNodeIds is { Count: > 0 })
            {
                prevSet = prevIdSetBuf;
                prevSet.Clear();
                for (int i = 0; i < previousPlannedNodeIds.Count; i++)
                    prevSet.Add(previousPlannedNodeIds[i]);
            }

            // Unconditionally retain all mandatory nodes first so priority/normal nodes never crowd them out.
            for (int i = 0; i < all.Count; i++)
            {
                if (all[i].IsMandatory)
                {
                    kept.Add(all[i]);
                    keptIndex.Add(i);
                }
            }

            // Fill remaining shortlist budget with priority, obstacle-clear, and warm-start nodes.
            for (int i = 0; i < all.Count && kept.Count < ShortlistLimit; i++)
            {
                if (keptIndex.Contains(i))
                    continue;

                PlanNode n = all[i];
                if (n.IsPriority || n.UnlocksClusterValue > 0.0
                    || (prevSet is not null && prevSet.Contains(n.NodeId)))
                {
                    kept.Add(n);
                    keptIndex.Add(i);
                }
            }

            if (kept.Count >= ShortlistLimit)
                return kept.ToArray();

            // Rank remaining candidates by standalone score and preserve stone-coverage diversity
            // plus slingshot/bomb consumable diversity.
            List<int> remaining = remainingIdxBuf;
            remaining.Clear();
            for (int i = 0; i < all.Count; i++)
            {
                if (!keptIndex.Contains(i))
                    remaining.Add(i);
            }
            remaining.Sort((a, b) => all[b].StandaloneScore.CompareTo(all[a].StandaloneScore));

            HashSet<(StoneMask Mask, bool IsSlingshot)> seenMasks = seenMasksBuf;
            seenMasks.Clear();
            for (int i = 0; i < kept.Count; i++)
            {
                if (kept[i].Kind == PlanNodeKind.Blast)
                    seenMasks.Add((kept[i].Mask, kept[i].IsSlingshot));
            }

            // First pass: distinct (stone mask, isSlingshot) & non-blast nodes.
            for (int i = 0; i < remaining.Count && kept.Count < ShortlistLimit - 6; i++)
            {
                int idx = remaining[i];
                PlanNode n = all[idx];
                if (n.Kind == PlanNodeKind.Blast && !seenMasks.Add((n.Mask, n.IsSlingshot)))
                    continue;

                kept.Add(n);
                keptIndex.Add(idx);
            }

            // Second pass: reserve slots for alternative consumables (e.g. slingshot vs bomb).
            for (int i = 0; i < remaining.Count && kept.Count < ShortlistLimit; i++)
            {
                int idx = remaining[i];
                if (keptIndex.Contains(idx))
                    continue;

                kept.Add(all[idx]);
                keptIndex.Add(idx);
            }

            return kept.ToArray();
        }

        private int RegisterItemType(string itemId, int stock)
        {
            if (itemTypeMap.TryGetValue(itemId, out int idx))
                return idx;

            idx = stockLimits.Count;
            itemTypeMap[itemId] = idx;
            stockLimits.Add(stock);
            return idx;
        }

        private static double ComputeExitCreationBonus(FloorSnapshot snapshot, ShadowPrices prices)
        {
            if (snapshot.Dungeon == DungeonKind.Volcano)
                return 0.0;

            bool hasSafeShaft = false;
            for (int i = 0; i < snapshot.Exits.Count; i++)
            {
                if (snapshot.Exits[i].IsShaft && snapshot.Exits[i].SafeForHealth)
                {
                    hasSafeShaft = true;
                    break;
                }
            }

            if (snapshot.HasExistingExit)
            {
                if (snapshot.IsRewardFloor && snapshot.SearchTreasureShafts && !hasSafeShaft
                    && snapshot.Dungeon == DungeonKind.SkullCavern)
                {
                    // Searching treasure floor rocks for a hidden shaft (~20% chance of shaft on exit reveal).
                    return Math.Max(0.0, 0.25 * 4.5 * prices.ExtraFloorBonus);
                }
                return 0.0;
            }

            // No existing exit on the floor yet.
            if (snapshot.StaircasePlacements.Count > 0)
            {
                // Revealing an exit saves 1 staircase plus potential shaft bonus in Skull Cavern.
                double shaftExpected = snapshot.Dungeon == DungeonKind.SkullCavern ? 0.85 * prices.ExtraFloorBonus : 0.0;
                return Math.Max(0.0, prices.StaircaseShadowCost + shaftExpected - 0.4 * prices.ValuePerSecond);
            }

            // No staircases left: must break rocks to spawn an exit!
            return Math.Max(2000.0, prices.ValuePerSecond * 15.0 + prices.ExtraFloorBonus);
        }
    }
}
