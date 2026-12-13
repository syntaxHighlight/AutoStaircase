using System;
using System.Collections.Generic;
using Microsoft.Xna.Framework;
using StardewValley;
using StardewValley.Enchantments;
using StardewValley.Locations;
using StardewValley.Monsters;
using StardewValley.Tools;

namespace AutoStaircase;

internal sealed class FloorCombat(Monster target, Point standingPixel, bool priorityPursuit)
{
    private const int NearbySearchDistance = 8;
    private const int NoProgressLimit = 420;
    private const int OptionalNoProgressLimit = 120;
    private const int LavaLurkNoProgressLimit = 1800;
    private const int EngagementLimit = 1800;
    private const int LavaLurkEngagementLimit = 3600;
    private const int MovementProgress = 32;

    private static readonly Comparison<(Point Tile, int Distance)> CompareApproachDistance =
        static (left, right) => left.Distance.CompareTo(right.Distance);

    internal sealed record LavaLurkApproach(Point? Attack, Point? Shore, HashSet<Point>? MeleeGoals);
    internal sealed record Pursuit(Monster Monster, Point Stand, LavaLurkApproach? LurkApproach);

    private int lowestHealth = target.Health;
    private int lowestShell = MeleeGeometry.ShellHealth(target);
    private float closestLurkDistSq = target is LavaLurk
        ? Vector2.DistanceSquared(target.StandingPixel.ToVector2(), standingPixel.ToVector2())
        : float.PositiveInfinity;
    private int idleUpdates;
    private int updates;
    private Point lastProgressPosition = standingPixel;
    private (Point Tile, bool Hidden) targetPosition = (target.TilePoint, target.IsInvisible);

    public Monster Target => target;
    public bool PriorityPursuit => priorityPursuit;
    public bool TargetChanged => targetPosition != (target.TilePoint, target.IsInvisible);
    public bool HasApproach { get; set; } = true;
    public int WaterCasts { get; set; }

    public void ObserveTargetPosition() => targetPosition = (target.TilePoint, target.IsInvisible);

    public bool CanContinue(Point standing, bool required)
    {
        if (!Game1.shouldTimePass() || Game1.activeClickableMenu is not null)
            return true;

        int shell = MeleeGeometry.ShellHealth(target);
        Point movement = standing - lastProgressPosition;
        bool lurkProgressed = false;
        if (target is LavaLurk lurk)
        {
            float distSq = Vector2.DistanceSquared(lurk.StandingPixel.ToVector2(), standing.ToVector2());
            if (distSq + 1024f < closestLurkDistSq)
            {
                closestLurkDistSq = distSq;
                lurkProgressed = true;
            }
            else if (lurk.currentState.Value is LavaLurk.State.Emerged or LavaLurk.State.Firing)
            {
                lurkProgressed = true;
            }
        }

        if (target.Health < lowestHealth || shell < lowestShell || lurkProgressed
            || Math.Abs(movement.X) + Math.Abs(movement.Y) >= MovementProgress)
        {
            lowestHealth = Math.Min(lowestHealth, target.Health);
            lowestShell = Math.Min(lowestShell, shell);
            lastProgressPosition = standing;
            idleUpdates = 0;
        }

        bool isLavaLurk = target is LavaLurk;
        // Let the planner move on after two idle seconds for optional work only.
        int idleLimit = isLavaLurk ? LavaLurkNoProgressLimit
            : required ? NoProgressLimit : OptionalNoProgressLimit;
        return ++idleUpdates < idleLimit
            && ++updates < (isLavaLurk ? LavaLurkEngagementLimit : EngagementLimit);
    }

    internal static int SpecialSlimePriority(Monster monster) => monster switch
    {
        GreenSlime { prismatic.Value: true } => 2,
        GreenSlime { hasSpecialItem.Value: true } => 1,
        BigSlime { hasSpecialItem.Value: true } or BigSlime { heldItem.Value: not null } => 1,
        _ => 0
    };

    internal static int Priority(Monster monster, ModConfig config)
    {
        int index = Array.IndexOf(config.PriorityMonsterNames, monster.Name);
        return index >= 0 ? config.PriorityMonsterNames.Length - index + 2
            : config.PrioritizeSpecialSlimes ? SpecialSlimePriority(monster) : 0;
    }

