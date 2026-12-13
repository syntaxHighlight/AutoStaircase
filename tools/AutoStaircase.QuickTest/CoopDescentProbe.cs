using HarmonyLib;
using Microsoft.Xna.Framework;
using StardewModdingAPI;
using StardewValley;
using StardewValley.Locations;

namespace AutoStaircase.QuickTest;

// One test farm per process. Observe the production calls without replacing their results.
internal sealed class CoopDescentProbe(IModHelper helper, Action<string> log)
{
    private static int placements, uses, placedAt, usedAt;
    private static Point placedTile;
    private HashSet<Point>? before;
    private bool joining;
    private int ready, settled;
    private IAutomationStatus api = null!;
    internal bool Synced { get; private set; }

    private static void RecordPlacement(Point tile)
    {
        placements++;
        placedTile = tile;
        placedAt = Game1.ticks;
    }

    private static void RecordUse()
    {
        uses++;
        usedAt = Game1.ticks;
    }

    internal static HashSet<Point> Ladders(MineShaft mine)
    {
        var layer = mine.Map.GetLayer("Buildings");
        var result = new HashSet<Point>();
        for (int y = 0; y < layer.LayerHeight; y++)
        for (int x = 0; x < layer.LayerWidth; x++)
            if (layer.Tiles[x, y] is { TileIndex: 173, TileSheet.Id: "mine" })
                result.Add(new Point(x, y));
        return result;
    }

    internal void ObserveHost(Farmer guest)
    {
        if (!joining && guest.currentLocation is MineShaft { mineLevel: 121 })
        {
            joining = true;
            Game1.enterMine(121);
            log("HOST following guest to 121");
        }
        if (!joining || Game1.currentLocation is not MineShaft { mineLevel: 121 } mine)
            return;

        if (before is null && guest.Items[0] is { QualifiedItemId: "(BC)71", Stack: 3 })
        {
            before = Ladders(mine);
            log($"HOST guest has three stairs, existing ladders={before.Count}");
        }
        if (before is null || Synced || guest.currentLocation is not MineShaft { mineLevel: 122 }
            || guest.Items[0] is not { QualifiedItemId: "(BC)71", Stack: 2 })
            return;
        var after = Ladders(mine);
        if (!before.IsSubsetOf(after) || after.Count != before.Count + 1)
            return;
        after.ExceptWith(before);
        Synced = true;
        log($"HOST new ladder={after.Single()}, guest=122 stairs=2 host=121");
    }

    internal bool StartGuest()
    {
        if (Game1.currentLocation is not MineShaft { mineLevel: 121 } || !Context.IsPlayerFree
            || Game1.fadeToBlack || Game1.MasterPlayer.currentLocation is not MineShaft { mineLevel: 121 })
            return false;
        if (++ready == 1)
            Game1.player.Items[0] = ItemRegistry.Create("(BC)71", 3);
        if (ready < 60)
            return false;
        var controller = ModEntry.CurrentController(helper);
        var stairs = controller.GetType().Assembly.GetType("AutoStaircase.Stairs", true)!;
        var harmony = new Harmony("unlikely.AutoStaircase.QuickTest.Descent");
        harmony.Patch(AccessTools.Method(stairs, "TryPlace"), prefix: new HarmonyMethod(typeof(CoopDescentProbe), nameof(RecordPlacement)));
        harmony.Patch(AccessTools.Method(stairs, "TryUse"), prefix: new HarmonyMethod(typeof(CoopDescentProbe), nameof(RecordUse)));
        api = helper.ModRegistry.GetApi<IAutomationStatus>("unlikely.AutoStaircase")!;
        helper.Reflection.GetMethod(controller, "Start").Invoke(Game1.currentLocation, Game1.player, true);
        log("GUEST started single descent from 121 with three stairs");
        return true;
    }

    internal bool CheckGuest()
    {
        if (placements > 1 || uses > 1 || Game1.player.Items[0] is not { QualifiedItemId: "(BC)71", Stack: 2 or 3 })
            throw new InvalidOperationException($"Unexpected stair actions place={placements} use={uses}.");
        if (Game1.currentLocation is not MineShaft { mineLevel: 122 } || !Context.IsPlayerFree || Game1.fadeToBlack)
            return false;
        if (placements != 1 || uses != 1 || usedAt <= placedAt || Game1.player.Items[0].Stack != 2
            || api.GetMiningActivity() is not null || Game1.MasterPlayer.currentLocation is not MineShaft { mineLevel: 121 })
            throw new InvalidOperationException($"Unexpected descent place={placements}@{placedAt} use={uses}@{usedAt}.");
        if (++settled < 90)
            return false;
        log($"GUEST one placement={placedTile}@{placedAt}, one use@{usedAt}, level=122 stairs=2");
        return true;
    }
}
