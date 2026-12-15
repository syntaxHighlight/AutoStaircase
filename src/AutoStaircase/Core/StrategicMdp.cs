using System;
using System.Collections.Concurrent;

namespace AutoStaircase;

public enum MiningGoal
{
    MaxValue,
    TargetItems,
    ReachFloor
}

internal enum DungeonKind
{
    SkullCavern,
    Mines,
    Volcano
}

internal readonly record struct StrategicState(
    DungeonKind Dungeon,
    MiningGoal Goal,
    int Aggressiveness,
    int TimeOfDay,
    int ClosingTime,
    int Depth,
    int TargetFloor,
    int Staircases,
    int Bombs,
    int ExplosiveAmmo,
    int StaircaseCostOverride,
    double ObservedRatePerSecond,
    bool IsMultiplayer = false,
    double YieldScale = 1.0);

internal readonly record struct ShadowPrices(
    double ValuePerSecond,
    double StaircaseShadowCost,
    double ExtraFloorBonus,
    double FloorEntryThreshold)
{
    internal ShadowPrices ForStaircaseUse(StrategicState state, bool descendFirst, FloorSnapshot floor)
    {
        if (floor.StaircasePlacements.Count == 0 || descendFirst || state.Goal == MiningGoal.ReachFloor
            || state.StaircaseCostOverride > 0 || (floor.IsInfested && floor.SkipInfestedWithStaircase))
            return this;

        // Cross-day staircase replacement cost adapts smoothly to staircase abundance:
        // abundant stocks stay low enough to skip barren floors promptly while still
        // preferring a 1-second-away existing ladder, and preserve floor entry screening.
        double remainingSec = StrategicMdp.RemainingRealSeconds(state.Dungeon, state.TimeOfDay, state.ClosingTime, state.IsMultiplayer);
        double usableFloors = Math.Max(1.0, remainingSec / 6.0);
        double coverage = state.Staircases / usableFloors;
        double abundance = Math.Clamp((coverage - 0.8) / 1.4, 0.0, 1.0);
        double floorSeconds = 2.2 - 1.05 * abundance;
        double jadeAnchor = 250.0 * Math.Clamp(state.YieldScale, 0.5, 4.0);
        double crossDayFloor = remainingSec > 0.0 ? Math.Max(jadeAnchor, floorSeconds * ValuePerSecond) : 0.0;
        double entryKeep = floor.HasExistingExit ? 1.0 : Math.Clamp(coverage, 0.25, 1.0);

        return this with
        {
            StaircaseShadowCost = Math.Max(StaircaseShadowCost, crossDayFloor),
            FloorEntryThreshold = FloorEntryThreshold * entryKeep
        };
    }
}

internal sealed class StrategicMdp
{
    private const int TimeBuckets = 40;
    private const double MaxHorizonSeconds = 1080.0; // 06:00 -> 26:00 in Skull Cavern (1200 game min * 0.9 s/min)
    private const double Dt = MaxHorizonSeconds / TimeBuckets; // 27.0s per bucket

    // 31 depth knots (0..30), denser where the Skull Cavern iridium ramp is steepest.
    private static readonly double[] DepthGrid =
    {
        0, 10, 20, 30, 40, 50, 60, 75, 90, 105,
        120, 140, 160, 180, 200, 225, 250, 280, 310, 350,
        400, 450, 500, 560, 620, 700, 780, 860, 950, 1050,
        1200
    };

    // 42 staircase knots (0..41), fine-grained when staircases are scarce and extending past MaxHorizonSeconds/stairTau.
    private static readonly double[] StairGrid =
    {
        0, 1, 2, 3, 4, 5, 6, 8, 10, 12,
        15, 18, 22, 26, 30, 35, 40, 46, 52, 60,
        68, 76, 85, 95, 105, 120, 135, 150, 170, 190,
        215, 240, 270, 300, 340, 380, 430, 500, 600, 750,
        950, 1200
    };

    private const int DepthCount = 31;
    private const int StairCount = 42;
    private const double ReachFloorStepReward = 4200.0;

    private readonly record struct DpCacheKey(MiningGoal Goal, int TargetFloor, bool HasExplosives);

    private sealed class DpTable
    {
        private readonly double[] values;
        private readonly double[]? oreValues;

