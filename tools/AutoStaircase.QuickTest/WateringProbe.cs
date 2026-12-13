using System.Reflection;
using Microsoft.Xna.Framework;
using StardewModdingAPI;
using StardewValley;
using StardewValley.Enchantments;
using StardewValley.Locations;
using StardewValley.Tools;

namespace AutoStaircase.QuickTest;

internal sealed class WateringProbe(IModHelper helper, IMonitor monitor)
{
    private const BindingFlags Static = BindingFlags.Static | BindingFlags.NonPublic;
    private static readonly (int Power, int Slot, bool Swift)[] Cases =
        [(0, 0, false), (0, 13, false), (1, 0, false), (2, 0, false), (-1, 24, false),
         (0, 0, true), (1, 0, true), (2, 0, true), (-1, 0, true), (5, 0, false), (3, 0, true), (4, 0, true),
         (3, 0, false), (4, 0, false)];
    private int nativeHit, nativeEnd;
    private float nativeCost;
    private int ticks, phase, request, start, hit, before;
    private float stamina;
    private Point target;
    private Type traversal = null!;
    private object controls = null!;
    private object? action, charge;
    private WateringCan can = null!;
    private bool done;

    internal void Update(bool ready)
    {
        if (done)
            return;
        try
        {
            if (++ticks > 3600)
                throw new TimeoutException($"phase={phase} start={start} hit={hit}");
            Farmer player = Game1.player;
            if (controls is null)
            {
                if (!ready)
                    return;
                var assembly = ModEntry.CurrentController(helper).GetType().Assembly;
                traversal = assembly.GetType("AutoStaircase.VolcanoTraversal", true)!;
                controls = Activator.CreateInstance(assembly.GetType("AutoStaircase.ToolControls", true)!, helper.Input)!;
                if (player.MaxItems < 36)
                    player.increaseBackpackSize(36 - player.MaxItems);
                VolcanoDungeon floor = VolcanoDungeon.GetLevel("VolcanoDungeon0");
                Point spawn = floor.startPosition ?? Point.Zero;
                Game1.warpFarmer("VolcanoDungeon0", spawn.X, spawn.Y, 0);
                return;
            }
            if (Game1.currentLocation is not VolcanoDungeon dungeon)
                return;
            var (power, slot, swift) = Cases[phase];
            if (action is null)
            {
                if (!ready || player.UsingTool || !Context.IsPlayerFree)
                    return;
                Prepare(dungeon, player, power, slot, swift);
            }

            if (start == 0)
            {
                if (phase == 0)
                {
                    player.faceDirection(2);
                    player.lastClick = target.ToVector2() * 64 + new Vector2(32);
                    player.BeginUsingTool();
                    helper.Input.Press(SButton.MouseLeft);
                }
                else
                {
                    object?[] args = [dungeon, player, controls, action, null];
                    if (traversal.GetMethod("TryWater", Static)!.Invoke(null, args) is not true)
                    {
                        if (ticks - request >= 2)
                            throw new InvalidOperationException($"Cannot start phase={phase} slot={player.CurrentToolIndex}");
                        return;
                    }
                    charge = args[4];
                }
                if (!player.UsingTool || player.CurrentTool != can || ticks - request != (slot == 13 ? 2 : slot == 24 ? 1 : 0))
                    throw new InvalidOperationException($"Selection mismatch phase={phase} delay={ticks-request}");
                start = ticks;
                return;
            }
            if (hit != 0 && ticks - start == hit + 31)
                monitor.Log($"[WateringProbe] delayed phase={phase} target={target} move={player.CanMove} freeze={player.freezePause} event={Game1.eventUp} fade={Game1.fadeToBlack} warp={Game1.isWarping} free={Context.IsPlayerFree} focus={Game1.game1.IsActive} stamina={player.Stamina} animation={player.FarmerSprite.PauseForSingleAnimation}", LogLevel.Info);
            if (ticks - start > 330)
                throw new TimeoutException($"phase={phase} hit={hit} using={player.UsingTool} release={player.canReleaseTool} power={player.toolPower.Value} water={can.WaterLeft} ready={ready} menu={Game1.activeClickableMenu?.GetType().Name}");
            if (charge is not null && charge.GetType().GetMethod("Hold", BindingFlags.NonPublic | BindingFlags.Instance)!
                .Invoke(charge, null) is not true)
                charge = null;
            if (hit == 0 && (power < 0 ? can.WaterLeft == can.waterCanMax : dungeon.IsCooledLava(target.X, target.Y)))
                hit = ticks - start;
            if (!ready || player.UsingTool || player.FarmerSprite.PauseForSingleAnimation || !Context.IsPlayerFree)
                return;

            monitor.Log($"[WateringProbe] phase={phase} power={power} speed={can.AnimationSpeedModifier} select={start-request} hit={hit} end={ticks-start} water={before}->{can.WaterLeft} stamina={stamina-player.Stamina}", LogLevel.Info);
            if (hit == 0 || (power >= 0 && before - can.WaterLeft != power + 1))
                throw new InvalidOperationException($"Incorrect water or map state, phase={phase}.");
            if (phase == 0)
                (nativeHit, nativeEnd, nativeCost) = (hit, ticks - start, stamina - player.Stamina);
            if (phase == 1 && (hit != nativeHit || ticks - start != nativeEnd || stamina - player.Stamina != nativeCost))
                throw new InvalidOperationException("Automatic cast differs from native input.");
            var timing = traversal.Assembly.GetType("AutoStaircase.VanillaActionTiming", true)!;
            double estimate = (double)timing.GetMethod("WateringSeconds", Static)!
                .Invoke(null, [power < 0, Math.Max(0, power), (double)can.AnimationSpeedModifier, start - request])!;
            if (Math.Abs(estimate * 60 - (ticks - request)) > 2.001)
                throw new InvalidOperationException($"Timing mismatch phase={phase} expected={estimate * 60} actual={ticks-request}");
            action = charge = null;
            start = hit = 0;
            if (++phase == Cases.Length)
            {
                monitor.Log("[WateringProbe] PASS", LogLevel.Info);
                done = Game1.quit = true;
            }
        }
        catch (Exception ex)
        {
            monitor.Log($"[WateringProbe] FAIL {ex}", LogLevel.Error);
            done = Game1.quit = true;
        }
    }

