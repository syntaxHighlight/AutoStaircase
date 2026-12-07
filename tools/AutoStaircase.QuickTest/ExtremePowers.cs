using StardewValley;
using StardewValley.Constants;

namespace AutoStaircase.QuickTest;

internal static class ExtremePowers
{
    // Permanent book powers in Stardew Valley 1.6's Data/Powers.
    private static readonly string[] BookPowers =
    [
        StatKeys.Book_PriceCatalogue,
        StatKeys.Book_Marlon,
        StatKeys.Book_Speed,
        StatKeys.Book_Speed2,
        StatKeys.Book_Void,
        StatKeys.Book_Friendship,
        StatKeys.Book_Defense,
        StatKeys.Book_Woodcutting,
        StatKeys.Book_WildSeeds,
        StatKeys.Book_Roe,
        StatKeys.Book_Bomb,
        StatKeys.Book_Crabbing,
        StatKeys.Book_Trash,
        StatKeys.Book_Diamonds,
        StatKeys.Book_Mystery,
        StatKeys.Book_Horse,
        StatKeys.Book_Artifact,
        StatKeys.Book_Grass,
        StatKeys.Book_AnimalCatalogue
    ];

    internal static void Grant(Farmer farmer)
    {
        farmer.mailReceived.Add("canReadJunimoText");
        farmer.canUnderstandDwarves = true;
        farmer.hasRustyKey = true;
        farmer.hasClubCard = true;
        farmer.hasSpecialCharm = true;
        farmer.hasSkullKey = true;
        farmer.hasMagnifyingGlass = true;
        farmer.hasDarkTalisman = true;
        farmer.hasMagicInk = true;
        farmer.eventsSeen.Add("2120303"); // Bear's Knowledge
        farmer.eventsSeen.Add("3910979"); // Spring Onion Mastery
        farmer.HasTownKey = true;

        foreach (string book in BookPowers)
        {
            if (farmer.stats.Get(book) == 0)
                farmer.stats.Set(book, 1);
        }
    }
}
