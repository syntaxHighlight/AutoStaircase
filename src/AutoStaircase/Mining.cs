using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.Xna.Framework;
using StardewValley;
using StardewValley.Constants;
using StardewValley.Locations;
using StardewValley.Monsters;
using StardewValley.Projectiles;
using StardewValley.Tools;
using StardewObject = StardewValley.Object;

namespace AutoStaircase;

internal static class Mining
{
    private const string ExplosiveAmmo = "(O)441";
    private const int TileSize = ShotGeometry.TileSize;
    private const int ProjectileBoxWidth = 29;
    private const int MaxApproachesPerBlast = 3;
    private const int MaxShotTargets = 48;
    private const int MaxShotTraces = 432;
    private const int NearestShotApproaches = 3;
    private const int ShotTargetRegionSize = 6;
    private const int MummyFuseMargin = 3000;
    private const int ExplosiveAmmoRadius = 2;
    private const int MummyShotMargin = 1500;
    private const int MummyWalkMillisecondsPerTile = 400;
    private const double BombFuseSeconds = 2.4;
    private const double OverlapSetupSeconds = 0.18;
    internal const double PickupSettleSeconds = 0.3;
    private const double PickaxeSwingSeconds = 0.55;
    private static readonly (string Id, int Radius)[] BlastTypes =
        [("(O)286", 3), ("(O)287", 5), ("(O)288", 7), (ExplosiveAmmo, ExplosiveAmmoRadius)];
    internal static IEnumerable<string> BlastItemIds => BlastTypes.Select(type => type.Id);
    private static readonly Point[] PlacementOffsets =
        [new(0, 0), new(0, -1), new(1, 0), new(0, 1), new(-1, 0),
         new(1, -1), new(1, 1), new(-1, 1), new(-1, -1)];
    internal sealed record Candidate(Point Stand, Point Center, Point? Retreat, string ItemId,
        Point ShotTarget = default, Slingshot? ShootingTool = null, Mummy? DownedMummy = null, Point? RouteRock = null,
        int ShotFlightUpdates = 0);

    internal readonly record struct BlastStart(Pending? Explosion, string Failure, int DamageRequiringHealing = 0,
        bool AwaitingShotCharge = false)
    {
        internal static BlastStart Started(Pending explosion) => new(explosion, "");
        internal static BlastStart Rejected(string reason) => new(null, reason);
        internal static BlastStart InsufficientHealth(int healingDamage) =>
            new(null, "Current health does not meet the post-blast reserve.", healingDamage);
    }

    internal readonly record struct PickaxeTarget(Point Rock, Point Stand, int Swings, double Net);
    internal readonly record struct ShotRelease(int Update, double Time);

    internal enum ActionState { Working, Exploded, Failed }

    private readonly record struct BlastPrice(int Cost, int MinimumNet);
    private sealed record ScoredBlast(Candidate Action, Point[] Stones, int Distance, int Cost, int MinimumNet, int Damage);
    private readonly record struct ShotApproach(Point Stand, Vector2 Origin, int Distance);
    private readonly record struct ShotImpact(Point Center, int FlightUpdates, int EarliestFlightUpdates = 0);

    internal sealed class Pending(GameLocation mine, Point center, int radius, Point[] covered,
        Projectile? projectile = null, TemporaryAnimatedSprite? fuse = null, bool requireStoneBreak = true,
        bool requiresRetreat = false, int flightUpdates = 0, int earliestFlightUpdates = 0)
    {
        private readonly HashSet<string> existingMarkers = mine.temporarySprites
            .Select(sprite => sprite.lightId).Where(id => id != null).ToHashSet();
        private readonly Rectangle damageArea = BlastDamageArea(center, radius);
        private double elapsedMs;
        private int settledUpdates;
        private bool sawBlast;
        private bool hitPlannedCenter;
        private int remainingFlightUpdates = flightUpdates;
        private int earliestRemainingFlightUpdates = earliestFlightUpdates;

        public Point Center => center;
        public bool IsPlacedBomb => projectile is null;
        public bool HasDetonated => sawBlast;
        public bool RequiresRetreat => requiresRetreat;
        internal IReadOnlyList<Point> CoveredStones => covered;
        internal bool TracksFuse(TemporaryAnimatedSprite sprite) => ReferenceEquals(fuse, sprite);
        public int PotentialDamage(Farmer farmer) => MaximumDamage(farmer, radius);
        public bool IntersectsDamage(Rectangle playerBox) => damageArea.Intersects(playerBox);
        internal double OverlapSeconds => projectile is null ? FuseRemainingMilliseconds.GetValueOrDefault() / 1000
            : projectile.destroyMe ? 0
            : ShotGeometry.FlightSeconds(Math.Max(0, remainingFlightUpdates), Game1.currentGameTime.ElapsedGameTime.TotalSeconds);
        internal double? EvasionRemainingMilliseconds => projectile is null ? FuseRemainingMilliseconds
            : projectile.destroyMe ? 0
            : Math.Max(0, earliestRemainingFlightUpdates)
                * Math.Min(1000d / 60, Game1.currentGameTime.ElapsedGameTime.TotalMilliseconds);

        public double? FuseRemainingMilliseconds
        {
            get
            {
                if (sawBlast)
                    return 0;
                if (fuse is null)
                    return null;

                // Native bombs advance one frame per loop and accelerate for the final five loops.
                int loops = fuse.totalNumberOfLoops - fuse.currentNumberOfLoops;
                int slowLoops = Math.Max(0, loops - 5);
                double fastInterval = slowLoops > 0 ? fuse.interval * (2d / 3) : fuse.interval;
                double remaining = slowLoops * fuse.interval + (loops - slowLoops) * fastInterval - fuse.timer;
                // A guest can finish its local animation before receiving the host's explosion marker.
                return remaining > 0 ? remaining : null;
            }
        }

        public void ReserveCoveredStones(Dictionary<Point, double> values)
        {
            foreach (Point tile in covered)
                values.Remove(tile);
        }

        public ActionState Update()
        {
            bool timePasses = Game1.shouldTimePass();
            if (projectile is { destroyMe: false } && mine.projectiles.Contains(projectile))
            {
                if (timePasses)
                {
                    remainingFlightUpdates--;
                    earliestRemainingFlightUpdates--;
                }
                return ActionState.Working;
            }

            // Fuse animation progresses only while the game clock permits it. The host creates the
            // actual blast and broadcasts its light marker, even if a guest's local fuse has ended.
            // For a projectile, this timeout starts only after the native flight has ended.
            if (timePasses)
                elapsedMs += Game1.currentGameTime.ElapsedGameTime.TotalMilliseconds;

            if (!sawBlast && (projectile is null || projectile.destroyMe))
            {
                Point impact = projectile is null ? center : TileAtPixel(projectile.getBoundingBox().Center);
                string marker = $"{mine.NameOrUniqueName}_explode_{impact.X}_{impact.Y}_";
                sawBlast = mine.temporarySprites.Any(sprite => sprite.lightRadius == radius
                    && sprite.lightId is string id && id.StartsWith(marker, StringComparison.Ordinal)
                    && !existingMarkers.Contains(id));
                hitPlannedCenter = impact == center;
            }

            if (sawBlast && ++settledUpdates >= 4
                && (!requireStoneBreak || !hitPlannedCenter || covered.Any(tile => !mine.Objects.ContainsKey(tile.ToVector2()))))
                return ActionState.Exploded;

            return elapsedMs >= 6000 ? ActionState.Failed : ActionState.Working;
        }
    }