        internal DpTable(double[] values, double[]? oreValues = null)
        {
            this.values = values;
            this.oreValues = oreValues;
        }

        internal double Lookup(double timeSeconds, double depth, double stairs) =>
            LookupArray(values, timeSeconds, depth, stairs);

        internal double LookupOre(double timeSeconds, double depth, double stairs) =>
            LookupArray(oreValues ?? values, timeSeconds, depth, stairs);

        private static double LookupArray(double[] data, double timeSeconds, double depth, double stairs)
        {
            double clampedTime = Math.Clamp(timeSeconds, 0.0, MaxHorizonSeconds);
            double tScaled = clampedTime / Dt;
            int t0 = Math.Min(TimeBuckets - 1, (int)tScaled);
            int t1 = t0 + 1;
            double ft = Math.Clamp(tScaled - t0, 0.0, 1.0);

            FindBracket(DepthGrid, depth, out int d0, out int d1, out double fd);
            FindBracket(StairGrid, stairs, out int s0, out int s1, out double fs);

            double c000 = data[Index(t0, d0, s0)];
            double c001 = data[Index(t0, d0, s1)];
            double c010 = data[Index(t0, d1, s0)];
            double c011 = data[Index(t0, d1, s1)];
            double c100 = data[Index(t1, d0, s0)];
            double c101 = data[Index(t1, d0, s1)];
            double c110 = data[Index(t1, d1, s0)];
            double c111 = data[Index(t1, d1, s1)];

            double c00 = c000 + (c001 - c000) * fs;
            double c01 = c010 + (c011 - c010) * fs;
            double c10 = c100 + (c101 - c100) * fs;
            double c11 = c110 + (c111 - c110) * fs;

            double c0 = c00 + (c01 - c00) * fd;
            double c1 = c10 + (c11 - c10) * fd;

            return c0 + (c1 - c0) * ft;
        }
    }

    private static readonly ConcurrentDictionary<DpCacheKey, DpTable> skullCache = new();

    internal int CachedTableCount => skullCache.Count;

    internal ShadowPrices Evaluate(StrategicState state)
    {
        return state.Dungeon switch
        {
            DungeonKind.SkullCavern => EvaluateSkullCavern(state),
            DungeonKind.Mines => EvaluateMines(state),
            DungeonKind.Volcano => EvaluateVolcano(state),
            _ => EvaluateSkullCavern(state)
        };
    }

    internal static double ComputeYieldScale(double currentReferenceValue, double baselineReferenceValue)
    {
        if (baselineReferenceValue <= 1e-6 || !double.IsFinite(currentReferenceValue) || currentReferenceValue <= 0.0)
            return 1.0;
        return Math.Clamp(currentReferenceValue / baselineReferenceValue, 0.25, 25.0);
    }

    internal static double ExplosiveCostMultiplier(int bombs, int explosiveAmmo, double remainingSeconds)
    {
        double units = Math.Max(0, bombs) + Math.Max(0, explosiveAmmo) * 0.5;
        double expectedNeed = Math.Clamp(remainingSeconds / 18.0, 4.0, 40.0);
        if (units >= expectedNeed)
            return 1.0;

        double deficit = 1.0 - units / expectedNeed;
        return 1.0 + 0.8 * deficit * deficit;
    }

    internal static double RemainingRealSeconds(
        DungeonKind dungeon,
        int timeOfDay,
        int closingTime,
        bool isMultiplayer = false)
    {
        int remainingMinutes = Math.Max(0, GameMinutes(closingTime) - GameMinutes(timeOfDay));
        // Vanilla 1.6.15: 9s per 10 in-game minutes in singleplayer Skull Cavern;
        // 7s in multiplayer Skull Cavern, Mines, and Volcano.
        double secondsPerGameMinute = dungeon == DungeonKind.SkullCavern && !isMultiplayer ? 0.9 : 0.7;
        return remainingMinutes * secondsPerGameMinute;
    }

