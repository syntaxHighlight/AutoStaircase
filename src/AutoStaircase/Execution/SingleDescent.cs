using System;
using System.Collections.Generic;
using Microsoft.Xna.Framework;
using StardewModdingAPI;
using StardewValley;
using StardewValley.Locations;
using StardewValley.Monsters;

namespace AutoStaircase;

internal sealed partial class MiningController
{
    private void UpdateSingleDescent(GameLocation mine, Farmer farmer, ModConfig config, AtomicExecutionContext execCtx)
    {
        if (MineExpedition.ReachedTarget(mine, config))
        {
            IReadOnlyList<TreasureChest> unopened = Treasure.GetUnopened(mine);
            string status = TargetStatus(mine, unopened.Count > 0);
            Handoff(farmer, helper.Translation.Get(status, new { Floor = MineExpedition.Level(mine) }));
            return;
        }

        if ((actionRunner.CurrentIntent is null || needsReplan) && !actionRunner.IsTransitionLocked)
        {
            needsReplan = false;
            RouteMap routes = motion.GetRouteMap(mine, farmer);
            var singleBindings = new SnapshotBindings { Routes = routes };

            if (mine is VolcanoDungeon volcano)
            {
                VolcanoTraversal.Action? action = VolcanoTraversal.Plan(volcano, farmer, routes,
                    IsRejectedStand, allowRock: exitSearches < config.FindExitAttempts, allowCombat: false,
                    rejectAction: a => IsRejectedVolcanoAction((a.Kind, a.Stand, a.Tile)));
                if (action is null)
                {
                    Handoff(farmer, helper.Translation.Get("status.volcano-route-blocked"));
                    return;
                }

                int id = HashCode.Combine((int)action.Kind, action.Stand.X, action.Stand.Y, action.Tile.X, action.Tile.Y);
                VolcanoActionKind kind = action.Kind switch
                {
                    VolcanoTraversal.ActionKind.Exit => VolcanoActionKind.ExitWarp,
                    VolcanoTraversal.ActionKind.CoolLava or VolcanoTraversal.ActionKind.RefillWater => VolcanoActionKind.WaterLava,
                    _ => VolcanoActionKind.PressButton
                };
                var node = new VolcanoNode(id, kind, new GridPoint(action.Tile.X, action.Tile.Y),
                    new GridPoint(action.Stand.X, action.Stand.Y), 0, action.WaterPower, action.EstimatedSeconds, 0, true, true);
                singleBindings.VolcanoActions[id] = new VolcanoBinding(action, null, VolcanoGoalKind.Exit);
                actionRunner.SetIntent(new VolcanoActionIntent(node), singleBindings);
            }
            else if (mine is MineShaft shaft)
            {
                // Ordinary mine: prefer existing reachable exit before placing a staircase.
                if (MineExpedition.IsOrdinaryMine(shaft))
                {
                    IReadOnlyList<MineExit> exits = Stairs.GetExits(shaft);
                    MineExit? bestExit = null;
                    Point bestStand = default;
                    int bestDist = int.MaxValue;
                    for (int i = 0; i < exits.Count; i++)
                    {
                        MineExit exit = exits[i];
                        if (exit.IsShaft)
                            continue;
                        if (Stairs.IsWithinReach(farmer, exit.Tile))
                        {
                            bestExit = exit;
                            bestStand = farmer.TilePoint;
                            bestDist = 0;
                            break;
                        }
                        for (int dx = -1; dx <= 1; dx++)
                        for (int dy = -1; dy <= 1; dy++)
                        {
                            if (dx == 0 && dy == 0)
                                continue;
                            Point cand = new(exit.Tile.X + dx, exit.Tile.Y + dy);
                            if (IsRejectedStand(cand))
                                continue;
                            if (routes.Distance(cand) is int d && d < bestDist)
                            {
                                bestDist = d;
                                bestExit = exit;
                                bestStand = cand;
                            }
                        }
                    }

                    if (bestExit is { } found)
                    {
                        int id = HashCode.Combine(found.Tile.X, found.Tile.Y, bestStand.X, bestStand.Y, found.IsShaft);
                        var exitNode = new ExitNode(id, new GridPoint(found.Tile.X, found.Tile.Y),
                            new GridPoint(bestStand.X, bestStand.Y), false, false, 1.0, true, 0);
                        singleBindings.Exits[id] = new ExitBinding(found, bestStand, 0);
                        actionRunner.SetIntent(new TakeExitIntent(exitNode), singleBindings);
                        goto Execute;
                    }
                }

                if (!Stairs.Has(farmer) || !shaft.shouldCreateLadderOnThisLevel())
                {
                    Stop(farmer, helper.Translation.Get(Stairs.Has(farmer) ? "status.staircase-unavailable" : "status.no-staircase"));
                    return;
                }

                Point? placeTile = null;
                Point placeStand = farmer.TilePoint;
                if (!IsRejectedStand(placeStand)
                    && SnapshotBuilder.FindPlacementBeside(shaft, farmer, placeStand, rejectedPlacements.Contains) is Point localTile)
                {
                    placeTile = localTile;
                }
                else
                {
                    int bestPlaceDist = int.MaxValue;
                    foreach (Point loc in routes.Tiles)
                    {
                        if (routes.Distance(loc) is not int dist)
                            continue;
                        if (placeTile.HasValue && dist >= bestPlaceDist)
                            continue;
                        if (IsRejectedStand(loc))
                            continue;
                        if (SnapshotBuilder.FindPlacementBeside(shaft, farmer, loc, rejectedPlacements.Contains) is Point tile)
                        {
                            placeTile = tile;
                            placeStand = loc;
                            bestPlaceDist = dist;
                            if (dist <= 8)
                                break;
                        }
                    }
                }

                if (placeTile is not Point spot)
                {
                    Handoff(farmer, helper.Translation.Get("status.staircase-spot-unreachable"));
                    return;
                }

                actionRunner.SetIntent(new PlaceStaircaseIntent(
                    new GridPoint(spot.X, spot.Y),
                    new GridPoint(placeStand.X, placeStand.Y)), singleBindings);
            }
        }

        Execute:
        AtomicActionResult res = actionRunner.Tick(execCtx);
        if (res.Status == IntentStatus.Failed)
        {
            if (res.FailedPlacement is Point p)
                rejectedPlacements.Add(p);
            if (res.FailedTile is Point t)
                RejectStand(t);
            if (res.FailedVolcanoAction is { } va)
                RejectVolcanoAction(va);

            motion.InvalidateCache();
            actionRunner.ReleaseAll();

            if (++consecutiveFailures >= 6)
            {
                Handoff(farmer, helper.Translation.Get(mine is VolcanoDungeon
                    ? "status.volcano-route-blocked"
                    : "status.staircase-route-blocked"));
                return;
            }
            needsReplan = true;
            return;
        }

        HandleActionResult(farmer, mine, res);
    }
}
