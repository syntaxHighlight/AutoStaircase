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
    private readonly record struct StepNode(Point Tile, Rectangle Box, Rectangle InflatedBox, int Steps, int Turns,
        Point Direction, byte Edges);

    private static readonly List<Blast> BlastBuffer = [];
    private static readonly List<Enemy> EnemyBuffer = [];
    private static readonly Queue<StepNode> FrontierBuffer = new();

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

        try
        {
            Rectangle currentBox = farmer.GetBoundingBox();
            bool couldAvoidBlast = false;
            int totalAvoidableDamage = 0;
            double maxAvoidableFuse = 0;
            if (avoidBlastDamage)
            {
                int explosionCount = explosions.Count;
                for (int i = 0; i < explosionCount; i++)
                {
                    Mining.Pending pending = explosions[i];
                    double? fuse = pending.EvasionRemainingMilliseconds;
                    int damage = pending.PotentialDamage(farmer);
                    if (pending.HasDetonated || damage <= 0)
                        continue;

                    bool inside = pending.IntersectsDamage(currentBox);
                    if (inside && fuse is double remaining && remaining > TravelMarginMilliseconds)
                    {
                        couldAvoidBlast = true;
                        totalAvoidableDamage += damage;
                        if (remaining > maxAvoidableFuse)
                            maxAvoidableFuse = remaining;
                    }
                    BlastBuffer.Add(new Blast(pending, fuse, damage, inside));
                }
            }

            int currentClearance = int.MaxValue;
            var characters = location.characters;
            int characterCount = characters.Count;
            for (int i = 0; i < characterCount; i++)
            {
                NPC npc = characters[i];
                if (npc is not Monster { Health: > 0, IsInvisible: false, IsMonster: true } monster
                    || (monster is Mummy mummy && mummy.reviveTimer.Value > 0))
                    continue;

                Rectangle box = monster.GetBoundingBox();
                bool dealsContactDamage = monster.DamageToFarmer > 0;
                EnemyBuffer.Add(new Enemy(box, dealsContactDamage));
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
            if (!routes.TryGetEdges(origin, out byte originEdges))
                return null;

            Point standing = farmer.StandingPixel;
            Point alignment = Navigation.TileCenter(origin) - standing;
            Rectangle centeredBox = currentBox;
            centeredBox.Offset(alignment);
            Rectangle originInflated = centeredBox;
            originInflated.Inflate(Navigation.CenterTolerance, Navigation.CenterTolerance);
            int initialTravel = Math.Abs(alignment.X) + Math.Abs(alignment.Y);
            int maxSteps = couldAvoidBlast ? MaximumSteps : 1;
            int minimumClearance = Math.Min(currentClearance, NearbyThreatPixels + 1);

            Point? bestTile = null;
            (int Damage, int Shorter, int Clearance, int FewerTurns) best = default;

            FrontierBuffer.Enqueue(new StepNode(origin, currentBox, originInflated, Steps: 0, Turns: 0,
                Direction: Point.Zero, originEdges));
            while (FrontierBuffer.TryDequeue(out StepNode current))
            {
                int nextSteps = current.Steps + 1;
                if (bestTile is not null && best.Damage == totalAvoidableDamage && nextSteps > -best.Shorter)
                    break;

                double eta = (nextSteps * ShotGeometry.TileSize + initialTravel) / pixelsPerMillisecond + TravelMarginMilliseconds;
                bool canAvoidAnyBlastAtStep = couldAvoidBlast && eta < maxAvoidableFuse;
                if (nextSteps > 1 && !canAvoidAnyBlastAtStep)
                    break;

                for (int i = 0; i < Navigation.Directions.Length; i++)
                {
                    if (!RouteMap.HasEdge(current.Edges, i))
                        continue;

                    Point direction = Navigation.Directions[i];
                    Point next = current.Tile + direction;
                    // Follow RouteMap's shortest-path tree so Navigation.Move walks the exact validated steps.
                    if (!routes.TryGetNode(next, out int distance, out Point previous, out byte nextEdges)
                        || distance != nextSteps || previous != current.Tile)
                        continue;

                    Point delta = Navigation.TileCenter(next) - standing;
                    Rectangle nextBox = currentBox;
                    nextBox.Offset(delta);
                    Rectangle nextInflated = nextBox;
                    nextInflated.Inflate(Navigation.CenterTolerance, Navigation.CenterTolerance);

                    Rectangle stepSwept = current.Steps == 0
                        ? Rectangle.Union(Rectangle.Union(currentBox, centeredBox), nextInflated)
                        : Rectangle.Union(current.InflatedBox, nextInflated);

                    if (permitsMove is not null && !permitsMove(current.Box, nextInflated, stepSwept))
                        continue;

                    if (EntersUnexposedBlast(BlastBuffer, stepSwept))
                        continue;

                    int? clearance = StepClearance(EnemyBuffer, currentBox, allowCurrentOverlap: current.Steps == 0,
                        nextInflated, stepSwept);
                    if (clearance is not int safeClearance)
                        continue;

                    int avoided = canAvoidAnyBlastAtStep ? ExposedDamageAvoided(BlastBuffer, nextInflated, eta) : 0;
                    int nextTurns = current.Steps > 0 && current.Direction != direction ? current.Turns + 1 : current.Turns;

                    if (safeClearance >= minimumClearance
                        && (avoided > 0 || (!requireDamageAvoided && nextSteps == 1 && closeToEnemy
                            && safeClearance - currentClearance >= MinimumEnemyClearanceGain)))
                    {
                        var score = (avoided, -nextSteps, safeClearance, -nextTurns);
                        if (bestTile is null || score.CompareTo(best) > 0)
                        {
                            best = score;
                            bestTile = next;
                        }
                    }

                    if (nextSteps < maxSteps && canAvoidAnyBlastAtStep)
                    {
                        double furtherEta = ((nextSteps + 1) * ShotGeometry.TileSize + initialTravel) / pixelsPerMillisecond
                            + TravelMarginMilliseconds;
                        if (furtherEta < maxAvoidableFuse)
                            FrontierBuffer.Enqueue(new StepNode(next, nextBox, nextInflated, nextSteps, nextTurns,
                                direction, nextEdges));
                    }
                }
            }

            return bestTile;
        }
        finally
        {
            BlastBuffer.Clear();
            EnemyBuffer.Clear();
            FrontierBuffer.Clear();
        }
    }

    private static bool EntersUnexposedBlast(List<Blast> blasts, Rectangle swept)
    {
        for (int i = 0; i < blasts.Count; i++)
        {
            Blast blast = blasts[i];
            if (!blast.Exposed && blast.Explosion.IntersectsDamage(swept))
                return true;
        }

        return false;
    }

    private static int ExposedDamageAvoided(List<Blast> blasts, Rectangle destination, double eta)
    {
        int avoided = 0;
        for (int i = 0; i < blasts.Count; i++)
        {
            Blast blast = blasts[i];
            if (blast.Exposed && blast.Fuse is double fuse && eta < fuse && !blast.Explosion.IntersectsDamage(destination))
                avoided += blast.Damage;
        }

        return avoided;
    }

    private static int? StepClearance(List<Enemy> enemies, Rectangle current, bool allowCurrentOverlap,
        Rectangle destination, Rectangle swept)
    {
        int closest = int.MaxValue;
        for (int i = 0; i < enemies.Count; i++)
        {
            Enemy enemy = enemies[i];
            if (enemy.Box.Intersects(destination)
                || (!(allowCurrentOverlap && enemy.Box.Intersects(current)) && enemy.Box.Intersects(swept)))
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