    internal static PickaxeTarget? PlanPickaxe(GameLocation mine, Farmer farmer, RouteMap routes, ModConfig config,
        int remainingSwings, bool requireFloorThreshold, Func<Point, int?>? toExit = null,
        Func<Point, bool>? isRejectedStand = null, double? timeValueOverride = null)
    {
        if (remainingSwings <= 0 || farmer.Stamina <= 2 || PickaxeSwing.AvailableTool(farmer) is not { } tool)
            return null;

        double timeValue = timeValueOverride ?? TimeValuePerSecond(mine, farmer, config);
        double walkCost = timeValue * Navigation.SecondsPerTile(farmer);
        double swingCost = timeValue * PickaxeSwingSeconds * tool.AnimationSpeedModifier;
        if (toExit?.Invoke(routes.Origin) is not int directToExit)
        {
            toExit = null;
            directToExit = 0;
        }
        int power = Math.Max(1, Math.Max(1, tool.UpgradeLevel + 1) + tool.additionalPower.Value);
        var candidates = new List<(Point Rock, Point Stand, int Swings, double Value, int ToExit)>();
        foreach (var (tile, value) in StoneValues(mine, farmer, config, findExit: false, pickaxeOnly: true))
        {
            int swings = Math.Max(1, (int)Math.Ceiling((double)mine.Objects[tile.ToVector2()].MinutesUntilReady / power));
            double valueAfterSwing = value - swings * swingCost - timeValue * PickupSettleSeconds;
            if (swings > remainingSwings || valueAfterSwing <= 0)
                continue;

            if (toExit is null)
            {
                if (routes.NearestAdjacent(tile) is not Point nearest)
                    continue;
                if (isRejectedStand?.Invoke(nearest) != true)
                {
                    candidates.Add((tile, nearest, swings, valueAfterSwing, 0));
                    continue;
                }
            }

            foreach (Point direction in Navigation.Directions)
            {
                Point stand = tile + direction;
                if (routes.Distance(stand) is null || isRejectedStand?.Invoke(stand) == true)
                    continue;

                int? tail = toExit is null ? 0 : toExit(stand);
                if (tail is int exitWalk)
                    candidates.Add((tile, stand, swings, valueAfterSwing, exitWalk));
            }
        }

        PickaxeTarget? first = null;
        Point from = routes.Origin;
        double total = 0;
        int totalWalk = 0;
        int extraWalk = 0;
        int stopLimit = config.ItemPolicy(mine).HasTargets ? 2 : BlastPlanner.MaximumStops;
        for (int stop = 0; stop < stopLimit && remainingSwings > 0; stop++)
        {
            int best = -1;
            int bestWalk = 0;
            int bestExtraWalk = 0;
            double bestNet = 0;
            for (int i = 0; i < candidates.Count; i++)
            {
                var candidate = candidates[i];
                if (candidate.Swings > remainingSwings || routes.Distance(from, candidate.Stand) is not int distance)
                    continue;
                int walk = totalWalk + distance;
                int extra = DecisionRules.ExtraDistance(walk, candidate.ToExit, directToExit);
                // Charge only the detour added by this stop to the route scored so far.
                double net = candidate.Value - (extra - extraWalk) * walkCost;
                if (net > bestNet)
                {
                    best = i;
                    bestWalk = walk;
                    bestExtraWalk = extra;
                    bestNet = net;
                }
            }
            if (best < 0)
                break;

            var picked = candidates[best];
            candidates.RemoveAll(candidate => candidate.Rock == picked.Rock);
            first ??= new PickaxeTarget(picked.Rock, picked.Stand, picked.Swings, bestNet);
            total += bestNet;
            totalWalk = bestWalk;
            extraWalk = bestExtraWalk;
            remainingSwings -= picked.Swings;
            from = picked.Stand;
        }

        return first is { } target && (!requireFloorThreshold || total >= config.FloorMinimumNet)
            ? target with { Net = total } : null;
    }

    internal static bool HasUsableExplosive(GameLocation mine, Farmer farmer, ModConfig config, int remaining, int planningHealth) =>
        remaining > 0 && ((CanPlaceBomb(mine, farmer)
            && BlastTypes.Any(type => type.Id != ExplosiveAmmo && FindBomb(farmer, type.Id) is not null))
            || FindAvailableExplosiveSlingshot(farmer, config, planningHealth) is not null);

    private static Slingshot? FindAvailableExplosiveSlingshot(Farmer farmer, ModConfig config, int planningHealth)
    {
        if (!CanPlanBlastDamage(farmer.health, planningHealth, MaximumDamage(farmer, ExplosiveAmmoRadius), config.MinimumBombHealth))
            return null;

        var looseAmmo = farmer.Items.GetById(ExplosiveAmmo).OfType<StardewObject>().FirstOrDefault(ammo => ammo.Stack > 0);
        return SelectShotTool(farmer, looseAmmo, out _);
    }

    internal static Candidate? PlanMummyBlast(GameLocation mine, Farmer farmer, RouteMap routes, ModConfig config,
        Mummy mummy, int planningHealth)
    {
        if (!IsDownedMummyAvailable(mine, mummy))
            return null;

        if (PlanMummyPlacedBomb(mine, farmer, routes, config, mummy, planningHealth, out Candidate? needsHealing) is { } placed)
            return placed;

        Candidate? shot = PlanMummyShot(mine, farmer, routes, config, mummy, planningHealth);
        return shot is not null && DecisionRules.CanAcceptDamage(farmer.health, MaximumDamage(farmer, ExplosiveAmmoRadius), config.MinimumBombHealth)
            ? shot : needsHealing ?? shot;
    }

    private static Candidate? PlanMummyPlacedBomb(GameLocation mine, Farmer farmer, RouteMap routes, ModConfig config,
        Mummy mummy, int planningHealth, out Candidate? needsHealing)
    {
        needsHealing = null;
        if (mummy.reviveTimer.Value <= MummyFuseMargin || !CanPlaceBomb(mine, farmer))
            return null;

        Rectangle[]? mummyObstacles = null;
        foreach (var (id, radius) in BlastTypes)
        {
            if (id == ExplosiveAmmo || FindBomb(farmer, id) is not { } bomb)
                continue;

            int damage = MaximumDamage(farmer, radius);
            bool canTakeDamage = DecisionRules.CanAcceptDamage(farmer.health, damage, config.MinimumBombHealth);
            bool canPlanDamage = CanPlanBlastDamage(farmer.health, planningHealth, damage, config.MinimumBombHealth);
            bool preferNoRetreat = canTakeDamage || (config.AllowTankBombs && canPlanDamage);
            foreach (Point center in PlacementOffsets.Select(offset => mummy.TilePoint + offset))
            {
                if (!mummy.TakesDamageFromHitbox(BlastDamageArea(center, radius)) || !mine.isTileOnMap(center)
                    || !bomb.canBePlacedHere(mine, center.ToVector2())
                    || mine.temporarySprites.Any(sprite => sprite.position == center.ToVector2() * TileSize))
                    continue;

                var stands = PlacementOffsets.Select(offset => center + offset)
                    .Select(stand => (Stand: stand, Distance: routes.Distance(stand)))
                    .Where(stand => stand.Distance.HasValue).OrderBy(stand => stand.Distance);
                foreach (var (stand, distance) in stands)
                {
                    // Leave time to walk to the placement tile and for the longest native fuse.
                    if (mummy.reviveTimer.Value <= MummyFuseMargin + distance!.Value * MummyWalkMillisecondsPerTile)
                        break;

                    Point? retreat = preferNoRetreat ? null : FindRetreat(mine, farmer, stand, center, radius,
                        mummyObstacles ??= Navigation.DownedMummyObstacles(mine, farmer).ToArray());
                    if (preferNoRetreat || retreat is not null)
                        return new Candidate(stand, center, retreat, id, DownedMummy: mummy);
                    if (canPlanDamage)
                        needsHealing ??= new Candidate(stand, center, null, id, DownedMummy: mummy);
                }
            }
        }

        return null;
    }

