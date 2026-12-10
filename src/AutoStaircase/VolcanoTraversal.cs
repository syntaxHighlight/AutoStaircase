using Microsoft.Xna.Framework;
using StardewModdingAPI;
using StardewValley;
using StardewValley.Enchantments;
using StardewValley.Locations;
using StardewValley.Monsters;
using StardewValley.Tools;

namespace AutoStaircase;

internal static class VolcanoTraversal
{
    internal enum ActionKind { Exit, GateSwitch, CoolLava, RefillWater, BreakRock, ClearMonster }

    internal sealed record Action(ActionKind Kind, Point Stand, Point Tile, string? Destination = null, DwarfGate? Gate = null,
        int WaterPower = 0);

    private const double WaterCastMilliseconds = 450;

    internal sealed class WateringCharge(ToolControls.Selection selection, int power)
    {
        internal const int ChargeMilliseconds = 600;
        private double elapsed;

        internal bool Hold()
        {
            Farmer farmer = selection.Farmer;
            if (!selection.OwnsSelection || !farmer.UsingTool || !farmer.canReleaseTool)
                return false;
            if (!Game1.shouldTimePass() || Stairs.IsInputLocked(farmer))
                return true;

            elapsed += Game1.currentGameTime.ElapsedGameTime.TotalMilliseconds;
            if (elapsed < ChargeMilliseconds * selection.Tool.AnimationSpeedModifier)
                return true;

            elapsed = 0;
            farmer.toolPowerIncrease();
            if (farmer.toolPower.Value < power)
                return true;

            farmer.EndUsingTool();
            return false;
        }

        internal void Cancel()
        {
            if (selection.OwnsSelection && selection.Farmer.UsingTool && selection.Farmer.canReleaseTool)
                selection.Farmer.completelyStopAnimatingOrDoingAction();
            selection.Dispose();
        }
    }

    private enum Cell { Wall, Open, Lava, Rock, Gate }

    internal static string? ForwardDestination(VolcanoDungeon dungeon) => dungeon.level.Value switch
    {
        >= 0 and < 9 => VolcanoDungeon.GetLevelName(dungeon.level.Value + 1),
        9 => "Caldera",
        _ => null
    };

    internal static Action? Plan(VolcanoDungeon dungeon, Farmer farmer, RouteMap routes,
        Func<Point, bool> rejectStand, bool allowRock, bool allowCombat, Func<Action, bool> rejectAction)
    {
        if (ForwardDestination(dungeon) is not string destination)
            return null;

        var exits = new Dictionary<Point, Action>();
        foreach (Warp warp in dungeon.warps)
        {
            if (warp.npcOnly.Value)
                continue;

            var tile = new Point(warp.X, warp.Y);
            if (warp.TargetName == destination)
            {
                // The generated stairs approach the warp from the south. Arm the expected
                // destination while still outside the warp, before pressing forward.
                Point stand = tile + new Point(0, 1);
                var exit = new Action(ActionKind.Exit, stand, tile, destination);
                if (!rejectStand(stand) && !rejectAction(exit))
                    exits.TryAdd(stand, exit);
            }
        }
        if (exits.Count == 0)
            return null;

        if (Closest(exits.Values) is { } direct)
            return direct;

        return PlanObstruction(dungeon, farmer, routes, exits.Keys.ToHashSet(), rejectStand, allowRock, allowCombat, rejectAction);

        Action? Closest(IEnumerable<Action> actions) => actions
            .Where(action => routes.Distance(action.Stand).HasValue)
            .MinBy(action => routes.Distance(action.Stand));
    }

    internal static Action? PlanObstruction(VolcanoDungeon dungeon, Farmer farmer, RouteMap routes,
        HashSet<Point> goals, Func<Point, bool> rejectStand, bool allowRock, bool allowCombat, Func<Action, bool> rejectAction) =>
        new Search(dungeon, farmer, routes, rejectStand, allowRock, allowCombat, rejectAction).Plan(goals);

    internal static Action? PlanShortCoolingRoute(VolcanoDungeon dungeon, Farmer farmer, RouteMap routes,
        HashSet<Point> goals, Func<Point, bool> rejectStand, Func<Action, bool> rejectAction) =>
        new Search(dungeon, farmer, routes, rejectStand, allowRock: false, allowCombat: false, rejectAction)
            .PlanCooling(goals, lavaLimit: 3);

