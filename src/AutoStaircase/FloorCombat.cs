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
    private const int LavaLurkNoProgressLimit = 900;
    private const int EngagementLimit = 1800;
    private const int MovementProgress = 32;

    internal sealed record LavaLurkApproach(Point? Attack, Point? Shore, HashSet<Point>? MeleeGoals);
    internal sealed record Pursuit(Monster Monster, Point Stand, LavaLurkApproach? LurkApproach);

    private int lowestHealth = target.Health;
    private int lowestShell = Survival.ShellHealth(target);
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

    public bool CanContinue(Point standing)
    {
        if (!Game1.shouldTimePass() || Game1.activeClickableMenu is not null)
            return true;

        int shell = Survival.ShellHealth(target);
        Point movement = standing - lastProgressPosition;
        if (target.Health < lowestHealth || shell < lowestShell
            || Math.Abs(movement.X) + Math.Abs(movement.Y) >= MovementProgress)
        {
            lowestHealth = Math.Min(lowestHealth, target.Health);
            lowestShell = Math.Min(lowestShell, shell);
            lastProgressPosition = standing;
            idleUpdates = 0;
        }

        return ++idleUpdates < (target is LavaLurk ? LavaLurkNoProgressLimit : NoProgressLimit)
            && ++updates < EngagementLimit;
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
        foreach (NPC npc in location.characters)
        {
            if (npc is not Monster { Health: > 0, IsMonster: true } monster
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

        if (tool is null || monster is Bug { isArmoredBug.Value: true } || Survival.HasClosedShell(monster))
            return null;
        Point center = monster.TilePoint;
        int radius = SlingshotCombat.MaxTargetDistance / ShotGeometry.TileSize + 1;
        Point? best = null;
        int bestDistance = int.MaxValue;
        for (int x = center.X - radius; x <= center.X + radius; x++)
        for (int y = center.Y - radius; y <= center.Y + radius; y++)
        {
            var tile = new Point(x, y);
            if (routes.Distance(tile) is not int distance || distance >= bestDistance
                || (monster is Duggy && !CanStandClear(farmer, tile, monster))
                || !SlingshotCombat.CanAimFrom(location, farmer, tool, monster, Navigation.TileCenter(tile) - farmer.StandingPixel))
                continue;

            best = tile;
            bestDistance = distance;
        }
        return best;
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
        foreach (NPC npc in location.characters)
        {
            if (npc is not Monster { Health: > 0, IsMonster: true } monster
                || (monster.IsInvisible && monster is not Duggy)
                || attempted.Contains(monster)
                || !weapons.CanDefeat(monster, canBombMummy))
                continue;

            if (FindApproach(location, farmer, monster, routes) is not Point stand || routes.Distance(stand) is not int distance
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

    private static bool HasMelee(Farmer farmer) => farmer.Items.Any(item => item is MeleeWeapon { maxDamage.Value: > 0 });

    private static Weapons ReadWeapons(Farmer farmer, ModConfig config)
    {
        bool hasMelee = HasMelee(farmer);
        return new Weapons(hasMelee, SlingshotCombat.FindLoadedWeapon(farmer, config.WeaponIds),
            hasMelee && farmer.Items.Any(item => item is MeleeWeapon { maxDamage.Value: > 0 } weapon
                && weapon.hasEnchantmentOfType<CrusaderEnchantment>()),
            hasMelee && Survival.HasBugKiller(farmer), farmer.Stamina > 2 && ToolSwing.AvailablePickaxe(farmer) is not null);
    }

    private readonly record struct Weapons(bool HasMelee, Slingshot? Slingshot, bool HasCrusader, bool HasBugKiller, bool CanBreakShell)
    {
        internal bool CanAttack => HasMelee || Slingshot is not null;

        internal bool CanDefeat(Monster monster, bool canBombMummy, bool finishDownedMummy = false) =>
            (monster is not Bug { isArmoredBug.Value: true } || HasBugKiller)
            && (monster is not Mummy mummy || (mummy.reviveTimer.Value > 0 ? finishDownedMummy && canBombMummy : HasCrusader || canBombMummy))
            && (!Survival.HasClosedShell(monster) || CanBreakShell && monster is not RockCrab { isStickBug.Value: true });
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

        if (Survival.HasClosedShell(monster))
            return null;

        Point? best = null;
        int bestDistance = int.MaxValue;
        for (int x = -1; x <= 1; x += 2)
        for (int y = -1; y <= 1; y += 2)
        {
            Point stand = tile + new Point(x, y);
            if (routes.Distance(stand) is not int distance || distance >= bestDistance
                || (needsClearStand && !CanStandClear(farmer, stand, monster))
                || !Survival.CanReachMonster(location, stand, monster))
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
        MeleeWeapon[] melee = farmer.Items.OfType<MeleeWeapon>().Where(weapon => weapon.maxDamage.Value > 0).ToArray();
        Slingshot? slingshot = SlingshotCombat.FindLoadedWeapon(farmer, config.WeaponIds);
        if (melee.Length == 0 && slingshot is null)
            return null;

        const int lureRange = 9;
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

        approaches.Sort((left, right) => left.Distance.CompareTo(right.Distance));
        foreach (var (tile, _) in approaches)
        {
            if (CanSwingAt(tile) || slingshot is not null && TileGap(tile) <= attackRange
                && SlingshotCombat.CanAimFrom(location, farmer, slingshot, lurk, Navigation.TileCenter(tile) - farmer.StandingPixel))
                return new LavaLurkApproach(tile, null, null);
        }

        Point? shore = approaches.Where(approach => TileGap(approach.Tile) <= lureRange)
            .OrderBy(approach => Vector2.DistanceSquared(Navigation.TileCenter(approach.Tile).ToVector2(),
                lurk.StandingPixel.ToVector2()))
            .ThenBy(approach => approach.Distance)
            .Select(approach => (Point?)approach.Tile).FirstOrDefault();

        if (shore is null)
            return null;
        if (melee.Length == 0)
            return new LavaLurkApproach(null, shore, null);

        const int meleeSearchRadius = 3;
        var goals = new HashSet<Point>();
        for (int x = center.X - meleeSearchRadius; x <= center.X + meleeSearchRadius; x++)
        for (int y = center.Y - meleeSearchRadius; y <= center.Y + meleeSearchRadius; y++)
        {
            Point candidate = new(x, y);
            if (routes.Distance(candidate) is null && CanStandClear(farmer, candidate, lurk) && CanSwingAt(candidate))
                goals.Add(candidate);
        }
        return new LavaLurkApproach(null, shore, goals);

        bool CanSwingAt(Point tile)
        {
            Rectangle box = StandingBox(farmer, tile);
            return melee.Any(weapon => Survival.CanSwingFrom(weapon, box, lurk));
        }

        int TileGap(Point tile) => Math.Max(Math.Abs(tile.X - center.X), Math.Abs(tile.Y - center.Y));
    }

    internal static bool CanDamageNow(Monster monster) =>
        monster is not LavaLurk { currentState.Value: LavaLurk.State.Submerged };
}
