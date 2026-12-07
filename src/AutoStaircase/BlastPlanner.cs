using System;
using System.Collections.Generic;
using System.Linq;

namespace AutoStaircase;

internal static class BlastPlanner
{
    internal const int MaximumStops = 4;

    internal sealed record Stop<TTile, TAction>(TAction Action, TTile Stand, TTile End,
        IReadOnlyList<TTile> Stones, string ItemId, int Cost, int MinimumNet, int Damage,
        double ActionSeconds = 0, double PickupSeconds = 0);

    internal readonly record struct Plan<TAction>(IReadOnlyList<TAction> Actions, double Net);

    private readonly record struct Candidate<TTile, TAction>(Stop<TTile, TAction> Stop, int Position, int FromStart,
        int ToExit, double Net, double ActionCost, double PickupCost);

    private sealed record Route(Route? Previous, int Last, int First, ulong Visited, int Health,
        double Net, int Walk, int FirstLeg, double TimeCost, double Score);

    private readonly record struct Expansion<TTile>(Route Route, HashSet<TTile> Claimed);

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
            if (net >= stop.MinimumNet)
                viable.Add(new Candidate<TTile, TAction>(stop, i, fromStart, exitWalk, net,
                    stop.ActionSeconds * timeValuePerSecond, stop.PickupSeconds * timeValuePerSecond));
        }

        var shortlist = Shortlist(viable, stoneValues, walkCostPerTile, directToExit);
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
        var frontier = new[] { new Expansion<TTile>(new Route(null, -1, -1, 0, health, 0, 0, 0, 0, 0), new HashSet<TTile>()) };
        Route? best = null;
        int depthLimit = Math.Min(limit, MaximumStops);
        for (int depth = 0; depth < depthLimit && frontier.Length > 0; depth++)
        {
            var next = new Dictionary<(ulong Visited, int Last), Expansion<TTile>>();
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

                    double net = DecisionRules.BlastNet(stop.Stones, stoneValues, stop.Cost, state.Claimed);
                    if (net < stop.MinimumNet || (net == 0 && stop.Stones.All(state.Claimed.Contains)))
                        continue;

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
                    next[key] = new Expansion<TTile>(expanded, state.Claimed);
                    bool qualifies = score > 0 && (!minimumFloorNet.HasValue || score >= minimumFloorNet.Value);
                    if (qualifies && (best is null || Preferred(score, totalWalk, firstLeg, best)))
                        best = expanded;
                }
            }

            if (depth + 1 == depthLimit)
                break;

            // Materialize the new claimed rocks only for routes that will actually branch again.
            frontier = NextFrontier(next.Values).Select(state =>
            {
                var claimed = new HashSet<TTile>(state.Claimed);
                claimed.UnionWith(choices[state.Route.Last].Candidate.Stop.Stones);
                return new Expansion<TTile>(state.Route, claimed);
            }).ToArray();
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
        List<Candidate<TTile, TAction>> viable, IReadOnlyDictionary<TTile, double> values, double walkCostPerTile,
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
        var comparer = new CoverageComparer<TTile>();
        var represented = new HashSet<IReadOnlyList<TTile>>(comparer);
        var representatives = ranked.DistinctBy(c => c.Stop.Stones, comparer).ToArray();

        // Retain less lucrative first blasts that leave a different set of rocks available.
        var potential = representatives.Select(c => c.Net).ToArray();
        for (int i = 0; i < Math.Min(8, representatives.Length); i++)
        {
            int best = 0;
            for (int j = 1; j < representatives.Length; j++)
            {
                if (Rank(j) > Rank(best))
                    best = j;
            }

            var selected = representatives[best];
            result.Add(selected);
            represented.Add(selected.Stop.Stones);
            potential[best] = double.NegativeInfinity;
            var claimed = new HashSet<TTile>(selected.Stop.Stones);
            for (int j = 0; j < representatives.Length; j++)
            {
                var option = representatives[j].Stop;
                potential[j] = Math.Min(potential[j], DecisionRules.BlastNet(option.Stones, values, option.Cost, claimed));
            }
        }

        AddDistinct(ranked, 22);

        // Keep alternative approaches or consumables for coverage already represented in the list.
        var alternatives = new HashSet<IReadOnlyList<TTile>>(comparer);
        foreach (var option in ranked)
        {
            if (!represented.Contains(option.Stop.Stones) || alternatives.Contains(option.Stop.Stones)
                || result.Any(kept => SameApproach(kept.Stop, option.Stop)))
                continue;

            result.Add(option);
            alternatives.Add(option.Stop.Stones);
            if (alternatives.Count == 6)
                break;
        }

        return result;

        double Rank(int i) => Score(representatives[i], potential[i]);

        // Assume the retreat fits in the action time until the shortlist can afford to measure it.
        double Score(Candidate<TTile, TAction> candidate, double net) =>
            DecisionRules.PickupNet(net, DecisionRules.ExtraDistance(candidate.FromStart, candidate.ToExit, directToExit),
                walkCostPerTile, candidate.ActionCost + candidate.PickupCost);

        void AddDistinct(IEnumerable<Candidate<TTile, TAction>> ordered, int count)
        {
            foreach (var option in ordered)
            {
                if (!represented.Add(option.Stop.Stones))
                    continue;

                result.Add(option);
                if (--count == 0)
                    return;
            }
        }

        bool SameApproach(Stop<TTile, TAction> first, Stop<TTile, TAction> second) => first.ItemId == second.ItemId
            && EqualityComparer<TTile>.Default.Equals(first.Stand, second.Stand)
            && EqualityComparer<TTile>.Default.Equals(first.End, second.End)
            && comparer.Equals(first.Stones, second.Stones);
    }

    private static IEnumerable<Expansion<TTile>> NextFrontier<TTile>(IEnumerable<Expansion<TTile>> routes)
    {
        var byScore = routes.OrderByDescending(state => state.Route.Score)
            .ThenBy(state => state.Route.Walk).ThenBy(state => state.Route.FirstLeg).ToArray();
        if (byScore.Length <= 36)
            return byScore;

        var result = byScore.Take(24).ToList();
        var included = result.Select(state => (state.Route.Visited, state.Route.Last)).ToHashSet();
        Add(byScore.DistinctBy(state => state.Route.First), 12);
        return result;

        void Add(IEnumerable<Expansion<TTile>> ordered, int count)
        {
            foreach (var state in ordered)
            {
                if (!included.Add((state.Route.Visited, state.Route.Last)))
                    continue;

                result.Add(state);
                if (--count == 0)
                    return;
            }
        }
    }

    private sealed class CoverageComparer<TTile> : IEqualityComparer<IReadOnlyList<TTile>> where TTile : notnull
    {
        public bool Equals(IReadOnlyList<TTile>? first, IReadOnlyList<TTile>? second) => ReferenceEquals(first, second)
            || (first is not null && second is not null && first.Count == second.Count
                && (first.SequenceEqual(second) || first.All(second.Contains)));

        public int GetHashCode(IReadOnlyList<TTile> stones)
        {
            int sum = 0;
            int xor = 0;
            foreach (TTile tile in stones)
            {
                int hash = EqualityComparer<TTile>.Default.GetHashCode(tile);
                sum = unchecked(sum + hash);
                xor ^= hash;
            }
            return HashCode.Combine(stones.Count, sum, xor);
        }
    }
}