    private static Candidate? PlanMummyShot(GameLocation mine, Farmer farmer, RouteMap routes, ModConfig config,
        Mummy mummy, int planningHealth)
    {
        if (FindAvailableExplosiveSlingshot(farmer, config, planningHealth) is not { } tool)
            return null;

        int maxWalk = (mummy.reviveTimer.Value - MummyShotMargin - 1) / MummyWalkMillisecondsPerTile;
        var impacts = new HashSet<Point>();
        Point target = mummy.TilePoint;
        for (int x = -ExplosiveAmmoRadius; x <= ExplosiveAmmoRadius; x++)
        for (int y = -ExplosiveAmmoRadius; y <= ExplosiveAmmoRadius; y++)
        {
            Point center = target + new Point(x, y);
            if (mummy.TakesDamageFromHitbox(BlastDamageArea(center, ExplosiveAmmoRadius)))
                impacts.Add(center);
        }

        foreach (var (stand, aim, impact, distance) in FindShotOptions(mine, farmer, tool, routes,
            impacts.OrderBy(center => DistanceSquared(center, target)), config.ExplosiveShotRangeTiles, maxWalk))
        {
            var shot = new Candidate(stand, impact.Center, null, ExplosiveAmmo, aim, tool, mummy, ShotFlightUpdates: impact.FlightUpdates);
            if (impacts.Contains(impact.Center) && mummy.reviveTimer.Value > MummyShotTime(shot) + distance * MummyWalkMillisecondsPerTile)
                return shot;
        }

        return null;
    }

    private static bool IsDownedMummyAvailable(GameLocation mine, Mummy mummy) =>
        mummy is { Health: > 0, IsInvisible: false } && mummy.reviveTimer.Value > MummyShotMargin
        && mine.characters.Contains(mummy);

    internal static bool WaitForMummyShot(Candidate candidate) => candidate.ItemId == ExplosiveAmmo
        && candidate.DownedMummy is { } mummy && mummy.reviveTimer.Value > MummyShotMargin && mummy.isInvincible();

    private static double MummyShotTime(Candidate shot) =>
        Math.Max(MummyShotMargin, ShotSeconds(shot) * 1000);

    private static bool CanPlaceBomb(GameLocation mine, Farmer farmer) =>
        !Utility.isPlacementForbiddenHere(mine) && !farmer.bathingClothes.Value && !farmer.onBridge.Value;

    private static StardewObject? FindBomb(Farmer farmer, string id) =>
        farmer.Items.GetById(id).OfType<StardewObject>().FirstOrDefault(bomb => bomb.Stack > 0);

    internal static BlastPlanner.Plan<Candidate> Plan(GameLocation mine, Farmer farmer, RouteMap routes,
        ModConfig config, int remaining, int planningHealth, bool requireFloorThreshold = false,
        bool findExit = false, IReadOnlyList<Pending>? pending = null, Point? routeRock = null, Func<Point, int?>? toExit = null,
        Func<Point, bool>? isRejectedStand = null, double? timeValueOverride = null, ShotRelease? lastShot = null)
    {
        if (remaining <= 0 || (findExit && !routeRock.HasValue && !CanBlastForExit(mine)))
            return new([], 0);

        double overlapSeconds = pending is null ? 0 : OverlapWindow(config, pending);
        if (pending is not null && overlapSeconds < OverlapSetupSeconds)
            return new([], 0);

        Dictionary<Point, double> stones = StoneValues(mine, farmer, config, findExit);
        if (pending is not null)
            foreach (Pending blast in pending)
                blast.ReserveCoveredStones(stones);
        if (stones.Count == 0 || (requireFloorThreshold && config.FloorMinimumNet > 0
            && stones.Values.Sum() < config.FloorMinimumNet))
            return new([], 0);

        var candidates = new List<ScoredBlast>();
        var counts = new Dictionary<string, int>();
        var map = mine.Map.GetLayer("Back");
        HashSet<Vector2> occupied = mine.temporarySprites.Select(sprite => sprite.position).ToHashSet();
        bool canPlace = CanPlaceBomb(mine, farmer);
        int actualHealth = pending is null ? farmer.health : OverlapHealth(farmer, pending);
        int availableHealth = pending is null ? planningHealth : actualHealth;
        double secondsPerTile = Navigation.SecondsPerTile(farmer);
        double maxOverlapWalk = (overlapSeconds - OverlapSetupSeconds) / secondsPerTile;
        HashSet<Point>? pendingCenters = pending?.Select(blast => blast.Center).ToHashSet();
        Rectangle[]? mummyObstacles = null;
        foreach ((string id, int radius) in BlastTypes)
        {
            int damage = MaximumDamage(farmer, radius);
            bool canTakeDamage = DecisionRules.CanAcceptDamage(actualHealth, damage, config.MinimumBombHealth);
            bool canPlanDamage = CanPlanBlastDamage(actualHealth, availableHealth, damage, config.MinimumBombHealth);
            bool preferNoRetreat = canTakeDamage || (config.AllowTankBombs && canPlanDamage);
            if (pending is not null && (!canTakeDamage || (id == ExplosiveAmmo && !config.OverlapExplosiveAmmo)))
                continue;

            StardewObject[] stacks = farmer.Items.GetById(id).OfType<StardewObject>().ToArray();
            int stock = stacks.Sum(stack => stack.Stack);
            Slingshot? shotTool = null;
            if (id == ExplosiveAmmo)
            {
                if ((findExit && !routeRock.HasValue) || !canPlanDamage)
                    continue;

                shotTool = SelectShotTool(farmer, stacks.FirstOrDefault(), out int loadedRounds);
                if (shotTool is null)
                    continue;

                stock += loadedRounds;
            }
            else if (!canPlace)
                continue;

            if (stock == 0)
                continue;

            counts.Add(id, stock);
            BlastPrice price = PriceOf(id, farmer, config);
            Point[] offsets = BlastOffsets(radius);
            var coveredByCenter = new Dictionary<Point, Point[]>();
            for (int y = 0; y < map.LayerHeight; y++)
            for (int x = 0; x < map.LayerWidth; x++)
            {
                Point center = new(x, y);
                if (pending is not null)
                {
                    int dx = Math.Abs(x - routes.Origin.X);
                    int dy = Math.Abs(y - routes.Origin.Y);
                    bool withinReach = shotTool is null ? dx + dy <= maxOverlapWalk + 2
                        : Math.Max(dx, dy) <= maxOverlapWalk + config.ExplosiveShotRangeTiles + 2;
                    if (pendingCenters!.Contains(center) || !withinReach)
                        continue;
                }

                Point[] covered = CoveredStones(center, radius, offsets, map.LayerHeight, stones);
                if (HasEnoughYield(covered, stones, price, config, findExit, routeRock))
                    coveredByCenter.Add(center, covered);
            }

            if (shotTool is { } tool)
            {
                if (coveredByCenter.Count == 0)
                    continue;

                Point[] centers = coveredByCenter.Keys
                    .OrderByDescending(center => DecisionRules.BlastNet(coveredByCenter[center], stones, price.Cost))
                    .ThenBy(center => DistanceSquared(center, routes.Origin)).ToArray();
                var targetOrder = RankShotTargets(mine, centers);
                var shots = new Dictionary<Point, Dictionary<Point, ScoredBlast>>();
                foreach (var (stand, aim, impact, distance) in FindShotOptions(mine, farmer, tool, routes,
                    targetOrder, config.ExplosiveShotRangeTiles, pending is null ? int.MaxValue : (int)maxOverlapWalk, isRejectedStand))
                {
                    if (!coveredByCenter.TryGetValue(impact.Center, out Point[]? covered))
                        continue;

                    var shot = new Candidate(stand, impact.Center, null, id, aim, tool, ShotFlightUpdates: impact.FlightUpdates);
                    if (pending is not null && !FitsOverlapWindow(farmer, shot, overlapSeconds, lastShot, distance))
                        continue;
                    if (!shots.TryGetValue(impact.Center, out var byStand))
                        shots.Add(impact.Center, byStand = []);
                    byStand.TryAdd(stand, new ScoredBlast(shot, covered, distance, price.Cost, price.MinimumNet, damage));
                }

                foreach (var approaches in shots.Values)
                    candidates.AddRange(SelectApproaches(approaches.Values, MaxApproachesPerBlast));
            }
            else
            {
                StardewObject bomb = stacks[0];
                foreach ((Point center, Point[] covered) in coveredByCenter)
                {
                    if (occupied.Contains(center.ToVector2() * TileSize)
                        || !bomb.canBePlacedHere(mine, center.ToVector2()))
                        continue;

                    var approaches = new List<Point>();
                    ScoredBlast? needsHealing = null;
                    var stands = PlacementOffsets.Select(offset => center + offset)
                        .Where(stand => isRejectedStand?.Invoke(stand) != true)
                        .Select(stand => (Stand: stand, Distance: routes.Distance(stand)))
                        .Where(stand => stand.Distance.HasValue && (pending is null || stand.Distance.Value <= maxOverlapWalk))
                        .OrderBy(stand => stand.Distance);
                    foreach (var (stand, distance) in stands)
                    {
                        if (approaches.Any(tile => SameApproach(tile, stand)))
                            continue;

                        Point? retreat = preferNoRetreat ? null : FindRetreat(mine, farmer, stand, center, radius,
                            mummyObstacles ??= Navigation.DownedMummyObstacles(mine, farmer).ToArray());
                        if (!preferNoRetreat && retreat is null)
                        {
                            if (canPlanDamage)
                                needsHealing ??= new ScoredBlast(new Candidate(stand, center, null, id), covered,
                                    distance!.Value, price.Cost, price.MinimumNet, damage);
                            continue;
                        }

                        candidates.Add(new ScoredBlast(new Candidate(stand, center, retreat, id), covered,
                            distance!.Value, price.Cost, price.MinimumNet, retreat is null ? damage : 0));
                        approaches.Add(stand);
                        if (approaches.Count >= (findExit ? 1 : MaxApproachesPerBlast))
                            break;
                    }
                    if (approaches.Count == 0 && needsHealing is not null)
                        candidates.Add(needsHealing);
                }
            }
        }

        if (findExit)
        {
            Candidate? exitBlast = candidates.OrderByDescending(candidate => routeRock.HasValue ? 0 : candidate.Stones.Length)
                .ThenBy(candidate => candidate.Cost).ThenBy(candidate => candidate.Damage)
                .ThenBy(candidate => candidate.Distance).FirstOrDefault()?.Action;
            return new(exitBlast is null ? [] : [exitBlast with { RouteRock = routeRock }], 0);
        }

        double timeValue = timeValueOverride ?? TimeValuePerSecond(mine, farmer, config);
        bool hasTargets = config.ItemPolicy(mine).HasTargets;
        double magnetTiles = timeValue > 0 ? (double)farmer.GetAppliedMagneticRadius() / TileSize : 0;
        var exitCorridors = new Dictionary<Point, Point[]>();
        var stops = candidates.Select(stop =>
        {
            Candidate action = stop.Action;
            Point end = action.Retreat ?? action.Stand;
            double duration = 0;
            double pickup = 0;
            if (timeValue > 0)
            {
                // An admitted overlap shot fits within the existing fuse. Walking and pickup still cost time.
                if (action.ShootingTool is null)
                    duration = Math.Max(0, BombFuseSeconds - overlapSeconds);
                else if (pending is null)
                    duration = ShotSeconds(action);
                if (stop.Damage > 0 && !DecisionRules.CanAcceptDamage(actualHealth, stop.Damage, config.MinimumBombHealth))
                    duration += 0.85; // A planned heal happens before the blast.
                if (hasTargets && toExit is not null && !exitCorridors.ContainsKey(end))
                    exitCorridors.Add(end, ExitCorridor(routes, toExit, end));
                pickup = EstimatePickupSeconds(stop.Stones, stones, end, magnetTiles, secondsPerTile,
                    exitCorridors.GetValueOrDefault(end));
            }
            return new BlastPlanner.Stop<Point, Candidate>(action, action.Stand, end, stop.Stones, action.ItemId,
                stop.Cost, stop.MinimumNet, stop.Damage, duration, pickup);
        }).ToArray();
        int stopLimit = pending is not null ? 1 : hasTargets ? Math.Min(2, remaining) : remaining;
        return BlastPlanner.Search(stops, routes.Origin, stones, counts, routes.Distance, stopLimit,
            availableHealth, config.MinimumBombHealth, requireFloorThreshold ? config.FloorMinimumNet : null,
            secondsPerTile, timeValue, toExit);
    }

