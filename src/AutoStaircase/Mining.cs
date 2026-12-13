using System;
using System.Collections.Generic;
using Microsoft.Xna.Framework;
using StardewValley;
using StardewValley.Constants;
using StardewValley.Enchantments;
using StardewValley.Locations;
using StardewValley.Monsters;
using StardewValley.Projectiles;
using StardewValley.Tools;
using StardewObject = StardewValley.Object;

namespace AutoStaircase;

internal static class Mining
{
    internal const string CherryBombId = "(O)286";
    internal const string BombId = "(O)287";
    internal const string MegaBombId = "(O)288";
    internal const string ExplosiveAmmo = "(O)441";
    internal const string StaircaseId = "(BC)71";
    internal const int ExplosiveAmmoRadius = 2;
    internal const double BombFuseSeconds = 2.4;
    internal const double PickupSettleSeconds = BlastCandidateFilter.PullSeconds;

    private const int TileSize = BlastGeometry.TileSize;
    private const int MaxRetreatLimit = 8;
    private const int MummyFuseMargin = 3000;
    private const int MummyShotMargin = 1500;
    private const int MummyWalkMillisecondsPerTile = 400;

    internal static readonly (string Id, int Radius)[] BlastTypes =
        [(CherryBombId, 3), (BombId, 5), (MegaBombId, 7), (ExplosiveAmmo, ExplosiveAmmoRadius)];

    internal static readonly HashSet<string> BlastItemIds = new(StringComparer.Ordinal)
        { CherryBombId, BombId, MegaBombId, ExplosiveAmmo };

    internal static readonly Point[] PlacementOffsets =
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

    internal readonly record struct ShotRelease(int Update, double Time);

    internal enum ActionState { Working, Exploded, Failed }

    private readonly record struct RetreatNode(sbyte Dx, sbyte Dy, byte Steps, byte Edges);