    private void Prepare(VolcanoDungeon dungeon, Farmer player, int power, int slot, bool swift)
    {
        for (int i = 0; i < player.Items.Count; i++)
            if (player.Items[i] is WateringCan)
                player.Items[i] = null;
        can = ItemRegistry.Create<WateringCan>("(T)IridiumWateringCan");
        if (swift)
            can.AddEnchantment(new SwiftToolEnchantment());
        if (power == 5)
            can.AddEnchantment(new ReachingToolEnchantment());
        can.WaterLeft = before = power < 0 ? 0 : can.waterCanMax;
        player.Items[slot] = can;
        player.CurrentToolIndex = 0;
        stamina = player.Stamina;
        var layer = dungeon.Map.Layers[0];
        for (int y = 2; y < layer.LayerHeight - 1; y++)
        for (int x = layer.LayerWidth - 2; x > 0; x--)
        {
            var stand = new Point(x, y - 1);
            if (power < 0 ? !dungeon.CanRefillWateringCanOnTile(x, y)
                : !dungeon.waterTiles[x, y] || !dungeon.isWaterTile(x, y) || dungeon.CanRefillWateringCanOnTile(x, y) || dungeon.IsCooledLava(x, y))
                continue;
            if (!dungeon.isTileOnClearAndSolidGround(stand.ToVector2()) || dungeon.IsTileOccupiedBy(stand.ToVector2()))
                continue;
            target = new Point(x, y);
            player.Position += stand.ToVector2() * 64 + new Vector2(32) - player.StandingPixel.ToVector2();
            var kind = Enum.Parse(traversal.GetNestedType("ActionKind", BindingFlags.NonPublic)!,
                power < 0 ? "RefillWater" : "CoolLava");
            action = Activator.CreateInstance(traversal.GetNestedType("Action", BindingFlags.NonPublic)!,
                kind, stand, target, null, null, Math.Max(0, power), 0d)!;
            request = ticks;
            return;
        }
        throw new InvalidOperationException($"No adjacent target for phase={phase}");
    }
}
