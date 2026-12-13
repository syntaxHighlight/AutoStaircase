using System;
using System.Collections.Generic;
using Microsoft.Xna.Framework;
using StardewValley;
using StardewValley.Locations;
using StardewValley.Monsters;
using StardewValley.Projectiles;

namespace AutoStaircase;

internal sealed class ProjectileDefense
{
    private const int Lookahead = 28;
    private const int BreathRange = 256;

    private readonly record struct Flight(Projectile? Projectile, Vector2 Direction, Rectangle[] Boxes);
    private readonly List<Flight> flights = [];
    private readonly List<Rectangle[]> boxPool = [];
    private int usedBoxes;
    private Rectangle playerBox;
    private float pixelsPerUpdate;

    internal ProjectileDefense() { }

    internal ProjectileDefense(GameLocation location, Farmer farmer) => Observe(location, farmer);

    internal void Observe(GameLocation location, Farmer farmer)
    {
        flights.Clear();
        usedBoxes = 0;
        playerBox = farmer.GetBoundingBox();
        float speed = farmer.getMovementSpeed();
        if (farmer.movementDirections.Count > 1)
            speed /= 0.707f;
        pixelsPerUpdate = speed * 0.75f;
        if (Game1.isTimePaused)
            return;

        int milliseconds = (int)Math.Clamp(Game1.currentGameTime.ElapsedGameTime.TotalMilliseconds, 16d, 33d);
        foreach (Projectile shot in location.projectiles)
        {
            if (shot.destroyMe || shot.damagesMonsters.Value || shot.ignoreCharacterCollisions.Value)
                continue;

            Character? owner = shot.theOneWhoFiredMe.Get(location);
            if (owner is Farmer)
                continue;

            if (shot is BasicProjectile || shot is DebuffingProjectile)
            {
                var velocity = new Vector2(shot.xVelocity.Value, shot.yVelocity.Value);
                float limit = shot is BasicProjectile ? shot.maxVelocity.Value : -1;
                int grace = shot.ignoreTravelGracePeriod.Value ? 0 : Projectile.travelTimeBeforeCollisionPossible - shot.travelTime;
                float range = shot.maxTravelDistance.Value >= 0 ? shot.maxTravelDistance.Value - shot.travelDistance : float.PositiveInfinity;
                Trace(shot, location, shot.getBoundingBox(), shot.position.Value, velocity, shot.acceleration.Value, limit,
                    range, grace, milliseconds, shot.IgnoreLocationCollision, owner);
            }
        }

        var characters = location.characters;
        for (int i = 0; i < characters.Count; i++)
        {
            if (characters[i] is not DinoMonster dino)
                continue;

            foreach (DinoMonster.BreathProjectile breath in dino.projectiles)
            {
                if (!breath.active.Value)
                    continue;

                float range = BreathRange - Vector2.Distance(breath.position.Value, breath.startPosition.Value);
                Trace(null, location, breath.GetBoundingBox(), breath.position.Value, breath.velocity.Value, Vector2.Zero,
                    -1, range, 0, milliseconds, ignoresWalls: false, dino);
            }
        }
    }

    private Rectangle[] RentBoxes()
    {
        Rectangle[] array;
        if (usedBoxes < boxPool.Count)
        {
            array = boxPool[usedBoxes];
            Array.Clear(array);
        }
        else
        {
            array = new Rectangle[Lookahead];
            boxPool.Add(array);
        }

        usedBoxes++;
        return array;
    }

