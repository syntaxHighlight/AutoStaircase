using Microsoft.Xna.Framework;
using StardewValley;
using StardewValley.Locations;
using StardewValley.Monsters;
using StardewValley.Projectiles;

namespace AutoStaircase;

internal sealed class ProjectileDefense
{
    private const int Lookahead = 18;
    private const int BreathRange = 256;

    private readonly record struct Flight(Projectile? Projectile, Vector2 Direction, Rectangle[] Boxes);
    private readonly List<Flight> flights = [];
    private readonly Rectangle playerBox;
    private readonly float pixelsPerUpdate;

    internal ProjectileDefense(GameLocation location, Farmer farmer)
    {
        playerBox = farmer.GetBoundingBox();
        pixelsPerUpdate = farmer.getMovementSpeed() * 0.75f;
        if (Game1.isTimePaused)
            return;

        int milliseconds = Math.Max(1, Game1.currentGameTime.ElapsedGameTime.Milliseconds);
        foreach (Projectile shot in location.projectiles)
        {
            if (shot.destroyMe || shot.damagesMonsters.Value || shot.ignoreCharacterCollisions.Value
                || shot.theOneWhoFiredMe.Get(location) is Farmer)
                continue;

            if (shot is BasicProjectile || shot is DebuffingProjectile)
            {
                var velocity = new Vector2(shot.xVelocity.Value, shot.yVelocity.Value);
                float limit = shot is BasicProjectile ? shot.maxVelocity.Value : -1;
                int grace = shot.ignoreTravelGracePeriod.Value ? 0 : Projectile.travelTimeBeforeCollisionPossible - shot.travelTime;
                float range = shot.maxTravelDistance.Value >= 0 ? shot.maxTravelDistance.Value - shot.travelDistance : float.PositiveInfinity;
                Trace(shot, location, shot.getBoundingBox(), shot.position.Value, velocity, shot.acceleration.Value, limit,
                    range, grace, milliseconds, shot.IgnoreLocationCollision, shot.theOneWhoFiredMe.Get(location));
            }
        }

        foreach (NPC npc in location.characters)
        {
            if (npc is not DinoMonster dino)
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
                boxes ??= new Rectangle[Lookahead];
                boxes[tick - 1] = projected;
            }

            // The original update tests the farmer before terrain and walls. Stop forecasting
            // through the first impact. A reflected shot is considered on its next native update.
            if (!location.isTileOnMap(position / 64f) || (!ignoresWalls
                && CollidesWithMap(location, projected, owner))
                || Utility.getListOfTileLocationsForBordersOfNonTileRectangle(projected)
                    .Any(tile => location.terrainFeatures.TryGetValue(tile, out var terrain) && !terrain.isPassable()))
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

    internal bool Hits(Point motion) => IncomingDirection(motion).HasValue;

    internal Vector2? IncomingDirection(Point motion)
    {
        int earliest = Lookahead + 1;
        Vector2? direction = null;
        foreach (Flight flight in flights)
        {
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
        for (int index = 0; index < flight.Boxes.Length; index++)
        {
            if (flight.Boxes[index].IsEmpty)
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
            if (flight.Boxes[index].Intersects(projected))
                return index + 1;
        }

        return null;
    }

    internal bool CanIntercept(GameLocation location, Rectangle swipe)
    {
        bool intercepts = false;
        foreach (Flight flight in flights)
        {
            if (FirstHit(flight, Point.Zero) is null)
                continue;

            // Ordinary swings use behaviorOnCollisionWithOther. For BasicProjectile this
            // only removes an object-colliding shot, and custom impact callbacks may be unsafe.
            if (flight.Projectile is not BasicProjectile { ignoreMeleeAttacks.Value: false,
                ignoreObjectCollisions.Value: false, collisionBehavior: null } shot
                || !swipe.Intersects(shot.getBoundingBox()))
                return false;

            intercepts = true;
        }
        if (!intercepts)
            return false;

        // A native swing also hits other projectiles in its rectangle without checking sides.
        return !location.projectiles.Any(shot => !shot.destroyMe && !shot.ignoreMeleeAttacks.Value
            && (shot.itemId.Value == "(O)441" || shot is BasicProjectile { collisionBehavior: not null }
                || ((shot.damagesMonsters.Value || shot.theOneWhoFiredMe.Get(location) is Farmer)
                    && swipe.Intersects(shot.getBoundingBox()))));
    }
}