    private ShadowPrices EvaluateSkullCavern(StrategicState state)
    {
        double remainingSec = Math.Clamp(
            RemainingRealSeconds(DungeonKind.SkullCavern, state.TimeOfDay, state.ClosingTime, state.IsMultiplayer),
            0.0,
            MaxHorizonSeconds);
        int depth = Math.Max(0, state.Depth);
        int stairs = Math.Max(0, state.Staircases);
        int targetFloor = state.Goal == MiningGoal.ReachFloor ? Math.Clamp(state.TargetFloor, 1, 10_000) : 0;
        int dpTargetFloor = Math.Min(targetFloor, 1200);
        bool isReachFloor = state.Goal == MiningGoal.ReachFloor;

        double explosiveUnits = Math.Max(0, state.Bombs) + Math.Max(0, state.ExplosiveAmmo) * 0.5;
        double explosiveWeight = Math.Clamp(explosiveUnits / 12.0, 0.0, 1.0);

        double rawOreDvDt, rawVirtualDvDt, rawOreDvDs, rawVirtualDvDs, rawOreDvDd, rawVirtualDvDd;
        if (explosiveWeight >= 1.0)
        {
            DpTable table = skullCache.GetOrAdd(new DpCacheKey(state.Goal, dpTargetFloor, HasExplosives: true), SolveSkullCavernTable);
            EvaluateSkullDerivatives(table, remainingSec, depth, stairs, isReachFloor, targetFloor,
                out rawOreDvDt, out rawVirtualDvDt, out rawOreDvDs, out rawVirtualDvDs, out rawOreDvDd, out rawVirtualDvDd);
        }
        else if (explosiveWeight <= 0.0)
        {
            DpTable table = skullCache.GetOrAdd(new DpCacheKey(state.Goal, dpTargetFloor, HasExplosives: false), SolveSkullCavernTable);
            EvaluateSkullDerivatives(table, remainingSec, depth, stairs, isReachFloor, targetFloor,
                out rawOreDvDt, out rawVirtualDvDt, out rawOreDvDs, out rawVirtualDvDs, out rawOreDvDd, out rawVirtualDvDd);
        }
        else
        {
            DpTable tableHigh = skullCache.GetOrAdd(new DpCacheKey(state.Goal, dpTargetFloor, HasExplosives: true), SolveSkullCavernTable);
            DpTable tableLow = skullCache.GetOrAdd(new DpCacheKey(state.Goal, dpTargetFloor, HasExplosives: false), SolveSkullCavernTable);
            EvaluateSkullDerivatives(tableHigh, remainingSec, depth, stairs, isReachFloor, targetFloor,
                out double hOreDt, out double hVirtDt, out double hOreDs, out double hVirtDs, out double hOreDd, out double hVirtDd);
            EvaluateSkullDerivatives(tableLow, remainingSec, depth, stairs, isReachFloor, targetFloor,
                out double lOreDt, out double lVirtDt, out double lOreDs, out double lVirtDs, out double lOreDd, out double lVirtDd);

            double lowW = 1.0 - explosiveWeight;
            rawOreDvDt = lOreDt * lowW + hOreDt * explosiveWeight;
            rawVirtualDvDt = lVirtDt * lowW + hVirtDt * explosiveWeight;
            rawOreDvDs = lOreDs * lowW + hOreDs * explosiveWeight;
            rawVirtualDvDs = lVirtDs * lowW + hVirtDs * explosiveWeight;
            rawOreDvDd = lOreDd * lowW + hOreDd * explosiveWeight;
            rawVirtualDvDd = lVirtDd * lowW + hVirtDd * explosiveWeight;
        }

        double aggr = Math.Clamp(state.Aggressiveness, -50, 50) / 50.0; // -1..+1
        double timeFactor = Math.Pow(1.6, aggr);
        double stairFactor = Math.Pow(0.65, aggr);
        double floorFactor = Math.Pow(1.35, aggr);
        double entryFactor = Math.Pow(1.4, aggr);

        // Deep Skull Cavern with abundant staircases (effectively free floor rerolls):
        // elevate opportunity cost and entry screening so we burst dense high-yield clusters
        // and immediately staircase past scattered scraps.
        double deepFactor = Math.Clamp((depth - 100.0) / 500.0, 0.0, 1.0);
        double ultraDeepFactor = Math.Clamp((depth - 600.0) / 1400.0, 0.0, 1.0);
        double freeStairThreshold = remainingSec / 5.0;
        double surplusFactor = explosiveWeight > 0.0 && remainingSec > 1.0 && stairs > freeStairThreshold
            ? explosiveWeight * Math.Clamp((stairs / Math.Max(1.0, freeStairThreshold) - 1.0) / 0.5, 0.0, 1.0)
            : 0.0;
        double cherryPickRateBoost = 1.0 + surplusFactor * (0.30 * deepFactor + 0.25 * ultraDeepFactor);
        double cherryPickSetupSeconds = surplusFactor * (0.25 * deepFactor + 0.20 * ultraDeepFactor);

        // Smoothly anchor pure ore rate with observed harvest rate; never blend virtual ReachFloor reward.
        double yieldScale = Math.Clamp(state.YieldScale, 0.25, 25.0);
        double scaledRawOreDvDt = rawOreDvDt * yieldScale;
        double modelOreRate = scaledRawOreDvDt * cherryPickRateBoost;
        double blendedOreRate = BlendWithObserved(modelOreRate, state.ObservedRatePerSecond);
        double yieldMultiplier = scaledRawOreDvDt > 1e-6
            ? Math.Clamp(blendedOreRate / scaledRawOreDvDt, 0.5, 8.0)
            : 1.0;

        double valuePerSecond = Math.Max(1.0, (blendedOreRate + rawVirtualDvDt) * timeFactor);

        // Synchronize effective yield multiplier to staircase shadow cost and extra floor bonus.
        double scaledDvDs = rawOreDvDs * yieldScale * yieldMultiplier + rawVirtualDvDs;
        double staircaseShadowCost = Math.Max(Math.Max(0, state.StaircaseCostOverride), scaledDvDs * stairFactor);

        double scaledDvDd = rawOreDvDd * yieldScale * yieldMultiplier + rawVirtualDvDd;
        double extraFloorBonus = Math.Max(0.0, scaledDvDd * floorFactor);

        // Minimum positive net gain over immediately leaving to justify starting floor mining.
        double shallowRatio = Math.Clamp((150.0 - depth) / 150.0, 0.0, 1.0);
        double setupSeconds = 1.0 + (stairs > 0 ? 0.6 * shallowRatio : 0.0) + cherryPickSetupSeconds;
        double floorEntryThreshold = Math.Max(0.0, valuePerSecond * setupSeconds * entryFactor);
        if (isReachFloor && depth < targetFloor)
            floorEntryThreshold += extraFloorBonus * 0.45;

        return new ShadowPrices(valuePerSecond, staircaseShadowCost, extraFloorBonus, floorEntryThreshold);
    }