    internal static Pursuit? FindPursuit(GameLocation location, Farmer farmer, Func<RouteMap> getRoutes,
        ModConfig config, HashSet<Monster> attempted, Func<bool> canBombMummy, bool dragonToothOnly)
    {
        Pursuit? best = null;
        var bestScore = (Priority: 0, CanAttack: false, Distance: int.MinValue);
        RouteMap? routes = null;
        Weapons? weapons = null;
        bool? bombsAvailable = null;
        var characters = location.characters;
        for (int i = 0; i < characters.Count; i++)
        {
            if (characters[i] is not Monster { Health: > 0, IsMonster: true } monster
                || (monster.IsInvisible && monster is not Duggy) || attempted.Contains(monster))
                continue;

            int priority = dragonToothOnly ? (monster is LavaLurk ? 1 : 0) : Priority(monster, config);
            if (priority == 0 || priority < bestScore.Priority)
                continue;

            Weapons loadout = weapons ??= ReadWeapons(farmer, config);
            if (!loadout.CanAttack || !loadout.CanDefeat(monster, monster is Mummy && (bombsAvailable ??= canBombMummy()),
                finishDownedMummy: true))
                continue;

            routes ??= getRoutes();
            var lurkApproach = location is VolcanoDungeon && monster is LavaLurk lurk
                ? FindLavaLurkApproach(location, farmer, lurk, routes, config) : null;
            Point? candidate = location is VolcanoDungeon && monster is LavaLurk ? lurkApproach?.Attack ?? lurkApproach?.Shore
                : FindPursuitApproach(location, farmer, monster, routes, loadout.HasMelee, loadout.Slingshot);
            if (candidate is not Point stand || routes.Distance(stand) is not int distance)
                continue;

            var score = (priority, lurkApproach is null || lurkApproach.Attack.HasValue, -distance);
            if (score.CompareTo(bestScore) > 0)
            {
                best = new Pursuit(monster, stand, lurkApproach);
                bestScore = score;
            }
        }
        return best;
    }

    internal static Point? FindPursuitApproach(GameLocation location, Farmer farmer, Monster monster,
        RouteMap routes, ModConfig config) => FindPursuitApproach(location, farmer, monster, routes, HasMelee(farmer),
        SlingshotCombat.FindLoadedWeapon(farmer, config.WeaponIds));

    private static Point? FindPursuitApproach(GameLocation location, Farmer farmer, Monster monster,
        RouteMap routes, bool hasMelee, Slingshot? tool)
    {
        if (monster is Duggy { IsInvisible: true } duggy)
            return FindDuggyLureTile(location, duggy, routes);

        if (hasMelee && FindApproach(location, farmer, monster, routes) is Point melee)
            return melee;

        if (tool is null || monster is Bug { isArmoredBug.Value: true } || MeleeGeometry.HasClosedShell(monster))
            return null;

        Point center = monster.TilePoint;
        int radius = SlingshotCombat.MaxTargetDistance / ShotGeometry.TileSize + 1;
        var candidates = new List<(Point Tile, int Distance)>();
        bool isDuggy = monster is Duggy;
        for (int x = center.X - radius; x <= center.X + radius; x++)
        for (int y = center.Y - radius; y <= center.Y + radius; y++)
        {
            var tile = new Point(x, y);
            if (routes.Distance(tile) is int distance && (!isDuggy || CanStandClear(farmer, tile, monster)))
                candidates.Add((tile, distance));
        }
        if (candidates.Count == 0)
            return null;

        candidates.Sort(CompareApproachDistance);
        SlingshotCombat.NpcCollision[] npcs = SlingshotCombat.SnapshotNpcCollisions(location);
        Point standing = farmer.StandingPixel;
        for (int i = 0; i < candidates.Count; i++)
        {
            Point tile = candidates[i].Tile;
            if (SlingshotCombat.CanAimFrom(location, farmer, tool, monster, Navigation.TileCenter(tile) - standing, npcs))
                return tile;
        }
        return null;
    }

    public static (Monster Monster, Point Stand)? FindTarget(GameLocation location, Farmer farmer, RouteMap routes,
        ModConfig config, HashSet<Monster> attempted, bool infested, bool canBombMummy)
    {
        Weapons weapons = ReadWeapons(farmer, config);
        if (!weapons.CanAttack)
            return null;

        (Monster Monster, Point Stand)? best = null;
        int maxDistance = infested ? int.MaxValue : NearbySearchDistance;
        var bestScore = (Priority: -1, Distance: int.MinValue);
        var characters = location.characters;
        for (int i = 0; i < characters.Count; i++)
        {
            if (characters[i] is not Monster { Health: > 0, IsMonster: true } monster
                || (monster.IsInvisible && monster is not Duggy)
                || attempted.Contains(monster)
                || !weapons.CanDefeat(monster, canBombMummy))
                continue;

            Point? approach = weapons.HasMelee
                ? FindApproach(location, farmer, monster, routes)
                : FindPursuitApproach(location, farmer, monster, routes, hasMelee: false, weapons.Slingshot);
            if (approach is not Point stand || routes.Distance(stand) is not int distance
                || distance > maxDistance)
                continue;

            var score = (Priority(monster, config), -distance);
            if (score.CompareTo(bestScore) > 0)
            {
                best = (monster, stand);
                bestScore = score;
            }
        }

        return best;
    }

