using Microsoft.Xna.Framework;
using StardewModdingAPI;
using StardewValley;
using StardewValley.Locations;
using StardewValley.TerrainFeatures;
using StardewValley.Tools;
using SObject = StardewValley.Object;

namespace AutoStaircase.QuickTest;

// Exercise the live controller, including menu loading, manual stop and native
// impact. The isolated profile chooses the firing mode before the game starts.
internal sealed class SlingshotProbe(IModHelper helper, IMonitor monitor, bool legacy)
{
    private enum Step { Enter, Prepare, Start, Cancel, Restart, Invalidate, CheckCancellation, Retry, Fire, Impact, Done }
    private Step step;
    private IAutomationStatus api = null!;
    private Slingshot tool = null!;
    private int ticks, started, fired, initialStones;
    private KeyValuePair<Vector2, SObject>[] rocks = [];
    internal bool Legacy => legacy;

    // Use a separate QuickTest fixture saved in reverse mode. Creating a new
    // farm resets the option even if startup_preferences has it enabled.
    internal void LoadFixture()
    {
        string[] fixtures = Directory.Exists(Constants.SavesPath)
            ? Directory.GetDirectories(Constants.SavesPath, "CavernTest_*") : [];
        if (fixtures.Length != 1)
        {
            monitor.Log("[SlingshotProbe] FAIL expected one isolated CavernTest reverse-mode fixture", LogLevel.Error);
            step = Step.Done;
            Game1.quit = true;
            return;
        }
        SaveGame.Load(Path.GetFileName(fixtures[0]));
        Game1.exitActiveMenu();
    }

    private object controller = null!;
    private object pending = null!;
    private SObject? originalAmmo;

    internal void Update(bool ready)
    {
        if (step == Step.Done)
            return;
        try
        {
            if (++ticks > 1200)
                throw new TimeoutException($"Timed out at {step}.");
            var player = Game1.player;
            if (step == Step.Enter)
            {
                if (!ready)
                    return;
                api = helper.ModRegistry.GetApi<IAutomationStatus>("unlikely.AutoStaircase")!;
                controller = ModEntry.CurrentController(helper);
                Game1.enterMine(1);
                step = Step.Prepare;
                return;
            }
            if (Game1.currentLocation is not MineShaft { mineLevel: 1 } mine)
                return;
            if (legacy != Game1.options.useLegacySlingshotFiring)
                throw new InvalidOperationException("Firing mode changed.");
            switch (step)
            {
                case Step.Prepare when ready && Context.IsPlayerFree:
                    Prepare(mine, player);
                    initialStones = mine.Objects.Length;
                    step = Step.Start;
                    break;
                case Step.Start or Step.Restart or Step.Retry when ready && Context.IsPlayerFree:
                    if (!api.StartContinuous())
                        throw new InvalidOperationException("Could not start automation.");
                    step = step switch { Step.Start => Step.Cancel, Step.Restart => Step.Invalidate, _ => Step.Fire };
                    break;
                case Step.Cancel when player.usingSlingshot && tool.mouseDragAmount >= 2:
                    api.StopAutomation();
                    if (player.usingSlingshot || player.UsingTool || !player.CanMove || mine.projectiles.Count != 0
                        || tool.attachments[0] is not { QualifiedItemId: "(O)441", Stack: 1 } || player.CursorSlotItem is not null
                        || !ReferenceEquals(player.Items[2], originalAmmo) || (originalAmmo is not null && originalAmmo.Stack != 10))
                        throw new InvalidOperationException("Stop left an active draw, changed ammo or fired.");
                    monitor.Log($"[SlingshotProbe] Cancelled after {tool.mouseDragAmount} updates, loaded one round.", LogLevel.Info);
                    step = Step.Restart;
                    break;
                case Step.Invalidate when player.usingSlingshot && tool.mouseDragAmount >= 2:
                    // Keep part of the cluster in reverse mode. An unchanged
                    // impact with fewer rocks must also trigger a fresh plan.
                    rocks = mine.Objects.Pairs.Take(legacy ? 1 : initialStones).ToArray();
                    foreach (var (tile, _) in rocks)
                        mine.Objects.Remove(tile);
                    step = Step.CheckCancellation;
                    break;
                case Step.CheckCancellation when !player.usingSlingshot:
                    if (player.UsingTool || !player.CanMove || mine.projectiles.Count != 0 || Pending() != 0
                        || tool.attachments[0]?.Stack != 1 || helper.Reflection.GetField<int>(controller, "bombsUsed").GetValue() != 0)
                        throw new InvalidOperationException("Stale shot consumed ammunition or left an active draw.");
                    api.StopAutomation();
                    foreach (var (tile, rock) in rocks)
                        mine.Objects.Add(tile, rock);
                    monitor.Log($"[SlingshotProbe] Lost {rocks.Length} of {initialStones} targets during draw, cancelled without spending.", LogLevel.Info);
                    step = Step.Retry;
                    break;
                case Step.Fire:
                    if (started == 0 && player.usingSlingshot)
                        started = ticks;
                    if (mine.projectiles.Count == 0)
                        break;
                    if (started == 0 || mine.projectiles.Count != 1 || tool.attachments[0] is not null
                        || player.usingSlingshot || player.UsingTool || !player.CanMove
                        || (legacy ? tool.mouseDragAmount < 5 : tool.GetSlingshotChargeTime() < 1)
                        || Pending() != 1)
                        throw new InvalidOperationException($"Release failed. drag={tool.mouseDragAmount} charge={tool.GetSlingshotChargeTime()} pending={Pending()}");
                    pending = helper.Reflection.GetField<System.Collections.IList>(controller, "activeBlasts").GetValue()[0]!;
                    fired = ticks;
                    step = Step.Impact;
                    break;
                case Step.Impact when mine.projectiles.Count == 0 && Pending() == 0:
                    if (mine.Objects.Length >= initialStones || api.GetMiningActivity() is null
                        || !helper.Reflection.GetProperty<bool>(pending, "HasDetonated").GetValue()
                        || helper.Reflection.GetProperty<bool>(pending, "Missed").GetValue()
                        || helper.Reflection.GetField<int>(controller, "bombsUsed").GetValue() != 1)
                        throw new InvalidOperationException("No confirmed stone break or incorrect cost.");
                    api.StopAutomation();
                    monitor.Log($"[SlingshotProbe] PASS legacy={legacy} draw={fired - started + 1} drag={tool.mouseDragAmount} flight={ticks - fired} stones={initialStones - mine.Objects.Length} spent=1", LogLevel.Info);
                    step = Step.Done;
                    Game1.quit = true;
                    return;
            }
            if (step is Step.Cancel or Step.Fire or Step.Impact && api.GetMiningActivity() is null)
                throw new InvalidOperationException($"Automation stopped. ammo={tool.attachments[0]?.Stack}, drag={tool.mouseDragAmount}, projectiles={mine.projectiles.Count}");
        }
        catch (Exception ex)
        {
            monitor.Log($"[SlingshotProbe] FAIL {step} {ex}", LogLevel.Error);
            step = Step.Done;
            Game1.quit = true;
        }
    }

