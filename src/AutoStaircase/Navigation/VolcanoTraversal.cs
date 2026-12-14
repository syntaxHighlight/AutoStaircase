using Microsoft.Xna.Framework;
using StardewModdingAPI;
using StardewValley;
using StardewValley.Enchantments;
using StardewValley.Locations;
using StardewValley.Monsters;
using StardewValley.Objects;
using StardewValley.Tools;

namespace AutoStaircase;

internal static class VolcanoTraversal
{
    internal enum ActionKind { Exit, GateSwitch, CoolLava, RefillWater, BreakRock, ClearMonster }

    internal sealed record Action(ActionKind Kind, Point Stand, Point Tile, string? Destination = null, DwarfGate? Gate = null,
        int WaterPower = 0, double WaterSeconds = 0)
    {
        internal double EstimatedSeconds => Kind switch
        {
            ActionKind.Exit or ActionKind.GateSwitch => 0.3,
            ActionKind.CoolLava or ActionKind.RefillWater => WaterSeconds,
            ActionKind.ClearMonster => 1.5,
            _ => 0.5
        };
    }

    private static double WaterSeconds(Farmer farmer, (int Slot, WateringCan Can) choice, bool refill, int power) =>
        VanillaActionTiming.WateringSeconds(refill, power, choice.Can.AnimationSpeedModifier,
            VanillaActionTiming.SelectionUpdates(choice.Slot, farmer.CurrentToolIndex, farmer.netItemStowed.Value));

    internal sealed class WateringCharge(ToolControls.Selection selection, int power)
    {
        internal bool Hold()
        {
            Farmer farmer = selection.Farmer;
            if (!selection.OwnsSelection || !farmer.UsingTool || !farmer.canReleaseTool)
                return false;
            if (!Game1.shouldTimePass() || Stairs.IsInputLocked(farmer)
                || Game1.activeClickableMenu is not null || Game1.dialogueUp || farmer.Stamina < 1
                || farmer.toolPower.Value >= power)
                return false;

            // SMAPI releases a simulated button on the next input update unless held.
            // Native input owns toolHold, power increments, EndUsingTool and stamina.
            selection.HoldUse();
            return true;
        }

        internal void Cancel() => selection.Dispose();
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
            .PlanCooling(goals, lavaLimit: 5);

    internal static bool IsComplete(VolcanoDungeon dungeon, Farmer farmer, Action action) => action.Kind switch
    {
        ActionKind.Exit => farmer.currentLocation?.NameOrUniqueName == action.Destination,
        ActionKind.GateSwitch => action.Gate is { } gate && (gate.localOpened
            || (gate.switches.TryGetValue(action.Tile, out bool pressed) && pressed && gate.switches.Pairs.Any(pair => !pair.Value))),
        ActionKind.CoolLava => dungeon.IsCooledLava(action.Tile.X, action.Tile.Y),
        ActionKind.RefillWater => FindCan(farmer, refill: false) is not null,
        ActionKind.BreakRock => !dungeon.Objects.TryGetValue(action.Tile.ToVector2(), out var obj)
            || !(obj.IsBreakableStone() || obj is BreakableContainer || obj.IsWeeds()),
        ActionKind.ClearMonster => !Navigation.RouteObstacles(dungeon, farmer, CanFight)
            .Any(box => MonsterBlocks(box, farmer, action.Stand, action.Tile)),
        _ => false
    };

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
        if (!farmer.UsingTool)
            return false;
        if (farmer.canReleaseTool)
        {
            selected.HoldUse();
            if (action.WaterPower > 0)
                charge = new WateringCharge(selected, action.WaterPower);
        }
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
        private readonly record struct Step((int Cost, int Lava) Cost, Point? Previous);

        private readonly VolcanoDungeon dungeon;
        private readonly RouteMap routes;
        private readonly HashSet<Point> warpTiles;
        private readonly Func<Point, bool> rejectStand;
        private readonly Func<Action, bool> rejectAction;
        private readonly Dictionary<Point, DwarfGate> gates = [];
        private readonly Dictionary<Point, Cell> cells = [];
        private readonly Dictionary<DwarfGate, (Action Action, int Cost)> gateActions = [];
        private readonly HashSet<DwarfGate> openingGates = [];
        private readonly Navigation.LocationCollision collision;
        private readonly Navigation.LocationCollision monsters;
        private readonly bool allowCombat;
        private readonly bool canBreakStone;
        private readonly bool canBreakContainer;
        private readonly bool hasWater;
        private readonly Farmer farmer;
        private readonly double baseWaterSeconds;
        private readonly double savedSecondsPerExtraLava;
        private readonly Action? refill;
        private readonly int refillCost;

