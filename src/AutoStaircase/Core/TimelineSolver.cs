using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Numerics;
using System.Runtime.CompilerServices;

namespace AutoStaircase;

internal sealed partial class TimelinePlanner
{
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

        const int MaxLocalSearchEvals = 48;
        int evals = 0;
        bool improved = true;
        int passes = 0;
        int maxPasses = len >= 6 ? 1 : 2;
        while (improved && passes++ < maxPasses)
        {
            improved = false;

            // 1. Relocate: move element at i to position j.
            for (int i = 0; i < len; i++)
            {
                for (int j = 0; j < len; j++)
                {
                    if (i == j)
                        continue;
                    if (++evals > MaxLocalSearchEvals || ((evals & 3) == 0 && Timestamp() >= deadlineTicks))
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
                    if (++evals > MaxLocalSearchEvals || ((evals & 3) == 0 && Timestamp() >= deadlineTicks))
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
}