    private int Pending() => helper.Reflection.GetField<System.Collections.ICollection>(controller, "activeBlasts").GetValue().Count;

    private void Prepare(MineShaft mine, Farmer player)
    {
        mine.characters.Clear();
        mine.Objects.Clear();
        mine.terrainFeatures.Clear();
        for (int i = 0; i < player.Items.Count; i++)
            player.Items[i] = null;
        player.Items[1] = tool = ItemRegistry.Create<Slingshot>("(W)33");
        if (legacy)
            tool.attachments[0] = originalAmmo = ItemRegistry.Create<SObject>("(O)390", 10);
        player.Items[2] = ItemRegistry.Create("(O)441");
        player.CurrentToolIndex = 0;
        var layer = mine.Map.Layers[0];
        for (int y = 6; y < layer.LayerHeight - 3; y++)
        for (int x = 7; x < layer.LayerWidth - 9; x++)
        {
            var stand = new Vector2(x, y);
            if (Enumerable.Range(0, 7).Any(dx => Enumerable.Range(-1, 3)
                .Any(dy => !mine.isTileOnClearAndSolidGround(stand + new Vector2(dx, dy)))))
                continue;
            player.Position += stand * 64 + new Vector2(32) - player.StandingPixel.ToVector2();
            // Stones alone do not stop a native projectile. The tree supplies a solid collision.
            mine.terrainFeatures.Add(stand + new Vector2(6, 0), new Tree("1", 5));
            for (int dy = -1; dy <= 1; dy++)
            {
                Vector2 tile = stand + new Vector2(5, dy);
                var rock = ItemRegistry.Create<SObject>("(O)765");
                rock.TileLocation = tile;
                rock.MinutesUntilReady = 1;
                mine.Objects.Add(tile, rock);
            }
            monitor.Log($"[SlingshotProbe] Stand={stand} legacy={legacy}", LogLevel.Info);
            return;
        }
        throw new InvalidOperationException("No open test area.");
    }
}
