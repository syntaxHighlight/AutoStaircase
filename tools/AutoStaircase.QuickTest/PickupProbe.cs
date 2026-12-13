using System.Collections;
using System.Reflection;
using Microsoft.Xna.Framework;
using StardewModdingAPI;
using StardewValley;

namespace AutoStaircase.QuickTest;

// Real game drops and inventory, with a small controlled set of reachable stands.
internal static class PickupProbe
{
    internal static Func<bool> Start(Farmer player, IModHelper helper, IMonitor monitor)
    {
        const BindingFlags instance = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
        Type configType = AppDomain.CurrentDomain.GetAssemblies().Select(a => a.GetType("AutoStaircase.ModConfig")).Single(t => t is not null)!;
        Type Resolve(string name) => configType.Assembly.GetType($"AutoStaircase.{name}", true)!;
        object config = Activator.CreateInstance(configType)!;
        var items = (IDictionary)configType.GetProperty("MinesItems")!.GetValue(config)!;
        items.Clear();
        var values = (Dictionary<string, int?>)configType.GetProperty("ItemValues")!.GetValue(config)!;
        values["(O)72"] = 750;
        values["(O)766"] = 5;
        object policy = configType.GetMethod("ItemPolicy", instance)!.Invoke(config, [Game1.currentLocation])!;
        object input = Activator.CreateInstance(Resolve("SnapshotInput"))!;
        void Set(string name, object value) => input.GetType().GetProperty(name, instance)!.SetValue(input, value);
        Set("Mine", Game1.currentLocation);
        Set("Farmer", player);
        Set("Config", config);
        Set("Loot", Activator.CreateInstance(Resolve("Loot"))!);
        Set("Valuation", Activator.CreateInstance(Resolve("MiningValue"), instance, null, [player, config, policy], null)!);
        Set("Policy", policy);
        Set("ChestRewards", new HashSet<Debris>());
        Set("IsRejectedStand", (Func<Point, bool>)(_ => false));

        int last = player.MaxItems - 1;
        for (int i = 0; i < last; i++)
            player.Items[i] = ItemRegistry.Create("(O)390", 999);
        player.Items[last] = null;
        Check([4, 6], [6], 1, false, (352, "(O)72", 0), (448, "(O)72", 0));
        Check([4, 8], [4, 8], 1, false, (352, "(O)72", 0), (448, "(O)72", 0));
        Check([6], [6], 1, false, (416, "(O)72", 0), (416, "(O)72", 0));
        Check([6], [6, 6], 1, true, (416, "(O)72", 0), (416, "(O)766", 0));
        Check([6], [6, 6], 1, true, (416, "(O)72", 0), (416, "(O)72", 2));
        player.Items[last] = ItemRegistry.Create("(O)766", 998);
        Check([6], [6, 6], 0, true, (416, "(O)766", 0), (416, "(O)766", 0));
        Check([5], [5], 0, false, (448, "(O)766", 0));

        return CheckExecution();

        Func<bool> CheckExecution()
        {
            // Run a separate controller against a frozen frame. Only the fixture moves the drop.
            configType.GetProperty("AutoSwitchMiningRings")!.SetValue(config, false);
            configType.GetProperty("PauseWhilePullingLoot")!.SetValue(config, false);
            object controller = Activator.CreateInstance(Resolve("MiningController"), instance, null, [helper, monitor], null)!;
            object Field(string name) => controller.GetType().GetField(name, instance)!.GetValue(controller)!;
            object runner = Field("actionRunner");
            object ctx = Field("reusableExecCtx");
            object loot = Field("loot");
            // A newly unsafe pickup must disappear from the recovery candidates,
            // before the planner spends time walking to it.
            player.trashCanLevel = Tool.iridium;
            player.Items[last] = ItemRegistry.Create("(O)390", 998);
            items["(O)766"] = Enum.Parse(Resolve("ItemHandling"), "Discard");
            Set("Policy", Activator.CreateInstance(Resolve("MiningItemPolicy"), items)!);
            Set("ActiveBlasts", Field("activeBlasts"));
            Set("AllowRecovery", true);
            Check([6], [6], 0, false, (416, "(O)766", 0));
            Set("AllowRecovery", false);
            Check([6], [], 0, false, (416, "(O)766", 0));
            items.Clear();
            Set("Policy", policy);
            player.Items[last] = ItemRegistry.Create("(O)766", 998);
            foreach (string name in new[] { "Mine", "Farmer", "Config", "Policy", "Valuation" })
                ctx.GetType().GetProperty(name, instance)!.SetValue(ctx, input.GetType().GetProperty(name, instance)!.GetValue(input));

            Point tile = player.TilePoint;
            Vector2 center = tile.ToVector2() * 64 + new Vector2(32);
            player.Position += center - player.StandingPixel.ToVector2();
            Debris drop = Game1.createItemDebris(ItemRegistry.Create("(O)766"), center, 2);
            object bindings = Activator.CreateInstance(Resolve("SnapshotBindings"))!;
            var map = (IDictionary)bindings.GetType().GetProperty("Loot", instance)!.GetValue(bindings)!;
            object target = Activator.CreateInstance(Resolve("GridPoint"), tile.X, tile.Y)!;
            object Bind(int id, params Debris[] drops)
            {
                map[id] = Activator.CreateInstance(Resolve("LootBinding"), tile, drops, new[] { "(O)766" }, false, false);
                object sweep = Activator.CreateInstance(Resolve("SweepLootIntent"), target, new[] { id }, false, null)!;
                runner.GetType().GetMethod("SetIntent", instance)!.Invoke(runner, [sweep, bindings]);
                return sweep;
            }
            object intent = Bind(1, drop);
            var execute = runner.GetType().GetMethod("ExecuteSweepLoot", instance)!;
            void AssertStep(string expected, bool skipped)
            {
                object result = execute.Invoke(runner, [ctx, intent])!;
                string status = result.GetType().GetProperty("Status", instance)!.GetValue(result)!.ToString()!;
                bool ignored = (bool)loot.GetType().GetMethod("IsSkipped", instance)!.Invoke(loot, [drop])!;
                if (status != expected || ignored != skipped)
                    throw new InvalidOperationException($"Expected {expected} skipped={skipped}, got {status} skipped={ignored}");
            }

            drop.Chunks[0].position.Value = center + new Vector2(player.GetAppliedMagneticRadius() + 64, -32);
            AssertStep("Succeeded", false);
            drop.Chunks[0].position.Value = center - new Vector2(32);
            AssertStep("Running", false);
            // Model a failed pause. Hold the pile at the destination without advancing native pickup.
            loot.GetType().GetMethod("BeginPullPause", instance)!.Invoke(loot, null);
            drop.Chunks[0].position.Value += new Vector2(player.GetAppliedMagneticRadius() + 64, 0);
            loot.GetType().GetMethod("ContinuePullPause", instance)!.Invoke(loot, [Game1.currentLocation, player]);
            if (loot.GetType().GetMethod("ShouldWalkAfterPullPause", instance)!.Invoke(loot, [drop]) is not true)
                throw new InvalidOperationException("Failed pull did not request an on-foot retry.");
            drop.Chunks[0].position.Value = center - new Vector2(32);
            for (int i = 1; i < 179; i++)
                AssertStep("Running", false);
            AssertStep("Succeeded", true);
            Game1.currentLocation.debris.Remove(drop);

            // An ID change must not restart the same pile's timeout. A late pile
            // joining the same binding must not inherit the older pile's timeout.
            Debris NewPile(int offset)
            {
                var pile = Game1.createItemDebris(ItemRegistry.Create("(O)766"), center, 2);
                pile.Chunks[0].position.Value = center - new Vector2(32) + new Vector2(offset, 0);
                return pile;
            }
            drop = NewPile(0);
            intent = Bind(2, drop);
            for (int i = 0; i < 90; i++)
                AssertStep("Running", false);
            intent = Bind(3, drop);
            for (int i = 90; i < 179; i++)
                AssertStep("Running", false);
            Debris fresh = NewPile(0);
            intent = Bind(3, drop, fresh);
            AssertStep("Succeeded", true);
            Game1.currentLocation.debris.Remove(drop);
            drop = fresh;
            intent = Bind(3, drop);
            AssertStep("Running", false);
            Game1.currentLocation.debris.Remove(drop);

            // A new closest approach grants a fresh wait. Bouncing back and
            // forth between the same two positions must not keep it alive.
            drop = NewPile(24);
            intent = Bind(4, drop);
            for (int i = 0; i < 179; i++)
                AssertStep("Running", false);
            for (int i = 0; i < 180; i++)
            {
                drop.Chunks[0].position.Value = center - new Vector2(32) + new Vector2(i % 2 == 0 ? 16 : 24, 0);
                AssertStep(i == 179 ? "Succeeded" : "Running", i == 179);
            }
            Game1.currentLocation.debris.Remove(drop);

            // Let vanilla physics move a newly spawned pile across the magnetic boundary.
            // The first out-of-range frame must release the stand without skipping the pile.
            int radius = player.GetAppliedMagneticRadius();
            Vector2 origin = center + new Vector2(0, radius - 1);
            drop = Game1.createItemDebris(ItemRegistry.Create("(O)766"), origin, 2, groundLevel: (int)origin.Y);
            drop.Chunks[0].position.Value = origin - new Vector2(32);
            intent = Bind(5, drop);
            AssertStep("Running", false);
            object motion = Field("motion");
            Set("Loot", loot);
            int updates = 0;
            bool crossed = false;
            Func<bool>? checkPause = null;
            return () =>
            {
                if (checkPause is not null)
                    return checkPause();
                updates++;
                if (updates > 240 || (!crossed && player.StandingPixel != center.ToPoint()))
                    throw new InvalidOperationException($"Pickup did not settle, crossed={crossed}.");
                if (drop.Chunks.Count == 0 || !Game1.currentLocation.debris.Contains(drop))
                {
                    AssertStep("Succeeded", false);
                    motion.GetType().GetMethod("Stop", instance)!.Invoke(motion, null);
                    if (!crossed || player.Items[last].Stack != 999 || player.StandingPixel == center.ToPoint())
                        throw new InvalidOperationException($"Unexpected pickup: crossed={crossed} stack={player.Items[last].Stack}");
                    monitor.Log($"[TrashProbe] Native pickup in {updates} updates, moved={player.StandingPixel - center.ToPoint()} stack 998 -> 999", LogLevel.Info);
                    checkPause = BeginThreatCheck();
                    return false;
                }
                Vector2 delta = drop.Chunks[0].position.Value + new Vector2(32) - player.StandingPixel.ToVector2();
                Point standCenter = new((int)Get(target, "X") * 64 + 32, (int)Get(target, "Y") * 64 + 32);
                Point offset = standCenter - player.StandingPixel;
                bool arrived = Math.Max(Math.Abs(offset.X), Math.Abs(offset.Y)) <= 7;
                if (!arrived || Math.Max(Math.Abs(delta.X), Math.Abs(delta.Y)) <= radius)
                {
                    AssertStep("Running", false);
                    return false;
                }
                AssertStep("Succeeded", false);
                if (player.Items[last].Stack != 998)
                    throw new InvalidOperationException($"Unexpected drift: delta={delta} radius={radius}.");
                monitor.Log($"[TrashProbe] Natural drift at update {updates}, delta={delta} radius={radius}", LogLevel.Info);
                crossed = true;
                // Rebuild the actual route map and binding. No more fixture writes
                // to the farmer, the ground item, or inventory after the initial spawn.
                object routes = motion.GetType().GetMethod("GetRouteMap", instance)!.Invoke(motion, [Game1.currentLocation, player, null, null])!;
                object builder = Activator.CreateInstance(Resolve("SnapshotBuilder"), true)!;
                object node = Collect(builder, routes, radius, out _).Cast<object>().Single();
                object stand = Get(node, "Tile");
                if (stand.Equals(target))
                    throw new InvalidOperationException("New stand still outside attraction range.");
                target = stand;
                object actualBindings = builder.GetType().GetField("bindings", instance)!.GetValue(builder)!;
                intent = Activator.CreateInstance(Resolve("SweepLootIntent"), stand, new[] { (int)Get(node, "Id") }, false, null)!;
                runner.GetType().GetMethod("SetIntent", instance)!.Invoke(runner, [intent, actualBindings]);
                return false;
            };

            Func<bool> BeginThreatCheck()
            {
                var mine = Game1.currentLocation;
                var type = controller.GetType();
                type.GetMethod("Start", instance)!.Invoke(controller, [mine, player, false]);
                // Model a current plan with no pending replan, and an attached drop.
                foreach (string flag in new[] { "urgentReplan", "needsReplan" })
                    type.GetField(flag, instance)!.SetValue(controller, false);
                configType.GetProperty("PauseWhilePullingLoot")!.SetValue(config, true);
                player.Items[last].Stack = 998;
                tile = player.TilePoint;
                target = Activator.CreateInstance(Resolve("GridPoint"), tile.X, tile.Y)!;
                Vector2 start = player.StandingPixel.ToVector2() + new Vector2(0, radius - 8);
                drop = Game1.createItemDebris(ItemRegistry.Create("(O)766"), start, 2);
                drop.Chunks[0].position.Value = start - new Vector2(32);
                drop.chunksMoveTowardPlayer = true;
                drop.player.Value = player;
                intent = Bind(6, drop);
                AssertStep("Running", false);
                var menu = Game1.activeClickableMenu;
                if (menu is not StardewValley.Menus.GameMenu || Get(Field("automaticInventory"), "IsPickupPause") is not true)
                    throw new InvalidOperationException("Pickup did not open its inventory.");
                var update = type.GetMethod("Update", instance)!;
                bool safeFrame = true;
                return () =>
                {
                    // Observe the attachment without advancing the controller's pull tracker.
                    if (drop.Chunks.Count != 1 || !drop.chunksMoveTowardPlayer || drop.player.Value != player
                        || !mine.debris.Contains(drop))
                        throw new InvalidOperationException("Drop stopped pulling before threat check.");
                    Vector2 offset = drop.Chunks[0].position.Value + new Vector2(32) - player.StandingPixel.ToVector2();
                    if (Math.Max(Math.Abs(offset.X), Math.Abs(offset.Y)) > radius)
                        throw new InvalidOperationException("Drop left attraction range before threat check.");
                    if (safeFrame)
                    {
                        update.Invoke(controller, [player, config, false]);
                        if (!ReferenceEquals(menu, Game1.activeClickableMenu) || (bool)Field("urgentReplan"))
                            throw new InvalidOperationException("Safe pickup pause ended early.");
                        safeFrame = false;
                        return false;
                    }

                    var slime = new StardewValley.Monsters.GreenSlime(player.Position + new Vector2(64, 0), 1);
                    mine.characters.Add(slime);
                    update.Invoke(controller, [player, config, false]);
                    if (Game1.activeClickableMenu is not null || !(bool)Field("urgentReplan") || !(bool)Field("needsReplan")
                        || !(bool)Field("active") || player.Items[last].Stack != 998 || !mine.debris.Contains(drop)
                        || player.CursorSlotItem is not null)
                        throw new InvalidOperationException("Threat did not release pickup pause for immediate replanning.");
                    monitor.Log("[TrashProbe] PASS safe pickup held, nearby slime released menu and requested immediate replan", LogLevel.Info);
                    return true;
                };
            }
        }

        object Get(object obj, string name) => obj.GetType().GetProperty(name, instance)!.GetValue(obj)!;

        IList Collect(object builder, object routes, int radius, out int free)
        {
            var output = (IList)Activator.CreateInstance(typeof(List<>).MakeGenericType(Resolve("LootClusterNode")))!;
            object?[] args = [input, routes, radius, 0, output, 0];
            builder.GetType().GetMethod("CollectLootClusters", instance)!.Invoke(builder, args);
            free = (int)args[5]!;
            return output;
        }

        void Check(int[] reachable, int[] expected, int free, bool competing, params (int X, string Id, int Quality)[] piles)
        {
            var points = reachable.Select(x => new Point(x, 5)).ToArray();
            int[] distance = Enumerable.Repeat(-1, 256).ToArray();
            foreach (Point p in points)
                distance[p.Y * 16 + p.X] = p.X - 3;
            object routes = Activator.CreateInstance(Resolve("RouteMap"), instance, null,
                [new Point(3, 5), 16, 16, distance, new int[256], new int[256], new byte[256], points, Array.Empty<Rectangle>(), false, false, false, null], null)!;
            var created = new List<Debris>();
            foreach (var pile in piles)
            {
                Item item = ItemRegistry.Create(pile.Id, 1, pile.Quality);
                Debris drop = Game1.createItemDebris(item, player.getStandingPosition(), 2);
                drop.Chunks[0].position.Value = new Vector2(pile.X - 32, 320);
                created.Add(drop);
            }
            object builder = Activator.CreateInstance(Resolve("SnapshotBuilder"), true)!;
            IList output = Collect(builder, routes, 128, out int slots);
            int[] actual = output.Cast<object>().Select(n => (int)Get(Get(n, "Tile"), "X")).OrderBy(x => x).ToArray();
            if (!actual.SequenceEqual(expected) || slots != free
                || output.Cast<object>().Any(n => (int)Get(Get(n, "Stack"), "Quantity") != (competing ? 1 : 0))
                || player.Items[last]?.Stack != (free == 0 ? 998 : (int?)null))
                throw new InvalidOperationException($"Expected stands [{string.Join(",", expected)}] free={free} competing={competing}, got free={slots} {string.Join(", ", output.Cast<object>())}");
            foreach (Debris drop in created)
                Game1.currentLocation.debris.Remove(drop);
        }
    }
}
