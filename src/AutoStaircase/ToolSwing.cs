using System.Runtime.CompilerServices;
using Microsoft.Xna.Framework;
using StardewValley;
using StardewValley.Enchantments;
using StardewValley.Monsters;
using StardewValley.Objects;
using StardewValley.Tools;

namespace AutoStaircase;

internal sealed class ToolSwing(GameLocation location, Farmer farmer, Tool tool, ToolControls.Selection selection,
    Func<Vector2, bool> hitsTarget)
{
    private sealed class Timings
    {
        internal double? Regular;
        internal double? CancelRequested;
    }

    private static readonly ConditionalWeakTable<Tool, Timings> measured = new();
    private readonly Point standingTile = farmer.TilePoint;
    private readonly int startedAt = Game1.ticks;
    private bool cancelRequested;

    internal static double EstimatedSeconds(Pickaxe pickaxe, bool cancelRecovery)
    {
        if (measured.TryGetValue(pickaxe, out var times)
            && (cancelRecovery ? times.CancelRequested : times.Regular) is double sample)
            return sample;
        return VanillaActionTiming.InitialPickaxeSeconds(
            pickaxe.hasEnchantmentOfType<SwiftToolEnchantment>(), cancelRecovery && StardewModdingAPI.Context.ScreenId == 0);
    }

    internal void TryCancelRecovery(ToolControls controls)
    {
        if (cancelRequested || !ImpactApplied || !OwnsSelection || !farmer.UsingTool
            || farmer.currentLocation != location || farmer.TilePoint != standingTile
            || farmer.canReleaseTool || farmer.toolOverrideFunction is not null)
            return;
        cancelRequested = true;
        controls.RequestRecoveryCancel();
    }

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
            () => location.Objects.TryGetValue(rock.ToVector2(), out var obj)
                && (obj.IsBreakableStone() || obj is BreakableContainer || obj.IsWeeds()));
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

    public bool ReleaseIfComplete()
    {
        if (Animating)
            return false;

        if (ImpactApplied && OwnsSelection && farmer.CanMove && farmer.currentLocation == location
            && Game1.activeClickableMenu is null && Game1.shouldTimePass())
        {
            Timings times = measured.GetOrCreateValue(tool);
            ref double? sample = ref (cancelRequested ? ref times.CancelRequested : ref times.Regular);
            // This update is consumed by settlement. The next input is one update later.
            double seconds = (Game1.ticks - startedAt + 1) / 60d;
            sample = sample is double previous ? 0.75 * previous + 0.25 * seconds : seconds;
        }
        Release();
        return true;
    }

    public void Reset() => Release();

    private bool HasTarget() => OwnsSelection && farmer.currentLocation == location && farmer.TilePoint == standingTile
        && farmer.CurrentTool == tool && hitsTarget(farmer.GetToolLocation());

    private void OnImpact(Farmer who)
    {
        // The hit frame can arrive after a blast, knockback, or another player removed the target.
        // Even a miss must run the native tool-use and exhaustion path.
        who.toolOverrideFunction = null;
        bool aimed = HasTarget();
        Vector2 aim = who.GetToolLocation();
        var tile = new Vector2((int)aim.X / Game1.tileSize, (int)aim.Y / Game1.tileSize);
        location.Objects.TryGetValue(tile, out var stone);
        int before = stone?.MinutesUntilReady ?? 0;
        Farmer.useTool(who);
        ImpactApplied = aimed && (stone is null || !stone.IsBreakableStone()
            || stone.MinutesUntilReady < before || !location.Objects.ContainsKey(tile));
    }

    private void Release()
    {
        if (farmer.toolOverrideFunction == OnImpact)
            farmer.toolOverrideFunction = null;
        selection.Dispose();
    }
}