    internal sealed class Pending
    {
        private readonly GameLocation mine;
        private readonly Point center;
        private readonly Point? secondaryCenter;
        private readonly int radius;
        private readonly Point[] covered;
        private readonly Projectile? projectile;
        private readonly TemporaryAnimatedSprite? fuse;
        private readonly bool requireStoneBreak;
        private readonly bool requiresRetreat;
        private readonly bool isMummyBlast;
        private readonly bool isObstacleBlast;
        private readonly string? placedMarker;
        private readonly HashSet<string>? existingMarkers;
        private readonly Rectangle damageArea;
        private readonly Rectangle? secondaryDamageArea;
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
            bool requiresRetreat = false, int flightUpdates = 0, int earliestFlightUpdates = 0,
            Point? secondaryCenter = null, bool isMummyBlast = false, bool isObstacleBlast = false)
        {
            this.mine = mine;
            this.center = center;
            this.secondaryCenter = secondaryCenter;
            this.radius = radius;
            this.covered = covered;
            this.projectile = projectile;
            this.fuse = fuse;
            this.requireStoneBreak = requireStoneBreak;
            this.requiresRetreat = requiresRetreat;
            this.isMummyBlast = isMummyBlast;
            this.isObstacleBlast = isObstacleBlast;
            remainingFlightUpdates = flightUpdates;
            earliestRemainingFlightUpdates = earliestFlightUpdates;
            damageArea = BlastGeometry.BlastDamageArea(center, radius);
            secondaryDamageArea = secondaryCenter is Point alt ? BlastGeometry.BlastDamageArea(alt, radius) : null;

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
        internal Point? SecondaryCenter => secondaryCenter;
        internal int Radius => radius;
        internal Rectangle DamageArea => damageArea;
        internal Rectangle? SecondaryDamageArea => secondaryDamageArea;
        public bool IsPlacedBomb => projectile is null;
        public bool HasDetonated => sawBlast;
        internal bool Missed => sawBlast && !hitPlannedCenter;
        public bool RequiresRetreat => requiresRetreat;
        internal bool IsMummyBlast => isMummyBlast;
        internal bool IsObstacleBlast => isObstacleBlast;
        internal IReadOnlyList<Point> CoveredStones => covered;
        internal bool TracksFuse(TemporaryAnimatedSprite sprite) => ReferenceEquals(fuse, sprite);
        public int PotentialDamage(Farmer farmer) => BlastDamage(farmer, radius);
        public bool IntersectsDamage(Rectangle playerBox) =>
            damageArea.Intersects(playerBox)
            || (secondaryDamageArea is Rectangle alt && alt.Intersects(playerBox));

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

        internal void CollectReservedStones(HashSet<Point> reserved)
        {
            for (int i = 0; i < covered.Length; i++)
                reserved.Add(covered[i]);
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
                hitPlannedCenter = impact == center || impact == secondaryCenter;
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

    internal static bool CanPlaceBomb(GameLocation mine, Farmer farmer) =>
        !Utility.isPlacementForbiddenHere(mine) && !farmer.bathingClothes.Value && !farmer.onBridge.Value;

    internal readonly record struct InventoryStock(
        Slingshot? ShotTool,
        int TotalBombs,
        int TotalAmmo,
        int Staircases,
        int CherryBombCount,
        StardewObject? CherryBomb,
        int BombCount,
        StardewObject? Bomb,
        int MegaBombCount,
        StardewObject? MegaBomb,
        bool HasBugKiller)
    {
        internal StardewObject? FirstPlacedBomb => CherryBomb ?? Bomb ?? MegaBomb;

        internal int GetBombCount(string itemId, out StardewObject? bomb)
        {
            if (itemId == CherryBombId)
            {
                bomb = CherryBomb;
                return CherryBombCount;
            }
            if (itemId == BombId)
            {
                bomb = Bomb;
                return BombCount;
            }
            if (itemId == MegaBombId)
            {
                bomb = MegaBomb;
                return MegaBombCount;
            }
            bomb = null;
            return 0;
        }
    }

    internal readonly struct StoneDropEvaluator
    {
        private readonly Func<string, Func<string, double>, double> estimate;
        private readonly Func<string, double> priceOf;
        private readonly Dictionary<string, double> geology;

        internal StoneDropEvaluator(
            Func<string, Func<string, double>, double> estimate,
            Func<string, double> priceOf,
            Dictionary<string, double> geology)
        {
            this.estimate = estimate;
            this.priceOf = priceOf;
            this.geology = geology;
        }

        internal double GetValue(string itemId)
        {
            if (!geology.TryGetValue(itemId, out double value))
                geology.Add(itemId, value = estimate(itemId, priceOf));
            return value;
        }
    }

    internal static InventoryStock ScanInventoryStock(GameLocation mine, Farmer farmer, Dictionary<string, int> output)
    {
        output.Clear();
        bool canPlace = CanPlaceBomb(mine, farmer);

        int cherryCount = 0;
        StardewObject? cherryObj = null;
        int bombCount = 0;
        StardewObject? bombObj = null;
        int megaCount = 0;
        StardewObject? megaObj = null;
        int looseAmmoCount = 0;
        StardewObject? looseAmmoObj = null;
        int staircases = 0;
        bool hasBugKiller = false;

        Slingshot? bestTool = null;
        int bestToolRank = int.MaxValue;
        int bestToolRounds = 0;
        int totalLoadedRounds = 0;

        // First pass: single scan over farmer.Items for bombs, loose ammo, staircases, Bug Killer, and loaded slingshots.
        var items = farmer.Items;
        int itemCount = items.Count;
        bool hasUnloadedSlingshot = false;
        for (int i = 0; i < itemCount; i++)
        {
            Item? item = items[i];
            if (item is null)
                continue;

            if (item is StardewObject obj && obj.Stack > 0)
            {
                string qid = obj.QualifiedItemId;
                if (qid == CherryBombId)
                {
                    cherryObj ??= obj;
                    cherryCount += obj.Stack;
                }
                else if (qid == BombId)
                {
                    bombObj ??= obj;
                    bombCount += obj.Stack;
                }
                else if (qid == MegaBombId)
                {
                    megaObj ??= obj;
                    megaCount += obj.Stack;
                }
                else if (qid == ExplosiveAmmo)
                {
                    looseAmmoObj ??= obj;
                    looseAmmoCount += obj.Stack;
                }
                else if (qid == StaircaseId)
                {
                    staircases += obj.Stack;
                }
            }
            else if (item is Slingshot tool && IsShotTool(tool))
            {
                int rounds = LoadedRounds(tool);
                totalLoadedRounds += rounds;
                if (rounds > 0)
                {
                    if (0 < bestToolRank || (0 == bestToolRank && (rounds > bestToolRounds || (rounds == bestToolRounds && i == farmer.CurrentToolIndex))))
                    {
                        bestTool = tool;
                        bestToolRank = 0;
                        bestToolRounds = rounds;
                    }
                }
                else
                {
                    hasUnloadedSlingshot = true;
                }
            }
            else if (!hasBugKiller && item is MeleeWeapon { maxDamage.Value: > 0 } weapon
                && weapon.hasEnchantmentOfType<BugKillerEnchantment>())
            {
                hasBugKiller = true;
            }
        }

        // Only check unloaded slingshots if no loaded slingshot was found and loose explosive ammo exists.
        if (bestTool is null && hasUnloadedSlingshot && looseAmmoObj is not null)
        {
            for (int i = 0; i < itemCount; i++)
            {
                if (items[i] is not Slingshot tool || !IsShotTool(tool))
                    continue;
                if (LoadedRounds(tool) > 0 || !tool.canThisBeAttached(looseAmmoObj))
                    continue;

                int rank = tool.attachments[0] is null ? 1 : 2;
                if (rank < bestToolRank || (rank == bestToolRank && i == farmer.CurrentToolIndex))
                {
                    bestTool = tool;
                    bestToolRank = rank;
                }
            }
        }

        int totalBombs = 0;
        if (canPlace)
        {
            if (cherryCount > 0)
            {
                output[CherryBombId] = cherryCount;
                totalBombs += cherryCount;
            }
            if (bombCount > 0)
            {
                output[BombId] = bombCount;
                totalBombs += bombCount;
            }
            if (megaCount > 0)
            {
                output[MegaBombId] = megaCount;
                totalBombs += megaCount;
            }
        }

        int totalAmmo = 0;
        if (bestTool is not null)
        {
            int total = looseAmmoCount + totalLoadedRounds;
            if (total > 0)
            {
                output[ExplosiveAmmo] = total;
                totalAmmo = total;
            }
        }

        return new InventoryStock(
            bestTool,
            totalBombs,
            totalAmmo,
            staircases,
            canPlace ? cherryCount : 0,
            canPlace ? cherryObj : null,
            canPlace ? bombCount : 0,
            canPlace ? bombObj : null,
            canPlace ? megaCount : 0,
            canPlace ? megaObj : null,
            hasBugKiller);
    }

    internal static void Stock(GameLocation mine, Farmer farmer, Dictionary<string, int> output,
        out Slingshot? shotTool, out int totalBombs, out int totalAmmo)
    {
        InventoryStock inv = ScanInventoryStock(mine, farmer, output);
        shotTool = inv.ShotTool;
        totalBombs = inv.TotalBombs;
        totalAmmo = inv.TotalAmmo;
    }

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

    internal static Slingshot? FindAvailableExplosiveSlingshot(Farmer farmer, ModConfig config, int planningHealth)
    {
        if (!CanPlanBlastDamage(farmer.health, planningHealth, BlastDamage(farmer, ExplosiveAmmoRadius), config.MinimumBombHealth))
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
        return shot is not null && DecisionRules.CanAcceptDamage(farmer.health, BlastDamage(farmer, ExplosiveAmmoRadius), config.MinimumBombHealth)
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

            int damage = BlastDamage(farmer, radius);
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
            orderedImpacts, SlingshotFire.RangeTiles, maxWalk))
        {
            var shot = new Candidate(stand, impact.Center, null, ExplosiveAmmo, aim, tool, mummy, ShotFlightUpdates: impact.FlightUpdates);
            if (impacts.Contains(impact.Center)
                && (impact.SecondaryCenter is not Point altImpact || impacts.Contains(altImpact))
                && mummy.reviveTimer.Value > MummyShotTime(shot) + distance * MummyWalkMillisecondsPerTile)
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

    internal static StardewObject? FindBomb(Farmer farmer, string id)
    {
        var items = farmer.Items;
        for (int i = 0; i < items.Count; i++)
        {
            if (items[i] is StardewObject obj && obj.QualifiedItemId == id && obj.Stack > 0)
                return obj;
        }

        return null;
    }

    internal static int CountStock(Farmer farmer, string id, out StardewObject? firstStack)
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

    internal static bool BuildOccupiedGrid(GameLocation mine, int mapWidth, int mapHeight, ref bool[] gridBuffer)
    {
        var sprites = mine.temporarySprites;
        bool hasAny = false;
        int gridSize = mapWidth * mapHeight;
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
                    if (!hasAny)
                    {
                        if (gridBuffer.Length < gridSize)
                            gridBuffer = new bool[gridSize];
                        else
                            Array.Clear(gridBuffer, 0, gridSize);
                        hasAny = true;
                    }
                    gridBuffer[ty * mapWidth + tx] = true;
                }
            }
        }