    private void Trace(Projectile? shot, GameLocation location, Rectangle box, Vector2 start, Vector2 velocity,
        Vector2 acceleration, float speedLimit, float range, int grace, int milliseconds, bool ignoresWalls, Character? owner)
    {
        if (velocity == Vector2.Zero && acceleration == Vector2.Zero
            && !box.Intersects(playerBox) && shot is not DebuffingProjectile { wavyMotion.Value: true })
            return;

        Rectangle envelope = playerBox;
        int possibleTravel = (int)Math.Ceiling(pixelsPerUpdate * Lookahead) + Navigation.CenterTolerance;
        envelope.Inflate(possibleTravel, possibleTravel);
        bool wavy = shot is DebuffingProjectile { wavyMotion.Value: true };
        float scaleGrowth = shot is null ? 0 : Math.Max(0, shot.scaleGrow.Value * shot.boundingBoxWidth.Value / 2f);
        Vector2 accelerationMagnitude = new(Math.Abs(acceleration.X), Math.Abs(acceleration.Y));
        Vector2 reach = (accelerationMagnitude * Lookahead + new Vector2(scaleGrowth + (wavy ? 8 : 0))) * Lookahead;
        Vector2 end = velocity * Lookahead;
        if (box.Right + Math.Max(0, end.X) + reach.X <= envelope.Left
            || box.Left + Math.Min(0, end.X) - reach.X >= envelope.Right
            || box.Bottom + Math.Max(0, end.Y) + reach.Y <= envelope.Top
            || box.Top + Math.Min(0, end.Y) - reach.Y >= envelope.Bottom)
            return;

        Rectangle[]? boxes = null;
        Vector2 position = start;
        Vector2 initialMotion = velocity == Vector2.Zero ? acceleration : velocity;
        for (int tick = 1; tick <= Lookahead; tick++)
        {
            Vector2 accelerated = velocity + acceleration;
            if (speedLimit < 0 || accelerated.LengthSquared() < speedLimit * speedLimit)
                velocity = accelerated;

            Vector2 step = velocity;
            if (wavy)
            {
                double angle = Game1.currentGameTime.TotalGameTime.Add(TimeSpan.FromMilliseconds(tick * milliseconds)).Milliseconds
                    * Math.PI / 128;
                step += new Vector2((float)Math.Sin(angle), (float)Math.Cos(angle)) * 8f;
            }
            position += step;
            range -= step.Length();
            if (range <= 0)
                break;
            if (grace >= 0 && tick * milliseconds <= grace)
                continue;

            Rectangle projected = box;
            projected.Offset((int)position.X - (int)start.X, (int)position.Y - (int)start.Y);
            int growth = (int)Math.Ceiling(scaleGrowth * tick);
            projected.Inflate(growth, growth);

            if (projected.Intersects(envelope))
            {
                boxes ??= RentBoxes();
                boxes[tick - 1] = projected;
            }

            // The original update tests the farmer before terrain and walls. Stop forecasting
            // through the first impact. A reflected shot is considered on its next native update.
            if (!location.isTileOnMap(position / 64f) || (!ignoresWalls
                && CollidesWithMap(location, projected, owner))
                || Navigation.HasImpassableBorderTerrain(location, projected))
                break;
        }

        if (boxes is not null)
            flights.Add(new Flight(shot, initialMotion, boxes));
    }

    private static bool CollidesWithMap(GameLocation location, Rectangle box, Character? owner)
    {
        // VolcanoDungeon drops skipCollisionEffects. A controlled NPC can open an action door
        // during the native collision check, so forecast the terrain with no mover in that case.
        bool omitMover = location is VolcanoDungeon && owner is not Farmer && owner?.controller is not null;
        return location.isCollidingPosition(box, Game1.viewport, isFarmer: false, 0, glider: true,
            omitMover ? null : owner, pathfinding: false, projectile: true, ignoreCharacterRequirement: omitMover,
            skipCollisionEffects: true);
    }

    internal bool HasThreats => flights.Count > 0;

    internal int FirstHit8Way(Rectangle startBox, Vector2 velocityPerTick, int maxTick = 24)
    {
        int limit = Math.Clamp(maxTick, 0, Lookahead);
        if (limit == 0 || flights.Count == 0 || startBox.IsEmpty)
            return 0;

        int earliest = 0;
        for (int i = 0; i < flights.Count; i++)
        {
            Rectangle[] boxes = flights[i].Boxes;
            int count = Math.Min(limit, boxes.Length);
            int upper = earliest > 0 ? Math.Min(count, earliest - 1) : count;
            for (int tick = 1; tick <= upper; tick++)
            {
                Rectangle danger = boxes[tick - 1];
                if (danger.IsEmpty)
                    continue;

                Rectangle moved = startBox;
                moved.Offset(
                    (int)MathF.Round(velocityPerTick.X * tick),
                    (int)MathF.Round(velocityPerTick.Y * tick));
                if (danger.Intersects(moved))
                {
                    earliest = tick;
                    break;
                }
            }

            if (earliest == 1)
                return 1;
        }

        return earliest;
    }

    internal bool IsDangerousAt(Rectangle box, int maxTick = 22)
    {
        int limit = Math.Clamp(maxTick, 0, Lookahead);
        if (limit == 0 || flights.Count == 0 || box.IsEmpty)
            return false;

        for (int i = 0; i < flights.Count; i++)
        {
            Rectangle[] boxes = flights[i].Boxes;
            int count = Math.Min(limit, boxes.Length);
            for (int tickIndex = 0; tickIndex < count; tickIndex++)
            {
                Rectangle danger = boxes[tickIndex];
                if (!danger.IsEmpty && danger.Intersects(box))
                    return true;
            }
        }

        return false;
    }

    internal void CopyUpcomingDangerBoxes(List<Rectangle> target, int maxTick = 22)
    {
        target.Clear();
        int limit = Math.Clamp(maxTick, 0, Lookahead);
        if (limit == 0 || flights.Count == 0)
            return;

        for (int i = 0; i < flights.Count; i++)
        {
            Rectangle[] boxes = flights[i].Boxes;
            int count = Math.Min(limit, boxes.Length);
            for (int tickIndex = 0; tickIndex < count; tickIndex++)
            {
                Rectangle danger = boxes[tickIndex];
                if (!danger.IsEmpty)
                    target.Add(danger);
            }
        }
    }