    internal static double TimeValuePerSecond(GameLocation mine, Farmer farmer, ModConfig config) =>
        config.MiningTimeValuePerSecond != 0 && mine is MineShaft shaft && MineExpedition.IsSkullCavern(shaft)
            ? DecisionRules.MiningTimeRate(config.MiningTimeValuePerSecond,
                shaft.mineLevel - MineShaft.bottomOfMineLevel, Game1.timeOfDay, config.NightProtectionTime ?? 2600,
                Stairs.Has(farmer))
            : config.MiningTimeValuePerSecond;

    private static double ShotSeconds(Candidate action) => 0.25
        + ShotGeometry.FlightSeconds(action.ShotFlightUpdates, Game1.currentGameTime.ElapsedGameTime.TotalSeconds);

    private static double EstimatePickupSeconds(Point[] covered, Dictionary<Point, double> values, Point end,
        double magnetTiles, double secondsPerTile, Point[]? exitCorridor)
    {
        double value = 0;
        double weightedDistance = 0;
        foreach (Point stone in covered)
        {
            double expectedDrop = values[stone];
            int distance = TileDistance(stone, end);
            if (exitCorridor is not null)
                foreach (Point step in exitCorridor)
                    distance = Math.Min(distance, TileDistance(stone, step));
            value += expectedDrop;
            weightedDistance += expectedDrop * Math.Max(0, distance - magnetTiles);
        }

        double settle = Math.Max(0, PickupSettleSeconds - secondsPerTile * (exitCorridor?.Length ?? 0));
        return value > 0 ? settle + secondsPerTile * weightedDistance / value : 0;

        static int TileDistance(Point first, Point second) => Math.Max(Math.Abs(first.X - second.X), Math.Abs(first.Y - second.Y));
    }

    private static Point[] ExitCorridor(RouteMap routes, Func<Point, int?> toExit, Point start)
    {
        const int previewTiles = 6;
        var steps = new List<Point>(previewTiles);
        Point tile = start;
        while (steps.Count < previewTiles && toExit(tile) is > 0 and int distance)
        {
            Point next = tile;
            for (int direction = 0; direction < Navigation.Directions.Length; direction++)
            {
                Point neighbor = tile + Navigation.Directions[direction];
                if (routes.HasStep(tile, direction) && toExit(neighbor) == distance - 1)
                {
                    next = neighbor;
                    break;
                }
            }
            if (next == tile)
                break;

            steps.Add(next);
            tile = next;
        }
        return steps.ToArray();
    }

    private static IEnumerable<ScoredBlast> SelectApproaches(IEnumerable<ScoredBlast> approaches, int maximum)
    {
        var selected = new List<Point>();
        foreach (ScoredBlast approach in approaches.OrderBy(candidate => candidate.Distance))
        {
            Point stand = approach.Action.Stand;
            if (selected.Any(tile => SameApproach(tile, stand)))
                continue;

            yield return approach;
            selected.Add(stand);
            if (selected.Count >= maximum)
                yield break;
        }
    }

    private static bool SameApproach(Point first, Point second) =>
        Math.Abs(first.X - second.X) + Math.Abs(first.Y - second.Y) < 2;

    private static bool CanPlanBlastDamage(int currentHealth, int planningHealth, int damage, int reserve) =>
        DecisionRules.CanAcceptDamage(damage > 0 ? planningHealth : currentHealth, damage, reserve);

    internal static bool CanPlanOverlap(ModConfig config, IReadOnlyList<Pending> pending) =>
        OverlapWindow(config, pending) >= OverlapSetupSeconds;

