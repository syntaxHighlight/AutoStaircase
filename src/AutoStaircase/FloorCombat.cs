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
    private const int EngagementLimit = 1800;
    private const int MovementProgress = 32;

    private int lowestHealth = target.Health;
    private int lowestShell = Survival.ShellHealth(target);
    private int idleUpdates;
    private int updates;
    private Point lastProgressPosition = standingPixel;

    public Monster Target => target;
    public Point TargetTile { get; set; } = target.TilePoint;
    public bool HasApproach { get; set; } = true;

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

        return ++idleUpdates < NoProgressLimit && ++updates < EngagementLimit;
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
        bool canBreakShell = farmer.Stamina > 2 && PickaxeSwing.AvailableTool(farmer) is not null;
        (Monster Monster, Point Stand)? best = null;
        int maxDistance = infested ? int.MaxValue : NearbySearchDistance;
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

            best = (monster, stand);
            maxDistance = distance - 1;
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

    internal static Point? FindLavaLurkApproach(GameLocation location, Farmer farmer, LavaLurk lurk, RouteMap routes,
        ModConfig config)
    {
        MeleeWeapon[] melee = farmer.Items.OfType<MeleeWeapon>().Where(weapon => weapon.maxDamage.Value > 0).ToArray();
        Slingshot? slingshot = SlingshotCombat.FindLoadedWeapon(farmer, config.WeaponIds);
        if (melee.Length == 0 && slingshot is null)
            return null;

        int radius = slingshot is null ? 2 : SlingshotCombat.MaxTargetDistance / ShotGeometry.TileSize + 1;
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
        foreach (var (tile, _) in approaches.OrderBy(approach => approach.Distance))
        {
            Point offset = Navigation.TileCenter(tile) - farmer.StandingPixel;
            Rectangle standingBox = box;
            standingBox.Offset(offset);
            if (melee.Any(weapon => Survival.CanSwingFrom(weapon, standingBox, lurk))
                || slingshot is not null && SlingshotCombat.CanAimFrom(location, farmer, slingshot, lurk, offset))
                return tile;
        }

        return null;
    }

    internal static bool CanDamageNow(Monster monster) =>
        monster is not LavaLurk { currentState.Value: LavaLurk.State.Submerged };
}