    private static void EvaluateSkullDerivatives(
        DpTable table,
        double remainingSec,
        int depth,
        int stairs,
        bool isReachFloor,
        int targetFloor,
        out double rawOreDvDt,
        out double rawVirtualDvDt,
        out double rawOreDvDs,
        out double rawVirtualDvDs,
        out double rawOreDvDd,
        out double rawVirtualDvDd)
    {
        // Partial derivative dV/dt (opportunity cost of time).
        double tLo = Math.Max(0.0, remainingSec - 13.5);
        double tHi = Math.Min(MaxHorizonSeconds, Math.Max(tLo + 1.0, remainingSec + 13.5));
        double rawTotalDvDt;
        if (remainingSec <= 0.0)
        {
            rawTotalDvDt = Math.Max(0.0, table.Lookup(1.0, depth, stairs));
            rawOreDvDt = Math.Max(0.0, table.LookupOre(1.0, depth, stairs));
        }
        else
        {
            double invSpan = 1.0 / (tHi - tLo);
            rawTotalDvDt = Math.Max(0.0, (table.Lookup(tHi, depth, stairs) - table.Lookup(tLo, depth, stairs)) * invSpan);
            rawOreDvDt = Math.Max(0.0, (table.LookupOre(tHi, depth, stairs) - table.LookupOre(tLo, depth, stairs)) * invSpan);
        }
        rawVirtualDvDt = Math.Max(0.0, rawTotalDvDt - rawOreDvDt);

        // Partial derivative dV/ds (shadow cost of consuming 1 staircase).
        double maxStairKnot = StairGrid[StairCount - 1];
        if (remainingSec <= 0.0 || stairs > maxStairKnot)
        {
            rawOreDvDs = 0.0;
            rawVirtualDvDs = 0.0;
        }
        else
        {
            double sHi = stairs >= 1 ? stairs : 1.0;
            double sLo = stairs >= 1 ? stairs - 1.0 : 0.0;
            double rawTotalDvDs = Math.Max(0.0, table.Lookup(remainingSec, depth, sHi) - table.Lookup(remainingSec, depth, sLo));
            rawOreDvDs = Math.Max(0.0, table.LookupOre(remainingSec, depth, sHi) - table.LookupOre(remainingSec, depth, sLo));
            rawVirtualDvDs = Math.Max(0.0, rawTotalDvDs - rawOreDvDs);
        }

        // Partial derivative dV/dd (marginal value of descending 1 extra floor).
        if (remainingSec <= 0.0)
        {
            rawOreDvDd = 0.0;
            rawVirtualDvDd = 0.0;
        }
        else
        {
            const double step = 5.0;
            if (depth < 1195)
            {
                rawOreDvDd = Math.Max(0.0, (table.LookupOre(remainingSec, depth + step, stairs) - table.LookupOre(remainingSec, depth, stairs)) / step);
            }
            else
            {
                double edgeSlope = Math.Max(0.0, (table.LookupOre(remainingSec, 1200.0, stairs) - table.LookupOre(remainingSec, 1200.0 - step, stairs)) / step);
                double beyondDecay = depth > 1200 ? Math.Exp(-(depth - 1200.0) / 260.0) : 1.0;
                rawOreDvDd = edgeSlope * beyondDecay;
            }

            double reachHorizon = Math.Clamp(remainingSec / 15.0, 0.0, 1.0);
            rawVirtualDvDd = isReachFloor && depth < targetFloor ? ReachFloorStepReward * reachHorizon : 0.0;
        }
    }

