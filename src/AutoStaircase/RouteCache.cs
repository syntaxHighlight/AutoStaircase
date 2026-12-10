using System;
using System.Collections.Generic;
using Microsoft.Xna.Framework;
using StardewValley;
using StardewValley.Locations;

namespace AutoStaircase;

internal sealed class RouteCache(int volcanoObstacleScanInterval)
{
    private RouteMap? routes;
    private RouteMap? exitRoutes;
    private (RouteMap Source, RouteMap Safe)? overlapRoutes;
    private int routesObstacleCheckedTick = int.MinValue;
    private int exitRoutesObstacleCheckedTick = int.MinValue;

    public RouteMap? CurrentRoutes => routes;
    public RouteMap? ExitRoutes => exitRoutes;
    public bool PickupExitScanned { get; private set; }
    public bool PickupCanLeave { get; private set; }

    public void InvalidateAll()
    {
        routes = null;
        exitRoutes = null;
        overlapRoutes = null;
        PickupExitScanned = false;
        PickupCanLeave = false;
        routesObstacleCheckedTick = int.MinValue;
        exitRoutesObstacleCheckedTick = int.MinValue;
    }

    public void InvalidateExit()
    {
        exitRoutes = null;
        PickupExitScanned = false;
        PickupCanLeave = false;
        exitRoutesObstacleCheckedTick = int.MinValue;
    }

    public void InvalidateOverlap() => overlapRoutes = null;

    public void InvalidateIfObstaclesChanged(GameLocation mine, Farmer farmer)
    {
        if (routes is { } previous && !previous.MatchesCharacterObstacles(mine, farmer))
            InvalidateAll();
    }

    public RouteMap GetRoutes(GameLocation mine, Farmer farmer, Navigation navigation)
    {
        int tick = Game1.ticks;
        if (routes is { } previous && routesObstacleCheckedTick != tick)
        {
            if (mine is MineShaft)
            {
                routesObstacleCheckedTick = tick;
                if (!previous.MatchesCharacterObstacles(mine, farmer))
                {
                    navigation.Stop();
                    InvalidateAll();
                }
            }
            else if (mine is VolcanoDungeon && tick % volcanoObstacleScanInterval == 0)
            {
                routesObstacleCheckedTick = tick;
                if (!previous.MatchesCharacterObstacles(mine, farmer))
                    InvalidateAll();
            }
        }

        if (routes is null || routes.Origin != farmer.TilePoint)
        {
            routes = navigation.Scan(mine, farmer);
            routesObstacleCheckedTick = tick;
        }

        return routes;
    }

    public RouteMap GetOverlapRoutes(RouteMap map, Farmer farmer, IReadOnlyList<Mining.Pending> explosions)
    {
        bool needsClearance = false;
        for (int i = 0; i < explosions.Count; i++)
        {
            if (Mining.RequiresBlastClearance(explosions[i]))
            {
                needsClearance = true;
                break;
            }
        }
        if (!needsClearance)
            return map;

        if (overlapRoutes is { } cached && ReferenceEquals(cached.Source, map))
            return cached.Safe;

        RouteMap safe = Mining.KeepOutsideBlast(map, farmer, explosions);
        overlapRoutes = (map, safe);
        return safe;
    }

    public void SetPickupExit(RouteMap? plannedExit, bool canLeave)
    {
        exitRoutes = plannedExit;
        PickupCanLeave = canLeave;
        PickupExitScanned = true;
        exitRoutesObstacleCheckedTick = plannedExit is not null ? Game1.ticks : int.MinValue;
    }

    public RouteMap? ScanPickupExit(GameLocation mine, Farmer farmer, Navigation navigation, DescentPlanner.Action? descent)
    {
        if (descent is not { Place: false })
            return null;

        int tick = Game1.ticks;
        if (exitRoutes is { } cached && cached.Origin == descent.Stand)
        {
            if (mine is not MineShaft || exitRoutesObstacleCheckedTick == tick)
                return cached;

            exitRoutesObstacleCheckedTick = tick;
            if (cached.MatchesCharacterObstacles(mine, farmer))
                return cached;
        }

        exitRoutes = navigation.Scan(mine, farmer, descent.Stand);
        exitRoutesObstacleCheckedTick = tick;
        return exitRoutes;
    }

    public RouteMap? EnsureExitRoutes(GameLocation mine, Farmer farmer, Navigation navigation,
        Func<DescentPlanner.Action?> getDescent)
    {
        int tick = Game1.ticks;
        if (exitRoutes is { } previous && exitRoutesObstacleCheckedTick != tick
            && (mine is MineShaft || tick % volcanoObstacleScanInterval == 0))
        {
            exitRoutesObstacleCheckedTick = tick;
            if (!previous.MatchesCharacterObstacles(mine, farmer))
                InvalidateExit();
        }

        if (!PickupExitScanned)
        {
            DescentPlanner.Action? departure = getDescent();
            RouteMap? scanned = ScanPickupExit(mine, farmer, navigation, departure);
            SetPickupExit(scanned, departure is not null);
        }

        return exitRoutes;
    }
}
