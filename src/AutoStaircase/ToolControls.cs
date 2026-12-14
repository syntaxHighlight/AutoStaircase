using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Input;
using StardewModdingAPI;
using StardewValley;
using StardewValley.Menus;
using StardewValley.Tools;
using SObject = StardewValley.Object;

namespace AutoStaircase;

internal enum EatingStatus { Idle, Waiting, Handoff }

internal sealed class ToolControls(IInputHelper input)
{
    internal sealed class Selection(ToolControls controls, Farmer farmer, int slot, Tool tool, bool releaseWhenIdle) : IDisposable
    {
        internal Farmer Farmer => farmer;
        internal Tool Tool => tool;
        internal bool ReleaseWhenIdle => releaseWhenIdle;

        internal bool OwnsSelection => controls.selection == this && farmer.CurrentToolIndex == slot
            && slot < farmer.Items.Count && ReferenceEquals(farmer.Items[slot], tool) && !farmer.netItemStowed.Value;

        internal void PrepareUse(Vector2 aim)
        {
            farmer.toolPower.Value = 0;
            farmer.toolHold.Value = 0;
            farmer.lastClick = aim;
        }

        internal void HoldUse() => controls.HoldUse();

        internal void BeginUse() => farmer.BeginUsingTool();

        public void Dispose()
        {
            if (controls.selection == this)
                controls.selection = null;
        }
    }

    private void HoldUse() => input.Press(SButton.MouseLeft);

    internal static double SelectionSeconds(Farmer farmer, Item? item)
    {
        int slot = item is null ? -1 : farmer.Items.IndexOf(item);
        return slot < 0 ? 0
            : VanillaActionTiming.SelectionUpdates(slot, farmer.CurrentToolIndex, farmer.netItemStowed.Value) / 60d;
    }

    // Game1.checkForEscapeKeys consumes the chord only in the main instance.
    // Use the input path, then wait for the game to unlock movement itself.
    internal void RequestRecoveryCancel()
    {
        if (selection is not { OwnsSelection: true } selected
            || selected.Tool is not (Axe or Pickaxe or MeleeWeapon)
            || Context.ScreenId != 0 || Game1.activeClickableMenu is not null || Game1.dialogueUp
            || Game1.isWarping || Game1.locationRequest is not null || Game1.fadeToBlack
            || Game1.currentMinigame is not null || !Game1.shouldTimePass())
            return;

        Farmer farmer = selected.Farmer;
        if (farmer != Game1.player || !farmer.UsingTool || farmer.CurrentTool != selected.Tool
            || farmer.health <= 0 || farmer.Stamina <= 0 || farmer.isEating || farmer.canOnlyWalk
            || farmer.xVelocity != 0 || farmer.yVelocity != 0 || farmer.noMovementPause > 0
            || Stairs.IsInputLocked(farmer))
            return;

        input.Press(SButton.RightShift);
        input.Press(SButton.R);
        input.Press(SButton.Delete);
    }

    private const int QuestionTimeoutUpdates = 120;
    private int questionUpdates;
    private Selection? selection;
    private (Farmer Farmer, GameLocation Location, SObject Food, DialogueBox Menu, SupplyPurpose Purpose)? meal;
    internal SupplyPurpose? PendingMeal => meal?.Purpose;
    internal bool OwnsEatingQuestion => meal is { } pending && pending.Menu == Game1.activeClickableMenu;
    private int? changedAt;
    internal bool ChangedSelectionThisTick => changedAt == Game1.ticks;

    // Shared by selection and an owned draw. A draw locks movement and sets
    // UsingTool itself, so those two start-only checks stay in TryHold.
    internal static bool AllowsToolInput(Farmer farmer) =>
        farmer == Game1.player && !Stairs.IsInputLocked(farmer) && Game1.shouldTimePass()
        && Game1.activeClickableMenu is null && !Game1.dialogueUp && !Game1.isWarping
        && !Game1.fadeToBlack && Game1.locationRequest is null && !farmer.canOnlyWalk
        && !farmer.isEating && farmer.health > 0 && !farmer.isRidingHorse()
        && !farmer.bathingClothes.Value && !farmer.onBridge.Value && Game1.currentMinigame is null
        && !Game1.messagePause && Game1.pauseTime <= 0f && farmer.TemporaryItem is null
        && farmer.toolOverrideFunction is null && farmer.noMovementPause <= 0;

