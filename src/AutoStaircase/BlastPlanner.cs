using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;

namespace AutoStaircase;

internal static class BlastPlanner
{
    internal const int MaximumStops = 4;

    internal sealed record Stop<TTile, TAction>(TAction Action, TTile Stand, TTile End,
        IReadOnlyList<TTile> Stones, string ItemId, int Cost, int MinimumNet, int Damage,
        double ActionSeconds = 0, double PickupSeconds = 0);

    internal readonly record struct Plan<TAction>(IReadOnlyList<TAction> Actions, double Net);

    private readonly record struct Candidate<TTile, TAction>(Stop<TTile, TAction> Stop, int Position, int FromStart,
        int ToExit, double Net, double ActionCost, double PickupCost, StoneMask Mask);

    private sealed record Route(Route? Previous, int Last, int First, ulong Visited, int Health,
        double Net, int Walk, int FirstLeg, double TimeCost, double Score);

    private readonly record struct Expansion(Route Route, StoneMask Claimed);

    private readonly struct StoneMask : IEquatable<StoneMask>
    {
        private readonly ulong lo;
        private readonly ulong hi;
        private readonly ulong[]? extra;

        internal static StoneMask Empty => default;

        internal StoneMask(ulong lo, ulong hi, ulong[]? extra)
        {
            this.lo = lo;
            this.hi = hi;
            this.extra = extra;
        }

        internal StoneMask Union(StoneMask other)
        {
            ulong newLo = lo | other.lo;
            ulong newHi = hi | other.hi;
            ulong[]? newExtra;
            if (extra is null)
                newExtra = other.extra;
            else if (other.extra is null)
                newExtra = extra;
            else
            {
                int len = Math.Max(extra.Length, other.extra.Length);
                newExtra = new ulong[len];
                for (int i = 0; i < len; i++)
                {
                    ulong a = i < extra.Length ? extra[i] : 0;
                    ulong b = i < other.extra.Length ? other.extra[i] : 0;
                    newExtra[i] = a | b;
                }
            }
            return new StoneMask(newLo, newHi, newExtra);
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

        internal double UnclaimedValue(StoneMask claimed, double[] valueById, out bool anyUnclaimed)
        {
            double total = 0;
            bool found = false;

            ulong bits = lo & ~claimed.lo;
            if (bits != 0)
            {
                found = true;
                do
                {
                    int bit = BitOperations.TrailingZeroCount(bits);
                    total += valueById[bit];
                    bits &= bits - 1;
                } while (bits != 0);
            }

            bits = hi & ~claimed.hi;
            if (bits != 0)
            {
                found = true;
                do
                {
                    int bit = BitOperations.TrailingZeroCount(bits);
                    total += valueById[64 + bit];
                    bits &= bits - 1;
                } while (bits != 0);
            }

            if (extra is not null)
            {
                ulong[]? claimedExtra = claimed.extra;
                for (int w = 0; w < extra.Length; w++)
                {
                    ulong claimedWord = claimedExtra is not null && w < claimedExtra.Length ? claimedExtra[w] : 0;
                    bits = extra[w] & ~claimedWord;
                    if (bits != 0)
                    {
                        found = true;
                        int baseIndex = (w + 2) << 6;
                        do
                        {
                            int bit = BitOperations.TrailingZeroCount(bits);
                            total += valueById[baseIndex + bit];
                            bits &= bits - 1;
                        } while (bits != 0);
                    }
                }
            }

            anyUnclaimed = found;
            return total;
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

    internal static Plan<TAction> Search<TTile, TAction>(
        IReadOnlyList<Stop<TTile, TAction>> candidates, TTile start, IReadOnlyDictionary<TTile, double> stoneValues,
        IReadOnlyDictionary<string, int> stock, Func<TTile, TTile, int?> distance, int limit, int health,
        int minimumHealth, double? minimumFloorNet, double secondsPerTile, double timeValuePerSecond,
        Func<TTile, int?>? toExit = null)
        where TTile : notnull
    {
        if (limit <= 0)
            return new([], 0);

        double walkCostPerTile = secondsPerTile * timeValuePerSecond;
        if (toExit?.Invoke(start) is not int directToExit)
        {
            toExit = null;
            directToExit = 0;
        }
        var viable = new List<Candidate<TTile, TAction>>();
        var stoneIds = new Dictionary<TTile, int>();
        var stoneValueList = new List<double>();
        for (int i = 0; i < candidates.Count; i++)
        {
            Stop<TTile, TAction> stop = candidates[i];
            if (stock.GetValueOrDefault(stop.ItemId) == 0 || stop.Stones.Count == 0
                || !CanAffordDamage(health, stop.Damage)
                || distance(start, stop.Stand) is not int fromStart)
                continue;

            int? tail = toExit is null ? 0 : toExit(stop.End);
            if (tail is not int exitWalk)
                continue;

            double net = DecisionRules.BlastNet(stop.Stones, stoneValues, stop.Cost);
            if (net < stop.MinimumNet)
                continue;

            ulong lo = 0;
            ulong hi = 0;
            ulong[]? extra = null;
            IReadOnlyList<TTile> stones = stop.Stones;
            for (int j = 0; j < stones.Count; j++)
            {
                TTile tile = stones[j];
                if (!stoneIds.TryGetValue(tile, out int id))
                {
                    id = stoneValueList.Count;
                    stoneIds.Add(tile, id);
                    stoneValueList.Add(stoneValues[tile]);
                }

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

            viable.Add(new Candidate<TTile, TAction>(stop, i, fromStart, exitWalk, net,
                stop.ActionSeconds * timeValuePerSecond, stop.PickupSeconds * timeValuePerSecond,
                new StoneMask(lo, hi, extra)));
        }

        if (viable.Count == 0)
            return new([], 0);

        double[] valueById = stoneValueList.ToArray();
        var shortlist = Shortlist(viable, valueById, walkCostPerTile, directToExit);
        var choices = new List<(Candidate<TTile, TAction> Candidate, int RetreatWalk, double TimeCost)>(shortlist.Count);
        foreach (var candidate in shortlist)
        {
            if (RetreatDistance(candidate.Stop) is int walk)
            {
                // Walking to safety can overlap the action but pickup happens afterwards.
                double timeCost = Math.Max(0, candidate.ActionCost - walk * walkCostPerTile) + candidate.PickupCost;
                choices.Add((candidate, walk, timeCost));
            }
        }
        if (choices.Count == 0)
            return new([], 0);

        var frontier = new[] { new Expansion(new Route(null, -1, -1, 0, health, 0, 0, 0, 0, 0), StoneMask.Empty) };
        Route? best = null;
        int depthLimit = Math.Min(limit, MaximumStops);
        for (int depth = 0; depth < depthLimit && frontier.Length > 0; depth++)
        {
            var next = new Dictionary<(ulong Visited, int Last), Expansion>();
            foreach (var state in frontier)
            {
                Route route = state.Route;
                for (int i = 0; i < choices.Count; i++)
                {
                    var option = choices[i];
                    Stop<TTile, TAction> stop = option.Candidate.Stop;
                    ulong bit = 1UL << i;
                    if ((route.Visited & bit) != 0 || !HasStock(route, stop.ItemId)
                        || !CanAffordDamage(route.Health, stop.Damage))
                        continue;

                    double net;
                    if (depth == 0)
                    {
                        net = option.Candidate.Net;
                    }
                    else
                    {
                        net = option.Candidate.Mask.UnclaimedValue(state.Claimed, valueById, out bool anyUnclaimed) - stop.Cost;
                        if (net < stop.MinimumNet || (net == 0 && !anyUnclaimed))
                            continue;
                    }

                    int? leg = route.Last < 0 ? option.Candidate.FromStart
                        : distance(choices[route.Last].Candidate.Stop.End, stop.Stand);
                    if (leg is not int walk)
                        continue;

                    ulong visited = route.Visited | bit;
                    var key = (visited, i);
                    int totalWalk = route.Walk + walk + option.RetreatWalk;
                    int firstLeg = route.Last < 0 ? walk : route.FirstLeg;
                    double totalNet = route.Net + net;
                    double totalTimeCost = route.TimeCost + option.TimeCost;
                    int extraWalk = DecisionRules.ExtraDistance(totalWalk, option.Candidate.ToExit, directToExit);
                    double score = DecisionRules.PickupNet(totalNet, extraWalk, walkCostPerTile, totalTimeCost);
                    if (next.TryGetValue(key, out var existing) && !Preferred(score, totalWalk, firstLeg, existing.Route))
                        continue;
                    var expanded = new Route(route, i, route.Last < 0 ? i : route.First, visited,
                        route.Health - stop.Damage, totalNet, totalWalk, firstLeg, totalTimeCost, score);
                    next[key] = new Expansion(expanded, state.Claimed);
                    bool qualifies = score > 0 && (!minimumFloorNet.HasValue || score >= minimumFloorNet.Value);
                    if (qualifies && (best is null || Preferred(score, totalWalk, firstLeg, best)))
                        best = expanded;
                }
            }

            if (depth + 1 == depthLimit)
                break;

            // Materialize the new claimed rocks only for routes that will actually branch again.
            IReadOnlyList<Expansion> kept = NextFrontier(next.Values);
            frontier = new Expansion[kept.Count];
            for (int i = 0; i < kept.Count; i++)
            {
                Expansion state = kept[i];
                frontier[i] = new Expansion(state.Route, state.Claimed.Union(choices[state.Route.Last].Candidate.Mask));
            }
        }

        if (best is null)
            return new([], 0);

        var actions = new List<TAction>();
        for (var route = best; route is not null && route.Last >= 0; route = route.Previous)
            actions.Add(choices[route.Last].Candidate.Stop.Action);
        actions.Reverse();
        return new(actions, best.Score);

        bool CanAffordDamage(int currentHealth, int damage) => damage <= 0
            || DecisionRules.CanAcceptDamage(currentHealth, damage, minimumHealth);

        int? RetreatDistance(Stop<TTile, TAction> stop) => EqualityComparer<TTile>.Default.Equals(stop.Stand, stop.End)
            ? 0 : distance(stop.Stand, stop.End);

        bool HasStock(Route route, string itemId)
        {
            int remaining = stock[itemId];
            for (var used = route; used is not null && used.Last >= 0; used = used.Previous)
            {
                if (choices[used.Last].Candidate.Stop.ItemId == itemId && --remaining == 0)
                    return false;
            }
            return true;
        }
    }

    private static bool Preferred(double score, int walk, int firstLeg, Route current) =>
        score > current.Score || (score == current.Score
            && (walk < current.Walk || (walk == current.Walk && firstLeg < current.FirstLeg)));

    private static IReadOnlyList<Candidate<TTile, TAction>> Shortlist<TTile, TAction>(
        List<Candidate<TTile, TAction>> viable, double[] valueById, double walkCostPerTile,
        int directToExit)
        where TTile : notnull
    {
        // Keep the whole set for small floors. On larger floors keep at most 36 distinct stops,
        // with places reserved for distinct coverage instead of equivalent positions for one blast.
        const int limit = 36;
        if (viable.Count <= limit)
            return viable;

        var ranked = viable.OrderByDescending(c => Score(c, c.Net))
            .ThenBy(c => c.FromStart).ThenBy(c => c.Position).ToArray();
        var result = new List<Candidate<TTile, TAction>>(limit);
        var represented = new HashSet<StoneMask>();
        var representatives = ranked.DistinctBy(c => c.Mask).ToArray();

        // Retain less lucrative first blasts that leave a different set of rocks available.
        var potential = new double[representatives.Length];
        for (int i = 0; i < representatives.Length; i++)
            potential[i] = representatives[i].Net;

        int greedyLimit = Math.Min(8, representatives.Length);
        for (int i = 0; i < greedyLimit; i++)
        {
            int best = -1;
            double bestRank = double.NegativeInfinity;
            for (int j = 0; j < representatives.Length; j++)
            {
                if (double.IsNegativeInfinity(potential[j]))
                    continue;

                double rank = Rank(j);
                if (best < 0 || rank > bestRank)
                {
                    best = j;
                    bestRank = rank;
                }
            }

            if (best < 0)
                break;

            var selected = representatives[best];
            result.Add(selected);
            represented.Add(selected.Mask);
            potential[best] = double.NegativeInfinity;
            StoneMask claimed = selected.Mask;
            for (int j = 0; j < representatives.Length; j++)
            {
                if (double.IsNegativeInfinity(potential[j]))
                    continue;

                var option = representatives[j];
                if (!option.Mask.Overlaps(claimed))
                    continue;

                double netAfter = option.Mask.UnclaimedValue(claimed, valueById, out _) - option.Stop.Cost;
                if (netAfter < potential[j])
                    potential[j] = netAfter;
            }
        }

        AddDistinct(ranked, 22);

        // Keep alternative approaches or consumables for coverage already represented in the list.
        var alternatives = new HashSet<StoneMask>();
        foreach (var option in ranked)
        {
            if (!represented.Contains(option.Mask) || alternatives.Contains(option.Mask)
                || result.Any(kept => SameApproach(kept, option)))
                continue;

            result.Add(option);
            alternatives.Add(option.Mask);
            if (alternatives.Count == 6)
                break;
        }

        return result;

        double Rank(int i) => Score(representatives[i], potential[i]);

        // Assume the retreat fits in the action time until the shortlist can afford to measure it.
        double Score(Candidate<TTile, TAction> candidate, double net) =>
            DecisionRules.PickupNet(net, DecisionRules.ExtraDistance(candidate.FromStart, candidate.ToExit, directToExit),
                walkCostPerTile, candidate.ActionCost + candidate.PickupCost);

        void AddDistinct(Candidate<TTile, TAction>[] ordered, int count)
        {
            for (int i = 0; i < ordered.Length; i++)
            {
                var option = ordered[i];
                if (!represented.Add(option.Mask))
                    continue;

                result.Add(option);
                if (--count == 0)
                    return;
            }
        }

        static bool SameApproach(Candidate<TTile, TAction> first, Candidate<TTile, TAction> second) =>
            first.Stop.ItemId == second.Stop.ItemId
            && EqualityComparer<TTile>.Default.Equals(first.Stop.Stand, second.Stop.Stand)
            && EqualityComparer<TTile>.Default.Equals(first.Stop.End, second.Stop.End)
            && first.Mask.Equals(second.Mask);
    }

    private static IReadOnlyList<Expansion> NextFrontier(IEnumerable<Expansion> routes)
    {
        var byScore = routes.OrderByDescending(state => state.Route.Score)
            .ThenBy(state => state.Route.Walk).ThenBy(state => state.Route.FirstLeg).ToArray();
        if (byScore.Length <= 36)
            return byScore;

        var result = new List<Expansion>(36);
        var included = new HashSet<(ulong Visited, int Last)>(36);
        for (int i = 0; i < 24; i++)
        {
            Expansion state = byScore[i];
            result.Add(state);
            included.Add((state.Route.Visited, state.Route.Last));
        }

        var seenFirst = new HashSet<int>();
        int remaining = 12;
        for (int i = 0; i < byScore.Length && remaining > 0; i++)
        {
            Expansion state = byScore[i];
            if (!seenFirst.Add(state.Route.First) || !included.Add((state.Route.Visited, state.Route.Last)))
                continue;

            result.Add(state);
            remaining--;
        }
        return result;
    }
}