    internal static bool IsComplete(VolcanoDungeon dungeon, Farmer farmer, Action action) => action.Kind switch
    {
        ActionKind.Exit => farmer.currentLocation?.NameOrUniqueName == action.Destination,
        ActionKind.GateSwitch => action.Gate is { } gate && (gate.localOpened
            || (gate.switches.TryGetValue(action.Tile, out bool pressed) && pressed && gate.switches.Pairs.Any(pair => !pair.Value))),
        ActionKind.CoolLava => dungeon.IsCooledLava(action.Tile.X, action.Tile.Y),
        ActionKind.RefillWater => FindCan(farmer, refill: false) is not null,
        ActionKind.BreakRock => !dungeon.Objects.TryGetValue(action.Tile.ToVector2(), out var stone) || !stone.IsBreakableStone(),
        ActionKind.ClearMonster => !Navigation.RouteObstacles(dungeon, farmer, CanFight)
            .Any(box => MonsterBlocks(box, farmer, action.Stand, action.Tile)),
        _ => false
    };

    internal static void PressSwitch(VolcanoDungeon dungeon, Farmer farmer, Action action)
    {
        Point tile = action.Tile;
        if (farmer.TilePoint == tile && action.Gate!.localSwitches.TryGetValue(tile, out bool pressed) && !pressed
            && dungeon.doesTileHaveProperty(tile.X, tile.Y, "TouchAction", "Back") == "DwarfSwitch")
        {
            // Vanilla's last-touch marker can already be on this tile when a run starts.
            dungeon.performTouchAction("DwarfSwitch", tile.ToVector2());
        }
    }

    private static bool CanFight(NPC npc) =>
        npc is Monster { Health: > 0, IsMonster: true } monster && FloorCombat.CanDamageNow(monster);

    private static bool MonsterBlocks(Rectangle obstacle, Farmer farmer, Point from, Point to)
    {
        Rectangle destination = farmer.GetBoundingBox();
        destination.Offset(Navigation.TileCenter(to) - farmer.StandingPixel);
        Rectangle midpoint = destination;
        midpoint.Offset((from - to) * new Point(Game1.tileSize / 2));
        return obstacle.Intersects(Rectangle.Union(midpoint, destination));
    }

    internal static bool TryWater(VolcanoDungeon dungeon, Farmer farmer, ToolControls tools, Action action,
        out WateringCharge? charge)
    {
        charge = null;
        bool refill = action.Kind == ActionKind.RefillWater;
        if ((!refill && action.Kind != ActionKind.CoolLava) || !farmer.IsLocalPlayer
            || !ReferenceEquals(dungeon, farmer.currentLocation) || !Context.CanPlayerMove
            || Stairs.IsInputLocked(farmer) || farmer.UsingTool || farmer.isEating
            || !Navigation.IsCentered(farmer.StandingPixel, action.Stand)
            || !Utility.tileWithinRadiusOfPlayer(action.Tile.X, action.Tile.Y, 1, farmer)
            || (refill ? !dungeon.CanRefillWateringCanOnTile(action.Tile.X, action.Tile.Y) : !IsUncooledLava(dungeon, action.Tile))
            || FindCan(farmer, refill, action.WaterPower) is not { } choice)
            return false;

        int direction = Array.IndexOf(Navigation.Directions, action.Tile - action.Stand);
        if (direction < 0 || tools.TrySelect(farmer, choice.Slot, choice.Can, releaseWhenIdle: true) is not { } selected)
            return false;

        farmer.faceDirection(direction);
        selected.PrepareUse(Navigation.TileCenter(action.Tile).ToVector2());
        selected.BeginUse();
        if (action.WaterPower > 0)
            charge = new WateringCharge(selected, action.WaterPower);
        else if (farmer.canReleaseTool)
            farmer.EndUsingTool();
        return true;
    }

    private static (int Slot, WateringCan Can)? FindCan(Farmer farmer, bool refill, int power = 0)
    {
        for (int slot = 0; slot < Math.Min(farmer.MaxItems, farmer.Items.Count); slot++)
        {
            if (farmer.Items[slot] is not WateringCan { InstantUse: false } can
                || (!can.isEfficient.Value && farmer.Stamina <= Math.Max(0, 2 * (power + 1) - farmer.FarmingLevel * 0.1f)))
                continue;
            if (refill ? !can.IsBottomless && can.WaterLeft < can.waterCanMax
                : (can.IsBottomless || can.WaterLeft > power)
                    && (power == 0 || farmer.Stamina >= 1
                        && power <= can.UpgradeLevel + (can.hasEnchantmentOfType<ReachingToolEnchantment>() ? 1 : 0)))
                return (slot, can);
        }

        return null;
    }