        internal Search(VolcanoDungeon dungeon, Farmer farmer, RouteMap routes,
            Func<Point, bool> rejectStand, bool allowRock, bool allowCombat, Func<Action, bool> rejectAction)
        {
            this.dungeon = dungeon;
            this.farmer = farmer;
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
            canBreakStone = allowRock && farmer.Stamina > 2 && ToolSwing.AvailablePickaxe(farmer) is not null;
            canBreakContainer = allowRock && (canBreakStone || MineObstacle.AvailableMeleeCutter(farmer, allowScythe: false) is not null);
            if (FindCan(farmer, refill: false) is { } baseCan)
            {
                hasWater = true;
                baseWaterSeconds = WaterSeconds(farmer, baseCan, false, 0);
                // The first cast pays for selecting the can. Subsequent casts reuse it.
                savedSecondsPerExtraLava = VanillaActionTiming.WateringSeconds(false, 0,
                    baseCan.Can.AnimationSpeedModifier, 0) + Navigation.SecondsPerTile(farmer);
            }
            else if (FindCan(farmer, refill: true) is { } emptyCan)
            {
                refill = FindRefill(WaterSeconds(farmer, emptyCan, true, 0));
                if (refill is not null && routes.Distance(refill.Stand) is int refillDist)
                    refillCost = refillDist + 12;
            }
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
                    if (openingGates.Contains(gate) || gateActions.ContainsKey(gate) || OpenGate(gate) is not { } result)
                        continue;
                    gateActions.Add(gate, result);
                    discovered = true;
                }
            } while (discovered);

