using Xunit;

namespace AutoStaircase.Tests;

public sealed class SlotValueTests
{
    [Fact]
    public void FirstEverNonStackableItemIsProtectedWhileOwnedOrDuplicateIsEligible()
    {
        double firstUnique = SlotValue.RetentionMultiplier(
            worldOwned: 0, isNonStackable: true, isExplicitDiscard: false, hasDuplicateStackInBackpack: false);
        double ownedAtHome = SlotValue.RetentionMultiplier(
            worldOwned: 1, isNonStackable: true, isExplicitDiscard: false, hasDuplicateStackInBackpack: false);
        double duplicateInBag = SlotValue.RetentionMultiplier(
            worldOwned: 0, isNonStackable: true, isExplicitDiscard: false, hasDuplicateStackInBackpack: true);

        Assert.True(double.IsPositiveInfinity(firstUnique));
        Assert.Equal(1.0, ownedAtHome, 6);
        Assert.Equal(1.0, duplicateInBag, 6);
    }

    [Fact]
    public void StackableRetentionDecaysWithWorldStockAndPrioritizesOverflowStack()
    {
        double scarce = SlotValue.RetentionMultiplier(
            worldOwned: 10, isNonStackable: false, isExplicitDiscard: false, hasDuplicateStackInBackpack: false);
        double moderate = SlotValue.RetentionMultiplier(
            worldOwned: 100, isNonStackable: false, isExplicitDiscard: false, hasDuplicateStackInBackpack: false);
        double abundant = SlotValue.RetentionMultiplier(
            worldOwned: 1000, isNonStackable: false, isExplicitDiscard: false, hasDuplicateStackInBackpack: false);
        double overflow = SlotValue.RetentionMultiplier(
            worldOwned: 100, isNonStackable: false, isExplicitDiscard: false, hasDuplicateStackInBackpack: true);

        Assert.True(scarce > moderate && moderate > abundant);
        Assert.Equal(moderate * 0.5, overflow, 6);
    }

    [Fact]
    public void ExplicitDiscardAlwaysBeatsTierOneAndReclamationReducesNetLoss()
    {
        var slots = new SlotValue(incomingQuantity: 1);
        // Tier 1 ordinary cloth: 470g value, 282g iridium trash refund -> 188g net loss.
        slots.AddDiscard(slot: 5, quantity: 1, unitValue: 470, vanillaStackRefund: 282, tier: 1, retentionMultiplier: 1.0);
        // Tier 0 explicit discard: even if raw value is higher, explicit discard always takes priority.
        slots.AddDiscard(slot: 8, quantity: 10, unitValue: 50, vanillaStackRefund: 300, tier: 0, retentionMultiplier: 1.0);

        var choice = slots.Choose(incomingValue: 1000, priority: false, menuCost: 20, remainingSeconds: 300,
            valuePerSecond: 100, futureTypes: 0, futureValue: 0);
        Assert.NotNull(choice);
        Assert.Equal(8, choice!.Value.Slot);

        // Without Tier 0, Tier 1 picks the lowest net-loss slot (cloth with 60% reclamation = 188g net loss < 250g stone).
        var tierOneOnly = new SlotValue(incomingQuantity: 1);
        tierOneOnly.AddDiscard(slot: 5, quantity: 1, unitValue: 470, vanillaStackRefund: 282, tier: 1, retentionMultiplier: 1.0);
        tierOneOnly.AddDiscard(slot: 9, quantity: 100, unitValue: 5, vanillaStackRefund: 250, tier: 1, retentionMultiplier: 1.0);

        // Cheap 100g incoming drop should NOT replace 188g net-loss cloth.
        Assert.Null(tierOneOnly.Choose(incomingValue: 100, priority: false, menuCost: 20, remainingSeconds: 300,
            valuePerSecond: 100, futureTypes: 0, futureValue: 0));

        // Valuable 1000g incoming drop SHOULD replace slot 5 (188g net loss).
        var chosen = tierOneOnly.Choose(incomingValue: 1000, priority: false, menuCost: 20, remainingSeconds: 300,
            valuePerSecond: 100, futureTypes: 0, futureValue: 0);
        Assert.NotNull(chosen);
        Assert.Equal(5, chosen!.Value.Slot);
    }
}