    private static bool IsUncooledLava(VolcanoDungeon dungeon, Point tile) =>
        dungeon.level.Value != 5 && dungeon.isTileOnMap(tile.ToVector2()) && dungeon.waterTiles[tile.X, tile.Y]
        && dungeon.isWaterTile(tile.X, tile.Y) && !dungeon.CanRefillWateringCanOnTile(tile.X, tile.Y)
        && !dungeon.IsCooledLava(tile.X, tile.Y);

    private sealed class Search
    {
        private readonly record struct Step((int Lava, int Cost) Cost, Point? Previous);

        private readonly VolcanoDungeon dungeon;
        private readonly RouteMap routes;
        private readonly HashSet<Point> warpTiles;
        private readonly Func<Point, bool> rejectStand;
        private readonly Func<Action, bool> rejectAction;
        private readonly Dictionary<Point, DwarfGate> gates = [];
        private readonly Dictionary<Point, Cell> cells = [];
        private readonly Dictionary<DwarfGate, Action> gateActions = [];
        private readonly HashSet<DwarfGate> openingGates = [];
        private readonly Navigation.LocationCollision collision;
        private readonly Navigation.LocationCollision monsters;
        private readonly bool allowCombat;
        private readonly bool canBreak;
        private readonly bool hasWater;
        private readonly int maxWaterPower;
        private readonly double waterChargeMilliseconds;
        private readonly double savedMillisecondsPerExtraLava;
        private readonly Action? refill;

        internal Search(VolcanoDungeon dungeon, Farmer farmer, RouteMap routes,
            Func<Point, bool> rejectStand, bool allowRock, bool allowCombat, Func<Action, bool> rejectAction)
        {
            this.dungeon = dungeon;
            this.routes = routes;
            this.allowCombat = allowCombat;
            warpTiles = dungeon.warps.Where(warp => !warp.npcOnly.Value)
                .Select(warp => new Point(warp.X, warp.Y)).ToHashSet();
            this.rejectStand = rejectStand;
            this.rejectAction = rejectAction;
            foreach (DwarfGate gate in dungeon.dwarfGates)
            {
                if (gate.localOpened)
                    continue;

                gates[gate.tilePosition.Value + new Point(0, 1)] = gate;
                if (gate.switches.Pairs.All(pair => pair.Value))
                    openingGates.Add(gate);
            }
            collision = new Navigation.LocationCollision(dungeon, farmer,
                Navigation.RouteObstacles(dungeon, farmer, npc => !allowCombat || !CanFight(npc)).ToArray());
            monsters = new Navigation.LocationCollision(dungeon, farmer,
                allowCombat ? Navigation.RouteObstacles(dungeon, farmer, CanFight).ToArray() : []);
            canBreak = allowRock && farmer.Stamina > 2 && ToolSwing.AvailablePickaxe(farmer) is not null;
            if (FindCan(farmer, refill: false) is { } baseCan)
            {
                hasWater = true;
                double animSpeed = baseCan.Can.AnimationSpeedModifier;
                for (int power = 5; power > 0; power--)
                {
                    if (FindCan(farmer, refill: false, power) is { } chargedCan)
                    {
                        maxWaterPower = power;
                        animSpeed = chargedCan.Can.AnimationSpeedModifier;
                        break;
                    }
                }
                waterChargeMilliseconds = WateringCharge.ChargeMilliseconds * animSpeed;
                savedMillisecondsPerExtraLava = WaterCastMilliseconds * animSpeed
                    + Navigation.SecondsPerTile(farmer) * 1000d;
            }
            else if (FindCan(farmer, refill: true) is not null)
                refill = FindRefill();
        }

        internal Action? Plan(HashSet<Point> goals)
        {
            // Each pass makes more gates available. A switch can depend on an earlier gate,
            // but the approach to its switch cannot go through its own still-closed gate.
            bool discovered;
            do
            {
                discovered = false;
                foreach (DwarfGate gate in gates.Values)
                {
                    if (openingGates.Contains(gate) || gateActions.ContainsKey(gate) || OpenGate(gate) is not { } action)
                        continue;
                    gateActions.Add(gate, action);
                    discovered = true;
                }
            } while (discovered);

            return FirstAction(goals);
        }

