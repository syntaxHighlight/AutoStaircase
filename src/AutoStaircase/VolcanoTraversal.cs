using Microsoft.Xna.Framework;
using StardewModdingAPI;
using StardewValley;
using StardewValley.Locations;
using StardewValley.Tools;

namespace AutoStaircase;

internal static class VolcanoTraversal
{
    internal enum ActionKind { Exit, GateSwitch, CoolLava, RefillWater, BreakRock }

    internal sealed record Action(ActionKind Kind, Point Stand, Point Tile, string? Destination = null, DwarfGate? Gate = null);

    private enum Cell { Wall, Open, Lava, Rock, Gate }

    internal static string? ForwardDestination(VolcanoDungeon dungeon) => dungeon.level.Value switch
    {
        >= 0 and < 9 => VolcanoDungeon.GetLevelName(dungeon.level.Value + 1),
        9 => "Caldera",
        _ => null
    };

    internal static Action? Plan(VolcanoDungeon dungeon, Farmer farmer, RouteMap routes,
        Func<Point, bool>? rejectStand = null, bool allowRock = true)
    {
        if (ForwardDestination(dungeon) is not string destination)
            return null;

        var exits = new Dictionary<Point, Action>();
        var warpTiles = new HashSet<Point>();
        foreach (Warp warp in dungeon.warps)
        {
            if (warp.npcOnly.Value)
                continue;

            var tile = new Point(warp.X, warp.Y);
            warpTiles.Add(tile);
            if (warp.TargetName == destination)
            {
                // The generated stairs approach the warp from the south. Arm the expected
                // destination while still outside the warp, before pressing forward.
                Point stand = tile + new Point(0, 1);
                if (rejectStand?.Invoke(stand) != true)
                    exits.TryAdd(stand, new Action(ActionKind.Exit, stand, tile, destination));
            }
        }
        if (exits.Count == 0)
            return null;

        if (Closest(exits.Values) is { } direct)
            return direct;

        var search = new Search(dungeon, farmer, routes, warpTiles, rejectStand, allowRock);
        return search.FirstAction(exits.Keys.ToHashSet(), gatesAllowed: true);

        Action? Closest(IEnumerable<Action> actions) => actions
            .Where(action => routes.Distance(action.Stand).HasValue)
            .MinBy(action => routes.Distance(action.Stand));
    }

    internal static bool IsComplete(VolcanoDungeon dungeon, Farmer farmer, Action action) => action.Kind switch
    {
        ActionKind.Exit => farmer.currentLocation?.NameOrUniqueName == action.Destination,
        ActionKind.GateSwitch => action.Gate is { } gate && (gate.localOpened
            || (gate.switches.TryGetValue(action.Tile, out bool pressed) && pressed && gate.switches.Pairs.Any(pair => !pair.Value))),
        ActionKind.CoolLava => dungeon.IsCooledLava(action.Tile.X, action.Tile.Y),
        ActionKind.RefillWater => FindCan(farmer, refill: false) is not null,
        ActionKind.BreakRock => !dungeon.Objects.TryGetValue(action.Tile.ToVector2(), out var stone) || !stone.IsBreakableStone(),
        _ => false
    };

    internal static bool TryWater(VolcanoDungeon dungeon, Farmer farmer, ToolControls tools, Action action)
    {
        bool refill = action.Kind == ActionKind.RefillWater;
        if ((!refill && action.Kind != ActionKind.CoolLava) || !farmer.IsLocalPlayer
            || !ReferenceEquals(dungeon, farmer.currentLocation) || !Context.CanPlayerMove
            || Stairs.IsInputLocked(farmer) || farmer.UsingTool || farmer.isEating
            || !Navigation.IsCentered(farmer.StandingPixel, action.Stand)
            || !Utility.tileWithinRadiusOfPlayer(action.Tile.X, action.Tile.Y, 1, farmer)
            || (refill ? !dungeon.CanRefillWateringCanOnTile(action.Tile.X, action.Tile.Y) : !IsUncooledLava(dungeon, action.Tile))
            || FindCan(farmer, refill) is not { } choice)
            return false;

        int direction = Array.IndexOf(Navigation.Directions, action.Tile - action.Stand);
        if (direction < 0 || tools.TrySelect(farmer, choice.Slot, choice.Can, releaseWhenIdle: true) is not { } selected)
            return false;

        farmer.faceDirection(direction);
        selected.PrepareUse(Navigation.TileCenter(action.Tile).ToVector2());
        selected.BeginUse();
        // Upgraded cans otherwise wait for a human to release a charged use.
        if (farmer.canReleaseTool)
            farmer.EndUsingTool();
        return true;
    }