    private static double OverlapWindow(ModConfig config, IReadOnlyList<Pending> pending)
    {
        if (pending.Count >= config.MaxPendingExplosions)
            return 0;

        double seconds = 0;
        foreach (Pending blast in pending)
        {
            if (!config.OverlapExplosiveAmmo && !blast.IsPlacedBomb)
                return 0;
            seconds = Math.Max(seconds, blast.OverlapSeconds);
        }
        return seconds;
    }

    internal static int OverlapHealth(Farmer farmer, IReadOnlyList<Pending> pending) =>
        farmer.health - pending.Sum(blast => blast.HasDetonated || blast.RequiresRetreat ? 0 : blast.PotentialDamage(farmer));

    internal static bool RequiresBlastClearance(Pending blast) => !blast.HasDetonated && blast.RequiresRetreat;

    private static double ShotChargeRemaining(Slingshot? tool, ShotRelease? lastShot)
    {
        if (tool is null || lastShot is not ShotRelease release)
            return 0;

        GameTime clock = Game1.currentGameTime;
        return Game1.options.useLegacySlingshotFiring
            ? ShotGeometry.FlightSeconds(DecisionRules.LegacyShotUpdatesRemaining(release.Update, Game1.ticks),
                clock.ElapsedGameTime.TotalSeconds)
            : DecisionRules.ShotChargeRemaining(release.Time, clock.TotalGameTime.TotalSeconds, tool.GetRequiredChargeTime());
    }

    private static bool FitsOverlapWindow(Farmer farmer, Candidate action, double overlapSeconds, ShotRelease? lastShot, int walkTiles) =>
        OverlapSetupSeconds + Math.Max(walkTiles * Navigation.SecondsPerTile(farmer),
            ShotChargeRemaining(action.ShootingTool, lastShot)) <= overlapSeconds;

    internal static RouteMap KeepOutsideBlast(RouteMap routes, Farmer farmer, IReadOnlyList<Pending> pending)
    {
        Rectangle body = farmer.GetBoundingBox();
        body.Offset(Navigation.TileCenter(routes.Origin) - farmer.StandingPixel);
        body.Inflate(Navigation.CenterTolerance, Navigation.CenterTolerance);
        Pending[] requiringClearance = pending.Where(RequiresBlastClearance).ToArray();
        return routes.FilterCrossings((from, to) =>
        {
            Rectangle start = body;
            start.Offset((from - routes.Origin) * new Point(TileSize));
            Rectangle end = body;
            end.Offset((to - routes.Origin) * new Point(TileSize));
            Rectangle sweep = Rectangle.Union(start, end);
            return requiringClearance.All(blast => !blast.IntersectsDamage(sweep));
        });
    }

    internal static bool CanOverlap(Farmer farmer, Candidate action, ModConfig config, IReadOnlyList<Pending> pending,
        ShotRelease? lastShot, int walkTiles = 0)
    {
        Rectangle playerBox = farmer.GetBoundingBox();
        if (action.Retreat is not null
            || (action.ItemId == ExplosiveAmmo && !config.OverlapExplosiveAmmo)
            || pending.Any(blast => blast.Center == action.Center || (RequiresBlastClearance(blast) && blast.IntersectsDamage(playerBox)))
            || !FitsOverlapWindow(farmer, action, OverlapWindow(config, pending), lastShot, walkTiles))
            return false;

        int radius = BlastTypes.First(type => type.Id == action.ItemId).Radius;
        return DecisionRules.CanAcceptDamage(OverlapHealth(farmer, pending), MaximumDamage(farmer, radius),
            config.MinimumBombHealth);
    }

    internal static BlastStart TryStart(ToolControls controls, GameLocation mine, Farmer farmer, Candidate candidate, ModConfig config,
        Func<Point, int?> retreatDistance, bool findExit, IReadOnlyList<Pending> pending, ShotRelease? lastShot)
    {
        if (farmer.currentLocation != mine || farmer.TilePoint != candidate.Stand
            || !farmer.CanMove || farmer.UsingTool || farmer.isEating || Game1.eventUp)
            return BlastStart.Rejected("The player is no longer ready at the planned standing tile.");
        if (pending.Count >= config.MaxPendingExplosions)
            return BlastStart.Rejected("The concurrent explosive limit has been reached.");

        int radius = BlastTypes.First(type => type.Id == candidate.ItemId).Radius;
        if (findExit && !candidate.RouteRock.HasValue && !CanBlastForExit(mine))
            return BlastStart.Rejected("Blasts can no longer open an exit on this floor.");

        Point shotCursor = default;
        int earliestFlightUpdates = 0;
        if (candidate.ItemId == ExplosiveAmmo)
        {
            if (candidate.ShootingTool is not { } tool || !IsShotTool(tool))
                return BlastStart.Rejected("The planned slingshot is no longer available.");
            if (ShotChargeRemaining(tool, lastShot) > 0)
                return new BlastStart(null, "", AwaitingShotCharge: true);

            Vector2 origin = tool.GetShootOrigin(farmer);
            shotCursor = ShotAim(origin, candidate.ShotTarget);
            if (FindImpact(mine, farmer, tool, origin, shotCursor, config.ExplosiveShotRangeTiles) is not { } impact
                || !mine.isTileOnMap(impact.Center.ToVector2()))
                return BlastStart.Rejected("The shot has no reliable first collision from the actual position.");

            // The first collision can move when the final standing position or the room changes.
            // The same yield, target and health checks below apply to the new explosion center.
            candidate = candidate with { Center = impact.Center, ShotFlightUpdates = impact.FlightUpdates };
            earliestFlightUpdates = impact.EarliestFlightUpdates;
        }

        if (pending.Count > 0 && !CanOverlap(farmer, candidate, config, pending, lastShot))
            return BlastStart.Rejected("This blast can no longer overlap the pending explosion safely.");

        Point[] covered = [];
        if (candidate.DownedMummy is { } mummy)
        {
            double margin = candidate.ItemId == ExplosiveAmmo ? MummyShotTime(candidate) : MummyFuseMargin;
            if (!IsDownedMummyAvailable(mine, mummy) || mummy.reviveTimer.Value <= margin || WaitForMummyShot(candidate)
                || !mummy.TakesDamageFromHitbox(BlastDamageArea(candidate.Center, radius)))
                return BlastStart.Rejected("The downed mummy is no longer a valid blast target.");
        }
        else
        {
            Dictionary<Point, double> stones = StoneValues(mine, farmer, config, findExit);
            foreach (Pending blast in pending)
                blast.ReserveCoveredStones(stones);
            covered = CoveredStones(candidate.Center, radius, BlastOffsets(radius), mine.Map.GetLayer("Back").LayerHeight, stones);
            BlastPrice price = findExit || covered.Length == 0 ? default : PriceOf(candidate.ItemId, farmer, config);
            if (!HasEnoughYield(covered, stones, price, config, findExit, candidate.RouteRock))
                return BlastStart.Rejected("The current blast area no longer meets the yield requirement.");
        }

        if (candidate.Retreat is Point retreat)
        {
            if (retreatDistance(retreat) is not int steps || steps > MaxRetreatSteps(farmer)
                || FindRetreat(mine, farmer, candidate.Stand, candidate.Center, radius,
                    Navigation.DownedMummyObstacles(mine, farmer).ToArray()) != retreat)
                return BlastStart.Rejected("The planned retreat tile is no longer reachable before detonation.");
        }

        int damage = MaximumDamage(farmer, radius);
        BlastStart? healthFailure = candidate.Retreat is null && !DecisionRules.CanAcceptDamage(farmer.health, damage, config.MinimumBombHealth)
            ? BlastStart.InsufficientHealth(pending.Count == 0 ? damage : 0) : null;
        if (candidate.ItemId == ExplosiveAmmo)
            return TryFire(controls, mine, farmer, candidate, shotCursor, radius, covered, healthFailure, earliestFlightUpdates);

        if (FindSlot(farmer, item => item?.QualifiedItemId == candidate.ItemId) is not int slot
            || farmer.Items[slot] is not StardewObject bomb)
            return BlastStart.Rejected("The planned bomb is no longer in the inventory.");

        Point pixel = candidate.Center * new Point(TileSize);
        if (!Utility.playerCanPlaceItemHere(mine, bomb, pixel.X, pixel.Y, farmer))
            return BlastStart.Rejected("The game would not allow placement at the planned tile.");
        if (healthFailure is { } blocked)
            return blocked;

        if (!bomb.placementAction(mine, pixel.X, pixel.Y, farmer))
            return BlastStart.Rejected("The game's bomb placement action did not place the bomb.");

        // The normal placement helper reports a handled input even if placementAction failed.
        if (ReferenceEquals(farmer.ActiveObject, bomb))
            farmer.reduceActiveItemByOne();
        else
            farmer.Items.Reduce(bomb, 1);
        TemporaryAnimatedSprite? fuse = mine.temporarySprites.LastOrDefault(sprite =>
            sprite.bombRadius == radius && sprite.owner == farmer && sprite.position == pixel.ToVector2());
        return BlastStart.Started(new Pending(mine, candidate.Center, radius, covered, fuse: fuse,
            requireStoneBreak: candidate.DownedMummy is null, requiresRetreat: candidate.Retreat is not null));
    }

