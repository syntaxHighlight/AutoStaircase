using System;
using System.Collections.Generic;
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
    private const int TileSize = BlastGeometry.TileSize;
    private const int MaxApproachesPerBlast = 3;
    private const int MaxRetreatLimit = 8;
    private const int MummyFuseMargin = 3000;
    private const int ExplosiveAmmoRadius = 2;
    private const int MummyShotMargin = 1500;
    private const int MummyWalkMillisecondsPerTile = 400;
    private const double BombFuseSeconds = 2.4;
    private const double OverlapSetupSeconds = 0.18;
    internal const double PickupSettleSeconds = 0.3;

    private static readonly (string Id, int Radius)[] BlastTypes =
        [("(O)286", 3), ("(O)287", 5), ("(O)288", 7), (ExplosiveAmmo, ExplosiveAmmoRadius)];

    internal static readonly HashSet<string> BlastItemIds = new(StringComparer.Ordinal)
        { "(O)286", "(O)287", "(O)288", ExplosiveAmmo };

    private static readonly Point[] PlacementOffsets =
        [new(0, 0), new(0, -1), new(1, 0), new(0, 1), new(-1, 0),
         new(1, -1), new(1, 1), new(-1, 1), new(-1, -1)];

    internal sealed record Candidate(Point Stand, Point Center, Point? Retreat, string ItemId,
        Point ShotTarget = default, Slingshot? ShootingTool = null, Mummy? DownedMummy = null, Point? RouteRock = null,
        int ShotFlightUpdates = 0);

    internal readonly record struct BlastStart(Pending? Explosion, string Failure, int DamageRequiringHealing = 0,
        bool AwaitingShotCharge = false, Point? Retreat = null)
    {
        internal static BlastStart Started(Pending explosion, Point? retreat = null) => new(explosion, "", Retreat: retreat);
        internal static BlastStart Rejected(string reason) => new(null, reason);
        internal static BlastStart InsufficientHealth(int healingDamage) =>
            new(null, "Current health does not meet the post-blast reserve.", healingDamage);
    }

    internal readonly record struct PickaxeTarget(Point Rock, Point Stand, int Swings, double Net);
    internal readonly record struct ShotRelease(int Update, double Time);

    internal enum ActionState { Working, Exploded, Failed }

    private readonly record struct BlastPrice(int Cost, int MinimumNet);
    private sealed record ScoredBlast(Candidate Action, Point[] Stones, int Distance, int Cost, int MinimumNet, int Damage);
    private readonly record struct RetreatNode(sbyte Dx, sbyte Dy, byte Steps, byte Edges);

    internal sealed class Pending
    {
        private readonly GameLocation mine;
        private readonly Point center;
        private readonly int radius;
        private readonly Point[] covered;
        private readonly Projectile? projectile;
        private readonly TemporaryAnimatedSprite? fuse;
        private readonly bool requireStoneBreak;
        private readonly bool requiresRetreat;
        private readonly string? placedMarker;
        private readonly HashSet<string>? existingMarkers;
        private readonly Rectangle damageArea;
        private Point lastProjectileImpact;
        private string? cachedProjectileMarker;
        private double elapsedMs;
        private int settledUpdates;
        private bool sawBlast;
        private bool hitPlannedCenter;
        private int remainingFlightUpdates;
        private int earliestRemainingFlightUpdates;

        internal Pending(GameLocation mine, Point center, int radius, Point[] covered,
            Projectile? projectile = null, TemporaryAnimatedSprite? fuse = null, bool requireStoneBreak = true,
            bool requiresRetreat = false, int flightUpdates = 0, int earliestFlightUpdates = 0)
        {
            this.mine = mine;
            this.center = center;
            this.radius = radius;
            this.covered = covered;
            this.projectile = projectile;
            this.fuse = fuse;
            this.requireStoneBreak = requireStoneBreak;
            this.requiresRetreat = requiresRetreat;
            remainingFlightUpdates = flightUpdates;
            earliestRemainingFlightUpdates = earliestFlightUpdates;
            damageArea = BlastGeometry.BlastDamageArea(center, radius);

            string markerPrefix;
            if (projectile is null)
            {
                placedMarker = $"{mine.NameOrUniqueName}_explode_{center.X}_{center.Y}_";
                markerPrefix = placedMarker;
            }
            else
            {
                markerPrefix = $"{mine.NameOrUniqueName}_explode_";
            }

            var sprites = mine.temporarySprites;
            for (int i = 0; i < sprites.Count; i++)
            {
                TemporaryAnimatedSprite sprite = sprites[i];
                if (sprite.lightRadius == radius && sprite.lightId is string id
                    && id.StartsWith(markerPrefix, StringComparison.Ordinal))
                    (existingMarkers ??= new HashSet<string>(StringComparer.Ordinal)).Add(id);
            }
        }

        public Point Center => center;
        public bool IsPlacedBomb => projectile is null;
        public bool HasDetonated => sawBlast;
        public bool RequiresRetreat => requiresRetreat;
        internal IReadOnlyList<Point> CoveredStones => covered;
        internal bool TracksFuse(TemporaryAnimatedSprite sprite) => ReferenceEquals(fuse, sprite);
        public int PotentialDamage(Farmer farmer) => MaximumDamage(farmer, radius);
        public bool IntersectsDamage(Rectangle playerBox) => damageArea.Intersects(playerBox);

        internal double OverlapSeconds => projectile is null
            ? FuseRemainingMilliseconds.GetValueOrDefault() / 1000
            : projectile.destroyMe ? 0
            : ShotGeometry.FlightSeconds(Math.Max(0, remainingFlightUpdates), ExplosiveShotPlanner.FixedFrameSeconds);

        internal double? EvasionRemainingMilliseconds => projectile is null
            ? FuseRemainingMilliseconds
            : projectile.destroyMe ? 0
            : Math.Max(0, earliestRemainingFlightUpdates) * ExplosiveShotPlanner.FixedFrameMilliseconds;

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
            for (int i = 0; i < covered.Length; i++)
                values.Remove(covered[i]);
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
                Point impact;
                string marker;
                if (projectile is null)
                {
                    impact = center;
                    marker = placedMarker!;
                }
                else
                {
                    impact = BlastGeometry.TileAtPixel(projectile.getBoundingBox().Center);
                    if (cachedProjectileMarker is null || impact != lastProjectileImpact)
                    {
                        lastProjectileImpact = impact;
                        cachedProjectileMarker = $"{mine.NameOrUniqueName}_explode_{impact.X}_{impact.Y}_";
                    }
                    marker = cachedProjectileMarker;
                }

                var sprites = mine.temporarySprites;
                for (int i = 0; i < sprites.Count; i++)
                {
                    TemporaryAnimatedSprite sprite = sprites[i];
                    if (sprite.lightRadius == radius && sprite.lightId is string id
                        && id.StartsWith(marker, StringComparison.Ordinal)
                        && existingMarkers?.Contains(id) != true)
                    {
                        sawBlast = true;
                        break;
                    }
                }
                hitPlannedCenter = impact == center;
            }

            if (sawBlast && ++settledUpdates >= 4)
            {
                if (!requireStoneBreak || !hitPlannedCenter)
                    return ActionState.Exploded;

                for (int i = 0; i < covered.Length; i++)
                {
                    if (!mine.Objects.ContainsKey(covered[i].ToVector2()))
                        return ActionState.Exploded;
                }
            }

            return elapsedMs >= 6000 ? ActionState.Failed : ActionState.Working;
        }
    }

    internal static PickaxeTarget? PlanPickaxe(GameLocation mine, Farmer farmer, RouteMap routes, ModConfig config,
        int remainingSwings, bool requireFloorThreshold, Func<Point, int?>? toExit = null,
        Func<Point, bool>? isRejectedStand = null, double? timeValueOverride = null,
        MiningValue? valuation = null, IReadOnlyDictionary<Point, double>? precomputedStones = null) =>
        PickaxePlanner.Plan(mine, farmer, routes, config, remainingSwings, requireFloorThreshold,
            toExit, isRejectedStand, timeValueOverride, valuation, precomputedStones);

    internal static bool HasUsableExplosive(GameLocation mine, Farmer farmer, ModConfig config, int remaining, int planningHealth)
    {
        if (remaining <= 0)
            return false;

        if (CanPlaceBomb(mine, farmer))
        {
            for (int i = 0; i < BlastTypes.Length; i++)
            {
                string id = BlastTypes[i].Id;
                if (id != ExplosiveAmmo && FindBomb(farmer, id) is not null)
                    return true;
            }
        }

        return FindAvailableExplosiveSlingshot(farmer, config, planningHealth) is not null;
    }

    private static Slingshot? FindAvailableExplosiveSlingshot(Farmer farmer, ModConfig config, int planningHealth)
    {
        if (!CanPlanBlastDamage(farmer.health, planningHealth, MaximumDamage(farmer, ExplosiveAmmoRadius), config.MinimumBombHealth))
            return null;

        StardewObject? looseAmmo = FindBomb(farmer, ExplosiveAmmo);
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

        Span<(Point Stand, int Distance)> validStands = stackalloc (Point, int)[PlacementOffsets.Length];
        Point mummyTile = mummy.TilePoint;

        for (int b = 0; b < BlastTypes.Length; b++)
        {
            var (id, radius) = BlastTypes[b];
            if (id == ExplosiveAmmo || FindBomb(farmer, id) is not { } bomb)
                continue;

            int damage = MaximumDamage(farmer, radius);
            bool canTakeDamage = DecisionRules.CanAcceptDamage(farmer.health, damage, config.MinimumBombHealth);
            bool canPlanDamage = CanPlanBlastDamage(farmer.health, planningHealth, damage, config.MinimumBombHealth);
            bool preferNoRetreat = canTakeDamage || (config.AllowTankBombs && canPlanDamage);

            for (int o = 0; o < PlacementOffsets.Length; o++)
            {
                Point center = mummyTile + PlacementOffsets[o];
                Vector2 centerTile = center.ToVector2();
                if (!mummy.TakesDamageFromHitbox(BlastGeometry.BlastDamageArea(center, radius))
                    || !mine.isTileOnMap(center)
                    || !bomb.canBePlacedHere(mine, centerTile)
                    || HasSpriteAtPixel(mine, centerTile * TileSize))
                    continue;

                int standCount = CollectSortedStands(routes, center, int.MaxValue, null, validStands);
                for (int s = 0; s < standCount; s++)
                {
                    var (stand, distance) = validStands[s];
                    // Leave time to walk to the placement tile and for the longest native fuse.
                    if (mummy.reviveTimer.Value <= MummyFuseMargin + distance * MummyWalkMillisecondsPerTile)
                        break;

                    Point? retreat = preferNoRetreat ? null : FindRetreat(routes, farmer, stand, center, radius);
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
        var orderedImpacts = new List<Point>();
        Point target = mummy.TilePoint;
        for (int x = -ExplosiveAmmoRadius; x <= ExplosiveAmmoRadius; x++)
        for (int y = -ExplosiveAmmoRadius; y <= ExplosiveAmmoRadius; y++)
        {
            Point center = target + new Point(x, y);
            if (mummy.TakesDamageFromHitbox(BlastGeometry.BlastDamageArea(center, ExplosiveAmmoRadius)))
            {
                impacts.Add(center);
                orderedImpacts.Add(center);
            }
        }

        orderedImpacts.Sort((first, second) => DistanceSquared(first, target).CompareTo(DistanceSquared(second, target)));

        foreach (var (stand, aim, impact, distance) in ExplosiveShotPlanner.FindShotOptions(mine, farmer, tool, routes,
            orderedImpacts, config.ExplosiveShotRangeTiles, maxWalk))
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
        Math.Max(MummyShotMargin, ExplosiveShotPlanner.ShotSeconds(shot.ShotFlightUpdates) * 1000);

    private static bool CanPlaceBomb(GameLocation mine, Farmer farmer) =>
        !Utility.isPlacementForbiddenHere(mine) && !farmer.bathingClothes.Value && !farmer.onBridge.Value;

    private static StardewObject? FindBomb(Farmer farmer, string id)
    {
        var items = farmer.Items;
        for (int i = 0; i < items.Count; i++)
        {
            if (items[i] is StardewObject obj && obj.QualifiedItemId == id && obj.Stack > 0)
                return obj;
        }

        return null;
    }

    private static int CountStock(Farmer farmer, string id, out StardewObject? firstStack)
    {
        int total = 0;
        firstStack = null;
        var items = farmer.Items;
        for (int i = 0; i < items.Count; i++)
        {
            if (items[i] is StardewObject obj && obj.QualifiedItemId == id && obj.Stack > 0)
            {
                firstStack ??= obj;
                total += obj.Stack;
            }
        }

        return total;
    }

    internal static BlastPlanner.Plan<Candidate> Plan(GameLocation mine, Farmer farmer, RouteMap routes,
        ModConfig config, int remaining, int planningHealth, bool requireFloorThreshold = false,
        bool findExit = false, IReadOnlyList<Pending>? pending = null, Point? routeRock = null, Func<Point, int?>? toExit = null,
        Func<Point, bool>? isRejectedStand = null, double? timeValueOverride = null, ShotRelease? lastShot = null,
        MiningValue? valuation = null, IReadOnlyDictionary<Point, double>? precomputedStones = null)
    {
        if (remaining <= 0 || (findExit && !routeRock.HasValue && !CanBlastForExit(mine)))
            return new([], 0);

        double overlapSeconds = pending is null ? 0 : OverlapWindow(config, pending);
        if (pending is not null && overlapSeconds < OverlapSetupSeconds)
            return new([], 0);

        IReadOnlyDictionary<Point, double> stones;
        if (precomputedStones is not null && !findExit)
        {
            if (pending is { Count: > 0 })
            {
                var mutable = new Dictionary<Point, double>(precomputedStones);
                for (int i = 0; i < pending.Count; i++)
                    pending[i].ReserveCoveredStones(mutable);
                stones = mutable;
            }
            else
            {
                stones = precomputedStones;
            }
        }
        else
        {
            Dictionary<Point, double> scanned = ScanStoneValues(mine, farmer, config, findExit, pickaxeOnly: false, valuation);
            if (pending is not null)
            {
                for (int i = 0; i < pending.Count; i++)
                    pending[i].ReserveCoveredStones(scanned);
            }
            stones = scanned;
        }

        if (stones.Count == 0 || (routeRock is Point requiredRock && !stones.ContainsKey(requiredRock)))
            return new([], 0);

        if (requireFloorThreshold && config.FloorMinimumNet > 0)
        {
            double totalStoneValue = 0;
            foreach (double value in stones.Values)
                totalStoneValue += value;
            if (totalStoneValue < config.FloorMinimumNet)
                return new([], 0);
        }

        var map = mine.Map.GetLayer("Back");
        int mapWidth = map.LayerWidth;
        int mapHeight = map.LayerHeight;
        BlastGeometry.StoneGrid? stoneGrid = BlastGeometry.StoneGrid.TryBuild(stones, mapWidth, mapHeight);
        if (stoneGrid is null)
            return new([], 0);

        var candidates = new List<ScoredBlast>();
        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        bool canPlace = CanPlaceBomb(mine, farmer);
        int actualHealth = pending is null ? farmer.health : OverlapHealth(farmer, pending);
        int availableHealth = pending is null ? planningHealth : actualHealth;
        double secondsPerTile = Navigation.SecondsPerTile(farmer);
        double maxOverlapWalk = (overlapSeconds - OverlapSetupSeconds) / secondsPerTile;
        int maxWalkTiles = pending is null ? int.MaxValue : (int)Math.Floor(maxOverlapWalk);

        bool[]? occupiedGrid = null;
        bool builtOccupied = false;
        bool[]? placeableMask = null;
        List<Point>? placeableCenters = null;
        bool[]? centerMark = null;
        List<Point>? candidateCenters = null;
        var coveredBuffer = new List<Point>(180);

        Span<(Point Stand, int Distance)> validStands = stackalloc (Point, int)[PlacementOffsets.Length];
        Span<Point> selectedApproaches = stackalloc Point[MaxApproachesPerBlast];

        for (int b = 0; b < BlastTypes.Length; b++)
        {
            var (id, radius) = BlastTypes[b];
            int damage = MaximumDamage(farmer, radius);
            bool canTakeDamage = DecisionRules.CanAcceptDamage(actualHealth, damage, config.MinimumBombHealth);
            bool canPlanDamage = CanPlanBlastDamage(actualHealth, availableHealth, damage, config.MinimumBombHealth);
            bool preferNoRetreat = canTakeDamage || (config.AllowTankBombs && canPlanDamage);
            if (pending is not null && (!canTakeDamage || (id == ExplosiveAmmo && !config.OverlapExplosiveAmmo)))
                continue;

            int stock = CountStock(farmer, id, out StardewObject? firstStack);
            Slingshot? shotTool = null;
            if (id == ExplosiveAmmo)
            {
                if ((findExit && !routeRock.HasValue) || !canPlanDamage)
                    continue;

                shotTool = SelectShotTool(farmer, firstStack, out int loadedRounds);
                if (shotTool is null)
                    continue;

                stock += loadedRounds;
            }
            else if (!canPlace)
                continue;

            if (stock == 0)
                continue;

            counts.Add(id, stock);
            BlastPrice price = PriceOf(id, config);
            Point[] offsets = BlastGeometry.BlastOffsets(radius);

            if (shotTool is { } tool)
            {
                centerMark ??= new bool[mapWidth * mapHeight];
                candidateCenters ??= new List<Point>(256);
                if (routeRock is Point targetRock)
                    BlastGeometry.CollectCentersCoveringTile(targetRock, radius, offsets, mapWidth, mapHeight,
                        null, centerMark, candidateCenters);
                else
                    BlastGeometry.CollectCentersCoveringAnyStone(stones, radius, offsets, mapWidth, mapHeight,
                        centerMark, candidateCenters);

                if (candidateCenters.Count == 0)
                    continue;

                var coveredByCenter = new Dictionary<Point, Point[]>();
                var scoredCenters = new List<(Point Center, double Net)>();
                double shotReachLimit = maxOverlapWalk + config.ExplosiveShotRangeTiles + 2;
                for (int i = 0; i < candidateCenters.Count; i++)
                {
                    Point center = candidateCenters[i];
                    if (pending is not null)
                    {
                        int dx = Math.Abs(center.X - routes.Origin.X);
                        int dy = Math.Abs(center.Y - routes.Origin.Y);
                        if (Math.Max(dx, dy) > shotReachLimit || IsPendingCenter(pending, center))
                            continue;
                    }

                    if (stoneGrid.TryCollectCovered(center, radius, offsets, mapHeight, price.Cost, price.MinimumNet,
                        config.FindExitBombMinimumStones, findExit, routeRock, coveredBuffer, out Point[] covered, out double net))
                    {
                        coveredByCenter.Add(center, covered);
                        scoredCenters.Add((center, net));
                    }
                }

                if (scoredCenters.Count == 0)
                    continue;

                Point origin = routes.Origin;
                scoredCenters.Sort((first, second) =>
                {
                    int cmp = second.Net.CompareTo(first.Net);
                    return cmp != 0 ? cmp : DistanceSquared(first.Center, origin).CompareTo(DistanceSquared(second.Center, origin));
                });

                var centers = new Point[scoredCenters.Count];
                for (int i = 0; i < scoredCenters.Count; i++)
                    centers[i] = scoredCenters[i].Center;

                List<Point> targetOrder = ExplosiveShotPlanner.RankShotTargets(mine, centers);
                var shots = new Dictionary<Point, Dictionary<Point, ScoredBlast>>();
                foreach (var (stand, aim, impact, distance) in ExplosiveShotPlanner.FindShotOptions(mine, farmer, tool, routes,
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
                    AddSelectedApproaches(approaches.Values, MaxApproachesPerBlast, candidates);
            }
            else
            {
                if (!builtOccupied)
                {
                    occupiedGrid = BuildOccupiedGrid(mine, mapWidth, mapHeight);
                    builtOccupied = true;
                }

                if (placeableCenters is null)
                {
                    placeableMask = new bool[mapWidth * mapHeight];
                    placeableCenters = BuildPlaceableCenters(routes, mapWidth, mapHeight, pending, maxOverlapWalk,
                        isRejectedStand, occupiedGrid, placeableMask);
                }

                List<Point> centersToCheck;
                if (routeRock is Point targetRock)
                {
                    centerMark ??= new bool[mapWidth * mapHeight];
                    candidateCenters ??= new List<Point>(64);
                    BlastGeometry.CollectCentersCoveringTile(targetRock, radius, offsets, mapWidth, mapHeight,
                        placeableMask, centerMark, candidateCenters);
                    centersToCheck = candidateCenters;
                }
                else
                {
                    centersToCheck = placeableCenters;
                }

                StardewObject bomb = firstStack!;
                int maxApproaches = findExit ? 1 : MaxApproachesPerBlast;
                for (int i = 0; i < centersToCheck.Count; i++)
                {
                    Point center = centersToCheck[i];
                    if (!stoneGrid.TryCollectCovered(center, radius, offsets, mapHeight, price.Cost, price.MinimumNet,
                        config.FindExitBombMinimumStones, findExit, routeRock, coveredBuffer, out Point[] covered, out _))
                        continue;

                    if (!bomb.canBePlacedHere(mine, center.ToVector2()))
                        continue;

                    int standCount = CollectSortedStands(routes, center, maxWalkTiles, isRejectedStand, validStands);
                    int approachCount = 0;
                    ScoredBlast? needsHealing = null;
                    for (int s = 0; s < standCount; s++)
                    {
                        var (stand, distance) = validStands[s];
                        bool overlaps = false;
                        for (int a = 0; a < approachCount; a++)
                        {
                            if (SameApproach(selectedApproaches[a], stand))
                            {
                                overlaps = true;
                                break;
                            }
                        }
                        if (overlaps)
                            continue;

                        Point? retreat = preferNoRetreat ? null : FindRetreat(routes, farmer, stand, center, radius);
                        if (!preferNoRetreat && retreat is null)
                        {
                            if (canPlanDamage)
                                needsHealing ??= new ScoredBlast(new Candidate(stand, center, null, id), covered,
                                    distance, price.Cost, price.MinimumNet, damage);
                            continue;
                        }

                        candidates.Add(new ScoredBlast(new Candidate(stand, center, retreat, id), covered,
                            distance, price.Cost, price.MinimumNet, retreat is null ? damage : 0));
                        selectedApproaches[approachCount++] = stand;
                        if (approachCount >= maxApproaches)
                            break;
                    }

                    if (approachCount == 0 && needsHealing is not null)
                        candidates.Add(needsHealing);
                }
            }
        }

        if (findExit)
        {
            ScoredBlast? bestExit = null;
            for (int i = 0; i < candidates.Count; i++)
            {
                ScoredBlast candidate = candidates[i];
                if (bestExit is null || IsBetterExitBlast(candidate, bestExit, routeRock.HasValue))
                    bestExit = candidate;
            }
            return new(bestExit is null ? [] : [bestExit.Action with { RouteRock = routeRock }], 0);
        }

        double timeValue = timeValueOverride ?? TimeValuePerSecond(mine, farmer, config);
        bool hasTargets = config.ItemPolicy(mine).HasTargets;
        double magnetTiles = timeValue > 0 ? (double)farmer.GetAppliedMagneticRadius() / TileSize : 0;
        var exitCorridors = hasTargets && toExit is not null && timeValue > 0
            ? new Dictionary<Point, Point[]>() : null;
        var stops = new BlastPlanner.Stop<Point, Candidate>[candidates.Count];
        for (int i = 0; i < candidates.Count; i++)
        {
            ScoredBlast stop = candidates[i];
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
                    duration = ExplosiveShotPlanner.ShotSeconds(action.ShotFlightUpdates);
                if (stop.Damage > 0 && !DecisionRules.CanAcceptDamage(actualHealth, stop.Damage, config.MinimumBombHealth))
                    duration += 0.85; // A planned heal happens before the blast.
                Point[]? corridor = null;
                if (exitCorridors is not null && !exitCorridors.TryGetValue(end, out corridor))
                    exitCorridors.Add(end, corridor = ExitCorridor(routes, toExit!, end));
                pickup = EstimatePickupSeconds(stop.Stones, stones, end, magnetTiles, secondsPerTile, corridor);
            }
            stops[i] = new BlastPlanner.Stop<Point, Candidate>(action, action.Stand, end, stop.Stones, action.ItemId,
                stop.Cost, stop.MinimumNet, stop.Damage, duration, pickup);
        }

        int stopLimit = pending is not null ? 1 : hasTargets ? Math.Min(2, remaining) : remaining;
        return BlastPlanner.Search(stops, routes.Origin, stones, counts, routes.Distance, stopLimit,
            availableHealth, config.MinimumBombHealth, requireFloorThreshold ? config.FloorMinimumNet : null,
            secondsPerTile, timeValue, toExit);
    }

    private static bool IsBetterExitBlast(ScoredBlast candidate, ScoredBlast current, bool hasRouteRock)
    {
        if (!hasRouteRock && candidate.Stones.Length != current.Stones.Length)
            return candidate.Stones.Length > current.Stones.Length;
        if (candidate.Cost != current.Cost)
            return candidate.Cost < current.Cost;
        if (candidate.Damage != current.Damage)
            return candidate.Damage < current.Damage;
        return candidate.Distance < current.Distance;
    }

    private static bool[]? BuildOccupiedGrid(GameLocation mine, int mapWidth, int mapHeight)
    {
        var sprites = mine.temporarySprites;
        bool[]? grid = null;
        for (int i = 0; i < sprites.Count; i++)
        {
            Vector2 pos = sprites[i].position;
            int px = (int)pos.X;
            int py = (int)pos.Y;
            if (pos.X == px && pos.Y == py && (px & 63) == 0 && (py & 63) == 0)
            {
                int tx = px >> 6;
                int ty = py >> 6;
                if ((uint)tx < (uint)mapWidth && (uint)ty < (uint)mapHeight)
                {
                    grid ??= new bool[mapWidth * mapHeight];
                    grid[ty * mapWidth + tx] = true;
                }
            }
        }

        return grid;
    }

    private static List<Point> BuildPlaceableCenters(RouteMap routes, int mapWidth, int mapHeight,
        IReadOnlyList<Pending>? pending, double maxOverlapWalk, Func<Point, bool>? isRejectedStand,
        bool[]? occupiedGrid, bool[] placeableMask)
    {
        var result = new List<Point>(256);
        foreach (Point stand in routes.Tiles)
        {
            if (isRejectedStand?.Invoke(stand) == true)
                continue;
            if (pending is not null && (!routes.TryGetNode(stand, out int dist, out _) || dist > maxOverlapWalk))
                continue;

            for (int o = 0; o < PlacementOffsets.Length; o++)
            {
                int cx = stand.X + PlacementOffsets[o].X;
                int cy = stand.Y + PlacementOffsets[o].Y;
                if ((uint)cx >= (uint)mapWidth || (uint)cy >= (uint)mapHeight)
                    continue;

                int idx = cy * mapWidth + cx;
                if (placeableMask[idx] || (occupiedGrid is not null && occupiedGrid[idx]))
                    continue;

                Point center = new(cx, cy);
                if (pending is not null && IsPendingCenter(pending, center))
                    continue;

                placeableMask[idx] = true;
                result.Add(center);
            }
        }

        return result;
    }

    private static int CollectSortedStands(RouteMap routes, Point center, int maxDistance,
        Func<Point, bool>? isRejectedStand, Span<(Point Stand, int Distance)> buffer)
    {
        int count = 0;
        for (int o = 0; o < PlacementOffsets.Length; o++)
        {
            Point stand = center + PlacementOffsets[o];
            if (isRejectedStand?.Invoke(stand) == true
                || !routes.TryGetNode(stand, out int distance, out _)
                || distance > maxDistance)
                continue;

            int pos = count++;
            while (pos > 0 && buffer[pos - 1].Distance > distance)
            {
                buffer[pos] = buffer[pos - 1];
                pos--;
            }
            buffer[pos] = (stand, distance);
        }

        return count;
    }

    private static bool IsPendingCenter(IReadOnlyList<Pending> pending, Point center)
    {
        for (int i = 0; i < pending.Count; i++)
        {
            if (pending[i].Center == center)
                return true;
        }
        return false;
    }

    private static bool HasSpriteAtPixel(GameLocation mine, Vector2 pixel)
    {
        var sprites = mine.temporarySprites;
        for (int i = 0; i < sprites.Count; i++)
        {
            if (sprites[i].position == pixel)
                return true;
        }
        return false;
    }

    internal static double TimeValuePerSecond(GameLocation mine, Farmer farmer, ModConfig config) =>
        config.MiningTimeValuePerSecond != 0 && mine is MineShaft shaft && MineExpedition.IsSkullCavern(shaft)
            ? DecisionRules.MiningTimeRate(config.MiningTimeValuePerSecond,
                shaft.mineLevel - MineShaft.bottomOfMineLevel, Game1.timeOfDay, config.NightProtectionTime ?? 2600,
                Stairs.Has(farmer))
            : config.MiningTimeValuePerSecond;

    private static double EstimatePickupSeconds(Point[] covered, IReadOnlyDictionary<Point, double> values, Point end,
        double magnetTiles, double secondsPerTile, Point[]? exitCorridor)
    {
        double value = 0;
        double weightedDistance = 0;
        for (int i = 0; i < covered.Length; i++)
        {
            Point stone = covered[i];
            double expectedDrop = values[stone];
            int distance = TileDistance(stone, end);
            if (exitCorridor is not null)
            {
                for (int j = 0; j < exitCorridor.Length; j++)
                    distance = Math.Min(distance, TileDistance(stone, exitCorridor[j]));
            }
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
        while (steps.Count < previewTiles && toExit(tile) is > 0 and int distance && routes.TryGetEdges(tile, out byte edges))
        {
            Point next = tile;
            for (int direction = 0; direction < Navigation.Directions.Length; direction++)
            {
                if (!RouteMap.HasEdge(edges, direction))
                    continue;

                Point neighbor = tile + Navigation.Directions[direction];
                if (toExit(neighbor) == distance - 1)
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

    private static void AddSelectedApproaches(ICollection<ScoredBlast> approaches, int maximum, List<ScoredBlast> output)
    {
        int limit = Math.Min(maximum, MaxApproachesPerBlast);
        if (limit <= 0)
            return;

        var ordered = new List<ScoredBlast>(approaches);
        ordered.Sort(static (first, second) => first.Distance.CompareTo(second.Distance));
        Span<Point> selected = stackalloc Point[MaxApproachesPerBlast];
        int count = 0;
        for (int i = 0; i < ordered.Count; i++)
        {
            ScoredBlast approach = ordered[i];
            Point stand = approach.Action.Stand;
            bool overlaps = false;
            for (int j = 0; j < count; j++)
            {
                if (SameApproach(selected[j], stand))
                {
                    overlaps = true;
                    break;
                }
            }
            if (overlaps)
                continue;

            output.Add(approach);
            selected[count++] = stand;
            if (count >= limit)
                return;
        }
    }

    internal static bool SameApproach(Point first, Point second) =>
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
        for (int i = 0; i < pending.Count; i++)
        {
            Pending blast = pending[i];
            if (!config.OverlapExplosiveAmmo && !blast.IsPlacedBomb)
                return 0;
            seconds = Math.Max(seconds, blast.OverlapSeconds);
        }
        return seconds;
    }

    internal static int OverlapHealth(Farmer farmer, IReadOnlyList<Pending> pending)
    {
        int totalDamage = 0;
        for (int i = 0; i < pending.Count; i++)
        {
            Pending blast = pending[i];
            if (!blast.HasDetonated && !blast.RequiresRetreat)
                totalDamage += blast.PotentialDamage(farmer);
        }
        return farmer.health - totalDamage;
    }

    internal static bool RequiresBlastClearance(Pending blast) => !blast.HasDetonated && blast.RequiresRetreat;

    private static bool FitsOverlapWindow(Farmer farmer, Candidate action, double overlapSeconds, ShotRelease? lastShot, int walkTiles) =>
        OverlapSetupSeconds + Math.Max(walkTiles * Navigation.SecondsPerTile(farmer),
            ExplosiveShotPlanner.ShotChargeRemaining(action.ShootingTool, lastShot)) <= overlapSeconds;

    internal static RouteMap KeepOutsideBlast(RouteMap routes, Farmer farmer, IReadOnlyList<Pending> pending)
    {
        Rectangle body = farmer.GetBoundingBox();
        body.Offset(Navigation.TileCenter(routes.Origin) - farmer.StandingPixel);
        body.Inflate(Navigation.CenterTolerance, Navigation.CenterTolerance);
        var clearanceList = new List<Pending>(pending.Count);
        for (int i = 0; i < pending.Count; i++)
        {
            if (RequiresBlastClearance(pending[i]))
                clearanceList.Add(pending[i]);
        }
        Pending[] requiringClearance = clearanceList.ToArray();
        return routes.FilterCrossings((from, to) =>
        {
            Rectangle start = body;
            start.Offset((from - routes.Origin) * new Point(TileSize));
            Rectangle end = body;
            end.Offset((to - routes.Origin) * new Point(TileSize));
            Rectangle sweep = Rectangle.Union(start, end);
            for (int i = 0; i < requiringClearance.Length; i++)
            {
                if (requiringClearance[i].IntersectsDamage(sweep))
                    return false;
            }
            return true;
        });
    }

    internal static bool CanOverlap(Farmer farmer, Candidate action, ModConfig config, IReadOnlyList<Pending> pending,
        ShotRelease? lastShot, int walkTiles = 0)
    {
        Rectangle playerBox = farmer.GetBoundingBox();
        if (action.Retreat is not null
            || (action.ItemId == ExplosiveAmmo && !config.OverlapExplosiveAmmo)
            || !FitsOverlapWindow(farmer, action, OverlapWindow(config, pending), lastShot, walkTiles))
            return false;

        for (int i = 0; i < pending.Count; i++)
        {
            Pending blast = pending[i];
            if (blast.Center == action.Center || (RequiresBlastClearance(blast) && blast.IntersectsDamage(playerBox)))
                return false;
        }

        int radius = BlastRadius(action.ItemId);
        return DecisionRules.CanAcceptDamage(OverlapHealth(farmer, pending), MaximumDamage(farmer, radius),
            config.MinimumBombHealth);
    }

    internal static BlastStart TryStart(ToolControls controls, GameLocation mine, Farmer farmer, Candidate candidate, ModConfig config,
        Func<Point, int?> retreatDistance, bool findExit, IReadOnlyList<Pending> pending, ShotRelease? lastShot,
        MiningValue? valuation = null, RouteMap? retreatRoutes = null)
    {
        if (farmer.currentLocation != mine || farmer.TilePoint != candidate.Stand
            || !farmer.CanMove || farmer.UsingTool || farmer.isEating || Game1.eventUp)
            return BlastStart.Rejected("The player is no longer ready at the planned standing tile.");
        if (pending.Count >= config.MaxPendingExplosions)
            return BlastStart.Rejected("The concurrent explosive limit has been reached.");

        int radius = BlastRadius(candidate.ItemId);
        if (findExit && !candidate.RouteRock.HasValue && !CanBlastForExit(mine))
            return BlastStart.Rejected("Blasts can no longer open an exit on this floor.");

        Point shotCursor = default;
        int earliestFlightUpdates = 0;
        if (candidate.ItemId == ExplosiveAmmo)
        {
            if (candidate.ShootingTool is not { } tool || !IsShotTool(tool))
                return BlastStart.Rejected("The planned slingshot is no longer available.");
            if (ExplosiveShotPlanner.ShotChargeRemaining(tool, lastShot) > 0)
                return new BlastStart(null, "", AwaitingShotCharge: true);

            Vector2 origin = tool.GetShootOrigin(farmer);
            shotCursor = ExplosiveShotPlanner.ShotAim(origin, candidate.ShotTarget);
            if (ExplosiveShotPlanner.FindImpact(mine, farmer, tool, origin, shotCursor, config.ExplosiveShotRangeTiles) is not { } impact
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
                || !mummy.TakesDamageFromHitbox(BlastGeometry.BlastDamageArea(candidate.Center, radius)))
                return BlastStart.Rejected("The downed mummy is no longer a valid blast target.");
        }
        else
        {
            Dictionary<Point, double> stones = ScanStoneValues(mine, farmer, config, findExit, pickaxeOnly: false, valuation);
            for (int i = 0; i < pending.Count; i++)
                pending[i].ReserveCoveredStones(stones);
            covered = BlastGeometry.CoveredStones(candidate.Center, radius, BlastGeometry.BlastOffsets(radius),
                mine.Map.GetLayer("Back").LayerHeight, stones);
            BlastPrice price = findExit || covered.Length == 0 ? default : PriceOf(candidate.ItemId, config);
            if (!HasEnoughYield(covered, stones, price, config, findExit, candidate.RouteRock))
                return BlastStart.Rejected("The current blast area no longer meets the yield requirement.");
        }

        Point? effectiveRetreat = candidate.Retreat;
        if (effectiveRetreat is Point retreat)
        {
            int maxSteps = MaxRetreatSteps(farmer);
            if (!BlastGeometry.IsOutsideBlastDamage(farmer, retreat, candidate.Center, radius)
                || retreatDistance(retreat) is not int steps || steps > maxSteps)
            {
                effectiveRetreat = retreatRoutes is not null
                    ? FindRetreat(retreatRoutes, farmer, candidate.Stand, candidate.Center, radius)
                    : FindRetreatFromDistances(farmer, candidate.Stand, candidate.Center, radius, maxSteps, retreatDistance);
                if (effectiveRetreat is null)
                    return BlastStart.Rejected("The planned retreat tile is no longer reachable before detonation.");
            }
        }

        int damage = MaximumDamage(farmer, radius);
        BlastStart? healthFailure = effectiveRetreat is null && !DecisionRules.CanAcceptDamage(farmer.health, damage, config.MinimumBombHealth)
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

        TemporaryAnimatedSprite? fuse = null;
        Vector2 pixelVec = pixel.ToVector2();
        var sprites = mine.temporarySprites;
        for (int i = sprites.Count - 1; i >= 0; i--)
        {
            TemporaryAnimatedSprite sprite = sprites[i];
            if (sprite.bombRadius == radius && sprite.owner == farmer && sprite.position == pixelVec)
            {
                fuse = sprite;
                break;
            }
        }

        return BlastStart.Started(new Pending(mine, candidate.Center, radius, covered, fuse: fuse,
            requireStoneBreak: candidate.DownedMummy is null, requiresRetreat: effectiveRetreat is not null), effectiveRetreat);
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

        StardewObject? looseAmmo = FindBomb(farmer, ExplosiveAmmo);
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
        return (int)Math.Clamp(speed * safeMoveTimeMs / TileSize, 0, MaxRetreatLimit);
    }

    internal static Point? FindRetreat(RouteMap routes, Farmer farmer, Point stand, Point center, int radius)
    {
        int maxSteps = MaxRetreatSteps(farmer);
        if (maxSteps < radius || !routes.TryGetEdges(stand, out byte startEdges))
            return null;

        Rectangle damageArea = BlastGeometry.BlastDamageArea(center, radius);
        Rectangle baseBox = BlastGeometry.RetreatCollisionBaseBox(farmer);
        if (!(routes.OriginNeedsDeparture && stand == routes.Origin)
            && BlastGeometry.IsOutsideBlastDamage(baseBox, stand, damageArea))
            return stand;

        const int gridSpan = 2 * MaxRetreatLimit + 1;
        const int maxNodes = 1 + 2 * MaxRetreatLimit * (MaxRetreatLimit + 1);
        Span<bool> visited = stackalloc bool[gridSpan * gridSpan];
        Span<RetreatNode> queue = stackalloc RetreatNode[maxNodes];
        visited[MaxRetreatLimit * gridSpan + MaxRetreatLimit] = true;
        int head = 0;
        int tail = 0;
        queue[tail++] = new RetreatNode(0, 0, 0, startEdges);

        while (head < tail)
        {
            RetreatNode current = queue[head++];
            int nextSteps = current.Steps + 1;
            byte edges = current.Edges;
            for (int dir = 0; dir < Navigation.Directions.Length; dir++)
            {
                if (!RouteMap.HasEdge(edges, dir))
                    continue;

                Point offset = Navigation.Directions[dir];
                int ndx = current.Dx + offset.X;
                int ndy = current.Dy + offset.Y;
                int visIndex = (ndy + MaxRetreatLimit) * gridSpan + (ndx + MaxRetreatLimit);
                if (visited[visIndex])
                    continue;

                visited[visIndex] = true;
                Point next = new(stand.X + ndx, stand.Y + ndy);
                if (!routes.TryGetEdges(next, out byte nextEdges))
                    continue;

                if (!(routes.OriginNeedsDeparture && next == routes.Origin)
                    && BlastGeometry.IsOutsideBlastDamage(baseBox, next, damageArea))
                    return next;

                if (nextSteps < maxSteps)
                    queue[tail++] = new RetreatNode((sbyte)ndx, (sbyte)ndy, (byte)nextSteps, nextEdges);
            }
        }

        return null;
    }

    private static Point? FindRetreatFromDistances(Farmer farmer, Point stand, Point center, int radius,
        int maxSteps, Func<Point, int?> retreatDistance)
    {
        if (maxSteps < radius)
            return null;

        Rectangle damageArea = BlastGeometry.BlastDamageArea(center, radius);
        Rectangle baseBox = BlastGeometry.RetreatCollisionBaseBox(farmer);
        Point? best = null;
        int bestSteps = maxSteps + 1;
        for (int dy = -maxSteps; dy <= maxSteps; dy++)
        {
            int maxDx = maxSteps - Math.Abs(dy);
            for (int dx = -maxDx; dx <= maxDx; dx++)
            {
                Point tile = new(stand.X + dx, stand.Y + dy);
                if (!BlastGeometry.IsOutsideBlastDamage(baseBox, tile, damageArea))
                    continue;
                if (retreatDistance(tile) is int steps && steps < bestSteps)
                {
                    best = tile;
                    bestSteps = steps;
                }
            }
        }

        return best;
    }

    private static int DistanceSquared(Point first, Point second)
    {
        Point delta = first - second;
        return delta.X * delta.X + delta.Y * delta.Y;
    }

    internal static Dictionary<Point, double> ScanStoneValues(GameLocation mine, Farmer farmer, ModConfig config,
        bool findExit = false, bool pickaxeOnly = false, MiningValue? valuation = null)
    {
        var values = new Dictionary<Point, double>();
        if (findExit)
        {
            foreach (var pair in mine.Objects.Pairs)
            {
                if (pair.Value.IsBreakableStone())
                    values.Add(pair.Key.ToPoint(), 1d);
            }
            return values;
        }

        var estimate = EstimateStoneDrops(mine, farmer);
        MiningItemPolicy policy = config.ItemPolicy(mine);
        valuation ??= new MiningValue(farmer, config, policy);
        var geology = new Dictionary<string, double>(StringComparer.Ordinal);
        Func<string, double> priceOf = policy.HasTargets
            ? valuation.HarvestScoreObject
            : valuation.GetObject;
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
        var geology = new Dictionary<string, double>(StringComparer.Ordinal);
        Func<string, double> price = valuation.HarvestScoreObject;
        for (int i = 0; i < covered.Count; i++)
        {
            Point tile = covered[i];
            if (!mine.Objects.TryGetValue(tile.ToVector2(), out var stone))
                continue;

            if (!geology.TryGetValue(stone.ItemId, out double value))
                geology.Add(stone.ItemId, value = estimate(stone.ItemId, price));
            if (value > 0)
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
        return new SkullCavernDrops(shaft.mineLevel - MineShaft.bottomOfMineLevel, rolls, festivalRating, qiBeans).ValueOf;
    }

    internal static bool IsPickaxeNode(string id, GameLocation mine) => id is "2" or "4" or "6" or "8" or "10" or "12" or "14" or "44"
        or "46" or "95" or "290" or "850" or "751" or "849" or "764" or "765" or "VolcanoGoldNode"
        or "BasicCoalNode0" or "BasicCoalNode1" or "VolcanoCoalNode0" or "VolcanoCoalNode1"
        || VolcanoDrops.IsCinderShardNode(id)
        || (id == "819" && mine is VolcanoDungeon);

    private static bool CanBlastForExit(GameLocation mine) =>
        mine is MineShaft shaft && shaft.shouldCreateLadderOnThisLevel() && !shaft.mustKillAllMonstersToAdvance();

    private static bool HasEnoughYield(Point[] covered, IReadOnlyDictionary<Point, double> values, BlastPrice price,
        ModConfig config, bool findExit, Point? routeRock)
    {
        if (routeRock is Point rock)
        {
            for (int i = 0; i < covered.Length; i++)
            {
                if (covered[i] == rock)
                    return true;
            }
            return false;
        }

        return covered.Length > 0 && (findExit
            ? covered.Length >= config.FindExitBombMinimumStones
            : DecisionRules.BlastNet(covered, values, price.Cost) >= price.MinimumNet);
    }

    private static BlastPrice PriceOf(string id, ModConfig config) => new(config.BombCost(id), config.MinimumBlastNet(id));

    private static int BlastRadius(string id) => id switch
    {
        "(O)286" => 3,
        "(O)287" => 5,
        "(O)288" => 7,
        ExplosiveAmmo => ExplosiveAmmoRadius,
        _ => throw new ArgumentOutOfRangeException(nameof(id), id, "Unknown blast item id.")
    };
}