    private static bool HasMelee(Farmer farmer)
    {
        var items = farmer.Items;
        for (int i = 0; i < items.Count; i++)
        {
            if (items[i] is MeleeWeapon { maxDamage.Value: > 0 })
                return true;
        }

        return false;
    }

    private static Weapons ReadWeapons(Farmer farmer, ModConfig config)
    {
        bool hasMelee = false;
        bool hasCrusader = false;
        bool hasBugKiller = false;
        bool hasPickaxe = false;
        string[] weaponIds = config.WeaponIds;
        bool hasWeaponFilter = weaponIds.Length > 0;
        Slingshot? slingshot = !hasWeaponFilter && farmer.CurrentTool is Slingshot held && SlingshotCombat.IsLoaded(held)
            ? held : null;
        int bestSlingshotPriority = int.MaxValue;
        int currentSlot = farmer.CurrentToolIndex;
        bool needsPickaxeCheck = farmer.Stamina > 2;

        var items = farmer.Items;
        for (int slot = 0; slot < items.Count; slot++)
        {
            Item? item = items[slot];
            if (item is MeleeWeapon { maxDamage.Value: > 0 } melee)
            {
                hasMelee = true;
                if (!hasCrusader && melee.hasEnchantmentOfType<CrusaderEnchantment>())
                    hasCrusader = true;
                if (!hasBugKiller && melee.hasEnchantmentOfType<BugKillerEnchantment>())
                    hasBugKiller = true;
            }
            else if (hasWeaponFilter && item is Slingshot ranged && SlingshotCombat.IsLoaded(ranged))
            {
                string qualifiedId = ranged.QualifiedItemId;
                int limit = Math.Min(weaponIds.Length, bestSlingshotPriority);
                for (int priority = 0; priority < limit; priority++)
                {
                    if (ModConfig.ItemMatches(weaponIds[priority], qualifiedId))
                    {
                        slingshot = ranged;
                        bestSlingshotPriority = priority;
                        break;
                    }
                }

                if (slot == currentSlot && bestSlingshotPriority < weaponIds.Length
                    && ModConfig.ItemMatches(weaponIds[bestSlingshotPriority], qualifiedId))
                    slingshot = ranged;
            }
            else if (needsPickaxeCheck && !hasPickaxe && item is Pickaxe { InstantUse: false })
            {
                hasPickaxe = true;
            }
        }

        return new Weapons(hasMelee, slingshot, hasCrusader, hasBugKiller, hasPickaxe);
    }

    private readonly record struct Weapons(bool HasMelee, Slingshot? Slingshot, bool HasCrusader, bool HasBugKiller, bool CanBreakShell)
    {
        internal bool CanAttack => HasMelee || Slingshot is not null;

        internal bool CanDefeat(Monster monster, bool canBombMummy, bool finishDownedMummy = false) =>
            monster is not Spiker
            && (monster is not Bug { isArmoredBug.Value: true } || HasBugKiller)
            && (monster is not Mummy mummy || (mummy.reviveTimer.Value > 0 ? finishDownedMummy && canBombMummy : HasCrusader || canBombMummy))
            && (!MeleeGeometry.HasClosedShell(monster) || CanBreakShell && monster is not RockCrab { isStickBug.Value: true });
    }

    public static Point? FindApproach(GameLocation location, Farmer farmer, Monster monster, RouteMap routes)
    {
        if (monster is Duggy { IsInvisible: true } duggy)
            return FindDuggyLureTile(location, duggy, routes);

        bool needsClearStand = monster is Duggy;
        Point tile = monster.TilePoint;
        if (!needsClearStand && routes.Origin == tile && routes.Distance(tile) == 0)
            return tile;

        if (routes.NearestAdjacent(tile, needsClearStand ? candidate => CanStandClear(farmer, candidate, monster) : null) is Point adjacent)
            return adjacent;

        if (MeleeGeometry.HasClosedShell(monster))
            return null;

        Point? best = null;
        int bestDistance = int.MaxValue;
        for (int x = -1; x <= 1; x += 2)
        for (int y = -1; y <= 1; y += 2)
        {
            Point stand = tile + new Point(x, y);
            if (routes.Distance(stand) is not int distance || distance >= bestDistance
                || (needsClearStand && !CanStandClear(farmer, stand, monster))
                || !MeleeGeometry.CanReachMonster(location, stand, monster))
                continue;

            best = stand;
            bestDistance = distance;
        }

        return best;
    }