    private static ShadowPrices EvaluateMines(StrategicState state)
    {
        double remainingSec = RemainingRealSeconds(DungeonKind.Mines, state.TimeOfDay, state.ClosingTime, state.IsMultiplayer);
        int depth = Math.Clamp(state.Depth, 0, 120);
        int targetFloor = Math.Clamp(state.TargetFloor > 0 ? state.TargetFloor : 120, 1, 120);
        int stairs = Math.Max(0, state.Staircases);
        double explosiveUnits = Math.Max(0, state.Bombs) + Math.Max(0, state.ExplosiveAmmo) * 0.5;
        double explosiveWeight = Math.Clamp(explosiveUnits / 10.0, 0.0, 1.0);
        double horizonFactor = Math.Clamp(remainingSec / 15.0, 0.0, 1.0);

        double aggr = Math.Clamp(state.Aggressiveness, -50, 50) / 50.0;
        double timeFactor = Math.Pow(1.5, aggr);
        double stairFactor = Math.Pow(0.65, aggr);
        double floorFactor = Math.Pow(1.35, aggr);
        double entryFactor = Math.Pow(1.35, aggr);

        // Ordinary Mines tier value rates (Copper 1-39, Iron 40-79, Gold 80-120).
        double tierRate = depth switch
        {
            < 40 => 40.0 + depth * 0.6,
            < 80 => 75.0 + (depth - 40) * 1.1,
            _ => 135.0 + (depth - 80) * 0.8
        };
        if (state.Goal == MiningGoal.TargetItems)
            tierRate *= 1.15;
        double yieldScale = Math.Clamp(state.YieldScale, 0.25, 25.0);
        tierRate *= (0.7 + 0.3 * explosiveWeight) * yieldScale;

        double blendedRate = BlendWithObserved(tierRate, state.ObservedRatePerSecond);
        double yieldMultiplier = Math.Clamp(blendedRate / Math.Max(1.0, tierRate), 0.5, 8.0);
        double valuePerSecond = Math.Max(1.0, blendedRate * timeFactor);

        int floorsToTarget = Math.Max(0, targetFloor - depth);
        double extraFloorBonus;
        double rawStairShadow;
        double entryThreshold;

        if (state.Goal == MiningGoal.ReachFloor && floorsToTarget > 0)
        {
            double urgency = remainingSec > 1.0 ? Math.Clamp((floorsToTarget * 10.0) / remainingSec, 0.7, 3.0) : 3.0;
            double rushBaseRate = Math.Max(tierRate, blendedRate);
            valuePerSecond = Math.Max(valuePerSecond, rushBaseRate * urgency * timeFactor);
            extraFloorBonus = Math.Max(1800.0, valuePerSecond * 14.0) * floorFactor * horizonFactor;

            // If player has more staircases than floors remaining to target, spending them is nearly free.
            double surplusRatio = stairs <= 0 ? 0.0 : (double)stairs / floorsToTarget;
            rawStairShadow = remainingSec <= 0.0 || surplusRatio >= 1.25
                ? 0.0
                : valuePerSecond * 5.0 * Math.Clamp(1.25 - surplusRatio, 0.0, 1.25) * horizonFactor;
            entryThreshold = valuePerSecond * 2.5 * entryFactor + extraFloorBonus * 0.4;
        }
        else
        {
            // Modest gradient below gold tier (floor 80), flatter once in gold tier.
            double rawFloorGrad = (depth < 80 ? (80 - depth) * 3.5 + 40.0 : 25.0) * yieldScale * yieldMultiplier;
            extraFloorBonus = rawFloorGrad * floorFactor * horizonFactor;

            // Staircase value decays as staircase stock exceeds what can be spent in remaining time.
            double maxUsableFloors = Math.Max(1.0, remainingSec / 6.0);
            double scarcity = Math.Clamp(1.0 - stairs / (maxUsableFloors * 1.1), 0.0, 1.0);
            rawStairShadow = remainingSec <= 0.0 ? 0.0 : valuePerSecond * 4.5 * scarcity * horizonFactor;
            entryThreshold = Math.Max(0.0, valuePerSecond * 1.0 * entryFactor);
        }

        double staircaseShadowCost = Math.Max(Math.Max(0, state.StaircaseCostOverride), rawStairShadow * stairFactor);
        return new ShadowPrices(valuePerSecond, staircaseShadowCost, extraFloorBonus, entryThreshold);
    }

