using Microsoft.Xna.Framework;
using StardewValley;
using StardewValley.Monsters;
using StardewValley.Tools;

namespace AutoStaircase;

internal sealed class ToolSwing(GameLocation location, Farmer farmer, Tool tool, ToolControls.Selection selection,
    Func<Vector2, bool> hitsTarget)
{
    private const int ImpactFrame = 2;
    private const int FinalFrame = 4;

    private readonly Point standingTile = farmer.TilePoint;

    public bool ImpactApplied { get; private set; }

    private bool OwnsSelection => selection.OwnsSelection;

    private bool Animating => OwnsSelection && (farmer.UsingTool || farmer.FarmerSprite.PauseForSingleAnimation);

    internal static Pickaxe? AvailablePickaxe(Farmer farmer)
    {
        Pickaxe? best = null;
        int bestUpgrade = int.MinValue;
        int bestPower = int.MinValue;
        var items = farmer.Items;
        for (int i = 0; i < items.Count; i++)
        {
            if (items[i] is not Pickaxe tool || tool.InstantUse)
                continue;

            int upgrade = tool.UpgradeLevel;
            int power = tool.additionalPower.Value;
            if (best is null || upgrade > bestUpgrade || (upgrade == bestUpgrade && power > bestPower))
            {
                best = tool;
                bestUpgrade = upgrade;
                bestPower = power;
            }
        }

        return best;
    }

    public static ToolSwing? Start(ToolControls controls, GameLocation location, Farmer farmer, Point rock)
    {
        if (AvailablePickaxe(farmer) is not { } pickaxe)
            return null;

        return StartAdjacent(controls, location, farmer, rock, pickaxe,
            () => location.Objects.TryGetValue(rock.ToVector2(), out var stone) && stone.IsBreakableStone());
    }

    internal static ToolSwing? StartAdjacent(ToolControls controls, GameLocation location, Farmer farmer,
        Point target, Tool tool, Func<bool> targetIsPresent)
    {
        Point delta = target - farmer.TilePoint;
        if (Math.Abs(delta.X) + Math.Abs(delta.Y) != 1)
            return null;

        int facing = delta.X > 0 ? 1 : delta.X < 0 ? 3 : delta.Y > 0 ? 2 : 0;
        return Start(controls, location, farmer, Navigation.TileCenter(target).ToVector2(), [facing], tool, aim =>
            (int)aim.X / Game1.tileSize == target.X && (int)aim.Y / Game1.tileSize == target.Y && targetIsPresent());
    }

    public static ToolSwing? Start(ToolControls controls, GameLocation location, Farmer farmer, RockCrab crab)
    {
        if (AvailablePickaxe(farmer) is not { } pickaxe)
            return null;

        Vector2 target = crab.GetBoundingBox().Center.ToVector2();
        int toward = farmer.getGeneralDirectionTowards(target, useTileCalculations: false);
        return Start(controls, location, farmer, target, [toward, (toward + 1) % 4, (toward + 3) % 4, (toward + 2) % 4], pickaxe, aim =>
            crab.Health > 0 && !crab.IsInvisible && !crab.isInvincible() && !crab.shellGone.Value
            && !crab.isStickBug.Value && crab.shellHealth.Value > 0 && location.characters.Contains(crab)
            && crab.TakesDamageFromHitbox(new Rectangle((int)aim.X - 32, (int)aim.Y - 32, 64, 64)));
    }

    private static ToolSwing? Start(ToolControls controls, GameLocation location, Farmer farmer, Vector2 target,
        ReadOnlySpan<int> directions, Tool tool, Func<Vector2, bool> hitsTarget)
    {
        if (!farmer.CanMove || farmer.canOnlyWalk || farmer.UsingTool || farmer.isEating || farmer.FarmerSprite.PauseForSingleAnimation
            || farmer.TemporaryItem is not null || farmer.toolOverrideFunction is not null)
            return null;

        if (controls.TrySelect(farmer, farmer.Items.IndexOf(tool), tool) is not { } selection)
            return null;

        var swing = new ToolSwing(location, farmer, tool, selection, hitsTarget);
        int originalFacing = farmer.FacingDirection;
        selection.PrepareUse(target);
        foreach (int facing in directions)
        {
            farmer.faceDirection(facing);
            if (!swing.HasTarget())
                continue;

            farmer.toolOverrideFunction = swing.OnImpact;
            // Axes and pickaxes auto-release on BeginUsingTool. The native animation schedules the hit frame.
            selection.BeginUse();
            if (swing.Animating || swing.ImpactApplied)
                return swing;
            break;
        }

        farmer.faceDirection(originalFacing);
        swing.Release();
        return null;
    }

    internal void TryCancelRecovery()
    {
        if (tool is not (Pickaxe or Axe) || !ImpactApplied || !OwnsSelection || farmer.CurrentTool != tool || farmer.currentLocation != location
            || farmer.TilePoint != standingTile || !farmer.UsingTool || farmer.CanMove || farmer.canReleaseTool
            || farmer.health <= 0 || farmer.Stamina <= 0 || farmer.isEating || farmer.canOnlyWalk
            || farmer.xVelocity != 0 || farmer.yVelocity != 0 || farmer.toolOverrideFunction is not null
            || farmer.freezePause > 0 || farmer.noMovementPause > 0
            || Game1.activeClickableMenu is not null || Game1.fadeToBlack || Game1.dialogueUp || Game1.eventUp
            || Game1.freezeControls || Game1.isWarping || Game1.locationRequest is not null || !Game1.shouldTimePass())
            return;

        FarmerSprite sprite = farmer.FarmerSprite;
        if (!sprite.PauseForSingleAnimation || sprite.loopThisAnimation
            || sprite.currentAnimationIndex is < ImpactFrame or > FinalFrame
            || sprite.CurrentAnimation is not { Count: FinalFrame + 1 } frames
            || frames[ImpactFrame].frameStartBehavior != Farmer.useTool
            || frames[FinalFrame].frameEndBehavior != Farmer.canMoveNow)
            return;

        // Let the native animation advance one recovery frame on its next update, including its
        // tool updates and final movement callback. Ending tool use again would restart the swing.
        sprite.timer = sprite.interval * sprite.intervalModifier;
    }

    public bool ReleaseIfComplete()
    {
        if (Animating)
            return false;

        Release();
        return true;
    }

    public void Reset()
    {
        if (Animating)
            farmer.completelyStopAnimatingOrDoingAction();

        Release();
    }

    private bool HasTarget() => OwnsSelection && farmer.currentLocation == location && farmer.TilePoint == standingTile
        && farmer.CurrentTool == tool && hitsTarget(farmer.GetToolLocation());

    private void OnImpact(Farmer who)
    {
        // The hit frame can arrive after a blast, knockback, or another player removed the target.
        // Give the valid hit back to the game's stamina, tool-use and exhaustion code.
        who.toolOverrideFunction = null;
        if (HasTarget())
        {
            Farmer.useTool(who);
            ImpactApplied = true;
        }
        else
        {
            who.lastClick = Vector2.Zero;
        }
    }

    private void Release()
    {
        if (farmer.toolOverrideFunction == OnImpact)
            farmer.toolOverrideFunction = null;
        if (OwnsSelection)
            farmer.lastClick = Vector2.Zero;
        selection.Dispose();
    }
}
