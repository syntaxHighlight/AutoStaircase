using Microsoft.Xna.Framework;
using StardewValley;
using StardewValley.Enchantments;
using StardewValley.Monsters;
using StardewValley.Tools;

namespace AutoStaircase;

internal sealed class FloorCombat(Monster target, Point standingPixel)
{
    private const int NearbySearchDistance = 8;
    private const int NoProgressLimit = 420;
    private const int LavaLurkNoProgressLimit = 900;
    private const int EngagementLimit = 1800;
    private const int MovementProgress = 32;

    internal sealed record LavaLurkApproach(Point? Attack, Point? Shore, HashSet<Point>? MeleeGoals);

    private int lowestHealth = target.Health;
    private int lowestShell = Survival.ShellHealth(target);
    private int idleUpdates;
    private int updates;
    private Point lastProgressPosition = standingPixel;

    public Monster Target => target;
    public Point TargetTile { get; set; } = target.TilePoint;
    public bool HasApproach { get; set; } = true;
    public int WaterCasts { get; set; }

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

    internal static (Monster Monster, Point Stand)? FindSpecialSlime(GameLocation location, Farmer farmer, Func<RouteMap> getRoutes,
        ModConfig config, HashSet<Monster> attempted)
    {
        (Monster Monster, Point Stand)? best = null;
        var bestScore = (Priority: 0, Distance: int.MinValue);
        RouteMap? routes = null;
        foreach (NPC npc in location.characters)
        {
            if (npc is not Monster { Health: > 0, IsMonster: true, IsInvisible: false } monster || attempted.Contains(monster))
                continue;

            int priority = SpecialSlimePriority(monster);
            if (priority == 0 || priority < bestScore.Priority)
                continue;
            routes ??= getRoutes();
            if (FindSpecialSlimeApproach(location, farmer, monster, routes, config) is not Point stand)
                continue;

            var score = (priority, -routes.Distance(stand)!.Value);
            if (score.CompareTo(bestScore) > 0)
            {
                best = (monster, stand);
                bestScore = score;
            }
        }
        return best;
    }

    internal static Point? FindSpecialSlimeApproach(GameLocation location, Farmer farmer, Monster monster,
        RouteMap routes, ModConfig config)
    {
        if (farmer.Items.OfType<MeleeWeapon>().Any(weapon => weapon.maxDamage.Value > 0)
            && FindApproach(location, monster, routes) is Point melee)
            return melee;

        if (SlingshotCombat.FindLoadedWeapon(farmer, config.WeaponIds) is not { } tool)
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
        bool hasMelee = farmer.Items.Any(item => item is MeleeWeapon weapon && weapon.maxDamage.Value > 0);
        bool hasSlingshot = SlingshotCombat.FindLoadedWeapon(farmer, config.WeaponIds) is not null;
        if (!hasMelee && !hasSlingshot)
            return null;

        bool hasCrusader = hasMelee && farmer.Items.Any(item => item is MeleeWeapon weapon && weapon.maxDamage.Value > 0
            && weapon.hasEnchantmentOfType<CrusaderEnchantment>());
        bool hasBugKiller = hasMelee && Survival.HasBugKiller(farmer);
        bool canBreakShell = farmer.Stamina > 2 && ToolSwing.AvailablePickaxe(farmer) is not null;
        (Monster Monster, Point Stand)? best = null;
        int maxDistance = infested ? int.MaxValue : NearbySearchDistance;
        var bestScore = (Priority: -1, Distance: int.MinValue);
        foreach (NPC npc in location.characters)
        {
            if (npc is not Monster { Health: > 0, IsMonster: true, IsInvisible: false } monster
                || attempted.Contains(monster)
                || (monster is Bug { isArmoredBug.Value: true } && !hasBugKiller)
                || (monster is Mummy mummy && (mummy.reviveTimer.Value > 0 || (!hasCrusader && !canBombMummy)))
                || (Survival.HasClosedShell(monster) && (!canBreakShell || monster is RockCrab { isStickBug.Value: true })))
                continue;

            if (FindApproach(location, monster, routes) is not Point stand || routes.Distance(stand) is not int distance
                || distance > maxDistance)
                continue;

            var score = (config.PrioritizeSpecialSlimes ? SpecialSlimePriority(monster) : 0, -distance);
            if (score.CompareTo(bestScore) > 0)
            {
                best = (monster, stand);
                bestScore = score;
            }
        }

        return best;
    }

    public static Point? FindApproach(GameLocation location, Monster monster, RouteMap routes)
    {
        Point tile = monster.TilePoint;
        if (routes.Origin == tile && routes.Distance(tile) == 0)
            return tile;

        if (routes.NearestAdjacent(tile) is Point adjacent)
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
                || !Survival.CanReachMonster(location, stand, monster))
                continue;

            best = stand;
            bestDistance = distance;
        }

        return best;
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
            if (routes.Distance(tile) is int distance)
                approaches.Add((tile, distance));
        }

        Rectangle box = farmer.GetBoundingBox();
        approaches.Sort((left, right) => left.Distance.CompareTo(right.Distance));
        foreach (var (tile, _) in approaches)
        {
            if (CanSwingAt(tile, out _) || slingshot is not null && TileGap(tile) <= attackRange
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
        Rectangle lurkBox = lurk.GetBoundingBox();
        var goals = new HashSet<Point>();
        for (int x = center.X - meleeSearchRadius; x <= center.X + meleeSearchRadius; x++)
        for (int y = center.Y - meleeSearchRadius; y <= center.Y + meleeSearchRadius; y++)
        {
            Point candidate = new(x, y);
            if (routes.Distance(candidate) is null && CanSwingAt(candidate, out Rectangle standingBox)
                && !standingBox.Intersects(lurkBox))
                goals.Add(candidate);
        }
        return new LavaLurkApproach(null, shore, goals);

        bool CanSwingAt(Point tile, out Rectangle standingBox)
        {
            Rectangle shifted = box;
            shifted.Offset(Navigation.TileCenter(tile) - farmer.StandingPixel);
            standingBox = shifted;
            return melee.Any(weapon => Survival.CanSwingFrom(weapon, shifted, lurk));
        }

        int TileGap(Point tile) => Math.Max(Math.Abs(tile.X - center.X), Math.Abs(tile.Y - center.Y));
    }

    internal static bool CanDamageNow(Monster monster) =>
        monster is not LavaLurk { currentState.Value: LavaLurk.State.Submerged };
}
