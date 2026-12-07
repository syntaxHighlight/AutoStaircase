using Microsoft.Xna.Framework;
using StardewValley;
using StardewValley.Locations;
using StardewValley.Monsters;

namespace AutoStaircase;

internal sealed partial class DescentRun
{
    private const string DragonToothId = "(O)852";
    private readonly HashSet<Point> skippedVolcanoForage = [];
    private Point volcanoForageTile;
    private VolcanoTraversal.Action? volcanoAction;
    private bool enteringVolcanoWarp;
    private RouteMap? volcanoWarpRoute;

    private bool PlanVolcanoForage(VolcanoDungeon volcano, Farmer farmer, ModConfig config)
    {
        var policy = ItemPolicy(config);
        ItemHandling? handling = policy.HandlingFor(DragonToothId);
        if (handling == ItemHandling.Discard || policy.HasTargets && handling is null)
            return false;

        bool protectedItem = policy.ShouldMakeRoom(DragonToothId);
        double value = GetMiningValue(farmer, config).Get(DragonToothId);
        if (!protectedItem && value <= 0)
            return false;

        RouteMap map = SafeRoutes(volcano, farmer);
        int bestDistance = handling == ItemHandling.Target || (protectedItem && !policy.HasTargets)
            ? int.MaxValue : config.PickupDetourLimit + 1;
        double valuePerTile = Mining.TimeValuePerSecond(volcano, farmer, config) * Navigation.SecondsPerTile(farmer);
        bool found = false;
        foreach (var (position, item) in volcano.Objects.Pairs)
        {
            Point tile = position.ToPoint();
            if (item.QualifiedItemId != DragonToothId || !item.IsSpawnedObject || skippedVolcanoForage.Contains(tile))
                continue;

            if (Stairs.IsWithinReach(farmer, tile))
                ConsiderApproach(farmer.TilePoint, 0);
            else
            {
                foreach (Point offset in DescentPlanner.Adjacent)
                {
                    Point approach = tile + offset;
                    if (map.Distance(approach) is int distance)
                        ConsiderApproach(approach, distance);
                }
            }

            void ConsiderApproach(Point approach, int distance)
            {
                if (distance >= bestDistance || (!protectedItem && value * item.Stack <= valuePerTile * distance))
                    return;

                found = true;
                bestDistance = distance;
                volcanoForageTile = tile;
                stand = approach;
            }
        }

        if (!found)
            return false;

        ChangePhase(Phase.WalkToVolcanoForage);
        return true;
    }

    private void CollectVolcanoForage(VolcanoDungeon volcano, Farmer farmer, ModConfig config)
    {
        Vector2 tile = volcanoForageTile.ToVector2();
        var policy = ItemPolicy(config);
        if (!volcano.Objects.TryGetValue(tile, out var item) || item.QualifiedItemId != DragonToothId || !item.IsSpawnedObject
            || policy.HandlingFor(DragonToothId) == ItemHandling.Discard)
        {
            ReplanFloor();
            return;
        }

        MoveStatus move = Stairs.IsWithinReach(farmer, volcanoForageTile) ? MoveStatus.Arrived : Walk(volcano, farmer, stand);
        if (MovementPending(move))
            return;
        if (move == MoveStatus.Arrived)
        {
            if (farmer.couldInventoryAcceptThisItem(item))
            {
                navigation.Stop();
                if (Game1.tryToCheckAt(tile, farmer) && !volcano.Objects.ContainsKey(tile))
                {
                    ReplanFloor();
                    return;
                }
            }
            else if (policy.ShouldMakeRoom(DragonToothId))
            {
                if (!InventoryCleanup.TryFreeSlot(farmer, config, policy, [DragonToothId]))
                    Handoff(farmer, helper.Translation.Get("status.pickup-inventory-full", new { Item = item.DisplayName }));
                return;
            }
        }

        skippedVolcanoForage.Add(volcanoForageTile);
        ReplanFloor();
    }

    private bool PlanLavaLurkHunt(VolcanoDungeon volcano, Farmer farmer, ModConfig config)
    {
        if (ItemPolicy(config).HandlingFor(DragonToothId) != ItemHandling.Target)
            return false;

        RouteMap map = SafeRoutes(volcano, farmer);
        (LavaLurk Monster, Point Stand)? best = null;
        int bestDistance = int.MaxValue;
        foreach (LavaLurk lurk in volcano.characters.OfType<LavaLurk>())
        {
            if (lurk.Health <= 0 || attemptedFloorMonsters.Contains(lurk)
                || FloorCombat.FindLavaLurkApproach(volcano, farmer, lurk, map, config) is not Point approach
                || map.Distance(approach) is not int distance || distance >= bestDistance)
                continue;

            best = (lurk, approach);
            bestDistance = distance;
        }

        if (best is not { } target)
            return false;

        BeginFloorFight(target.Monster, usesExitAttempt: false, farmer.StandingPixel);
        stand = target.Stand;
        ChangePhase(Phase.FightFloorMonster);
        return true;
    }

