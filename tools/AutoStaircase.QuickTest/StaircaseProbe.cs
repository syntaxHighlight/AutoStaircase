using System.Reflection;
using StardewModdingAPI;
using StardewValley;
using StardewValley.Locations;
using StardewValley.Menus;

namespace AutoStaircase.QuickTest;

// A private controller leaves both the live configuration and its input bindings alone.
internal sealed class StaircaseProbe(IModHelper helper, IMonitor monitor, bool shaft)
{
    private const BindingFlags Flags = BindingFlags.Instance | BindingFlags.NonPublic;
    private object controller = null!;
    private object config = null!;
    private bool done;
    private int updates;
    private int from;
    private int placed;
    private int changed;
    private int paused;
    private int menus;
    private int seen;
    private bool hasLadder;
    private int completed;
    private Item stairs = null!;
    private bool testFall;
    private int fallInventory;
    private int initialHealth;
    private int predictedLevels;
    private DialogueBox? question;
    private DialogueBox? landing;
    private bool Fast => completed % 2 == 1;

    internal void Update(bool ready)
    {
        if (done)
            return;
        try
        {
            if (++updates > 2400)
                throw new TimeoutException($"floor={from} placed={placed} menu={Game1.activeClickableMenu?.GetType().Name}");
            Farmer player = Game1.player;
            if (controller is null)
            {
                if (!ready)
                    return;
                Type type = ModEntry.CurrentController(helper).GetType();
                controller = Activator.CreateInstance(type, Flags, null, [helper, monitor], null)!;
                config = Activator.CreateInstance(type.Assembly.GetType("AutoStaircase.ModConfig", true)!)!;
                config.GetType().GetProperty("DescendFirstDepth")!.SetValue(config, 100);
                config.GetType().GetProperty("AutoShafts")!.SetValue(config, false);
                config.GetType().GetProperty("PredictShaftDepth")!.SetValue(config, shaft);
                player.Items[0] = stairs = ItemRegistry.Create("(BC)71", 12);
                player.CurrentToolIndex = 0;
                Game1.enterMine(121);
                return;
            }
            if (from == 0)
            {
                if (!ready || Game1.currentLocation is not MineShaft first || !Context.IsPlayerFree)
                    return;
                from = first.mineLevel;
                if (shaft)
                {
                    // Supply only the adjacent map tile. The game owns the question, fall and landing.
                    var tile = player.TilePoint;
                    first.setMapTile(tile.X, tile.Y + 1, 174, "Buildings", "mine");
                    initialHealth = player.health;
                    fallInventory = stairs.Stack;
                    config.GetType().GetProperty("AutoShafts")!.SetValue(config, testFall);
                    Type stairsType = controller.GetType().Assembly.GetType("AutoStaircase.Stairs", true)!;
                    var forecast = ((int Levels, int Damage))stairsType.GetMethod("ForecastShaft",
                        BindingFlags.Static | BindingFlags.NonPublic)!.Invoke(null, [first, true])!;
                    predictedLevels = forecast.Levels;
                }
                hasLadder = CoopDescentProbe.Ladders(first).Count > 0;
                config.GetType().GetProperty("FastStaircases")!.SetValue(config, Fast);
                controller.GetType().GetMethod("Start", Flags)!.Invoke(controller, [first, player, false]);
            }

            if (placed > 0 && !Game1.shouldTimePass())
                paused++;
            if (testFall ? CheckShaft(player) : CheckArrival(player))
                return;
            controller.GetType().GetMethod("Update", Flags)!.Invoke(controller, [player, config, false]);
            if (controller.GetType().GetProperty("Active", Flags)!.GetValue(controller) is not true)
                throw new InvalidOperationException($"Controller stopped at {from}.");
            if (!ReferenceEquals(player.Items[0], stairs) || player.CursorSlotItem is not null)
                throw new InvalidOperationException("Unexpected inventory change.");
            if (shaft && !testFall && Game1.activeClickableMenu is DialogueBox { isQuestion: true })
                throw new InvalidOperationException("Shaft question appeared with AutoShafts disabled.");
            if (testFall)
            {
                if (stairs.Stack != fallInventory)
                    throw new InvalidOperationException("Shaft consumed a staircase.");
                return;
            }
            if (stairs.Stack == 11 - completed && placed == 0)
                placed = updates;
            if (stairs.Stack != 12 - completed - (placed > 0 ? 1 : 0))
                throw new InvalidOperationException("Unexpected staircase consumption.");
            if (Game1.activeClickableMenu is GameMenu)
            {
                if (!Fast || changed == 0)
                    throw new InvalidOperationException("Unexpected fade menu.");
                menus++;
            }
        }
        catch (Exception ex)
        {
            monitor.Log($"[StaircaseProbe] FAIL {ex}", LogLevel.Error);
            done = Game1.quit = true;
        }
    }