    // UpdateControlInput processes the numbered slots after use/action. Wait for the
    // next input update and resolve the item again, even when it was already on row one.
    internal bool TryHold(Farmer farmer, Item item)
    {
        ReleaseFinished(farmer);
        if (selection is not null || meal is not null || ChangedSelectionThisTick
            || !Context.CanPlayerMove || farmer.UsingTool || farmer.FarmerSprite.PauseForSingleAnimation
            || !AllowsToolInput(farmer))
            return false;

        int slot = farmer.Items.IndexOf(item);
        if (slot < 0 || slot >= farmer.MaxItems || !ReferenceEquals(farmer.Items[slot], item))
            return false;
        var step = VanillaActionTiming.Next(slot, farmer.CurrentToolIndex, farmer.netItemStowed.Value);
        if (step == VanillaActionTiming.SelectionStep.Ready)
            return ReferenceEquals(farmer.CurrentItem, item);
        if (step == VanillaActionTiming.SelectionStep.Select)
        {
            farmer.CurrentToolIndex = slot;
            farmer.UpdateItemStow();
        }
        else
            farmer.shiftToolbar(step == VanillaActionTiming.SelectionStep.ShiftForward);

        changedAt = Game1.ticks;
        return false;
    }

    internal Selection? TrySelect(Farmer farmer, int slot, Tool tool, bool releaseWhenIdle = false)
    {
        if (slot < 0 || slot >= farmer.Items.Count || !ReferenceEquals(farmer.Items[slot], tool)
            || !TryHold(farmer, tool) || farmer.CurrentTool != tool)
            return null;

        return selection = new Selection(this, farmer, slot, tool, releaseWhenIdle);
    }

    internal bool TryStartAttack(Farmer farmer, int slot, MeleeWeapon weapon, int facing, bool special)
    {
        if (TrySelect(farmer, slot, weapon, releaseWhenIdle: true) is not { } selected)
            return false;

        farmer.faceDirection(facing);
        selected.PrepareUse(Vector2.Zero);
        if (special)
            weapon.animateSpecialMove(farmer);
        else
            selected.BeginUse();

        if (farmer.UsingTool)
            return true;

        ReleaseFinished(farmer);
        return false;
    }

    internal bool TryEat(Farmer farmer, SObject food, SupplyPurpose purpose)
    {
        // Same question, animation and restrictions as the edible branch of pressActionButton.
        GameLocation location = farmer.currentLocation;
        if (food.Stack <= 0 || food.Edibility == -300 || !Game1.objectData.ContainsKey(food.ItemId)
            || !SupplyManager.CanEatNow(farmer, food)
            || !TryHold(farmer, food) || !ReferenceEquals(farmer.ActiveObject, food)
            || !ReferenceEquals(farmer.mostRecentlyGrabbedItem, food))
            return false;

        farmer.faceDirection(2);
        farmer.itemToEat = food;
        farmer.FarmerSprite.setCurrentSingleAnimation(304);
        string key = SupplyManager.IsDrink(food)
            ? @"Strings\StringsFromCSFiles:Game1.cs.3159" : @"Strings\StringsFromCSFiles:Game1.cs.3160";
        location.createQuestionDialogue(Game1.content.LoadString(key, food.DisplayName), location.createYesNoResponses(), "Eat");
        if (Game1.activeClickableMenu is not DialogueBox menu)
            return false;
        questionUpdates = 0;
        meal = (farmer, location, food, menu, purpose);
        return true;
    }

    internal EatingStatus AdvanceEating(Farmer farmer)
    {
        if (meal is not { } pending)
            return EatingStatus.Idle;

        if (++questionUpdates > QuestionTimeoutUpdates
            || farmer != pending.Farmer || farmer.currentLocation != pending.Location
            || !ReferenceEquals(Game1.activeClickableMenu, pending.Menu)
            || pending.Location.lastQuestionKey != "Eat" || !ReferenceEquals(farmer.ActiveObject, pending.Food)
            || !ReferenceEquals(farmer.itemToEat, pending.Food) || pending.Food.Stack <= 0
            || !ReferenceEquals(farmer.mostRecentlyGrabbedItem, pending.Food)
            || farmer.health <= 0 || farmer.isEating || Game1.eventUp || Game1.isWarping
            || !SupplyManager.CanEatNow(farmer, pending.Food))
        {
            meal = null;
            return EatingStatus.Handoff;
        }

        // DialogueBox ignores keys during the opening transition. The native answer
        // consumes the held item and starts the animation only when it accepts Y.
        pending.Menu.receiveKeyPress(Keys.Y);
        if (farmer.isEating)
            meal = null;
        return EatingStatus.Waiting;
    }

    internal void ReleaseFinished(Farmer farmer)
    {
        if (selection is { } selected && (selected.Farmer != farmer || !selected.OwnsSelection
            || (selected.ReleaseWhenIdle && !farmer.UsingTool && !farmer.FarmerSprite.PauseForSingleAnimation)))
            selected.Dispose();
    }

    internal void Reset()
    {
        selection = null;
        meal = null;
        changedAt = null;
    }
}