    internal int CopyUpcomingDangerBoxes(Span<Rectangle> target, int maxTick = 22)
    {
        int limit = Math.Clamp(maxTick, 0, Lookahead);
        if (limit == 0 || flights.Count == 0 || target.IsEmpty)
            return 0;

        int written = 0;
        for (int i = 0; i < flights.Count; i++)
        {
            Rectangle[] boxes = flights[i].Boxes;
            int count = Math.Min(limit, boxes.Length);
            for (int tickIndex = 0; tickIndex < count; tickIndex++)
            {
                Rectangle danger = boxes[tickIndex];
                if (danger.IsEmpty)
                    continue;

                target[written++] = danger;
                if (written == target.Length)
                    return written;
            }
        }

        return written;
    }

    internal bool Hits(Point motion) => IncomingDirection(motion).HasValue;

    internal Vector2? IncomingDirection(Point motion)
    {
        int earliest = Lookahead + 1;
        Vector2? direction = null;
        for (int i = 0; i < flights.Count; i++)
        {
            Flight flight = flights[i];
            int? hit = FirstHit(flight, motion);
            if (hit is int tick && tick < earliest)
            {
                earliest = tick;
                direction = flight.Direction;
            }
        }

        return direction;
    }

    private int? FirstHit(Flight flight, Point motion)
    {
        Rectangle[] boxes = flight.Boxes;
        for (int index = 0; index < boxes.Length; index++)
        {
            if (boxes[index].IsEmpty)
                continue;

            Rectangle projected = playerBox;
            float travel = pixelsPerUpdate * index;
            Point offset = new(Math.Sign(motion.X) * (int)Math.Min(travel, Math.Abs(motion.X)),
                Math.Sign(motion.Y) * (int)Math.Min(travel, Math.Abs(motion.Y)));
            // AutoStaircase presses one cardinal movement at a time.
            if (Math.Abs(motion.X) >= Math.Abs(motion.Y))
                offset.Y = 0;
            else
                offset.X = 0;

            projected.Offset(offset);
            if (boxes[index].Intersects(projected))
                return index + 1;
        }

        return null;
    }

    internal bool HasImminentParryableHit(int maxTick, out Vector2 incomingDirection)
    {
        int limit = Math.Clamp(maxTick, 1, Lookahead);
        int earliest = limit + 1;
        incomingDirection = Vector2.Zero;
        for (int i = 0; i < flights.Count; i++)
        {
            Flight flight = flights[i];
            if (flight.Projectile is not BasicProjectile { damageToFarmer.Value: > 0 })
                continue;

            if (FirstHit(flight, Point.Zero) is int tick && tick < earliest)
            {
                earliest = tick;
                incomingDirection = flight.Direction;
            }
        }

        return earliest <= limit;
    }

    internal bool CanIntercept(GameLocation location, Rectangle swipe, int swingLockTicks = 10)
    {
        bool intercepts = false;
        for (int i = 0; i < flights.Count; i++)
        {
            Flight flight = flights[i];
            if (FirstHit(flight, Point.Zero) is not int hitTick)
                continue;

            // Ordinary swings use behaviorOnCollisionWithOther. For BasicProjectile this
            // destroys an object-colliding shot immediately (destroyMe = true), and custom
            // impact callbacks may be unsafe. Match both current box and next-tick box so
            // fast 7-8 px/tick fireballs do not slip past the 1-tick swipe window.
            bool covered = flight.Projectile is BasicProjectile
            {
                ignoreMeleeAttacks.Value: false,
                ignoreObjectCollisions.Value: false,
                collisionBehavior: null
            } shot && (swipe.Intersects(shot.getBoundingBox())
                || (flight.Boxes.Length > 0 && !flight.Boxes[0].IsEmpty && swipe.Intersects(flight.Boxes[0])));

            if (covered)
            {
                intercepts = true;
            }
            else if (hitTick <= swingLockTicks)
            {
                // Another un-intercepted threat would strike during this swing's lock window.
                return false;
            }
        }
        if (!intercepts)
            return false;

        // A native swing also hits other projectiles in its rectangle without checking sides.
        foreach (Projectile shot in location.projectiles)
        {
            if (shot.destroyMe || shot.ignoreMeleeAttacks.Value || !swipe.Intersects(shot.getBoundingBox()))
                continue;

            if (shot.itemId.Value == "(O)441"
                || shot is BasicProjectile { collisionBehavior: not null }
                || shot.damagesMonsters.Value
                || shot.theOneWhoFiredMe.Get(location) is Farmer)
                return false;
        }

        return true;
    }
}
