using System;

namespace AutoStaircase;

// Streaming scan: no heap allocation for an inventory full of ineligible items.
internal struct SlotValue(int incomingQuantity)
{
    private int remaining = incomingQuantity;
    private int candidates;
    private int bestSlot;
    private int bestTier;
    private double loss;

    internal readonly bool NeedsReplacement => remaining > 0 && candidates > 0;

    internal static bool MatchesChunkPickup(int quantity, int remaining, int inventoryGain, int received) =>
        received > 0 && inventoryGain == received && quantity - remaining == received;

    internal static double RetentionMultiplier(
        int worldOwned,
        bool isNonStackable,
        bool isExplicitDiscard,
        bool hasDuplicateStackInBackpack)
    {
        if (isExplicitDiscard)
            return 0.0;

        if (isNonStackable)
            return worldOwned <= 0 && !hasDuplicateStackInBackpack ? double.PositiveInfinity : 1.0;

        double baseMult = worldOwned < 50
            ? 1.25
            : worldOwned < 200
                ? 1.0
                : Math.Max(0.65, 1.0 - 0.35 * Math.Min(1.0, (worldOwned - 200.0) / 800.0));
        return hasDuplicateStackInBackpack ? baseMult * 0.5 : baseMult;
    }

    internal void AddSpace(int compatibleUnits) => remaining -= compatibleUnits;

    internal void AddDiscard(
        int slot,
        int quantity,
        double unitValue,
        int vanillaStackRefund,
        int tier = 0,
        double retentionMultiplier = 1.0)
    {
        if (!double.IsFinite(retentionMultiplier))
            return;

        double effectiveValue = tier == 0 ? unitValue * quantity : unitValue * quantity * retentionMultiplier;
        double net = Math.Max(0.0, effectiveValue - Math.Max(0, vanillaStackRefund));
        if (candidates++ == 0 || tier < bestTier || (tier == bestTier && net < loss))
        {
            bestTier = tier;
            loss = net;
            bestSlot = slot;
        }
    }

    internal readonly (int Slot, double Cost)? Choose(double incomingValue, bool priority,
        double menuCost, double remainingSeconds, double valuePerSecond, int futureTypes, double futureValue)
    {
        if (!NeedsReplacement)
            return null;

        // Bound expected demand for distinct new stacks by both time and missing valuable types.
        // For geometric demand with this mean, P(demand >= N) prices the Nth available slot.
        double opportunity = 0;
        if (futureTypes > 0 && futureValue > 0)
        {
            double average = futureValue / futureTypes;
            double demand = Math.Min(futureTypes, Math.Max(0, remainingSeconds * valuePerSecond) / average);
            opportunity = average * Math.Pow(demand / (1 + demand), candidates);
        }

        double cost = loss + opportunity + menuCost;
        return priority || incomingValue > cost ? (bestSlot, cost) : null;
    }
}
