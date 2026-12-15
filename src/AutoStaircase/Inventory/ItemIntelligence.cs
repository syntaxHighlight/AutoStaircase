using System;
using StardewValley;
using StardewValley.Locations;

namespace AutoStaircase;

internal static class ItemIntelligence
{
    internal static bool IsNeededForMuseum(string qualifiedId)
    {
        if (!qualifiedId.StartsWith(ItemRegistry.type_object, StringComparison.Ordinal))
            return false;

        string itemId = qualifiedId[ItemRegistry.type_object.Length..];
        try
        {
            return LibraryMuseum.IsItemSuitableForDonation(itemId, checkDonatedItems: true);
        }
        catch
        {
            return false;
        }
    }

    internal static bool IsIntrinsicRare(string qualifiedId) => qualifiedId switch
    {
        "(O)74" or "(O)72" or "(O)70" // Prismatic Shard, Diamond, Jade
            or "(O)279" // Magic Rock Candy
            or "(BC)272" // Auto-Petter
            or "(O)GoldenMysteryBox"
            or "(O)GoldenAnimalCracker"
            or "(O)896" // Galaxy Soul
            or "(O)858" // Qi Gem
            or "(O)852" // Dragon Tooth
            or "(O)848" // Cinder Shard
            or "(O)851" // Magma Cap
            or "(O)827" // Hot Java Ring
            or "(O)857" // Tiger Slime Egg
            => true,
        _ => false
    };

    internal static double IntrinsicFallbackValue(string qualifiedId) => qualifiedId switch
    {
        "(BC)272" => 50000.0, // Auto-Petter
        "(O)896" => 20000.0,  // Galaxy Soul
        "(O)GoldenAnimalCracker" => 10000.0,
        "(O)GoldenMysteryBox" => 8000.0,
        "(O)858" => 5000.0,   // Qi Gem
        "(O)279" => 5000.0,   // Magic Rock Candy
        "(O)74" => 3000.0,    // Prismatic Shard
        "(O)852" => 2000.0,   // Dragon Tooth
        "(O)848" => 500.0,    // Cinder Shard
        _ => 0.0
    };

    internal static bool IsAutoPriority(string qualifiedId, Item? physicalItem, InventoryHoldings? holdings)
    {
        if (IsIntrinsicRare(qualifiedId) || IsNeededForMuseum(qualifiedId))
            return true;

        if (physicalItem is not null && physicalItem.maximumStackSize() <= 1
            && (holdings?.GetWorldOwned(qualifiedId) ?? 0) == 0)
            return true;

        return false;
    }
}