    private static ShadowPrices EvaluateVolcano(StrategicState state)
    {
        double remainingSec = RemainingRealSeconds(DungeonKind.Volcano, state.TimeOfDay, state.ClosingTime, state.IsMultiplayer);
        int targetFloor = Math.Clamp(state.TargetFloor > 0 ? state.TargetFloor : 10, 1, 10);
        int depth = Math.Clamp(state.Depth, 0, targetFloor);
        int floorsLeft = Math.Max(1, targetFloor - depth);
        double horizonFactor = Math.Clamp(remainingSec / 15.0, 0.0, 1.0);

        double aggr = Math.Clamp(state.Aggressiveness, -50, 50) / 50.0;
        double timeFactor = Math.Pow(1.5, aggr);
        double floorFactor = Math.Pow(1.35, aggr);
        double entryFactor = Math.Pow(1.3, aggr);

        // Volcano floors average ~30s traverse time; reaching Caldera Forge (floor 10) creates urgency.
        double urgency = remainingSec > 1.0 ? Math.Clamp((floorsLeft * 35.0) / remainingSec, 0.55, 3.5) : 3.5;
        double yieldScale = Math.Clamp(state.YieldScale, 0.25, 25.0);
        double baseRate = (state.Goal == MiningGoal.TargetItems ? 175.0 : 145.0) * yieldScale;
        double blendedRate = BlendWithObserved(baseRate, state.ObservedRatePerSecond);
        double effectiveRate = state.Goal == MiningGoal.ReachFloor && depth < targetFloor
            ? Math.Max(baseRate, blendedRate)
            : blendedRate;
        double valuePerSecond = Math.Max(1.0, effectiveRate * urgency * timeFactor);

        double goalBoost = state.Goal == MiningGoal.ReachFloor && depth < targetFloor ? 1.8 : 1.0;
        double extraFloorBonus = Math.Max(300.0, valuePerSecond * 12.0 * goalBoost) * floorFactor * horizonFactor;

        // Volcano does not allow backpack staircases; keep finite non-negative shadow cost.
        double staircaseShadowCost = Math.Max(0, state.StaircaseCostOverride);
        double entryThreshold = Math.Max(0.0, valuePerSecond * (0.8 * urgency) * entryFactor);

        return new ShadowPrices(valuePerSecond, staircaseShadowCost, extraFloorBonus, entryThreshold);
    }