    private static BlastStart TryFire(ToolControls controls, GameLocation mine, Farmer farmer, Candidate candidate, Point cursor,
        int radius, Point[] covered, BlastStart? healthFailure, int earliestFlightUpdates)
    {
        Slingshot tool = candidate.ShootingTool!;
        if (FindSlot(farmer, item => ReferenceEquals(item, tool)) is not int slot)
            return BlastStart.Rejected("The planned slingshot is no longer available.");

        StardewObject? previousAmmo = tool.attachments[0];
        int? ammoSlot = null;
        if (previousAmmo is not { QualifiedItemId: ExplosiveAmmo, Stack: > 0 })
        {
            ammoSlot = FindSlot(farmer, item => item is StardewObject { QualifiedItemId: ExplosiveAmmo, Stack: > 0 } ammo
                && tool.canThisBeAttached(ammo));
            if (ammoSlot is null)
                return BlastStart.Rejected("There is no compatible explosive ammo for the planned shot.");
        }

        if (healthFailure is { } blocked)
            return blocked;

        using var selection = controls.TrySelect(farmer, slot, tool);
        if (selection is null)
            return BlastStart.Rejected("The slingshot is no longer available for this action.");

        bool loadedFromInventory = false;
        Projectile? shot = null;

        try
        {
            if (ammoSlot is int from)
            {
                var ammo = (StardewObject)farmer.Items[from];
                // The loose stack's slot can hold displaced ammunition even with a full backpack.
                // Unparent both objects before moving them between synchronized item collections.
                farmer.Items[from] = null;
                tool.attachments[0] = null;
                tool.attachments[0] = ammo;
                farmer.Items[from] = previousAmmo;
                loadedFromInventory = true;
            }

            shot = SlingshotFire.TryFire(mine, selection, cursor, candidate.ShotTarget.ToVector2());
        }
        finally
        {
            if (shot is null && loadedFromInventory && ammoSlot is int from)
            {
                StardewObject? ammoLeft = tool.attachments[0];
                tool.attachments[0] = null;
                farmer.Items[from] = null;
                tool.attachments[0] = previousAmmo;
                farmer.Items[from] = ammoLeft;
            }
        }

        return shot is null ? BlastStart.Rejected("The slingshot action did not launch a projectile.")
            : BlastStart.Started(new Pending(mine, candidate.Center, radius, covered, shot,
                requireStoneBreak: candidate.DownedMummy is null, flightUpdates: candidate.ShotFlightUpdates,
                earliestFlightUpdates: earliestFlightUpdates));
    }

    internal static Candidate? RefreshShotTool(Farmer farmer, Candidate candidate)
    {
        if (candidate.ItemId != ExplosiveAmmo)
            return candidate;

        var looseAmmo = farmer.Items.GetById(ExplosiveAmmo).OfType<StardewObject>().FirstOrDefault(ammo => ammo.Stack > 0);
        if (candidate.ShootingTool is { } tool && IsShotTool(tool)
            && (LoadedRounds(tool) > 0 || (looseAmmo is not null && tool.canThisBeAttached(looseAmmo)))
            && FindSlot(farmer, item => ReferenceEquals(item, tool)) is not null)
            return candidate;

        Slingshot? replacement = SelectShotTool(farmer, looseAmmo, out _);
        return replacement is null ? null : candidate with { ShootingTool = replacement };
    }

    private static Slingshot? SelectShotTool(Farmer farmer, StardewObject? looseAmmo, out int loadedRounds)
    {
        loadedRounds = 0;
        Slingshot? best = null;
        int bestRank = int.MaxValue;
        int bestRounds = 0;
        for (int slot = 0; slot < farmer.Items.Count; slot++)
        {
            if (farmer.Items[slot] is not Slingshot tool || !IsShotTool(tool))
                continue;

            StardewObject? ammo = tool.attachments[0];
            int rounds = LoadedRounds(tool);
            loadedRounds += rounds;
            if (rounds == 0 && (looseAmmo is null || !tool.canThisBeAttached(looseAmmo)))
                continue;

            int rank = rounds > 0 ? 0 : ammo is null ? 1 : 2;
            if (rank < bestRank || (rank == bestRank && (rounds > bestRounds || (rounds == bestRounds && slot == farmer.CurrentToolIndex))))
            {
                best = tool;
                bestRank = rank;
                bestRounds = rounds;
            }
        }

        return best;
    }

    private static bool IsShotTool(Slingshot tool) => !tool.CanAutoFire() && tool.attachments.Count == 1;

    private static int LoadedRounds(Slingshot tool) => tool.attachments[0] is { QualifiedItemId: ExplosiveAmmo, Stack: > 0 } ammo
        ? ammo.Stack : 0;

    private static int? FindSlot(Farmer farmer, Func<Item?, bool> matches)
    {
        for (int i = 0; i < farmer.Items.Count; i++)
        {
            if (matches(farmer.Items[i]))
                return i;
        }

        return null;
    }

    private static int MaximumDamage(Farmer farmer, int radius)
    {
        // The statue prevents bomb damage entirely. The handbook reduces the nominal damage before
        // the normal damage roll; ignore variable mitigation and account for applied vulnerability.
        if (farmer.hasBuff("dwarfStatue_3"))
            return 0;
        int damage = radius * 3;
        if (farmer.stats.Get("Book_Bombs") != 0)
            damage = (int)(damage * 0.75f);
        damage += Math.Max(1, damage / 8) - 1;
        damage += Math.Max(0, -farmer.buffs.Defense);
        if (Utility.GetDayOfPassiveFestival("DesertFestival") > 0)
        {
            double multiplier = 1 + 0.25 * (farmer.team.calicoStatueEffects.GetValueOrDefault(8)
                + farmer.team.calicoStatueEffects.GetValueOrDefault(14));
            damage = (int)Math.Ceiling(damage * Math.Max(1, multiplier));
        }

        return damage;
    }

    private static int MaxRetreatSteps(Farmer farmer)
    {
        const int safeMoveTimeMs = 1600;
        double speed = farmer.hasBuff("19") ? 0
            : (farmer.speed + Math.Min(0, farmer.addedSpeed) + Math.Min(0, farmer.temporarySpeedBuff)) * 0.066;
        return (int)Math.Clamp(speed * safeMoveTimeMs / TileSize, 0, 8);
    }