        return hasAny;
    }

    internal static void BuildPlaceableCenters(GameLocation mine, RouteMap routes, int mapWidth, int mapHeight,
        IReadOnlyList<Pending>? pending, Func<Point, bool>? isRejectedStand,
        bool[]? occupiedGrid, bool[] placeableMask, StardewObject? sampleBomb, List<Point> output)
    {
        output.Clear();
        int gridSize = mapWidth * mapHeight;
        Array.Clear(placeableMask, 0, gridSize);

        foreach (Point stand in routes.Tiles)
        {
            if (isRejectedStand?.Invoke(stand) == true)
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

                placeableMask[idx] = true;
                Point center = new(cx, cy);
                if (pending is not null && IsPendingCenter(pending, center))
                    continue;

                if (sampleBomb is not null && !sampleBomb.canBePlacedHere(mine, center.ToVector2()))
                    continue;

                output.Add(center);
            }
        }
    }

    internal static int CollectSortedStands(RouteMap routes, Point center, int maxDistance,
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

    internal static bool IsPendingCenter(IReadOnlyList<Pending> pending, Point center)
    {
        for (int i = 0; i < pending.Count; i++)
        {
            if (pending[i].Center == center || pending[i].SecondaryCenter == center)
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

    internal static bool SameApproach(Point first, Point second) =>
        Math.Abs(first.X - second.X) + Math.Abs(first.Y - second.Y) < 2;

    internal static bool CanPlanBlastDamage(int currentHealth, int planningHealth, int damage, int reserve) =>
        DecisionRules.CanAcceptDamage(damage > 0 ? planningHealth : currentHealth, damage, reserve);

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

    internal static bool IsSafeFromPending(Farmer farmer, Point tile, IReadOnlyList<Pending> pending)
    {
        if (pending.Count == 0)
            return true;

        Rectangle baseBox = BlastGeometry.RetreatCollisionBaseBox(farmer);
        for (int i = 0; i < pending.Count; i++)
        {
            Pending blast = pending[i];
            if (blast.HasDetonated)
                continue;
            if (!BlastGeometry.IsOutsideBlastDamage(baseBox, tile, blast.DamageArea)
                || (blast.SecondaryDamageArea is Rectangle alt && !BlastGeometry.IsOutsideBlastDamage(baseBox, tile, alt)))
                return false;
        }
        return true;
    }

    internal static bool CanStartWithPending(Farmer farmer, Candidate action, ModConfig config,
        IReadOnlyList<Pending> pending, int effectiveDamage)
    {
        Rectangle playerBox = farmer.GetBoundingBox();
        for (int i = 0; i < pending.Count; i++)
        {
            Pending blast = pending[i];
            if (blast.Center == action.Center || blast.SecondaryCenter == action.Center)
                return false;
            if (RequiresBlastClearance(blast) && blast.IntersectsDamage(playerBox))
                return false;
        }

        if (effectiveDamage <= 0)
            return true;

        return DecisionRules.CanAcceptDamage(OverlapHealth(farmer, pending), effectiveDamage, config.MinimumBombHealth);
    }

    internal static BlastStart TryStart(ToolControls controls, AutomaticInventory inventory, GameLocation mine, Farmer farmer, Candidate candidate, ModConfig config,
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
        ExplosiveShotPlanner.ShotImpact? shotImpact = null;
        if (candidate.ItemId == ExplosiveAmmo)
        {
            if (candidate.ShootingTool is not { } tool || !IsShotTool(tool))
                return BlastStart.Rejected("The planned slingshot is no longer available.");

            Vector2 origin = tool.GetShootOrigin(farmer);
            shotCursor = ExplosiveShotPlanner.ShotAim(origin, candidate.ShotTarget);
            if (ExplosiveShotPlanner.FindImpact(mine, farmer, tool, origin, shotCursor, SlingshotFire.RangeTiles) is not { } impact
                || !mine.isTileOnMap(impact.Center.ToVector2()))
                return BlastStart.Rejected("The shot has no reliable first collision from the actual position.");

            shotImpact = impact;
            candidate = candidate with { Center = impact.Center, ShotFlightUpdates = impact.FlightUpdates };
            earliestFlightUpdates = impact.EarliestFlightUpdates;
        }

        int fullDamage = BlastDamage(farmer, radius);
        int selfDamage = candidate.ItemId == ExplosiveAmmo && shotImpact is { } imp
            ? ExplosiveShotPlanner.ConservativeDamage(farmer.GetBoundingBox(), imp, radius, fullDamage)
            : candidate.Retreat is null ? fullDamage : 0;

        if (pending.Count > 0 && !CanStartWithPending(farmer, candidate, config, pending, selfDamage))
            return BlastStart.Rejected("This blast cannot safely start while another explosion is pending.");

        Point[] covered = [];
        if (candidate.DownedMummy is { } mummy)
        {
            double margin = candidate.ItemId == ExplosiveAmmo ? MummyShotTime(candidate) : MummyFuseMargin;
            if (!IsDownedMummyAvailable(mine, mummy) || mummy.reviveTimer.Value <= margin || WaitForMummyShot(candidate)
                || !mummy.TakesDamageFromHitbox(BlastGeometry.BlastDamageArea(candidate.Center, radius))
                || (shotImpact?.SecondaryCenter is Point altCenter
                    && !mummy.TakesDamageFromHitbox(BlastGeometry.BlastDamageArea(altCenter, radius))))
                return BlastStart.Rejected("The downed mummy is no longer a valid blast target.");
        }
        else
        {
            Dictionary<Point, double> stones = ScanStoneValues(mine, farmer, config, findExit: true, pickaxeOnly: false, valuation: valuation);
            for (int i = 0; i < pending.Count; i++)
                pending[i].ReserveCoveredStones(stones);
            Point[] offsets = BlastGeometry.BlastOffsets(radius);
            int mapHeight = mine.Map.GetLayer("Back").LayerHeight;
            covered = shotImpact is { SecondaryCenter: not null } dualImpact
                ? ExplosiveShotPlanner.ConservativeCoveredStones(dualImpact, radius, offsets, mapHeight, stones, out _)
                : BlastGeometry.CoveredStones(candidate.Center, radius, offsets, mapHeight, stones);
            if (covered.Length == 0)
                return BlastStart.Rejected("The blast area no longer covers any breakable stones.");

            if (candidate.RouteRock is Point routeRock)
            {
                bool hitsRock = false;
                for (int i = 0; i < covered.Length; i++)
                {
                    if (covered[i] == routeRock)
                    {
                        hitsRock = true;
                        break;
                    }
                }
                if (!hitsRock)
                    return BlastStart.Rejected("The blast area no longer covers the blocking rock.");
            }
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

        int damageToTank = effectiveRetreat is null ? selfDamage : 0;
        BlastStart? healthFailure = damageToTank > 0
            && !DecisionRules.CanAcceptDamage(farmer.health, damageToTank, config.MinimumBombHealth)
            ? BlastStart.InsufficientHealth(pending.Count == 0 ? damageToTank : 0)
            : null;
        if (candidate.ItemId == ExplosiveAmmo)
            return TryFire(controls, inventory, mine, farmer, candidate, shotCursor, radius, covered, healthFailure,
                earliestFlightUpdates, shotImpact?.SecondaryCenter);

        if (FindSlot(farmer, item => item?.QualifiedItemId == candidate.ItemId) is not int slot
            || farmer.Items[slot] is not StardewObject bomb)
            return BlastStart.Rejected("The planned bomb is no longer in the inventory.");

        Point pixel = candidate.Center * new Point(TileSize);
        if (!Utility.playerCanPlaceItemHere(mine, bomb, pixel.X, pixel.Y, farmer))
            return BlastStart.Rejected("The game would not allow placement at the planned tile.");
        if (healthFailure is { } blocked)
            return blocked;

        if (!controls.TryHold(farmer, bomb) || !ReferenceEquals(farmer.ActiveObject, bomb))
            return BlastStart.Rejected("The bomb is not in hand.");

        if (!bomb.placementAction(mine, pixel.X, pixel.Y, farmer))
            return BlastStart.Rejected("The game's bomb placement action did not place the bomb.");

        // The normal placement helper reports a handled input even if placementAction failed.
        farmer.reduceActiveItemByOne();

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
            requireStoneBreak: candidate.DownedMummy is null, requiresRetreat: effectiveRetreat is not null,
            isMummyBlast: candidate.DownedMummy is not null, isObstacleBlast: candidate.RouteRock.HasValue), effectiveRetreat);
    }

    private static BlastStart TryFire(ToolControls controls, AutomaticInventory inventory, GameLocation mine, Farmer farmer, Candidate candidate, Point cursor,
        int radius, Point[] covered, BlastStart? healthFailure, int earliestFlightUpdates, Point? secondaryCenter)
    {
        Slingshot tool = candidate.ShootingTool!;
        if (FindSlot(farmer, item => ReferenceEquals(item, tool)) is not int slot)
            return BlastStart.Rejected("The planned slingshot is no longer available.");

        if (healthFailure is { } blocked)
            return blocked;

        if (LoadedRounds(tool) == 0)
        {
            if (FindBomb(farmer, ExplosiveAmmo) is not { } ammo || !tool.canThisBeAttached(ammo)
                || !inventory.RequestLoad(farmer, tool, ammo))
                return BlastStart.Rejected("Cannot queue explosive ammo loading.");
            return new BlastStart(null, "", AwaitingShotCharge: true);
        }

        using var selection = controls.TrySelect(farmer, slot, tool);
        if (selection is null)
            return BlastStart.Rejected("The slingshot is no longer available for this action.");

        Projectile? shot = SlingshotFire.TryFire(mine, selection, cursor, candidate.ShotTarget.ToVector2());
        return shot is null ? BlastStart.Rejected("The slingshot action did not launch a projectile.")
            : BlastStart.Started(new Pending(mine, candidate.Center, radius, covered, shot,
                requireStoneBreak: candidate.DownedMummy is null, flightUpdates: candidate.ShotFlightUpdates,
                earliestFlightUpdates: earliestFlightUpdates, secondaryCenter: secondaryCenter,
                isMummyBlast: candidate.DownedMummy is not null, isObstacleBlast: candidate.RouteRock.HasValue));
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

    internal static Slingshot? SelectShotTool(Farmer farmer, StardewObject? looseAmmo, out int loadedRounds)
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

    private static bool IsShotTool(Slingshot tool) => SlingshotFire.Available && !tool.CanAutoFire() && tool.attachments.Count == 1;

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

    internal static int BlastDamage(Farmer farmer, string id) => BlastDamage(farmer, BlastRadius(id));

    internal static int BlastDamage(Farmer farmer, int radius)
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

    internal static int MaxRetreatSteps(Farmer farmer)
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

    internal static StoneDropEvaluator CreateStoneDropEvaluator(
        GameLocation mine,
        Farmer farmer,
        MiningValue valuation,
        bool useHarvestScore,
        Dictionary<string, double> geologyBuffer, Func<string, double, double>? netPrice = null)
    {
        geologyBuffer.Clear();
        Func<string, Func<string, double>, double> estimate = EstimateStoneDrops(mine, farmer);
        Func<string, double> priceOf = useHarvestScore ? valuation.HarvestScoreObject : valuation.GetObject;
        return new StoneDropEvaluator(estimate, netPrice is null ? priceOf : id => netPrice(id, priceOf(id)), geologyBuffer);
    }

    internal static Dictionary<Point, double> ScanStoneValues(GameLocation mine, Farmer farmer, ModConfig config,
        bool findExit = false, bool pickaxeOnly = false, MiningValue? valuation = null,
        StoneDropEvaluator? sharedEvaluator = null)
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

        MiningItemPolicy policy = config.ItemPolicy(mine);
        StoneDropEvaluator evaluator;
        if (sharedEvaluator.HasValue)
        {
            evaluator = sharedEvaluator.Value;
        }
        else
        {
            valuation ??= new MiningValue(farmer, config, policy);
            evaluator = CreateStoneDropEvaluator(mine, farmer, valuation, policy.HasTargets,
                new Dictionary<string, double>(StringComparer.Ordinal));
        }

        foreach (var pair in mine.Objects.Pairs)
        {
            StardewObject stone = pair.Value;
            if (!stone.IsBreakableStone() || (pickaxeOnly && !policy.HasTargets && !IsPickaxeNode(stone.ItemId, mine)))
                continue;

            double value = evaluator.GetValue(stone.ItemId);
            if (policy.HasTargets && value <= 0)
                continue;
            values.Add(pair.Key.ToPoint(), value);
        }

        return values;
    }

    internal static void EvaluateCoveredStones(
        GameLocation mine,
        StoneDropEvaluator evaluator,
        IReadOnlyList<Point> covered,
        Func<Point, bool>? guaranteedExitPred,
        out double expectedValue,
        out double sumX,
        out double sumY,
        out int liveBreakableCount,
        out bool guaranteedExit)
    {
        expectedValue = 0.0;
        sumX = 0.0;
        sumY = 0.0;
        liveBreakableCount = 0;
        guaranteedExit = false;

        for (int i = 0; i < covered.Count; i++)
        {
            Point tile = covered[i];
            if (!mine.Objects.TryGetValue(tile.ToVector2(), out StardewObject? stone))
                continue;

            double value = evaluator.GetValue(stone.ItemId);
            if (value > 0.0)
            {
                expectedValue += value;
                sumX += tile.X * value;
                sumY += tile.Y * value;
            }

            if (stone.IsBreakableStone())
            {
                liveBreakableCount++;
                if (!guaranteedExit && guaranteedExitPred is not null && guaranteedExitPred(tile))
                    guaranteedExit = true;
            }
        }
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

    internal static bool CanBlastForExit(GameLocation mine) =>
        mine is MineShaft shaft && shaft.shouldCreateLadderOnThisLevel() && !shaft.mustKillAllMonstersToAdvance();

    internal static int BlastRadius(string id) => id switch
    {
        CherryBombId => 3,
        BombId => 5,
        MegaBombId => 7,
        ExplosiveAmmo => ExplosiveAmmoRadius,
        _ => throw new ArgumentOutOfRangeException(nameof(id), id, "Unknown blast item id.")
    };
}
