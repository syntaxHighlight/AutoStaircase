using Microsoft.Xna.Framework;
using StardewValley;
using StardewValley.Locations;
using StardewValley.Monsters;
using StardewValley.Tools;

namespace AutoStaircase;

internal sealed partial class DescentRun
{
    private const string DragonToothId = VolcanoDrops.DragonToothId;
    private const int LavaLurkWaterCastLimit = 3;
    private const int CinderShardSwingRetryUpdates = 12;

    private enum VolcanoGoal { Exit, Treasure, CinderShards, LavaLurk }

    private sealed class VolcanoStep(VolcanoGoal goal, VolcanoTraversal.Action action)
        : RunAction(goal is VolcanoGoal.CinderShards or VolcanoGoal.LavaLurk)
    {
        public VolcanoGoal Goal { get; } = goal;
        public VolcanoTraversal.Action Action { get; } = action;
        public FloorTransition.Volcano? Warp { get; set; }
        public RouteMap? WarpRoute { get; set; }
        public ToolSwing? Swing { get; set; }
        public bool AwaitingMapChange { get; set; }
        public int WaitUpdates { get; set; }
        public VolcanoTraversal.WateringCharge? Charge { get; set; }
        public override Point? WalkTarget => Swing is not null || AwaitingMapChange ? null
            : Warp is null ? Action.Stand : Action.Tile;

        public override void Advance(DescentRun run, GameLocation mine, Farmer farmer, ModConfig config)
        {
            if (WalkTarget is null)
                run.FinishVolcanoAction(this, (VolcanoDungeon)mine, farmer, config);
            else
                run.UseVolcanoAction(this, (VolcanoDungeon)mine, farmer, config);
        }

        public void CancelWater()
        {
            Charge?.Cancel();
            Charge = null;
        }
    }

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
        FloorState currentFloor = floor!;
        int bestDistance = MiningItemPolicy.Includes(handling, ItemHandling.Target) || (protectedItem && !policy.HasTargets)
            ? int.MaxValue : config.PickupDetourLimit + 1;
        double valuePerTile = Mining.TimeValuePerSecond(volcano, farmer, config) * Navigation.SecondsPerTile(farmer);
        bool found = false;
        foreach (var (position, item) in volcano.Objects.Pairs)
        {
            Point tile = position.ToPoint();
            if (item.QualifiedItemId != DragonToothId || !item.IsSpawnedObject || currentFloor.SkippedVolcanoForage.Contains(tile))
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
                currentFloor.VolcanoForageTile = tile;
                currentFloor.Stand = approach;
            }
        }

        if (!found)
            return false;

        ChangePhase(Phase.WalkToVolcanoForage);
        return true;
    }

    private void CollectVolcanoForage(VolcanoDungeon volcano, Farmer farmer, ModConfig config)
    {
        FloorState currentFloor = floor!;
        Vector2 tile = currentFloor.VolcanoForageTile.ToVector2();
        var policy = ItemPolicy(config);
        if (!volcano.Objects.TryGetValue(tile, out var item) || item.QualifiedItemId != DragonToothId || !item.IsSpawnedObject
            || policy.HandlingFor(DragonToothId) == ItemHandling.Discard)
        {
            ReplanFloor();
            return;
        }

        MoveStatus move = Stairs.IsWithinReach(farmer, currentFloor.VolcanoForageTile) ? MoveStatus.Arrived : Walk(volcano, farmer, currentFloor.Stand);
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

        currentFloor.SkippedVolcanoForage.Add(currentFloor.VolcanoForageTile);
        ReplanFloor();
    }

    private bool PlanCinderShardHarvest(VolcanoDungeon volcano, Farmer farmer, ModConfig config)
    {
        if (!ItemPolicy(config).IsHarvestTarget(VolcanoDrops.CinderShardId)
            || farmer.Stamina <= 2 || ToolSwing.AvailablePickaxe(farmer) is null)
            return false;

        RouteMap map = SafeRoutes(volcano, farmer);
        FloorState currentFloor = floor!;
        var nodes = new HashSet<Point>();
        foreach (var (tile, stone) in volcano.Objects.Pairs)
        {
            if (VolcanoDrops.IsCinderShardNode(stone.ItemId) && stone.IsBreakableStone())
                nodes.Add(tile.ToPoint());
        }
        if (nodes.Count == 0)
            return false;

        (Point Rock, Point Stand)? closest = null;
        int bestDistance = int.MaxValue;
        foreach (Point node in nodes)
        {
            foreach (Point offset in Navigation.Directions)
            {
                Point approach = node + offset;
                if (nodes.Contains(approach) || currentFloor.FailedCinderShardSwings.Contains((node, approach))
                    || DescentWalkFailed(map, approach))
                    continue;

                if (map.Distance(approach) is int distance && distance < bestDistance)
                {
                    closest = (node, approach);
                    bestDistance = distance;
                }
            }
        }

        if (closest is { } available)
        {
            HeadToStone(available.Rock, available.Stand, StonePurpose.VolcanoShard);
            return true;
        }

        var approaches = new HashSet<Point>();
        foreach (Point node in nodes)
        {
            foreach (Point offset in Navigation.Directions)
            {
                Point approach = node + offset;
                if (!nodes.Contains(approach) && !currentFloor.FailedCinderShardSwings.Contains((node, approach))
                    && !DescentWalkFailed(map, approach))
                    approaches.Add(approach);
            }
        }

        if (approaches.Count == 0 || VolcanoTraversal.PlanObstruction(volcano, farmer, map, approaches,
            tile => DescentWalkFailed(map, tile), allowRock: currentFloor.Searches < config.FindExitAttempts,
            allowCombat: CanClearVolcanoMonsters(farmer, config), rejectAction: VolcanoActionFailed) is not { } action)
            return false;

        StartVolcanoAction(VolcanoGoal.CinderShards, action);
        return true;
    }

    private void RefreshLavaLurkApproach(VolcanoDungeon volcano, Farmer farmer, ModConfig config, FloorCombat fight, LavaLurk lurk)
    {
        RouteMap map = SafeRoutes(volcano, farmer);
        if (fight.HasApproach && !fight.TargetChanged && map.Distance(floor!.Stand).HasValue
            && FloorCombat.CanStandClear(farmer, floor.Stand, lurk))
            return;

        fight.ObserveTargetPosition();
        ApproachLavaLurk(volcano, farmer, fight, map, FloorCombat.FindLavaLurkApproach(volcano, farmer, lurk, map, config));
    }

    private void ApproachLavaLurk(VolcanoDungeon volcano, Farmer farmer, FloorCombat fight, RouteMap map,
        FloorCombat.LavaLurkApproach? approach)
    {
        if (approach is { Attack: null, MeleeGoals: { Count: > 0 } goals } && fight.WaterCasts < LavaLurkWaterCastLimit)
        {
            goals.RemoveWhere(tile => DescentWalkFailed(map, tile));
            if (goals.Count > 0 && VolcanoTraversal.PlanShortCoolingRoute(volcano, farmer, map, goals,
                tile => DescentWalkFailed(map, tile) || !FloorCombat.CanStandClear(farmer, tile, fight.Target),
                action => VolcanoActionFailed(action) || !FloorCombat.CanStandClear(farmer, action.Stand, fight.Target)) is { } water)
            {
                fight.WaterCasts++;
                StartVolcanoAction(VolcanoGoal.LavaLurk, water);
                return;
            }
        }

        Point? destination = approach?.Attack ?? approach?.Shore;
        fight.HasApproach = destination.HasValue;
        if (destination is Point tile)
            floor!.Stand = tile;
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

    private DescentPlanner.Action? GetVolcanoDescentPlan(VolcanoDungeon volcano, Farmer farmer, ModConfig config,
        Point? avoidStanding = null)
    {
        RouteMap map = SafeRoutes(volcano, farmer);
        VolcanoTraversal.Action? action = VolcanoTraversal.Plan(volcano, farmer, map,
            stand => stand == avoidStanding || DescentWalkFailed(map, stand),
            allowRock: floor!.Searches < config.FindExitAttempts, allowCombat: CanClearVolcanoMonsters(farmer, config),
            rejectAction: VolcanoActionFailed);
        if (action is null)
            return null;

        return new DescentPlanner.Action(action.Stand, action.Tile, Place: false, Shaft: false,
            WalkTiles: map.Distance(action.Stand)!.Value, Volcano: action);
    }

    private void PlanVolcanoTreasure(VolcanoDungeon volcano, Farmer farmer, ModConfig config,
        IReadOnlyList<TreasureChest> unopened)
    {
        routeCache.InvalidateIfObstaclesChanged(volcano, farmer);
        RouteMap map = SafeRoutes(volcano, farmer);
        (TreasureChest Reward, Point Stand)? nearest = null;
        int best = int.MaxValue;
        foreach (TreasureChest reward in unopened)
        {
            if (Stairs.IsWithinReach(farmer, reward.Tile))
            {
                StartAction(new TreasureAction(reward, farmer.TilePoint));
                return;
            }

            foreach (Point offset in DescentPlanner.Adjacent)
            {
                Point candidate = reward.Tile + offset;
                if (DescentWalkFailed(map, candidate))
                    continue;

                if (map.Distance(candidate) is not int distance || distance >= best)
                    continue;

                best = distance;
                nearest = (reward, candidate);
            }
        }
        if (nearest is { } selected)
        {
            StartAction(new TreasureAction(selected.Reward, selected.Stand));
            return;
        }

        var approaches = new HashSet<Point>();
        foreach (TreasureChest reward in unopened)
        {
            foreach (Point offset in DescentPlanner.Adjacent)
            {
                Point candidate = reward.Tile + offset;
                if (!DescentWalkFailed(map, candidate))
                    approaches.Add(candidate);
            }
        }

        if (approaches.Count == 0 || VolcanoTraversal.PlanObstruction(volcano, farmer, map, approaches,
            tile => DescentWalkFailed(map, tile), allowRock: floor!.Searches < config.FindExitAttempts,
            allowCombat: CanClearVolcanoMonsters(farmer, config), rejectAction: VolcanoActionFailed) is not { } action)
        {
            Handoff(farmer, helper.Translation.Get("status.treasure-unreachable"));
            return;
        }

        StartVolcanoAction(VolcanoGoal.Treasure, action);
    }

    private bool CanClearVolcanoMonsters(Farmer farmer, ModConfig config)
    {
        if (single)
            return false;

        var items = farmer.Items;
        for (int i = 0; i < items.Count; i++)
        {
            if (items[i] is MeleeWeapon weapon && weapon.maxDamage.Value > 0)
                return true;
        }

        return SlingshotCombat.FindLoadedWeapon(farmer, config.WeaponIds) is not null;
    }

    private bool VolcanoActionFailed(VolcanoTraversal.Action action) =>
        floor!.FailedVolcanoActions.Contains((action.Kind, action.Stand, action.Tile));

    private void StartVolcanoAction(VolcanoGoal goal, VolcanoTraversal.Action action) =>
        StartAction(new VolcanoStep(goal, action));

    private RouteMap VolcanoWalkRoutes(VolcanoDungeon volcano, Farmer farmer, VolcanoStep step)
    {
        if (step.Warp is null)
            return Routes(volcano, farmer);

        if (step.WarpRoute?.Origin != farmer.TilePoint)
            step.WarpRoute = navigation.Scan(volcano, farmer, permittedVolcanoWarp: step.Action.Tile);
        return step.WarpRoute;
    }

    private void PlanVolcanoExit(VolcanoDungeon volcano, Farmer farmer, ModConfig config)
    {
        if (GetVolcanoDescentPlan(volcano, farmer, config) is { } next)
            StartDescent(next);
        else
            Handoff(farmer, helper.Translation.Get("status.volcano-route-blocked"));
    }

    private bool VolcanoGoalEnded(VolcanoStep step, VolcanoDungeon volcano, ModConfig config) => step.Goal switch
    {
        VolcanoGoal.Treasure => !config.AutoCollectTreasure,
        VolcanoGoal.CinderShards => !ItemPolicy(config).IsHarvestTarget(VolcanoDrops.CinderShardId),
        VolcanoGoal.LavaLurk => floor!.FloorCombat!.Target.Health <= 0 || !volcano.characters.Contains(floor.FloorCombat.Target)
            || !CanPursue(volcano, floor.FloorCombat.Target, config),
        _ => false
    };

    private void UseVolcanoAction(VolcanoStep step, VolcanoDungeon volcano, Farmer farmer, ModConfig config)
    {
        VolcanoTraversal.Action action = step.Action;
        if (VolcanoGoalEnded(step, volcano, config) || VolcanoTraversal.IsComplete(volcano, farmer, action)
            || step.Goal == VolcanoGoal.LavaLurk && !FloorCombat.CanStandClear(farmer, action.Stand, floor!.FloorCombat!.Target))
        {
            ResumeVolcanoGoal(step);
            return;
        }

        bool exit = action.Kind == VolcanoTraversal.ActionKind.Exit;
        if (exit && step.Warp is null && Navigation.IsCentered(farmer.StandingPixel, action.Stand))
        {
            if (!PrepareToLeave(volcano, farmer, config, atExit: true))
                return;
            step.Warp = new FloorTransition.Volcano(action.Destination!);
        }

        Point destination = step.Warp is null ? action.Stand : action.Tile;
        MoveStatus move = Walk(volcano, farmer, destination, VolcanoWalkRoutes(volcano, farmer, step));
        if (MovementPending(move))
            return;
        if (move != MoveStatus.Arrived)
        {
            if (step.Warp is not null)
            {
                bool blockedByDynamicObstacle = step.WarpRoute is not { } warpRoute
                    || !warpRoute.MatchesCharacterObstacles(volcano, farmer)
                    || (warpRoute.HasCharacterObstacles && warpRoute.Distance(destination) is null);
                step.Warp = null;
                step.WarpRoute = null;
                if (blockedByDynamicObstacle)
                    ResumeVolcanoGoal(step);
                else
                    FailVolcanoAction(step);
            }
            else
            {
                RetryVolcanoWalk(volcano, farmer, action.Stand);
                ResumeVolcanoGoal(step);
            }
            return;
        }

        switch (action.Kind)
        {
            case VolcanoTraversal.ActionKind.Exit:
                if (step.Warp is { } warp)
                    StartAction(warp);
                return;
            case VolcanoTraversal.ActionKind.ClearMonster:
                if (++step.WaitUpdates >= MapChangeTimeout)
                    FailVolcanoAction(step);
                return;
            case VolcanoTraversal.ActionKind.BreakRock:
                if (farmer.Stamina <= 2 || (step.Swing = StartStoneSwing(volcano, farmer, config, action.Tile)) is null)
                    FailVolcanoAction(step);
                return;
            case VolcanoTraversal.ActionKind.GateSwitch:
                VolcanoTraversal.PressSwitch(volcano, farmer, action);
                break;
            case VolcanoTraversal.ActionKind.CoolLava:
            case VolcanoTraversal.ActionKind.RefillWater:
                if (step.Goal == VolcanoGoal.LavaLurk && floor!.FloorCombat!.Target is LavaLurk lurk
                    && floor.FloorCombat.TargetChanged && FloorCombat.FindLavaLurkApproach(volcano, farmer, lurk,
                        SafeRoutes(volcano, farmer), config) is { Attack: not null })
                {
                    ResumeVolcanoGoal(step);
                    return;
                }
                if (!VolcanoTraversal.TryWater(volcano, farmer, tools, action, out var charge))
                {
                    FailVolcanoAction(step);
                    return;
                }
                step.Charge = charge;
                break;
        }

        step.AwaitingMapChange = true;
        ResetMovement();
    }

    private void FinishVolcanoAction(VolcanoStep step, VolcanoDungeon volcano, Farmer farmer, ModConfig config)
    {
        if (step.Action.Kind == VolcanoTraversal.ActionKind.BreakRock)
        {
            ToolSwing swing = step.Swing!;
            if (!swing.ReleaseIfComplete())
                return;
            step.Swing = null;
            if (swing.ImpactApplied)
                floor!.Searches++;
            if (!swing.ImpactApplied && HasStone(volcano, step.Action.Tile))
                FailVolcanoAction(step);
            else
                ResumeVolcanoGoal(step);
            return;
        }

        if (VolcanoGoalEnded(step, volcano, config) || VolcanoTraversal.IsComplete(volcano, farmer, step.Action))
        {
            ResumeVolcanoGoal(step);
            return;
        }

        if (step.Charge is { } charge)
        {
            if (charge.Hold())
                return;
            step.Charge = null;
        }

        if (++step.WaitUpdates >= MapChangeTimeout)
            FailVolcanoAction(step);
    }

    private void FailVolcanoAction(VolcanoStep step)
    {
        floor!.FailedVolcanoActions.Add((step.Action.Kind, step.Action.Stand, step.Action.Tile));
        ResumeVolcanoGoal(step);
    }

    private void ResumeVolcanoGoal(VolcanoStep step)
    {
        routeCache.InvalidateAll();
        switch (step.Goal)
        {
            case VolcanoGoal.LavaLurk:
                floor!.FloorCombat!.HasApproach = false;
                floor.UpdatesUntilCombatExitScan = 0;
                ChangePhase(Phase.FightFloorMonster);
                break;
            case VolcanoGoal.Treasure:
                ChangePhase(Phase.FindTreasure);
                break;
            default:
                ReplanFloor();
                break;
        }
    }

    private void RetryVolcanoWalk(VolcanoDungeon volcano, Farmer farmer, Point failedStand)
    {
        // An enemy may have invalidated the old path. Exclude the stand only if it
        // still had a route in the snapshot used for the failed move.
        if (routeCache.CurrentRoutes is { } previous && previous.Distance(failedStand) is not null
            && previous.MatchesCharacterObstacles(volcano, farmer))
            RecordFailedWalk(volcano, farmer, failedStand, navigation.FailedWaypoint);

        routeCache.InvalidateAll();
    }
}
