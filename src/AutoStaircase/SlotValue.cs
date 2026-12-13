using System;

namespace AutoStaircase;

// Streaming scan: no heap allocation for an inventory full of ineligible items.
internal struct SlotValue(int incomingQuantity)
{
    private int remaining = incomingQuantity;
    private int candidates;
    private int bestSlot;
    private double loss;

    internal readonly bool NeedsReplacement => remaining > 0 && candidates > 0;

    internal static bool MatchesChunkPickup(int quantity, int remaining, int inventoryGain, int received) =>
        received > 0 && inventoryGain == received && quantity - remaining == received;

    internal void AddSpace(int compatibleUnits) => remaining -= compatibleUnits;

    internal void AddDiscard(int slot, int quantity, double unitValue, int vanillaStackRefund)
    {
        double net = unitValue * quantity - Math.Max(0, vanillaStackRefund);
        if (candidates++ == 0 || net < loss)
        {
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