        internal Action? PlanCooling(HashSet<Point> goals, int lavaLimit) =>
            hasWater ? FirstAction(goals, lavaLimit) : null;

        private Action? FirstAction(HashSet<Point> goals, int? lavaLimit = null)
        {
            var queue = new PriorityQueue<(Point Tile, Action? First), (int Lava, int Cost)>();
            var costs = new Dictionary<Point, Step>();
            foreach (Point stand in routes.Tiles)
            {
                if (warpTiles.Contains(stand) || rejectStand(stand))
                    continue;

                int distance = routes.Distance(stand)!.Value;
                var startCost = (0, distance);
                queue.Enqueue((stand, null), startCost);
                costs.Add(stand, new Step(startCost, null));
            }

            while (queue.TryDequeue(out var current, out var cost))
            {
                if (costs[current.Tile].Cost != cost)
                    continue;
                if (goals.Contains(current.Tile) && current.First is { } action)
                    return action.Kind == ActionKind.CoolLava && maxWaterPower > 0
                        ? ChargeForRoute(action, current.Tile, costs) : action;

                byte currentEdges = 0;
                if (current.First is null)
                    routes.TryGetEdges(current.Tile, out currentEdges);
                Cell? previous = null;

                for (int dir = 0; dir < Navigation.Directions.Length; dir++)
                {
                    if (current.First is null && RouteMap.HasEdge(currentEdges, dir))
                        continue;

                    Point step = Navigation.Directions[dir];
                    Point neighbor = current.Tile + step;
                    Cell kind = KindAt(neighbor);
                    if (kind == Cell.Wall || (lavaLimit.HasValue && kind == Cell.Gate))
                        continue;
                    if (current.First is null && kind == Cell.Open && !allowCombat)
                        continue;
                    int lava = cost.Lava;
                    if (lavaLimit is int limit && kind == Cell.Lava && ++lava > limit)
                        continue;

                    Point midpoint = Navigation.EdgeMidpoint(Navigation.TileCenter(current.Tile), step);
                    Cell currentKind = previous ??= KindAt(current.Tile);
                    if (currentKind == Cell.Open && kind == Cell.Open
                        ? collision.CollidesAt(midpoint) : collision.CharacterBlocksAt(midpoint))
                        continue;

                    bool blockedByMonster = monsters.CharacterBlocksAt(midpoint)
                        || monsters.CharacterBlocksAt(Navigation.TileCenter(neighbor));
                    Action? gateAction = kind == Cell.Gate ? GateAction(current.Tile, neighbor) : null;
                    if (kind == Cell.Gate && gateAction is null)
                        continue;

                    var first = current.First;
                    if (first is null)
                    {
                        // The actual navigation graph already includes all accessible open tiles.
                        first = kind switch
                        {
                            Cell.Lava when hasWater => new Action(ActionKind.CoolLava, current.Tile, neighbor),
                            Cell.Lava => refill,
                            Cell.Rock => new Action(ActionKind.BreakRock, current.Tile, neighbor),
                            Cell.Gate => gateAction,
                            Cell.Open when blockedByMonster => new Action(ActionKind.ClearMonster, current.Tile, neighbor),
                            _ => null
                        };
                        if (first is null || rejectAction(first))
                            continue;
                    }

                    // Estimate future work only. Movement starts with a confirmed real edge,
                    // and the dungeon is rescanned once the obstacle change is confirmed.
                    var next = (lava, cost.Cost + (kind == Cell.Open ? 1 : 9) + (blockedByMonster ? 12 : 0));
                    if (costs.TryGetValue(neighbor, out var old) && old.Cost.CompareTo(next) <= 0)
                        continue;

                    costs[neighbor] = new Step(next, current.Tile);
                    queue.Enqueue((neighbor, first), next);
                }
            }

            return null;
        }