    private static DpTable SolveSkullCavernTable(DpCacheKey key)
    {
        int totalCells = (TimeBuckets + 1) * DepthCount * StairCount;
        var values = new double[totalCells];
        double[]? oreValues = key.Goal == MiningGoal.ReachFloor ? new double[totalCells] : null;

        double mineTau = key.HasExplosives ? 7.5 : 11.0;
        double quickTau = key.HasExplosives ? 4.2 : 6.0;
        const double stairTau = 1.2;

        // Average floor gain per natural exit in Skull Cavern (~20% shaft with ~6-floor fall -> ~2.0-2.2 floors).
        const double mineDeltaD = 2.2;
        const double quickDeltaD = 2.0;
        const double stairDeltaD = 1.0;

        for (int t = 1; t <= TimeBuckets; t++)
        {
            for (int d = DepthCount - 1; d >= 0; d--)
            {
                double depth = DepthGrid[d];
                double dGap = d < DepthCount - 1 ? DepthGrid[d + 1] - depth : 0.0;

                double floorYield = ExpectedSkullFloorYield(depth, key.Goal, key.HasExplosives);
                double mineConsumable = key.HasExplosives ? Math.Min(floorYield * 0.20, 600.0) : 0.0;
                double quickConsumable = key.HasExplosives ? Math.Min(floorYield * 0.05, 180.0) : 0.0;
                double netMineOre = Math.Max(0.0, floorYield - mineConsumable);
                double netQuickOre = Math.Max(0.0, floorYield * 0.22 - quickConsumable);

                double mineReward = netMineOre + ReachProgressBonus(depth, mineDeltaD, key);
                double quickReward = netQuickOre + ReachProgressBonus(depth, quickDeltaD, key);
                double stairReward = ReachProgressBonus(depth, stairDeltaD, key);

                for (int s = 0; s < StairCount; s++)
                {
                    int bestAction = 0;
                    double best = EvaluateNoStairTransition(values, t, d, s, dGap, mineTau, mineDeltaD, mineReward);
                    double quick = EvaluateNoStairTransition(values, t, d, s, dGap, quickTau, quickDeltaD, quickReward);
                    if (quick > best)
                    {
                        best = quick;
                        bestAction = 1;
                    }

                    double sGap = 0.0;
                    if (s > 0)
                    {
                        sGap = StairGrid[s] - StairGrid[s - 1];
                        double stair = EvaluateStairTransition(values, t, d, s, dGap, sGap, stairTau, stairDeltaD, stairReward);
                        if (stair > best)
                        {
                            best = stair;
                            bestAction = 2;
                        }
                    }

                    int idx = Index(t, d, s);
                    values[idx] = best;

                    if (oreValues is not null)
                    {
                        oreValues[idx] = bestAction switch
                        {
                            0 => EvaluateNoStairTransition(oreValues, t, d, s, dGap, mineTau, mineDeltaD, netMineOre),
                            1 => EvaluateNoStairTransition(oreValues, t, d, s, dGap, quickTau, quickDeltaD, netQuickOre),
                            _ => EvaluateStairTransition(oreValues, t, d, s, dGap, sGap, stairTau, stairDeltaD, 0.0)
                        };
                    }
                }
            }
        }

        return new DpTable(values, oreValues);
    }

    private static double ExpectedSkullFloorYield(double depth, MiningGoal goal, bool hasExplosives)
    {
        // Stardew 1.6.15 Skull Cavern iridium density curve: rises monotonically from floor 1
        // through 100/300 and approaches a high-iridium saturation plateau near 1000+.
        double saturation = 1.0 - Math.Exp(-Math.Max(0.0, depth) / 260.0);
        double yield = 500.0 + 10_200.0 * saturation;

        if (goal == MiningGoal.TargetItems)
        {
            // Emphasize target-rich deep iridium/prismatic floors over shallow mixed-ore floors.
            double deepEmphasis = 0.65 + 0.65 * saturation;
            yield *= deepEmphasis;
        }
        else if (goal == MiningGoal.ReachFloor)
        {
            yield *= 0.9;
        }

        if (!hasExplosives)
            yield *= 0.45;

        return yield;
    }

    private static double ReachProgressBonus(double depth, double deltaD, DpCacheKey key)
    {
        if (key.Goal != MiningGoal.ReachFloor || depth >= key.TargetFloor)
            return 0.0;

        double gained = Math.Min(deltaD, key.TargetFloor - depth);
        return gained * ReachFloorStepReward;
    }

