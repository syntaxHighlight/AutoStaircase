using StardewModdingAPI;
using StardewValley;
using StardewValley.Menus;

namespace AutoStaircase;

internal enum InventoryPauseReason { None, StaircaseFade, PickupPlanning, PullingLoot }

internal sealed class AutomaticInventory
{
    private GameMenu? menu;

    internal InventoryPauseReason Reason { get; private set; }
    internal bool IsPickupPause => Reason is InventoryPauseReason.PickupPlanning or InventoryPauseReason.PullingLoot;
    internal static bool IsOpen => Game1.activeClickableMenu is GameMenu current && current.currentTab == GameMenu.inventoryTab;
    internal bool OwnsMenu => menu is not null && ReferenceEquals(menu, Game1.activeClickableMenu)
        && menu.currentTab == GameMenu.inventoryTab && menu.readyToClose();

    internal bool TryPausePickup(Farmer farmer, InventoryPauseReason reason)
    {
        if (Context.IsMultiplayer || !Context.CanPlayerMove || Game1.isWarping || Game1.locationRequest is not null || Game1.fadeToBlack
            || Game1.currentMinigame is not null || Game1.messagePause || Game1.pauseTime > 0f
            || Game1.overlayMenu is not null || Game1.textEntry is not null
            || Stairs.IsInputLocked(farmer) || Game1.newDay || Game1.timeOfDay >= 2600
            || farmer.passedOut || farmer.health <= 0 || farmer.UsingTool || farmer.isEating
            || farmer.FarmerSprite.PauseForSingleAnimation)
            return false;

        return TryOpen(reason);
    }

    internal void BufferStaircaseFade(Farmer farmer)
    {
        if (!Context.IsMultiplayer && Game1.fadeToBlack && CanBufferFade(farmer))
            TryOpen(InventoryPauseReason.StaircaseFade);
    }

    internal bool HoldStaircaseFade(Farmer farmer)
    {
        if (Reason != InventoryPauseReason.StaircaseFade)
            return false;

        if (OwnsMenu && CanBufferFade(farmer) && (Game1.fadeToBlack || Game1.globalFade || farmer.freezePause > 0))
            return true;

        Close();
        return false;
    }

    internal void Close()
    {
        GameMenu? owned = OwnsMenu ? menu : null;
        Relinquish();
        owned?.exitThisMenuNoSound();
    }

    internal void Relinquish()
    {
        menu = null;
        Reason = InventoryPauseReason.None;
    }

    internal void OpenForPlayer()
    {
        Relinquish();
        Game1.activeClickableMenu = new GameMenu(GameMenu.inventoryTab);
    }

    private bool TryOpen(InventoryPauseReason reason)
    {
        if (Reason != InventoryPauseReason.None || Game1.activeClickableMenu is not null)
            return false;

        Game1.activeClickableMenu = menu = new GameMenu(GameMenu.inventoryTab, playOpeningSound: false);
        Reason = reason;
        return true;
    }

    private static bool CanBufferFade(Farmer farmer) => !Context.IsMultiplayer && !Game1.isWarping && Game1.locationRequest is null
        && Game1.pauseTime <= 0f && !Game1.eventUp && !Game1.messagePause && !Game1.dialogueUp
        && Game1.overlayMenu is null && Game1.textEntry is null && Game1.currentMinigame is null
        && !Game1.newDay && !farmer.passedOut && Game1.timeOfDay < 2600;
}