        private Action ChargeForRoute(Action action, Point goal, Dictionary<Point, Step> costs)
        {
            var lava = new List<Point>();
            for (Point? tile = goal; tile is Point step; tile = costs[step].Previous)
            {
                if (KindAt(step) == Cell.Lava)
                    lava.Add(step);
            }
            // An action obtained from a gate already has a charge for the route to its switch.
            if (lava.Count <= 1 || !lava.Contains(action.Tile))
                return action;

            int bestPower = action.WaterPower;
            int bestCoverage = CountCovered(lava, action, bestPower);
            for (int power = bestPower + 1; power <= maxWaterPower; power++)
            {
                int coverage = CountCovered(lava, action, power);
                int extraLava = coverage - bestCoverage;
                if (extraLava <= 0)
                    continue;

                double extraChargeMs = (power - bestPower) * waterChargeMilliseconds;
                double savedMs = extraLava * savedMillisecondsPerExtraLava;
                if (savedMs > extraChargeMs)
                {
                    bestPower = power;
                    bestCoverage = coverage;
                }
            }
            return action with { WaterPower = bestPower };
        }

        private static int CountCovered(List<Point> lava, Action action, int power)
        {
            int count = 0;
            for (int i = 0; i < lava.Count; i++)
            {
                if (Covers(action, lava[i], power))
                    count++;
            }
            return count;
        }

        private static bool Covers(Action action, Point tile, int power)
        {
            // Native Tool.tilesAffected starts at the selected tile in front of the farmer.
            (int length, int halfWidth) = power switch
            {
                0 => (1, 0),
                1 => (3, 0),
                2 => (5, 0),
                3 => (3, 1),
                4 => (6, 1),
                _ => (5, 2)
            };
            Point direction = action.Tile - action.Stand;
            Point offset = tile - action.Tile;
            int depth = direction.X * offset.X + direction.Y * offset.Y;
            int width = Math.Abs(direction.X * offset.Y - direction.Y * offset.X);
            return depth >= 0 && depth < length && width <= halfWidth;
        }

        private Action? GateAction(Point from, Point tile)
        {
            DwarfGate gate = gates[tile];
            if (!openingGates.Contains(gate))
                return gateActions.GetValueOrDefault(gate);

            var action = new Action(ActionKind.GateSwitch, from, tile, Gate: gate);
            return rejectAction(action) ? null : action;
        }

        private Action? OpenGate(DwarfGate gate)
        {
            Action? best = null;
            int bestCost = int.MaxValue;
            foreach (var (tile, pressed) in gate.switches.Pairs)
            {
                if (pressed)
                    continue;
                if (rejectStand(tile))
                    return null;
                bool reachable = CanStand(tile);
                Action? action = reachable ? new Action(ActionKind.GateSwitch, tile, tile, Gate: gate) : FirstAction([tile]);
                if (action is null || reachable && rejectAction(action))
                    return null;

                int cost = routes.Distance(action.Stand)!.Value + (reachable ? 0 : 9);
                if (cost < bestCost)
                {
                    best = action;
                    bestCost = cost;
                }
            }
            return best;
        }

        private Action? FindRefill()
        {
            foreach (Point stand in routes.Tiles.Where(CanStand))
            {
                foreach (Point direction in Navigation.Directions)
                {
                    Point target = stand + direction;
                    if (!dungeon.CanRefillWateringCanOnTile(target.X, target.Y))
                        continue;
                    var action = new Action(ActionKind.RefillWater, stand, target);
                    if (!rejectAction(action))
                        return action;
                }
            }

            return null;
        }

        private bool CanStand(Point tile) => routes.Distance(tile).HasValue && !warpTiles.Contains(tile) && !rejectStand(tile);

        private Cell KindAt(Point tile)
        {
            if (cells.TryGetValue(tile, out Cell known))
                return known;

            Cell kind = Cell.Wall;
            if (!warpTiles.Contains(tile) && collision.HasFloor(tile))
            {
                if (gates.ContainsKey(tile))
                {
                    if (!collision.HasPersistentBlock(tile))
                        kind = Cell.Gate;
                }
                else if (dungeon.isWaterTile(tile.X, tile.Y) && !dungeon.IsCooledLava(tile.X, tile.Y))
                {
                    if ((hasWater || refill is not null) && IsUncooledLava(dungeon, tile) && !collision.HasPersistentBlock(tile))
                        kind = Cell.Lava;
                }
                else
                {
                    if (!collision.CollidesAt(Navigation.TileCenter(tile)))
                        kind = Cell.Open;
                    else if (canBreak && collision.CanCrossAfterBreakingRock(tile))
                        kind = Cell.Rock;
                }
            }

            cells.Add(tile, kind);
            return kind;
        }
    }
}