    private bool CheckShaft(Farmer player)
    {
        if (Game1.activeClickableMenu is DialogueBox dialogue)
        {
            if (dialogue.isQuestion && Game1.currentLocation.lastQuestionKey == "Shaft")
            {
                if (question is not null && question != dialogue)
                    throw new InvalidOperationException("Duplicate shaft question.");
                question = dialogue;
            }
            else if (!dialogue.isQuestion && Game1.messagePause)
                landing = dialogue;
        }
        if (Game1.currentLocation is not MineShaft next || next.mineLevel == from
            || Game1.fadeToBlack || Game1.globalFade || player.freezePause > 0 || Game1.isWarping
            || Game1.activeClickableMenu is not null || !Context.IsPlayerFree)
            return false;
        int levels = next.mineLevel - from;
        int loss = initialHealth - player.health;
        if (question is null || landing is null || levels != predictedLevels || loss != levels * 3)
            throw new InvalidOperationException($"question={question is not null} landing={landing is not null} predicted={predictedLevels} actual={levels} hpLoss={loss}");
        controller.GetType().GetMethod("Stop", Flags)!.Invoke(controller, [player, null]);
        monitor.Log($"[StaircaseProbe] PASS shaft from={from} levels={levels} hpLoss={loss} left={stairs.Stack}", LogLevel.Info);
        done = Game1.quit = true;
        return true;
    }

    // Sample before advancing the controller. It may place on the first playable update.
    private bool CheckArrival(Farmer player)
    {
        if (Game1.currentLocation is not MineShaft next || next.mineLevel == from)
            return false;
        if (next.mineLevel != from + 1 || (placed == 0 && !hasLadder))
            throw new InvalidOperationException($"Unexpected transition from {from} to {next.mineLevel}.");
        if (changed == 0)
            changed = updates;
        if (Game1.fadeToBlack || Game1.globalFade || player.freezePause > 0 || Game1.isWarping
            || Game1.activeClickableMenu is not null || !Context.IsPlayerFree)
            return false;
        controller.GetType().GetMethod("Stop", Flags)!.Invoke(controller, [player, null]);
        if (shaft)
        {
            if (player.health != initialHealth || stairs.Stack != fallInventory - (placed > 0 ? 1 : 0))
                throw new InvalidOperationException("Unexpected cost while bypassing a shaft.");
            monitor.Log($"[StaircaseProbe] shaft disabled from={from} left={stairs.Stack}", LogLevel.Info);
            testFall = true;
            from = placed = changed = paused = menus = 0;
            return true;
        }
        if (placed == 0)
        {
            if (stairs.Stack != 12 - completed)
                throw new InvalidOperationException("Existing ladder consumed a staircase.");
            monitor.Log($"[StaircaseProbe] existing ladder from={from} left={stairs.Stack}", LogLevel.Info);
            from = changed = paused = menus = 0;
            return true;
        }
        monitor.Log($"[StaircaseProbe] from={from} fast={Fast} warp={changed - placed} ready={updates - placed} menu={menus} paused={paused} left={stairs.Stack}", LogLevel.Info);
        if (menus > 0)
            seen++;
        from = placed = changed = paused = menus = 0;
        if (++completed == 4)
        {
            if (seen != 2)
                throw new InvalidOperationException($"Expected two fast fade menus, saw {seen}.");
            monitor.Log($"[StaircaseProbe] PASS four single deductions, fade menus={seen}/2", LogLevel.Info);
            done = Game1.quit = true;
        }
        return true;
    }
}
