using System;
using System.Collections.Generic;
using Microsoft.Xna.Framework;
using StardewValley;
using StardewValley.Locations;
using StardewValley.Menus;
using StardewObject = StardewValley.Object;

namespace AutoStaircase;

internal readonly record struct MineExit(Point Tile, bool IsShaft);

internal static class Stairs
{
    private const string StaircaseId = "(BC)71";
    private const string BuildingsLayer = "Buildings";
    private const string MineTileSheet = "mine";
    private const int LadderIndex = 173;
    private const int ShaftIndex = 174;
    private const int MaxShaftLevels = 15;

    internal static bool Has(Farmer farmer) => farmer.Items.ContainsId(StaircaseId);

    internal static IReadOnlyList<MineExit> GetExits(MineShaft mine, Point? near = null)
    {
        if (!MineExpedition.CanDescend(mine))
            return [];

        bool allowShafts = MineExpedition.IsSkullCavern(mine);
        var layer = mine.Map?.GetLayer(BuildingsLayer);
        if (layer is null)
            return [];

        int left = 0, top = 0, right = layer.LayerWidth, bottom = layer.LayerHeight;
        if (near is Point center)
        {
            left = Math.Max(0, center.X - 1);
            top = Math.Max(0, center.Y - 1);
            right = Math.Min(right, center.X + 2);
            bottom = Math.Min(bottom, center.Y + 2);
        }

        List<MineExit>? exits = null;
        var tiles = layer.Tiles;
        for (int y = top; y < bottom; y++)
        {
            for (int x = left; x < right; x++)
            {
                var tile = tiles[x, y];
                if (tile is null)
                    continue;
                int index = tile.TileIndex;
                if ((index == LadderIndex || (allowShafts && index == ShaftIndex)) && tile.TileSheet.Id == MineTileSheet)
                    (exits ??= []).Add(new MineExit(new Point(x, y), index == ShaftIndex));
            }
        }

        if (exits is null)
            return [];
        return exits;
    }

    internal static bool CanPlace(MineShaft mine, Farmer farmer, Point tile) =>
        IsWithinReach(farmer, tile) && FindStair(farmer) is { } stair && CanPlace(mine, farmer, tile, stair);

    internal static bool HasExitAt(MineShaft mine, MineExit exit) =>
        MineExpedition.CanDescend(mine) && (!exit.IsShaft || MineExpedition.IsSkullCavern(mine))
        && mine.getTileIndexAt(exit.Tile, BuildingsLayer, MineTileSheet) == (exit.IsShaft ? ShaftIndex : LadderIndex);

    internal static bool IsWithinReach(Farmer farmer, Point tile) =>
        Utility.tileWithinRadiusOfPlayer(tile.X, tile.Y, 1, farmer);

    internal static bool IsInputLocked(Farmer farmer) =>
        Game1.globalFade || Game1.freezeControls || Game1.paused || Game1.HostPaused || Game1.IsChatting
        || Game1.farmEvent is not null || Game1.eventUp || farmer.freezePause > 0
        || Game1.overlayMenu is not null || Game1.textEntry is not null;

    internal static bool IsCandidateTile(MineShaft mine, Point tile) =>
        mine.isTileOnMap(tile)
        && !mine.IsTileOccupiedBy(tile.ToVector2())
        && mine.isTileOnClearAndSolidGround(tile.ToVector2())
        && mine.doesTileHaveProperty(tile.X, tile.Y, "Type", "Back") == "Stone";

    internal static bool TryPlace(ToolControls controls, MineShaft mine, Farmer farmer, Point tile)
    {
        StardewObject? stair = FindStair(farmer);
        if (stair is null || !CanInteract(mine, farmer) || !IsWithinReach(farmer, tile) || !CanPlace(mine, farmer, tile, stair)
            || !controls.TryHold(farmer, stair) || !ReferenceEquals(farmer.ActiveObject, stair))
            return false;

        // The generic placement utility can report a handled click when placementAction declines.
        if (!stair.placementAction(mine, tile.X * Game1.tileSize, tile.Y * Game1.tileSize, farmer))
            return false;

        farmer.reduceActiveItemByOne();

        return true;
    }

    internal static bool TryUse(MineShaft mine, Farmer farmer, MineExit exit)
    {
        Point tile = exit.Tile;
        if (!CanInteract(mine, farmer)
            || !IsWithinReach(farmer, tile)
            || !HasExitAt(mine, exit))
            return false;

        return Game1.tryToCheckAt(tile.ToVector2(), farmer)
            && (!exit.IsShaft || (Game1.activeClickableMenu is DialogueBox && mine.lastQuestionKey == "Shaft"));
    }

    internal static (int Levels, int Damage) ForecastShaft(MineShaft mine, bool predictDepth)
    {
        int depth = mine.mineLevel - MineShaft.bottomOfMineLevel;
        var (levels, maximumLevels) = DecisionRules.EstimateShaftFall(depth);
        if (predictDepth)
        {
            // Native MineShaft.enterMineShaft uses a fresh per-floor/day RNG for this fall.
            var random = Utility.CreateRandom(mine.mineLevel, Game1.uniqueIDForThisGame, Game1.Date.TotalDays);
            levels = maximumLevels = DecisionRules.ShaftFallLevels(depth, random.Next(3, 9), random.NextDouble() < 0.1);
        }

        return (levels, 3 * maximumLevels);
    }

    internal static bool TryDismissShaftLanding(int levels)
    {
        if (levels is < 1 or > MaxShaftLevels || Game1.eventUp || !Game1.messagePause
            || Game1.activeClickableMenu is not DialogueBox dialogue)
            return false;

        string key = levels > 7 ? "Mines_FallenFar" : "Mines_Fallen";
        if (string.Join("#", dialogue.dialogues) != Game1.content.LoadString($"Strings\\Locations:{key}", levels))
            return false;

        dialogue.receiveLeftClick(0, 0);
        return Game1.activeClickableMenu != dialogue;
    }

    internal static StardewObject? FindStair(Farmer farmer)
    {
        var items = farmer.Items;
        int count = items.Count;
        int selected = farmer.CurrentToolIndex;
        if (selected >= 0 && selected < count
            && items[selected] is StardewObject { QualifiedItemId: StaircaseId } activeStair)
            return activeStair;

        for (int i = 0; i < count; i++)
        {
            if (items[i] is StardewObject { QualifiedItemId: StaircaseId } stair)
                return stair;
        }

        return null;
    }

    private static bool CanPlace(MineShaft mine, Farmer farmer, Point tile, StardewObject stair)
    {
        // Require the target itself to satisfy the mine's predicate so placement won't search neighboring tiles.
        return MineExpedition.CanDescend(mine)
            && Utility.playerCanPlaceItemHere(mine, stair, tile.X * Game1.tileSize, tile.Y * Game1.tileSize, farmer)
            && IsCandidateTile(mine, tile);
    }

    private static bool CanInteract(MineShaft mine, Farmer farmer) =>
        ReferenceEquals(farmer, Game1.player) && ReferenceEquals(mine, Game1.currentLocation)
        && !IsInputLocked(farmer) && !farmer.canOnlyWalk && !farmer.FarmerSprite.PauseForSingleAnimation
        && farmer.CanMove && !farmer.UsingTool && !farmer.isEating && !farmer.onBridge.Value
        && !Game1.isWarping
        && Game1.activeClickableMenu is null && !Game1.dialogueUp && !Game1.eventUp && !Game1.fadeToBlack;
}
