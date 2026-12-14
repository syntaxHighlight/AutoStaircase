using System;
using System.Collections.Generic;

namespace AutoStaircase;

internal static class DecisionRules
{
    internal enum PickupAction { Wait, Approach, Skip }

    internal static PickupAction StalledPickup(int updates, bool special, bool alreadyApproaching) =>
        updates >= (special ? 180 : 60) ? PickupAction.Skip :
        updates >= 24 && !alreadyApproaching ? PickupAction.Approach : PickupAction.Wait;

    internal sealed class LurkWait
    {
        private int missingUpdates;
        internal bool Waiting => missingUpdates > 0;

        // Allow five seconds of consecutive lost shoreline, independent of the eight-update rescan.
        internal bool Continue(bool hasApproach)
        {
            missingUpdates = hasApproach ? 0 : missingUpdates + 1;
            return missingUpdates < 300;
        }
    }

    internal static bool ShouldFinishMummy(bool required, bool priority, bool attempted, int pendingBlasts) =>
        (required || priority) && !attempted && pendingBlasts == 0;

    internal static bool FoodAllowedByOrder(bool noFoodOrder, int? mineArea) =>
        !noFoodOrder || mineArea != 121;

    internal static bool CanAcceptDamage(int health, int maximumDamage, int minimumRemainingHealth)
    {
        return health - maximumDamage >= Math.Max(1, minimumRemainingHealth);
    }

    internal static bool CanScheduleBlast(int pending, int pendingLimit, int usedOnFloor, int floorLimit) =>
        pending < pendingLimit && usedOnFloor < floorLimit;

    internal static int ShaftFallLevels(int cavernDepth, int roll, bool longFall)
        => CapShaftFall(cavernDepth, longFall ? roll * 2 - 1 : roll);

    internal static (int EstimatedLevels, int MaximumLevels) EstimateShaftFall(int cavernDepth) =>
        // The average is 5.95 floors before applying the floor-100 cap.
        (CapShaftFall(cavernDepth, 6), ShaftFallLevels(cavernDepth, 8, longFall: true));

    private static int CapShaftFall(int cavernDepth, int levels)
    {
        const int firstGuaranteedRewardDepth = 100;
        return cavernDepth < firstGuaranteedRewardDepth ? Math.Min(levels, firstGuaranteedRewardDepth - cavernDepth) : levels;
    }

    internal static int ExtraDistance(int toPickup, int pickupToExit, int directToExit)
    {
        return Math.Max(0, toPickup + pickupToExit - directToExit);
    }

    internal static double AdjustWalkingCost(double costPerTile, double normalSpeed, double currentSpeed) =>
        costPerTile * normalSpeed / Math.Max(1, currentSpeed);

    internal static double MiningTimeRate(int baseRate, int floor, int time, int closingTime, bool hasStaircase)
    {
        if (!hasStaircase)
            return baseRate;

        double shallow = Math.Clamp((120 - floor) / 120d, 0, 1);
        double timeToBenefit = Math.Clamp((Minutes(closingTime) - Minutes(time)) / 120d, 0, 1);
        return baseRate * (1 + shallow * timeToBenefit);

        static int Minutes(int gameTime) => gameTime / 100 * 60 + gameTime % 100;
    }

    internal static bool AllowsDetour(int extraDistance, int ordinaryCap, bool priority) =>
        priority || extraDistance <= ordinaryCap;

    internal static double PickupNet(double value, int extraDistance, double valuePerTile, double settleCost) =>
        value - extraDistance * valuePerTile - settleCost;

    internal static double BlastNet<TTile>(IReadOnlyList<TTile> targets, IReadOnlyDictionary<TTile, double> values,
        int cost, IReadOnlySet<TTile>? alreadyClaimed = null)
    {
        double total = 0;
        for (int i = 0; i < targets.Count; i++)
        {
            TTile tile = targets[i];
            if (alreadyClaimed?.Contains(tile) != true)
                total += values[tile];
        }
        return total - cost;
    }
}