    private static Point? FindRetreat(GameLocation mine, Farmer farmer, Point stand, Point center, int radius,
        Rectangle[] mummyObstacles)
    {
        int maxSteps = MaxRetreatSteps(farmer);
        if (maxSteps < radius)
            return null;

        Rectangle damageArea = BlastDamageArea(center, radius);
        Rectangle farmerBox = farmer.GetBoundingBox();
        Point standing = farmer.StandingPixel;
        var seen = new HashSet<Point> { stand };
        var queue = new Queue<(Point Tile, int Steps)>();
        queue.Enqueue((stand, 0));
        while (queue.TryDequeue(out var entry))
        {
            Point pixel = Navigation.TileCenter(entry.Tile);
            Rectangle atTile = farmerBox;
            atTile.Offset(pixel - standing);
            atTile.Inflate(8, 8);
            if (!damageArea.Intersects(atTile))
                return entry.Tile;

            if (entry.Steps >= maxSteps)
                continue;

            foreach (Point direction in Navigation.Directions)
            {
                Point next = entry.Tile + direction;
                if (seen.Contains(next) || !mine.isTileOnMap(next.ToVector2()) || !mine.hasTileAt(next.X, next.Y, "Back")
                    || Collides(Navigation.TileCenter(next)) || Collides(pixel + direction * new Point(TileSize / 2)))
                    continue;

                seen.Add(next);
                queue.Enqueue((next, entry.Steps + 1));
            }
        }

        return null;

        bool Collides(Point pixel)
        {
            Rectangle box = farmerBox;
            box.Offset(pixel - standing);
            foreach (Rectangle mummy in mummyObstacles)
            {
                if (mummy.Intersects(box))
                    return true;
            }
            return mine.isCollidingPosition(box, Game1.viewport, isFarmer: true, 0, glider: false,
                farmer, pathfinding: true, skipCollisionEffects: true);
        }
    }

    private static Rectangle BlastDamageArea(Point center, int radius) =>
        new((center.X - radius) * TileSize, (center.Y - radius) * TileSize,
            (2 * radius + 1) * TileSize, (2 * radius + 1) * TileSize);

    private static IEnumerable<Point> RankShotTargets(GameLocation mine, IReadOnlyList<Point> byYield)
    {
        var buildings = mine.Map.GetLayer("Buildings");
        bool IsSurface(Point tile) => buildings.Tiles[tile.X, tile.Y] is not null
            || (mine.terrainFeatures.TryGetValue(tile.ToVector2(), out var feature) && !feature.isPassable());
        Point Region(Point tile) => new(tile.X / ShotTargetRegionSize, tile.Y / ShotTargetRegionSize);
        return byYield.Where(IsSurface).DistinctBy(Region).Take(MaxShotTargets / 3)
            .Concat(byYield.DistinctBy(Region).Take(MaxShotTargets / 2))
            .Concat(byYield).Distinct();
    }

    private static IEnumerable<(Point Stand, Point Aim, ShotImpact Impact, int Distance)> FindShotOptions(
        GameLocation mine, Farmer farmer, Slingshot tool, RouteMap routes, IEnumerable<Point> targets,
        int rangeTiles, int maxWalk, Func<Point, bool>? isRejectedStand = null)
    {
        var stands = routes.Tiles.Select(tile => (Tile: tile, Distance: routes.Distance(tile)!.Value))
            .Where(stand => stand.Distance <= maxWalk && isRejectedStand?.Invoke(stand.Tile) != true)
            .OrderBy(stand => stand.Distance)
            .Select(stand => new ShotApproach(stand.Tile, stand.Tile == farmer.TilePoint ? tool.GetShootOrigin(farmer)
                : tool.AdjustForHeight(Navigation.TileCenter(stand.Tile).ToVector2(), for_cursor: false), stand.Distance))
            .ToArray();
        var options = targets.Take(2 * MaxShotTargets)
            .Select(tile => (Tile: tile, Stands: ShotApproaches(tile, stands, rangeTiles)))
            .Where(option => option.Stands.Length > 0).Take(MaxShotTargets).ToArray();
        var traced = new HashSet<(Point Stand, int X, int Y)>();
        for (int approach = 0; approach < NearestShotApproaches + 8; approach++)
        for (int sample = 0; sample < ShotGeometry.AimSamples; sample++)
        foreach (var (tile, approaches) in options)
        {
            if (approach >= approaches.Length)
                continue;

            var (stand, origin, distance) = approaches[approach];
            Point target = ShotTargetPixel(origin, tile, sample);
            var (x, y) = ShotGeometry.Heading(target.X - (int)origin.X, target.Y - (int)origin.Y);
            if ((x == 0 && y == 0) || !traced.Add((stand, x, y)))
                continue;

            if (FindImpact(mine, farmer, tool, origin, ShotAim(origin, target), rangeTiles) is { } impact)
                yield return (stand, target, impact, distance);
            if (traced.Count == MaxShotTraces)
                yield break;
        }
    }

    private static ShotApproach[] ShotApproaches(Point target, IReadOnlyList<ShotApproach> byWalkingDistance, int rangeTiles)
    {
        var near = new List<ShotApproach>();
        var sectors = new ShotApproach?[8];
        foreach (ShotApproach approach in byWalkingDistance)
        {
            Point delta = approach.Stand - target;
            if (!ShotGeometry.CanReachTile(delta.X, delta.Y, rangeTiles))
                continue;

            if (near.Count < NearestShotApproaches && near.All(other => !SameApproach(other.Stand, approach.Stand)))
                near.Add(approach);
            int sector = ShotGeometry.ApproachSector(delta.X, delta.Y);
            sectors[sector] ??= approach;
        }

        return near.Take(1).Concat(sectors.OfType<ShotApproach>().OrderBy(option => option.Distance))
            .Concat(near.Skip(1)).Distinct().ToArray();
    }

    private static int DistanceSquared(Point first, Point second)
    {
        Point delta = first - second;
        return delta.X * delta.X + delta.Y * delta.Y;
    }

    private static Point ShotTargetPixel(Vector2 origin, Point tile, int sample)
    {
        var (x, y) = ShotGeometry.TargetPixel((int)origin.X, (int)origin.Y, tile.X, tile.Y, sample);
        return new Point(x, y);
    }

    private static Point ShotAim(Vector2 origin, Point target)
    {
        var (x, y) = ShotGeometry.CursorForTarget(origin.X, origin.Y, target.X, target.Y, Game1.options.useLegacySlingshotFiring);
        return new Point(x, y);
    }

    private static ShotImpact? FindImpact(GameLocation mine, Farmer farmer, Slingshot tool, Vector2 origin, Point aim, int rangeTiles)
    {
        Vector2 target = tool.AdjustForHeight(aim.ToVector2());
        bool reverse = Game1.options.useLegacySlingshotFiring;
        float multiplier = 1f + farmer.buffs.WeaponSpeedMultiplier;
        if (multiplier <= 0)
            return null;

        int frameMs = Math.Max(1, Game1.currentGameTime.ElapsedGameTime.Milliseconds);
        int graceUpdates = 100 / frameMs;
        bool hasCharacters = mine.characters.Count > 0;
        bool hasTerrain = mine.terrainFeatures.Any();
        if (Trace(19f * multiplier) is not { } slower || Trace(20f * multiplier) is not { } faster
            || slower.Center != faster.Center)
            return null;

        return slower with { FlightUpdates = Math.Max(slower.FlightUpdates, faster.FlightUpdates),
            EarliestFlightUpdates = Math.Min(slower.FlightUpdates, faster.FlightUpdates) };

        ShotImpact? Trace(float speed)
        {
            Vector2 velocity = Utility.getVelocityTowardPoint(origin, target, speed);
            if (velocity == Vector2.Zero)
                return null;
            if (reverse)
                velocity = -velocity;
            Vector2 position = origin - new Vector2(TileSize / 2);
            int updateLimit = ShotGeometry.FlightUpdateLimit(rangeTiles, speed);
            for (int tick = 1; tick <= updateLimit; tick++)
            {
                position += velocity;
                if (tick <= graceUpdates)
                    continue;

                Point pixel = position.ToPoint() + new Point(TileSize / 2);
                Rectangle area = new(pixel.X - ProjectileBoxWidth / 2, pixel.Y - ProjectileBoxWidth / 2,
                    ProjectileBoxWidth, ProjectileBoxWidth);
                NPC? character = hasCharacters ? mine.doesPositionCollideWithCharacter(area) : null;
                if (character?.IsInvisible == true)
                    continue;

                bool blocked = character is not null;
                if (!blocked)
                {
                    blocked = (hasTerrain && Utility.getListOfTileLocationsForBordersOfNonTileRectangle(area)
                        .Any(tile => mine.terrainFeatures.TryGetValue(tile, out var terrain) && !terrain.isPassable()))
                        || !mine.isTileOnMap(position / TileSize)
                        || mine.isCollidingPosition(area, Game1.viewport, isFarmer: false, 0, glider: true,
                            farmer, pathfinding: false, projectile: true, skipCollisionEffects: true);
                }

                if (blocked)
                    return new ShotImpact(TileAtPixel(pixel), tick);
            }

            return null;
        }
    }

