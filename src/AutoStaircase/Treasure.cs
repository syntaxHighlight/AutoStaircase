using Microsoft.Xna.Framework;
using StardewValley;
using StardewValley.BellsAndWhistles;
using StardewValley.Locations;
using StardewValley.Menus;
using StardewValley.Objects;

namespace AutoStaircase;

internal readonly record struct TreasureChest(Point Tile, Chest Chest);

internal sealed record TreasureReceipt(string[] Messages, bool IsStardrop = false, Item[]? DroppedItems = null);

internal enum TreasureOpenResult
{
    Unavailable,
    InventoryFull,
    Started
}

internal static class Treasure
{
    // Normal Skull Cavern floors exclude this layout. mapPath is synced to farmhands.
    internal static bool IsRewardFloor(GameLocation location) =>
        location is MineShaft mine && MineExpedition.IsSkullCavern(mine)
        && (mine.mineLevel is 220 or 320 or 420 || mine.mapPath.Value == "Maps\\Mines\\10");

    internal static IReadOnlyList<TreasureChest> GetUnopened(GameLocation mine)
    {
        var rewards = new List<TreasureChest>();
        IEnumerable<KeyValuePair<Vector2, StardewValley.Object>> objects = mine is VolcanoDungeon
            ? mine.Objects.Pairs : mine.overlayObjects;
        foreach (var (tile, item) in objects)
        {
            if (item is Chest chest && !chest.playerChest.Value && !chest.giftbox.Value
                && chest.Items.HasAny())
                rewards.Add(new TreasureChest(tile.ToPoint(), chest));
        }

        return rewards;
    }

    internal static TreasureOpenResult TryOpen(GameLocation mine, Farmer farmer, TreasureChest reward,
        out TreasureReceipt? receipt)
    {
        receipt = null;
        Chest chest = reward.Chest;
        bool dropsContents = mine is VolcanoDungeon;
        bool found = dropsContents ? mine.Objects.TryGetValue(reward.Tile.ToVector2(), out var nativeChest)
            : mine.overlayObjects.TryGetValue(reward.Tile.ToVector2(), out nativeChest);
        if (!farmer.IsLocalPlayer || !ReferenceEquals(farmer.currentLocation, mine)
            || !farmer.CanMove || farmer.UsingTool || farmer.isEating
            || Game1.isWarping || Game1.fadeToBlack || Game1.eventUp || Game1.dialogueUp
            || Game1.activeClickableMenu is not null
            || !Utility.tileWithinRadiusOfPlayer(reward.Tile.X, reward.Tile.Y, 1, farmer)
            || !found || !ReferenceEquals(nativeChest, chest) || !chest.Items.HasAny()
            || chest.playerChest.Value || chest.giftbox.Value || (!dropsContents && chest.synchronized.Value)
            || chest.GetMutex().IsLocked() || chest.frameCounter.Value >= 0)
            return TreasureOpenResult.Unavailable;

        // Each native mine reward chest holds one stack, even on floors with several chests.
        Item item = chest.Items[0];
        if (!dropsContents && !CanFit(farmer, item))
            return TreasureOpenResult.InventoryFull;

        TreasureReceipt expected = dropsContents ? new TreasureReceipt([], DroppedItems: chest.Items.ToArray())
            : item.QualifiedItemId == "(O)434" ? StardropReceipt(farmer)
            : new TreasureReceipt([GetReceiptText(item, item.Stack)]);
        if (!chest.checkForAction(farmer))
            return TreasureOpenResult.Unavailable;

        farmer.faceGeneralDirection(reward.Tile.ToVector2() * Game1.tileSize);
        farmer.Halt();
        receipt = expected;
        return TreasureOpenResult.Started;
    }

    internal static bool TryDismissReceipt(TreasureReceipt receipt)
    {
        if (Game1.eventUp || Game1.activeClickableMenu is not DialogueBox dialogue
            || dialogue.dialogues.Count != 1 || !receipt.Messages.Contains(dialogue.dialogues[0], StringComparer.Ordinal))
            return false;

        dialogue.closeDialogue();
        return true;
    }

    private static TreasureReceipt StardropReceipt(Farmer farmer)
    {
        // Chest.dumpContents feeds the Stardrop directly to the farmer. Match either native
        // dialogue from Farmer.doneEating without drawing from the game's random stream.
        const string prefix = "Strings\\StringsFromCSFiles:Game1.cs.";
        string? favorite = farmer.favoriteThing.Value;
        string[] text = favorite?.Contains("Stardew", StringComparison.Ordinal) == true
            ? [Game1.content.LoadString(prefix + "3097")]
            : favorite is not null && farmer.favoriteThing.Equals("ConcernedApe")
                ? [Game1.content.LoadString(prefix + "3099")]
                : [Game1.content.LoadString(prefix + "3094") + favorite, Game1.content.LoadString(prefix + "3095") + favorite];
        string start = Game1.content.LoadString(prefix + "3100");
        string end = Game1.content.LoadString(prefix + "3101");
        return new TreasureReceipt(text.Select(message => start + message + end).ToArray(), IsStardrop: true);
    }

    private static string GetReceiptText(Item reward, int count)
    {
        // Match the message produced by Farmer.showReceiveNewItemMessage after the native animation.
        string? special = reward.checkForSpecialItemHoldUpMeessage();
        if (special is not null)
            return special;

        // Chest.dumpContents marks all of its rewards FromStarterGiftBox before the handoff.
        if (reward.QualifiedItemId == "(O)472" && count == 15)
            return Game1.content.LoadString("Strings\\StringsFromCSFiles:Farmer.cs.1918");

        if (reward.HasContextTag("book_item"))
            return Game1.content.LoadString("Strings\\1_6_Strings:FoundABook", reward.DisplayName);

        return count > 1
            ? Game1.content.LoadString("Strings\\StringsFromCSFiles:Farmer.cs.1922", count, reward.DisplayName)
            : Game1.content.LoadString("Strings\\StringsFromCSFiles:Farmer.cs.1919", reward.DisplayName,
                Lexicon.getProperArticleForWord(reward.DisplayName));
    }

    private static bool CanFit(Farmer farmer, Item reward)
    {
        if (reward.QualifiedItemId == "(O)434")
            return true;

        farmer.GetItemReceiveBehavior(reward, out bool needsInventorySpace, out _);
        if (!needsInventorySpace)
            return true;

        int remaining = reward.Stack;
        for (int slot = 0; slot < farmer.Items.Count; slot++)
        {
            Item? existing = farmer.Items[slot];
            if (existing is null && slot < farmer.MaxItems)
                return true;

            if (existing is not null && reward.canStackWith(existing))
            {
                remaining -= existing.maximumStackSize() - existing.Stack;
                if (remaining <= 0)
                    return true;
            }
        }

        return false;
    }
}
