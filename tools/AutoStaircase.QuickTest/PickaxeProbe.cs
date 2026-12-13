using System.Reflection;
using Microsoft.Xna.Framework;
using StardewModdingAPI;
using StardewValley;
using StardewValley.Enchantments;
using StardewValley.Locations;
using StardewValley.Tools;

namespace AutoStaircase.QuickTest;

// Compare identical adjacent rocks, with the same tool, on an isolated farm.
internal sealed class PickaxeProbe(IModHelper helper, IMonitor monitor)
{
    private int ticks, phase, start, hit, nativeHit, nativeEnd;
    private bool done;
    private Pickaxe pick = null!;
    private object controls = null!;
    private object? swing;
    private Point target;
    private float stamina, nativeCost;
    private Type swingType = null!;
    private int Mode => phase % 3;
    private double initialEstimate;

    internal void Update(bool ready)
    {
        if (done)
            return;
        try
        {
            if (++ticks > 900)
                throw new TimeoutException($"phase={phase} hit={hit}");
            var player = Game1.player;
            if (pick is null)
            {
                if (!ready)
                    return;
                var assembly = ModEntry.CurrentController(helper).GetType().Assembly;
                swingType = assembly.GetType("AutoStaircase.ToolSwing", true)!;
                controls = Activator.CreateInstance(assembly.GetType("AutoStaircase.ToolControls", true)!, helper.Input)!;
                pick = player.Items.OfType<Pickaxe>().First();
                player.CurrentToolIndex = player.Items.IndexOf(pick);
                Game1.enterMine(1);
                return;
            }
            if (Game1.currentLocation is not MineShaft { mineLevel: 1 } mine)
                return;
            if (start == 0)
            {
                if (!ready || player.UsingTool || !Context.IsPlayerFree)
                    return;
                target = player.TilePoint + new Point(0, 1);
                if (phase == 0)
                    mine.Objects.Remove(target.ToVector2());
                var rock = ItemRegistry.Create<StardewValley.Object>("(O)343");
                if (mine.Objects.ContainsKey(target.ToVector2()) || !rock.IsBreakableStone() || player.CurrentTool != pick)
                    throw new InvalidOperationException($"phase={phase} occupied={mine.Objects.ContainsKey(target.ToVector2())} selected={player.CurrentTool?.QualifiedItemId}");
                rock.TileLocation = target.ToVector2();
                rock.MinutesUntilReady = 1;
                mine.Objects.Add(target.ToVector2(), rock);
                player.faceDirection(2);
                stamina = player.Stamina;
                hit = 0;
                start = Game1.ticks;
                if (Mode == 0)
                {
                    player.lastClick = target.ToVector2() * 64 + new Vector2(32);
                    player.BeginUsingTool();
                }
                else
                {
                    initialEstimate = (double)swingType.GetMethod("EstimatedSeconds", BindingFlags.NonPublic | BindingFlags.Static)!
                        .Invoke(null, [pick, Mode == 2])!;
                    var method = swingType.GetMethods().Single(m => m.Name == "Start" && m.GetParameters()[3].ParameterType == typeof(Point));
                    swing = method.Invoke(null, [controls, mine, player, target])
                        ?? throw new InvalidOperationException("Could not start mining.");
                }
                return;
            }
            int elapsed = Game1.ticks - start;
            if (hit == 0 && !mine.Objects.ContainsKey(target.ToVector2()))
                hit = elapsed;
            if (swing is not null)
            {
                if (Mode == 2)
                    helper.Reflection.GetMethod(swing, "TryCancelRecovery").Invoke(controls);
                if (!helper.Reflection.GetMethod(swing, "ReleaseIfComplete").Invoke<bool>())
                    return;
            }
            else if (player.UsingTool || player.FarmerSprite.PauseForSingleAnimation)
                return;

            float cost = stamina - player.Stamina;
            if (hit == 0 || !player.CanMove || cost <= 0)
                throw new InvalidOperationException($"Invalid completion hit={hit} move={player.CanMove} cost={cost}.");
            if (Mode == 0)
                (nativeHit, nativeEnd, nativeCost) = (hit, elapsed, cost);
            else
            {
                bool requested = helper.Reflection.GetField<bool>(swing!, "cancelRequested").GetValue();
                double estimate = (double)swingType.GetMethod("EstimatedSeconds", BindingFlags.NonPublic | BindingFlags.Static)!
                    .Invoke(null, [pick, requested])!;
                if (hit != nativeHit || Mode == 1 && elapsed != nativeEnd || requested != (Mode == 2)
                    || cost != nativeCost || Math.Abs(initialEstimate * 60 - elapsed - 1) > 0.001
                    || Math.Abs(estimate * 60 - elapsed - 1) > 0.001)
                    throw new InvalidOperationException($"phase={phase} hit={hit} end={elapsed} requested={requested} estimate={estimate} cost={cost}");
            }
            monitor.Log($"[PickaxeProbe] tool={pick.QualifiedItemId} mode={Mode} hit={hit} end={elapsed} cost={cost}", LogLevel.Info);
            start = 0;
            swing = null;
            if (++phase == 3)
            {
                pick = ItemRegistry.Create<Pickaxe>("(T)IridiumPickaxe");
                pick.AddEnchantment(new SwiftToolEnchantment());
                player.Items[player.CurrentToolIndex] = pick;
            }
            if (phase == 6)
            {
                monitor.Log("[PickaxeProbe] PASS native, regular, cancel requested", LogLevel.Info);
                done = Game1.quit = true;
            }
        }
        catch (Exception ex)
        {
            monitor.Log($"[PickaxeProbe] FAIL {ex}", LogLevel.Error);
            done = Game1.quit = true;
        }
    }
}