    private static (int Slot, WateringCan Can)? FindCan(Farmer farmer, bool refill)
    {
        for (int slot = 0; slot < Math.Min(farmer.MaxItems, farmer.Items.Count); slot++)
        {
            if (farmer.Items[slot] is not WateringCan can
                || (!can.isEfficient.Value && farmer.Stamina <= Math.Max(0, 2 - farmer.FarmingLevel * 0.1f)))
                continue;
            if (refill ? !can.IsBottomless && can.WaterLeft < can.waterCanMax
                : can.WaterLeft > 0)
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
        private readonly VolcanoDungeon dungeon;
        private readonly Farmer farmer;
        private readonly RouteMap routes;
        private readonly HashSet<Point> warpTiles;
        private readonly Func<Point, bool>? rejectStand;
        private readonly Dictionary<Point, DwarfGate> gates = [];
        private readonly Dictionary<Point, Cell> cells = [];
        private readonly Dictionary<DwarfGate, Action?> gateActions = [];
        private readonly Rectangle body;
        private readonly Point standing;
        private readonly bool canBreak;
        private readonly bool hasWater;
        private readonly Action? refill;

        internal Search(VolcanoDungeon dungeon, Farmer farmer, RouteMap routes, HashSet<Point> warpTiles,
            Func<Point, bool>? rejectStand, bool allowRock)
        {
            this.dungeon = dungeon;
            this.farmer = farmer;
            this.routes = routes;
            this.warpTiles = warpTiles;
            this.rejectStand = rejectStand;
            foreach (DwarfGate gate in dungeon.dwarfGates)
            {
                if (!gate.localOpened)
                    gates[gate.tilePosition.Value + new Point(0, 1)] = gate;
            }
            body = farmer.GetBoundingBox();
            standing = farmer.StandingPixel;
            canBreak = allowRock && farmer.Stamina > 2 && PickaxeSwing.AvailableTool(farmer) is not null;
            hasWater = FindCan(farmer, refill: false) is not null;
            if (!hasWater && FindCan(farmer, refill: true) is not null)
                refill = FindRefill();
        }

        internal Action? FirstAction(HashSet<Point> goals, bool gatesAllowed)
        {
            var queue = new PriorityQueue<(Point Tile, Action? First), int>();
            var costs = new Dictionary<Point, int>();
            foreach (Point stand in routes.Tiles)
            {
                if (warpTiles.Contains(stand) || rejectStand?.Invoke(stand) == true)
                    continue;

                int distance = routes.Distance(stand)!.Value;
                queue.Enqueue((stand, null), distance);
                costs.Add(stand, distance);
            }

            while (queue.TryDequeue(out var current, out int cost))
            {
                if (costs[current.Tile] != cost)
                    continue;
                if (goals.Contains(current.Tile) && current.First is { } action)
                    return action;

                foreach (Point step in Navigation.Directions)
                {
                    Point neighbor = current.Tile + step;
                    Cell kind = KindAt(neighbor);
                    if (kind == Cell.Wall || (!gatesAllowed && kind == Cell.Gate))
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
                            Cell.Gate => OpenGate(gates[neighbor]),
                            _ => null
                        };
                        if (first is null)
                            continue;
                    }
                    else if (kind == Cell.Gate && OpenGate(gates[neighbor]) is null)
                        continue;

                    // Estimate future work only. Movement starts with a confirmed real edge,
                    // and the dungeon is rescanned once the obstacle change is confirmed.
                    int next = cost + (kind == Cell.Open ? 1 : 9);
                    if (costs.TryGetValue(neighbor, out int old) && old <= next)
                        continue;

                    costs[neighbor] = next;
                    queue.Enqueue((neighbor, first), next);
                }
            }

            return null;
        }

        private Action? OpenGate(DwarfGate gate)
        {
            if (gateActions.TryGetValue(gate, out Action? cached))
                return cached;

            var targets = gate.switches.Pairs.Where(pair => !pair.Value && rejectStand?.Invoke(pair.Key) != true)
                .Select(pair => pair.Key).ToHashSet();
            Point? nearest = targets.Where(CanStand)
                .OrderBy(tile => routes.Distance(tile)).Select(tile => (Point?)tile).FirstOrDefault();
            Action? action = nearest is Point button ? new Action(ActionKind.GateSwitch, button, button, Gate: gate)
                : targets.Count == 0 ? null : FirstAction(targets, gatesAllowed: false);
            gateActions.Add(gate, action);
            return action;
        }

        private Action? FindRefill()
        {
            foreach (Point stand in routes.Tiles.Where(CanStand))
            {
                foreach (Point direction in Navigation.Directions)
                {
                    Point target = stand + direction;
                    if (dungeon.CanRefillWateringCanOnTile(target.X, target.Y))
                        return new Action(ActionKind.RefillWater, stand, target);
                }
            }

            return null;
        }

        private bool CanStand(Point tile) => routes.Distance(tile).HasValue && !warpTiles.Contains(tile) && rejectStand?.Invoke(tile) != true;

        private Cell KindAt(Point tile)
        {
            if (cells.TryGetValue(tile, out Cell known))
                return known;

            Cell kind = Cell.Wall;
            var back = dungeon.Map.GetLayer("Back");
            if (!warpTiles.Contains(tile) && tile.X >= 0 && tile.Y >= 0 && tile.X < back.LayerWidth && tile.Y < back.LayerHeight
                && back.Tiles[tile.X, tile.Y] is not null)
            {
                if (gates.ContainsKey(tile))
                    kind = Cell.Gate;
                else if (dungeon.isWaterTile(tile.X, tile.Y) && !dungeon.IsCooledLava(tile.X, tile.Y))
                {
                    if ((hasWater || refill is not null) && IsUncooledLava(dungeon, tile))
                        kind = Cell.Lava;
                }
                else
                {
                    Vector2 vector = tile.ToVector2();
                    Rectangle centered = body;
                    centered.Offset(Navigation.TileCenter(tile) - standing);
                    if (!dungeon.isCollidingPosition(centered, Game1.viewport, isFarmer: true, 0, glider: false,
                        farmer, pathfinding: true, skipCollisionEffects: true))
                        kind = Cell.Open;
                    else if (canBreak && dungeon.Objects.TryGetValue(vector, out var rock) && rock.IsBreakableStone()
                        && !dungeon.IsTileBlockedBy(vector, CollisionMask.All & ~(CollisionMask.Objects | CollisionMask.Characters | CollisionMask.Farmers),
                            CollisionMask.All))
                        kind = Cell.Rock;
                }
            }

            cells.Add(tile, kind);
            return kind;
        }
    }
}