    private static Point? FindDuggyLureTile(GameLocation location, Duggy duggy, RouteMap routes)
    {
        // Stardew tests the farmer's standing pixel against this rectangle, then checks the Back tile.
        Rectangle trigger = duggy.GetBoundingBox();
        trigger.Inflate(128, 128);
        var back = location.Map.GetLayer("Back");
        Point? nearest = null;
        int bestDistance = int.MaxValue;
        for (int y = Math.Max(0, trigger.Top / ShotGeometry.TileSize); y <= Math.Min(back.LayerHeight - 1, trigger.Bottom / ShotGeometry.TileSize); y++)
        for (int x = Math.Max(0, trigger.Left / ShotGeometry.TileSize); x <= Math.Min(back.LayerWidth - 1, trigger.Right / ShotGeometry.TileSize); x++)
        {
            Point tile = new(x, y);
            if (!trigger.Contains(Navigation.TileCenter(tile)) || routes.Distance(tile) is not int distance || distance >= bestDistance
                || back.Tiles[x, y] is not { } ground || ground.Properties.ContainsKey("NPCBarrier")
                || (ground.TileIndex != 0 && !ground.TileIndexProperties.ContainsKey("Diggable")))
                continue;

            bool canStepAside = false;
            for (int direction = 0; direction < Navigation.Directions.Length && !canStepAside; direction++)
                canStepAside = routes.HasStep(tile, direction);
            if (!canStepAside)
                continue;

            nearest = tile;
            bestDistance = distance;
        }
        return nearest;
    }

    internal static bool CanStandClear(Farmer farmer, Point tile, Monster monster) => tile != monster.TilePoint
        && !StandingBox(farmer, tile).Intersects(monster.GetBoundingBox());

    internal static bool NeedsSeparation(Farmer farmer, Monster monster) => monster is LavaLurk or Duggy { IsInvisible: false }
        && farmer.GetBoundingBox().Intersects(monster.GetBoundingBox());

    private static Rectangle StandingBox(Farmer farmer, Point tile)
    {
        Rectangle box = farmer.GetBoundingBox();
        box.Offset(Navigation.TileCenter(tile) - farmer.StandingPixel);
        return box;
    }