            return FirstAction(goals);
        }

        internal Action? PlanCooling(HashSet<Point> goals, int lavaLimit) =>
            hasWater ? FirstAction(goals, lavaLimit) : null;

        private Action? FirstAction(HashSet<Point> goals, int? lavaLimit = null) =>
            FirstActionWithCost(goals, lavaLimit)?.Action;

        private (Action Action, int Cost)? FirstActionWithCost(HashSet<Point> goals, int? lavaLimit = null)
        {
            var queue = new PriorityQueue<(Point Tile, Action? First), (int Cost, int Lava)>();
            var costs = new Dictionary<Point, Step>();
            foreach (Point stand in routes.Tiles)
            {
                if (warpTiles.Contains(stand) || rejectStand(stand))
                    continue;

                int distance = routes.Distance(stand)!.Value;
                var startCost = (distance, 0);
                queue.Enqueue((stand, null), startCost);
                costs.Add(stand, new Step(startCost, null));
            }

            while (queue.TryDequeue(out var current, out var cost))
            {
                if (costs[current.Tile].Cost != cost)
                    continue;
                if (goals.Contains(current.Tile) && current.First is { } action)
                {
                    Action resolved = action.Kind == ActionKind.CoolLava
                        ? ChargeForRoute(action, current.Tile, costs) : action;
                    return (resolved, cost.Cost);
                }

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
                    if (kind == Cell.Lava)
                    {
                        lava++;
                        if (lavaLimit is int limit && lava > limit)
                            continue;
                    }

                    Point midpoint = Navigation.EdgeMidpoint(Navigation.TileCenter(current.Tile), step);
                    Cell currentKind = previous ??= KindAt(current.Tile);
                    if (currentKind == Cell.Open && kind == Cell.Open
                        ? collision.CollidesAt(midpoint) : collision.CharacterBlocksAt(midpoint))
                        continue;

                    bool blockedByMonster = monsters.CharacterBlocksAt(midpoint)
                        || monsters.CharacterBlocksAt(Navigation.TileCenter(neighbor));
                    (Action Action, int Cost)? gateStep = kind == Cell.Gate ? GateAction(current.Tile, neighbor) : null;
                    if (kind == Cell.Gate && gateStep is null)
                        continue;

                    var first = current.First;
                    if (first is null)
                    {
                        // The actual navigation graph already includes all accessible open tiles.
                        first = kind switch
                        {
                            Cell.Lava when hasWater => new Action(ActionKind.CoolLava, current.Tile, neighbor, WaterSeconds: baseWaterSeconds),
                            Cell.Lava => refill,
                            Cell.Rock => new Action(ActionKind.BreakRock, current.Tile, neighbor),
                            Cell.Gate => gateStep!.Value.Action,
                            Cell.Open when blockedByMonster => new Action(ActionKind.ClearMonster, current.Tile, neighbor),
                            _ => null
                        };
                        if (first is null || rejectAction(first))
                            continue;
                    }

                    // Price real effort so a 1-2 tile lava bridge right ahead beats a 40+ tile detour
                    // back to the entrance or a far-away gate switch, while short dry paths still win.
                    int stepCost = kind switch
                    {
                        Cell.Open => 1,
                        Cell.Lava => 7 + (!hasWater && cost.Lava == 0 ? refillCost : 0),
                        Cell.Rock => 8,
                        Cell.Gate => 6 + gateStep!.Value.Cost,
                        _ => 9
                    };
                    var next = (cost.Cost + stepCost + (blockedByMonster ? 12 : 0), lava);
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

            Action best = action;
            int bestCoverage = CountCovered(lava, action, action.WaterPower);
            for (int power = action.WaterPower + 1; power <= 5; power++)
            {
                int coverage = CountCovered(lava, action, power);
                if (coverage <= bestCoverage)
                    continue;
                if (FindCan(farmer, refill: false, power) is not { } choice)
                    break;

                double seconds = WaterSeconds(farmer, choice, false, power);
                if (seconds - best.WaterSeconds < (coverage - bestCoverage) * savedSecondsPerExtraLava)
                {
                    best = action with { WaterPower = power, WaterSeconds = seconds };
                    bestCoverage = coverage;
                }
            }
            return best;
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

        private (Action Action, int Cost)? GateAction(Point from, Point tile)
        {
            DwarfGate gate = gates[tile];
            if (!openingGates.Contains(gate))
                return gateActions.TryGetValue(gate, out var step) ? step : null;

            var action = new Action(ActionKind.GateSwitch, from, tile, Gate: gate);
            return rejectAction(action) ? null : (action, 0);
        }

        private (Action Action, int Cost)? OpenGate(DwarfGate gate)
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
                Action? action;
                int cost;
                if (reachable)
                {
                    action = new Action(ActionKind.GateSwitch, tile, tile, Gate: gate);
                    if (rejectAction(action))
                        return null;
                    cost = routes.Distance(tile)!.Value;
                }
                else
                {
                    if (FirstActionWithCost([tile]) is not { } step)
                        return null;
                    action = step.Action;
                    cost = step.Cost;
                }

                if (cost < bestCost)
                {
                    best = action;
                    bestCost = cost;
                }
            }
            return best is not null ? (best, bestCost) : null;
        }

        private Action? FindRefill(double seconds)
        {
            Action? best = null;
            int bestDist = int.MaxValue;
            foreach (Point stand in routes.Tiles)
            {
                if (!CanStand(stand) || routes.Distance(stand) is not int dist || dist >= bestDist)
                    continue;

                foreach (Point direction in Navigation.Directions)
                {
                    Point target = stand + direction;
                    if (!dungeon.CanRefillWateringCanOnTile(target.X, target.Y))
                        continue;
                    var action = new Action(ActionKind.RefillWater, stand, target, WaterSeconds: seconds);
                    if (!rejectAction(action))
                    {
                        best = action;
                        bestDist = dist;
                        break;
                    }
                }
            }

            return best;
        }

        private bool CanStand(Point tile) => routes.Distance(tile).HasValue && !warpTiles.Contains(tile) && !rejectStand(tile);

        private Cell KindAt(Point tile)
        {
            if (cells.TryGetValue(tile, out Cell known))
                return known;

            Cell kind = Cell.Wall;
            if (gates.ContainsKey(tile))
            {
                if (!collision.HasPersistentBlock(tile))
                    kind = Cell.Gate;
            }
            else if (!warpTiles.Contains(tile) && WalkabilityGrid.Shared.IsTileWalkable(tile)
                && !collision.CollidesWithCharacters(Navigation.TileCenter(tile)))
            {
                kind = Cell.Open;
            }
            else if (!warpTiles.Contains(tile) && collision.HasFloor(tile))
            {
                if (dungeon.isWaterTile(tile.X, tile.Y) && !dungeon.IsCooledLava(tile.X, tile.Y))
                {
                    if ((hasWater || refill is not null) && IsUncooledLava(dungeon, tile) && !collision.HasPersistentBlock(tile))
                        kind = Cell.Lava;
                }
                else
                {
                    if (!collision.CollidesAt(Navigation.TileCenter(tile)))
                        kind = Cell.Open;
                    else if ((canBreakStone || canBreakContainer) && collision.CanCrossAfterBreakingRock(tile)
                        && dungeon.Objects.TryGetValue(tile.ToVector2(), out var obstacle)
                        && (obstacle.IsBreakableStone() ? canBreakStone : canBreakContainer))
                        kind = Cell.Rock;
                }
            }

            cells.Add(tile, kind);
            return kind;
        }
    }
}