    private static Point[] BlastOffsets(int radius)
    {
        bool[,] outline = Game1.getCircleOutlineGrid(radius);
        var offsets = new List<Point>();
        // Use the native outline and the same filled columns as GameLocation.explode.
        for (int x = 0; x <= 2 * radius; x++)
        {
            int outlineCount = 0;
            for (int y = 0; y <= 2 * radius; y++)
            {
                bool onOutline = outline[x, y];
                if (x == 0 || y == 0 || x == 2 * radius || y == 2 * radius)
                    outlineCount = onOutline ? 1 : 0;
                else if (onOutline)
                    outlineCount += y <= radius ? 1 : -1;

                if (outlineCount > 0 || (onOutline && x > 0 && x < 2 * radius && y > 0 && y < 2 * radius))
                    offsets.Add(new Point(x, y));
            }
        }

        return offsets.ToArray();
    }

    private static Point[] CoveredStones(Point center, int radius, Point[] offsets, int height, Dictionary<Point, double> values)
    {
        Point start = new(Math.Max(0, center.X - radius), Math.Max(0, center.Y - radius));
        List<Point>? covered = null;
        bool clipped = start.Y + 2 * radius >= height;
        foreach (Point offset in offsets)
        {
            Point tile = new(start.X + offset.X, Math.Min(height - 1, start.Y + offset.Y));
            if (values.ContainsKey(tile) && (!clipped || covered is null || !covered.Contains(tile)))
                (covered ??= []).Add(tile);
        }

        return covered?.ToArray() ?? [];
    }

    private static Dictionary<Point, double> StoneValues(GameLocation mine, Farmer farmer, ModConfig config,
        bool findExit, bool pickaxeOnly = false)
    {
        if (findExit)
            return mine.Objects.Pairs.Where(pair => pair.Value.IsBreakableStone())
                .ToDictionary(pair => pair.Key.ToPoint(), _ => 1d);

        var estimate = EstimateStoneDrops(mine, farmer);
        var values = new Dictionary<Point, double>();
        MiningItemPolicy policy = config.ItemPolicy(mine);
        var valuation = new MiningValue(farmer, config, policy);
        var geology = new Dictionary<string, double>();
        Func<string, double> priceOf = policy.HasTargets
            ? id => valuation.HarvestScore("(O)" + id)
            : id => valuation.Get("(O)" + id);
        foreach (var pair in mine.Objects.Pairs)
        {
            StardewObject stone = pair.Value;
            if (!stone.IsBreakableStone() || (pickaxeOnly && !policy.HasTargets && !IsPickaxeNode(stone.ItemId, mine)))
                continue;

            if (!geology.TryGetValue(stone.ItemId, out double value))
                geology.Add(stone.ItemId, value = estimate(stone.ItemId, priceOf));
            if (policy.HasTargets && value <= 0)
                continue;
            values.Add(pair.Key.ToPoint(), value);
        }

        return values;
    }

    internal static IReadOnlyList<(Point Tile, double Value)> HarvestCoverage(GameLocation mine, Farmer farmer,
        MiningValue valuation, IReadOnlyList<Point> covered)
    {
        var estimate = EstimateStoneDrops(mine, farmer);
        var values = new List<(Point, double)>();
        double Price(string id) => valuation.HarvestScore("(O)" + id);
        foreach (Point tile in covered)
        {
            if (mine.Objects.TryGetValue(tile.ToVector2(), out var stone)
                && estimate(stone.ItemId, Price) is > 0 and var value)
                values.Add((tile, value));
        }
        return values;
    }

    private static Func<string, Func<string, double>, double> EstimateStoneDrops(GameLocation mine, Farmer farmer)
    {
        var rolls = new MineStoneRolls(
            Luck: farmer.LuckLevel,
            DailyLuck: farmer.DailyLuck,
            Mining: farmer.MiningLevel,
            ExtraOre: (farmer.professions.Contains(Farmer.miner) ? 1 : 0) + (farmer.hasBuff("dwarfStatue_0") ? 1 : 0),
            Geologist: farmer.professions.Contains(Farmer.geologist),
            MiningMastery: farmer.stats.Get(StatKeys.Mastery(3)) != 0,
            Prospector: farmer.professions.Contains(Farmer.burrower),
            Excavator: farmer.professions.Contains(Farmer.excavator),
            CoalBlessing: farmer.hasBuff("dwarfStatue_2"),
            GeodeBlessing: farmer.hasBuff("dwarfStatue_4"));
        bool qiBeans = farmer.team.SpecialOrderRuleActive("DROP_QI_BEANS");
        if (mine is VolcanoDungeon)
            return new VolcanoDrops(rolls, qiBeans).ValueOf;

        var shaft = (MineShaft)mine;
        if (MineExpedition.IsOrdinaryMine(shaft))
            return new OrdinaryMineDrops(shaft.mineLevel, shaft.getMineArea(), rolls, qiBeans).ValueOf;

        int? festivalRating = Utility.GetDayOfPassiveFestival("DesertFestival") > 0
            ? farmer.team.calicoEggSkullCavernRating.Value : null;
        return new SkullCavernDrops(shaft.mineLevel - MineShaft.bottomOfMineLevel, rolls.Luck, rolls.DailyLuck,
            rolls.Mining, rolls.ExtraOre, rolls.Geologist, rolls.MiningMastery, rolls.Prospector, rolls.Excavator,
            rolls.CoalBlessing, rolls.GeodeBlessing, festivalRating, qiBeans).ValueOf;
    }

    private static bool IsPickaxeNode(string id, GameLocation mine) => id is "2" or "4" or "6" or "8" or "10" or "12" or "14" or "44"
        or "46" or "95" or "290" or "850" or "751" or "849" or "764" or "765" or "VolcanoGoldNode"
        or "843" or "844" or "BasicCoalNode0" or "BasicCoalNode1" or "VolcanoCoalNode0" or "VolcanoCoalNode1"
        || (id == "819" && mine is VolcanoDungeon);

    private static bool CanBlastForExit(GameLocation mine) =>
        mine is MineShaft shaft && shaft.shouldCreateLadderOnThisLevel() && !shaft.mustKillAllMonstersToAdvance();

    private static bool HasEnoughYield(Point[] covered, Dictionary<Point, double> values, BlastPrice price,
        ModConfig config, bool findExit, Point? routeRock) => routeRock is Point rock
        ? covered.Contains(rock)
        : covered.Length > 0 && (findExit ? covered.Length >= config.FindExitBombMinimumStones
            : DecisionRules.BlastNet(covered, values, price.Cost) >= price.MinimumNet);

    private static BlastPrice PriceOf(string id, Farmer farmer, ModConfig config)
    {
        int cost = ModConfig.ConfiguredValue(config.BombCosts, id) ?? config.ItemValues.GetValueOrDefault(id)
            ?? ItemRegistry.Create(id).sellToStorePrice(farmer.UniqueMultiplayerID);
        return new BlastPrice(Math.Max(0, cost), ModConfig.ConfiguredValue(config.BombMinimumNet, id) ?? 0);
    }

    private static Point TileAtPixel(Point pixel) => new(pixel.X / TileSize, pixel.Y / TileSize);
}
