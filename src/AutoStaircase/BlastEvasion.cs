using System;
using System.Collections.Generic;
using Microsoft.Xna.Framework;
using StardewValley;
using StardewValley.Monsters;

namespace AutoStaircase;

internal static class BlastEvasion
{
    private const int MaximumSteps = 8;
    private const int NearbyThreatPixels = 24;
    private const int MinimumEnemyClearanceGain = 12;
    private const int TravelMarginMilliseconds = 180;

    private readonly record struct Blast(Mining.Pending Explosion, double? Fuse, int Damage, bool Exposed);
    private readonly record struct Enemy(Rectangle Box, bool DealsContactDamage);

    public static Point? Find(GameLocation location, Farmer farmer, RouteMap routes, IReadOnlyList<Mining.Pending> explosions,
        Func<Rectangle, Rectangle, Rectangle, bool>? permitsMove = null, bool requireDamageAvoided = false,
        bool avoidBlastDamage = true)
    {
        if (!farmer.CanMove || farmer.UsingTool || farmer.isEating || farmer.hasBuff(Buff.frozen))
            return null;

        // Native cardinal speed, with headroom for input alignment and the next movement update.
        double pixelsPerMillisecond = (farmer.speed + farmer.addedSpeed + farmer.temporarySpeedBuff) * 0.066 * 0.75;
        if (pixelsPerMillisecond <= 0)
            return null;

        Rectangle currentBox = farmer.GetBoundingBox();
        List<Blast> blasts = [];
        bool couldAvoidBlast = false;
        if (avoidBlastDamage)
        {
            foreach (Mining.Pending pending in explosions)
            {
                double? fuse = pending.EvasionRemainingMilliseconds;
                int damage = pending.PotentialDamage(farmer);
                if (pending.HasDetonated || damage <= 0)
                    continue;

                bool inside = pending.IntersectsDamage(currentBox);
                couldAvoidBlast |= inside && fuse is > TravelMarginMilliseconds;
                blasts.Add(new Blast(pending, fuse, damage, inside));
            }
        }

        List<Enemy> enemies = [];
        int currentClearance = int.MaxValue;
        foreach (NPC npc in location.characters)
        {
            if (npc is not Monster { Health: > 0, IsInvisible: false, IsMonster: true } monster
                || (monster is Mummy mummy && mummy.reviveTimer.Value > 0))
                continue;

            Rectangle box = monster.GetBoundingBox();
            bool dealsContactDamage = monster.DamageToFarmer > 0;
            enemies.Add(new Enemy(box, dealsContactDamage));
            if (dealsContactDamage)
            {
                int clearance = monster.OverlapsFarmerForDamage(farmer) ? 0 : Clearance(box, currentBox);
                currentClearance = Math.Min(currentClearance, clearance);
            }
        }

        bool closeToEnemy = currentClearance <= NearbyThreatPixels;
        if (!couldAvoidBlast && !closeToEnemy)
            return null;

        Point origin = routes.Origin;
        Point standing = farmer.StandingPixel;
        Point alignment = Navigation.TileCenter(origin) - standing;
        Rectangle centeredBox = currentBox;
        centeredBox.Offset(alignment);
        int initialTravel = Math.Abs(alignment.X) + Math.Abs(alignment.Y);
        int maxSteps = couldAvoidBlast ? MaximumSteps : 1;
        Point? bestTile = null;
        (int Damage, int Shorter, int Clearance) best = default;
        foreach (Point direction in Navigation.Directions)
        {
            for (int steps = 1; steps <= maxSteps; steps++)
            {
                Point tile = origin + direction * new Point(steps);
                // An equally short cardinal route is unique, so the swept box matches the route we will walk.
                if (routes.Distance(tile) != steps)
                    break;

                Point delta = Navigation.TileCenter(tile) - standing;
                Rectangle destination = currentBox;
                destination.Offset(delta);
                destination.Inflate(Navigation.CenterTolerance, Navigation.CenterTolerance);
                Rectangle swept = Rectangle.Union(Rectangle.Union(currentBox, centeredBox), destination);
                if (permitsMove is not null && !permitsMove(currentBox, destination, swept))
                    continue;
                double eta = (steps * ShotGeometry.TileSize + initialTravel) / pixelsPerMillisecond + TravelMarginMilliseconds;

                int? damageAvoided = DamageAvoided(blasts, destination, swept, eta);
                if (damageAvoided is not int avoided)
                    continue;

                int? clearance = DestinationClearance(enemies, currentBox, destination, swept);
                if (clearance is not int safeClearance || safeClearance < Math.Min(currentClearance, NearbyThreatPixels + 1))
                    continue;

                if (avoided == 0 && (requireDamageAvoided || steps > 1 || !closeToEnemy
                    || safeClearance - currentClearance < MinimumEnemyClearanceGain))
                    continue;

                var score = (avoided, -steps, safeClearance);
                if (bestTile is null || score.CompareTo(best) > 0)
                {
                    best = score;
                    bestTile = tile;
                }
            }
        }

        return bestTile;
    }

    private static int? DamageAvoided(List<Blast> blasts, Rectangle destination, Rectangle swept, double eta)
    {
        int avoided = 0;
        foreach (Blast blast in blasts)
        {
            if (blast.Exposed)
            {
                if (blast.Fuse is double fuse && eta < fuse && !blast.Explosion.IntersectsDamage(destination))
                    avoided += blast.Damage;
            }
            else if (blast.Explosion.IntersectsDamage(swept))
            {
                return null;
            }
        }

        return avoided;
    }

    private static int? DestinationClearance(List<Enemy> enemies, Rectangle current, Rectangle destination, Rectangle swept)
    {
        int closest = int.MaxValue;
        foreach (Enemy enemy in enemies)
        {
            if (enemy.Box.Intersects(destination) || (!enemy.Box.Intersects(current) && enemy.Box.Intersects(swept)))
                return null;

            if (enemy.DealsContactDamage)
                closest = Math.Min(closest, Clearance(enemy.Box, destination));
        }

        return closest;
    }

    private static int Clearance(Rectangle first, Rectangle second)
    {
        int horizontal = Math.Max(first.Left - second.Right, second.Left - first.Right);
        int vertical = Math.Max(first.Top - second.Bottom, second.Top - first.Bottom);
        return Math.Max(0, Math.Max(horizontal, vertical));
    }
}