    internal static LavaLurkApproach? FindLavaLurkApproach(GameLocation location, Farmer farmer, LavaLurk lurk, RouteMap routes,
        ModConfig config)
    {
        var melee = new List<MeleeWeapon>();
        var items = farmer.Items;
        for (int i = 0; i < items.Count; i++)
        {
            if (items[i] is MeleeWeapon { maxDamage.Value: > 0 } weapon)
                melee.Add(weapon);
        }

        Slingshot? slingshot = SlingshotCombat.FindLoadedWeapon(farmer, config.WeaponIds);
        if (melee.Count == 0 && slingshot is null)
            return null;

        const int lureRange = 14;
        const int meleeSearchRadius = 3;
        int attackRange = slingshot is null ? 2 : SlingshotCombat.MaxTargetDistance / ShotGeometry.TileSize + 1;
        int radius = Math.Max(lureRange, attackRange);
        Point center = lurk.TilePoint;
        var approaches = new List<(Point Tile, int Distance)>();
        for (int x = center.X - radius; x <= center.X + radius; x++)
        for (int y = center.Y - radius; y <= center.Y + radius; y++)
        {
            Point tile = new(x, y);
            if (routes.Distance(tile) is int distance && CanStandClear(farmer, tile, lurk))
                approaches.Add((tile, distance));
        }

        approaches.Sort(CompareApproachDistance);
        SlingshotCombat.NpcCollision[] npcs = slingshot is not null ? SlingshotCombat.SnapshotNpcCollisions(location) : [];
        Point standing = farmer.StandingPixel;
        for (int i = 0; i < approaches.Count; i++)
        {
            Point tile = approaches[i].Tile;
            if (CanSwingAt(tile) || (slingshot is not null && TileGap(tile) <= attackRange
                && SlingshotCombat.CanAimFrom(location, farmer, slingshot, lurk, Navigation.TileCenter(tile) - standing, npcs)))
                return new LavaLurkApproach(tile, null, null);
        }

        Point? shore = null;
        float bestShoreDistSq = float.PositiveInfinity;
        int bestShoreRouteDist = int.MaxValue;
        Vector2 lurkStanding = lurk.StandingPixel.ToVector2();
        HashSet<Point>? lavaPool = location is VolcanoDungeon volcano
            ? CollectConnectedLavaPool(volcano, center, maxRadius: 18)
            : null;
        for (int i = 0; i < approaches.Count; i++)
        {
            var (tile, distance) = approaches[i];
            if (TileGap(tile) > lureRange)
                continue;

            if (lavaPool is not null && !IsOpenLavaShoreline((VolcanoDungeon)location, tile, lavaPool))
                continue;

            float distSq = Vector2.DistanceSquared(Navigation.TileCenter(tile).ToVector2(), lurkStanding);
            if (distSq < bestShoreDistSq || (distSq == bestShoreDistSq && distance < bestShoreRouteDist))
            {
                bestShoreDistSq = distSq;
                bestShoreRouteDist = distance;
                shore = tile;
            }
        }

        if (shore is null)
            return null;
        if (melee.Count == 0)
            return new LavaLurkApproach(null, shore, null);

        var goals = new HashSet<Point>();
        for (int x = center.X - meleeSearchRadius; x <= center.X + meleeSearchRadius; x++)
        for (int y = center.Y - meleeSearchRadius; y <= center.Y + meleeSearchRadius; y++)
        {
            Point candidate = new(x, y);
            if (routes.Distance(candidate) is null
                && (lavaPool is null || lavaPool.Contains(candidate))
                && CanStandClear(farmer, candidate, lurk)
                && CanSwingAt(candidate))
                goals.Add(candidate);
        }
        return new LavaLurkApproach(null, shore, goals);

        bool CanSwingAt(Point tile)
        {
            if (melee.Count == 0 || TileGap(tile) > meleeSearchRadius
                || !MeleeGeometry.CanReachMonster(location, tile, lurk))
                return false;

            Rectangle box = StandingBox(farmer, tile);
            for (int i = 0; i < melee.Count; i++)
            {
                if (MeleeGeometry.CanSwingFrom(melee[i], box, lurk))
                    return true;
            }

            return false;
        }

        int TileGap(Point tile) => Math.Max(Math.Abs(tile.X - center.X), Math.Abs(tile.Y - center.Y));
    }

    private static HashSet<Point> CollectConnectedLavaPool(VolcanoDungeon volcano, Point origin, int maxRadius)
    {
        var pool = new HashSet<Point>();
        var back = volcano.Map?.GetLayer("Back");
        if (back is null)
            return pool;

        int w = back.LayerWidth;
        int h = back.LayerHeight;
        var queue = new Queue<Point>(64);

        void TrySeed(Point p)
        {
            if ((uint)p.X < (uint)w && (uint)p.Y < (uint)h
                && volcano.isWaterTile(p.X, p.Y) && pool.Add(p))
                queue.Enqueue(p);
        }

        TrySeed(origin);
        if (pool.Count == 0)
        {
            for (int dy = -1; dy <= 1; dy++)
            for (int dx = -1; dx <= 1; dx++)
            {
                if (dx != 0 || dy != 0)
                    TrySeed(new Point(origin.X + dx, origin.Y + dy));
            }
        }

        while (queue.Count > 0)
        {
            Point current = queue.Dequeue();
            for (int i = 0; i < Navigation.Directions.Length; i++)
            {
                Point next = current + Navigation.Directions[i];
                if ((uint)next.X >= (uint)w || (uint)next.Y >= (uint)h)
                    continue;
                if (Math.Abs(next.X - origin.X) > maxRadius || Math.Abs(next.Y - origin.Y) > maxRadius)
                    continue;
                if (volcano.isWaterTile(next.X, next.Y) && pool.Add(next))
                    queue.Enqueue(next);
            }
        }

        return pool;
    }

    private static bool IsOpenLavaShoreline(VolcanoDungeon volcano, Point tile, HashSet<Point> lavaPool)
    {
        if (lavaPool.Count == 0)
            return false;

        // Already standing on a cooled lava tile inside this pool.
        if (lavaPool.Contains(tile))
            return true;

        // Must directly border the connected lava pool with no solid wall tile between them.
        for (int i = 0; i < Navigation.Directions.Length; i++)
        {
            Point neighbor = tile + Navigation.Directions[i];
            if (lavaPool.Contains(neighbor) && !volcano.BlocksDamageLOS(neighbor.X, neighbor.Y))
                return true;
        }

        return false;
    }

    internal static bool CanDamageNow(Monster monster) => MeleeGeometry.CanDamageNow(monster);
}