    private static double EvaluateNoStairTransition(
        double[] values,
        int t,
        int d,
        int s,
        double dGap,
        double tau,
        double deltaD,
        double reward)
    {
        double alpha = Math.Min(1.0, tau / Dt);
        double oneMinusAlpha = 1.0 - alpha;

        if (d == DepthCount - 1)
            return values[Index(t - 1, d, s)] + reward / alpha;

        double beta = Math.Min(1.0, deltaD / dGap);
        double oneMinusBeta = 1.0 - beta;
        double stay = oneMinusAlpha * oneMinusBeta;
        double rhs = reward
            + oneMinusAlpha * beta * values[Index(t, d + 1, s)]
            + alpha * oneMinusBeta * values[Index(t - 1, d, s)]
            + alpha * beta * values[Index(t - 1, d + 1, s)];
        return rhs / (1.0 - stay);
    }

    private static double EvaluateStairTransition(
        double[] values,
        int t,
        int d,
        int s,
        double dGap,
        double sGap,
        double tau,
        double deltaD,
        double reward)
    {
        double alpha = Math.Min(1.0, tau / Dt);
        double oneMinusAlpha = 1.0 - alpha;
        double gamma = Math.Min(1.0, 1.0 / sGap);
        double oneMinusGamma = 1.0 - gamma;

        if (d == DepthCount - 1)
        {
            double stay2 = oneMinusAlpha * oneMinusGamma;
            double rhs2 = reward
                + oneMinusAlpha * gamma * values[Index(t, d, s - 1)]
                + alpha * oneMinusGamma * values[Index(t - 1, d, s)]
                + alpha * gamma * values[Index(t - 1, d, s - 1)];
            return rhs2 / (1.0 - stay2);
        }

        double beta = Math.Min(1.0, deltaD / dGap);
        double oneMinusBeta = 1.0 - beta;
        double stay3 = oneMinusAlpha * oneMinusBeta * oneMinusGamma;
        double rhs3 = reward
            + oneMinusAlpha * oneMinusBeta * gamma * values[Index(t, d, s - 1)]
            + oneMinusAlpha * beta * oneMinusGamma * values[Index(t, d + 1, s)]
            + oneMinusAlpha * beta * gamma * values[Index(t, d + 1, s - 1)]
            + alpha * oneMinusBeta * oneMinusGamma * values[Index(t - 1, d, s)]
            + alpha * oneMinusBeta * gamma * values[Index(t - 1, d, s - 1)]
            + alpha * beta * oneMinusGamma * values[Index(t - 1, d + 1, s)]
            + alpha * beta * gamma * values[Index(t - 1, d + 1, s - 1)];
        return rhs3 / (1.0 - stay3);
    }

    private static double BlendWithObserved(double modelRate, double observedRate)
    {
        if (observedRate <= 0.0 || !double.IsFinite(observedRate))
            return modelRate;

        // Adopt high observed harvest rates quickly so rich deep floors do not get undervalued by the
        // static model, while keeping a downside floor so shallow-floor history cannot collapse opportunity cost.
        if (observedRate > modelRate)
        {
            double clampedHigh = Math.Min(observedRate, modelRate * 8.0);
            return modelRate * 0.35 + clampedHigh * 0.65;
        }

        double clampedLow = Math.Max(observedRate, modelRate * 0.35);
        return modelRate * 0.65 + clampedLow * 0.35;
    }

    private static void FindBracket(double[] grid, double value, out int lo, out int hi, out double frac)
    {
        int last = grid.Length - 1;
        if (value <= grid[0])
        {
            lo = 0;
            hi = 1;
            frac = 0.0;
            return;
        }
        if (value >= grid[last])
        {
            lo = last - 1;
            hi = last;
            frac = 1.0;
            return;
        }

        int left = 0;
        int right = last;
        while (left + 1 < right)
        {
            int mid = (left + right) >> 1;
            if (grid[mid] <= value)
                left = mid;
            else
                right = mid;
        }

        lo = left;
        hi = right;
        frac = (value - grid[lo]) / (grid[hi] - grid[lo]);
    }

    private static int Index(int t, int d, int s) => ((t * DepthCount) + d) * StairCount + s;

    private static int GameMinutes(int gameTime) => gameTime / 100 * 60 + Math.Clamp(gameTime % 100, 0, 59);
}