    private void RefreshLavaLurkApproach(GameLocation mine, Farmer farmer, ModConfig config, FloorCombat fight, LavaLurk lurk)
    {
        if (fight.HasApproach && fight.TargetTile == lurk.TilePoint)
            return;

        fight.TargetTile = lurk.TilePoint;
        Point? approach = FloorCombat.FindLavaLurkApproach(mine, farmer, lurk, SafeRoutes(mine, farmer), config);
        fight.HasApproach = approach.HasValue;
        if (approach is Point tile)
            stand = tile;
        else
            navigation.Stop();
    }

    private static string DepartureStatus(GameLocation location) => MineExpedition.IsVolcano(location) ? "status.left-volcano"
        : MineExpedition.IsOrdinaryMine(location) ? "status.left-mines" : "status.left-cavern";

    private static string TargetStatus(GameLocation location, bool hasChest)
    {
        if (MineExpedition.IsVolcano(location))
            return hasChest ? "status.volcano-target-chest" : "status.volcano-target";

        return hasChest ? "status.mines-target-treasure" : "status.mines-target";
    }

    private bool ExpectedDestination(GameLocation destination)
    {
        if (volcanoAction is { Destination: string name })
            return enteringVolcanoWarp && destination.NameOrUniqueName == name;

        return destination is MineShaft mine && floor is MineShaft origin
            && mine.mineLevel == pendingDestinationFloor
            && MineExpedition.IsSkullCavern(mine) == MineExpedition.IsSkullCavern(origin);
    }

    private DescentPlanner.Action? GetVolcanoDescentPlan(VolcanoDungeon volcano, Farmer farmer, ModConfig config,
        Point? avoidStanding = null)
    {
        RouteMap map = SafeRoutes(volcano, farmer);
        VolcanoTraversal.Action? action = VolcanoTraversal.Plan(volcano, farmer, map,
            stand => stand == avoidStanding || DescentWalkFailed(map, stand), allowRock: searches < config.FindExitAttempts);
        if (action is null)
            return null;

        return new DescentPlanner.Action(action.Stand, action.Tile, Place: false, Shaft: false,
            WalkTiles: map.Distance(action.Stand)!.Value, Volcano: action);
    }

    private void PlanVolcanoExit(VolcanoDungeon volcano, Farmer farmer, ModConfig config)
    {
        if (GetVolcanoDescentPlan(volcano, farmer, config) is { } next)
            StartDescent(next);
        else
            Handoff(farmer, helper.Translation.Get("status.volcano-route-blocked"));
    }

    private void UseVolcanoAction(VolcanoDungeon volcano, Farmer farmer, ModConfig config)
    {
        VolcanoTraversal.Action action = volcanoAction!;
        if (VolcanoTraversal.IsComplete(volcano, farmer, action))
        {
            ReplanVolcano();
            return;
        }

        bool exit = action.Kind == VolcanoTraversal.ActionKind.Exit;
        if (exit && !enteringVolcanoWarp && Navigation.IsCentered(farmer.StandingPixel, action.Stand))
        {
            if (!PickupFinishedBeforeLeaving(volcano, farmer, config, atExit: true))
                return;
            enteringVolcanoWarp = true;
            stand = action.Tile;
        }

        RouteMap? approach = null;
        if (enteringVolcanoWarp)
        {
            if (volcanoWarpRoute?.Origin != farmer.TilePoint)
                volcanoWarpRoute = navigation.Scan(volcano, farmer, permittedVolcanoWarp: action.Tile);
            approach = volcanoWarpRoute;
        }

        MoveStatus move = Walk(volcano, farmer, stand, approach);
        if (MovementPending(move))
            return;
        if (move != MoveStatus.Arrived)
        {
            RecordFailedWalk(volcano, farmer, action.Stand);
            ReplanVolcano();
            return;
        }

        if (exit)
        {
            if (enteringVolcanoWarp)
                ChangePhase(Phase.AwaitFloor);
            return;
        }

        if (action.Kind is VolcanoTraversal.ActionKind.CoolLava or VolcanoTraversal.ActionKind.RefillWater
            && !VolcanoTraversal.TryWater(volcano, farmer, tools, action))
        {
            Handoff(farmer, helper.Translation.Get("status.volcano-watering"));
            return;
        }
        ChangePhase(Phase.AwaitVolcanoAction);
    }

    private void FinishVolcanoAction(VolcanoDungeon volcano, Farmer farmer)
    {
        if (VolcanoTraversal.IsComplete(volcano, farmer, volcanoAction!))
            ReplanVolcano();
        else if (++ticksInPhase >= MapChangeTimeout)
            Handoff(farmer, helper.Translation.Get("status.volcano-route-blocked"));
    }

    private void ReplanVolcano()
    {
        volcanoAction = null;
        enteringVolcanoWarp = false;
        volcanoWarpRoute = null;
        ReplanFloor();
    }
}
