using StardewModdingAPI;
using StardewValley;

namespace AutoStaircase;

internal static class VanillaGuards
{
    internal static bool CanRunTick(Farmer farmer) =>
        !Game1.isWarping && Game1.locationRequest is null && !Game1.fadeToBlack
        && Game1.pauseTime <= 0f && !Game1.eventUp && !Game1.messagePause && !Game1.dialogueUp
        && Game1.overlayMenu is null && Game1.textEntry is null && Game1.currentMinigame is null
        && !Game1.newDay && !farmer.passedOut && Game1.timeOfDay < 2600;

    internal static bool CanStartAction(Farmer farmer) =>
        Context.IsPlayerFree && CanRunTick(farmer) && farmer.CanMove
        && !farmer.UsingTool && !farmer.isEating && !farmer.FarmerSprite.PauseForSingleAnimation;

    internal static bool CanOpenMenu(Farmer farmer, bool allowMultiplayer) =>
        (allowMultiplayer || !Context.IsMultiplayer) && CanRunTick(farmer);
}
