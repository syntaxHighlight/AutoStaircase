using System.Diagnostics;
using Microsoft.Xna.Framework.Input;
using StardewModdingAPI;
using StardewValley;
using StardewValley.Menus;

namespace AutoStaircase;

internal enum InventoryPauseReason { None, StaircaseFade, PickupPlanning, PullingLoot, Batch }

internal sealed partial class AutomaticInventory
{
    private GameMenu? menu;
    private InventoryPage? page;
    private readonly MenuBatch batch = new();
    private GameLocation? origin;
    private MenuTiming timing;
    private long lastUpdate;
    private int updates;

    internal bool RequestsBlocked { get; set; }
    internal bool HasWork => batch.HasWork || Reason == InventoryPauseReason.Batch;

    internal InventoryPauseReason Reason { get; private set; }
    internal bool IsPickupPause => Reason is InventoryPauseReason.PickupPlanning or InventoryPauseReason.PullingLoot;
    internal static bool IsOpen => Game1.activeClickableMenu is GameMenu current && current.currentTab == GameMenu.inventoryTab;
    internal bool OwnsMenu => IsMyPage && menu!.readyToClose() && Game1.player.CursorSlotItem is null;
    private bool IsMyPage => menu is not null && ReferenceEquals(menu, Game1.activeClickableMenu)
        && menu.currentTab == GameMenu.inventoryTab && page is not null && ReferenceEquals(menu.GetCurrentPage(), page)
        && menu.GetChildMenu() is null && page.GetChildMenu() is null && !GameMenu.forcePreventClose;

    internal bool TryPausePickup(Farmer farmer, InventoryPauseReason reason, bool allowMultiplayer = false)
    {
        if (HasWork || (!allowMultiplayer && Context.IsMultiplayer) || !Context.CanPlayerMove || Game1.isWarping || Game1.locationRequest is not null || Game1.fadeToBlack
            || Game1.currentMinigame is not null || Game1.messagePause || Game1.pauseTime > 0f
            || Game1.overlayMenu is not null || Game1.textEntry is not null
            || Stairs.IsInputLocked(farmer) || Game1.newDay || Game1.timeOfDay >= 2600
            || farmer.passedOut || farmer.health <= 0 || farmer.UsingTool || farmer.isEating
            || farmer.FarmerSprite.PauseForSingleAnimation)
            return false;

        return TryOpen(reason);
    }

    internal void BufferStaircaseFade(Farmer farmer, bool allowMultiplayer = false)
    {
        if (!HasWork && Game1.fadeToBlack && CanBufferFade(farmer, allowMultiplayer))
            TryOpen(InventoryPauseReason.StaircaseFade);
    }

    internal bool HoldStaircaseFade(Farmer farmer, bool allowMultiplayer = false)
    {
        if (Reason != InventoryPauseReason.StaircaseFade)
            return false;

        if (OwnsMenu && CanBufferFade(farmer, allowMultiplayer) && (Game1.fadeToBlack || Game1.globalFade || farmer.freezePause > 0))
            return true;

        // The menu close consumes this input update, even when the next floor is ready.
        Close();
        return true;
    }

    internal void Close()
    {
        GameMenu? owned = OwnsMenu ? menu : null;
        Relinquish();
        Keys key = Game1.options.menuButton.FirstOrDefault(button => button.key != Keys.None).key;
        if (owned is not null && key != Keys.None)
            Game1.InUIMode(() => owned.receiveKeyPress(key));
    }

    internal void Relinquish()
    {
        batch.Clear();
        holdPending = false;
        reserved.Clear();
        origin = null;
        menu = null;
        page = null;
        Reason = InventoryPauseReason.None;
    }

    internal void OpenForPlayer()
    {
        Relinquish();
        TryOpen(InventoryPauseReason.None);
        Relinquish();
    }

    private bool CanOpen() =>
        Reason == InventoryPauseReason.None && Game1.activeClickableMenu is null
        && Game1.CanShowPauseMenu() && Game1.player.CursorSlotItem is null
        && Game1.overlayMenu is null && Game1.textEntry is null && !Game1.IsChatting
        && Game1.options.menuButton.Any(button => button.key != Keys.None);

    private bool TryOpen(InventoryPauseReason reason)
    {
        if (!CanOpen())
            return false;

        // Game1.UpdateControlInput enters UI mode and uses the default inventory tab and sound.
        Game1.InUIMode(() => Game1.activeClickableMenu = menu = new GameMenu());
        page = menu!.GetCurrentPage() as InventoryPage;
        if (!OwnsMenu)
        {
            Relinquish();
            return false;
        }
        Reason = reason;
        return true;
    }

    internal bool Tick(Farmer farmer)
    {
        if (!HasWork)
            return false;

        if (!ReferenceEquals(origin, farmer.currentLocation) || !ReferenceEquals(farmer, Game1.player)
            || !CanBufferFade(farmer, allowMultiplayer: true) || Stairs.IsInputLocked(farmer)
            || Game1.fadeToBlack || farmer.health <= 0 || farmer.UsingTool || farmer.isEating
            || farmer.FarmerSprite.PauseForSingleAnimation || Game1.GetKeyboardState().IsKeyDown(Keys.LeftShift)
            || Game1.oldKBState.IsKeyDown(Keys.LeftShift))
        {
            Relinquish();
            return false;
        }

        if (Reason == InventoryPauseReason.None)
        {
            lastUpdate = Stopwatch.GetTimestamp();
            if (Context.CanPlayerMove && TryOpen(InventoryPauseReason.Batch))
            {
                timing = default;
                updates = 0;
                return true;
            }
            Relinquish();
            return false;
        }

        if (Reason != InventoryPauseReason.Batch || !IsMyPage)
        {
            Relinquish();
            return false;
        }

        long now = Stopwatch.GetTimestamp();
        timing = timing.Observe(Game1.currentGameTime.ElapsedGameTime.TotalSeconds,
            (now - lastUpdate) / (double)Stopwatch.Frequency, Game1.shouldTimePass());
        lastUpdate = now;
        updates++;
        if (!batch.HasWork)
        {
            Close();
            if (Game1.activeClickableMenu is not null)
                return false;
            MenuBatch.Calibrate(!Context.IsMultiplayer, timing.PerUpdate(updates));
            return true;
        }

        if (batch.Advance() != MenuStep.Abort && IsMyPage)
            return true;
        Relinquish();
        return false;
    }

    private static bool CanBufferFade(Farmer farmer, bool allowMultiplayer) => (allowMultiplayer || !Context.IsMultiplayer)
        && !Game1.isWarping && Game1.locationRequest is null
        && Game1.pauseTime <= 0f && !Game1.eventUp && !Game1.messagePause && !Game1.dialogueUp
        && Game1.overlayMenu is null && Game1.textEntry is null && Game1.currentMinigame is null
        && !Game1.newDay && !farmer.passedOut && Game1.timeOfDay < 2600;
}
