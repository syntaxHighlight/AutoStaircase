using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.Xna.Framework;
using StardewValley;
using StardewValley.Monsters;
using StardewValley.Projectiles;
using StardewValley.Tools;

namespace AutoStaircase;

internal sealed class SlingshotCombat(ToolControls controls)
{
    internal const int MaxTargetDistance = 6 * ShotGeometry.TileSize;
    private const int MaxFlightUpdates = 24;
    private const int ShotTimeoutTicks = MaxFlightUpdates + 6;
    private const int MaxMissesPerTarget = 2;
    private const int ProjectileWidth = 21 + 8; // Native projectile width plus the monster-hit allowance.

    private readonly record struct Aim(Monster Target, Point Cursor, Vector2 FaceToward);
    private sealed record PendingShot(Projectile Projectile, Monster Target, int InitialHealth, int TimeoutTick);

    private readonly Dictionary<Monster, int> misses = new();
    private GameLocation? currentLocation;
    private PendingShot? pending;
    private int nextShotTick;

    internal void Reset()
    {
        currentLocation = null;
        pending = null;
        nextShotTick = 0;
        misses.Clear();
    }

    internal bool IsReady(GameLocation location)
    {
        if (currentLocation != location)
        {
            Reset();
            currentLocation = location;
        }

        return !Game1.isTimePaused && ObserveShot(location) && Game1.ticks >= nextShotTick;
    }

    internal bool TryShoot(GameLocation location, Farmer farmer, Slingshot tool, int slot, bool prioritizeSpecialSlimes, Monster? focus)
    {
        if (FindAim(location, farmer, tool, prioritizeSpecialSlimes, focus) is not { } aim)
            return false;

        using var selection = controls.TrySelect(farmer, slot, tool);
        if (selection is null)
            return false;

        int health = aim.Target.Health;
        if (SlingshotFire.TryFire(location, selection, aim.Cursor, aim.FaceToward) is not { } projectile)
            return false;

        nextShotTick = Game1.ticks + (int)MathF.Ceiling(tool.GetRequiredChargeTime() * 60f);
        pending = new PendingShot(projectile, aim.Target, health, Game1.ticks + ShotTimeoutTicks);
        return true;
    }

    private bool ObserveShot(GameLocation location)
    {
        if (pending is not { } shot)
            return true;

        if (Game1.ticks < shot.TimeoutTick && !shot.Projectile.destroyMe && location.projectiles.Contains(shot.Projectile))
            return false;

        pending = null;
        if (shot.Target.Health < shot.InitialHealth)
            misses.Remove(shot.Target);
        else
            misses[shot.Target] = misses.GetValueOrDefault(shot.Target) + 1;
        return true;
    }

    internal static bool IsLoaded(Slingshot tool) => tool.GetType() == typeof(Slingshot)
        && tool.ItemId is Slingshot.basicSlingshotId or Slingshot.masterSlingshotId or Slingshot.galaxySlingshotId
        && tool.attachments.Count == 1
        && tool.attachments[0] is { Stack: > 0 } ammo && ammo.QualifiedItemId != "(O)441"
        && tool.canThisBeAttached(ammo);

    internal static Slingshot? FindLoadedWeapon(Farmer farmer, IReadOnlyList<string> weapons) =>
        weapons.Count == 0 ? farmer.CurrentTool is Slingshot held && IsLoaded(held) ? held : null
        : farmer.Items.OfType<Slingshot>().FirstOrDefault(tool => IsLoaded(tool)
            && weapons.Any(id => ModConfig.ItemMatches(id, tool.QualifiedItemId)));

    internal static bool CanAimFrom(GameLocation location, Farmer farmer, Slingshot tool, Monster monster, Point offset)
    {
        Vector2 origin = tool.GetShootOrigin(farmer) + offset.ToVector2();
        return AimAt(location, farmer, tool, monster, origin, monster.GetBoundingBox(),
            1f + farmer.buffs.WeaponSpeedMultiplier) is not null;
    }

    private Aim? FindAim(GameLocation location, Farmer farmer, Slingshot tool, bool prioritizeSpecialSlimes, Monster? focus)
    {
        Vector2 origin = tool.GetShootOrigin(farmer);
        float speedMultiplier = 1f + farmer.buffs.WeaponSpeedMultiplier;
        if (speedMultiplier <= 0f)
            return null;

        float distanceLimit = MaxTargetDistance * MaxTargetDistance;
        Aim? best = null;
        int bestPriority = 0;

        foreach (NPC npc in location.characters)
        {
            if (npc is not Monster { Health: > 0, IsMonster: true, IsInvisible: false } monster
                || (monster is Bug bug && bug.isArmoredBug.Value)
                || Survival.HasClosedShell(monster)
                || (monster is Mummy mummy && mummy.reviveTimer.Value > 0)
                || !FloorCombat.CanDamageNow(monster) || monster.isInvincible()
                || misses.GetValueOrDefault(monster) >= MaxMissesPerTarget)
                continue;

            Rectangle box = monster.GetBoundingBox();
            int priority = prioritizeSpecialSlimes ? FloorCombat.SpecialSlimePriority(monster) : 0;
            if (monster.DamageToFarmer <= 0 && priority == 0 && monster != focus)
                continue;
            float distanceSquared = Vector2.DistanceSquared(origin, box.Center.ToVector2());
            if ((monster != focus && (priority < bestPriority || priority == bestPriority && distanceSquared >= distanceLimit))
                || AimAt(location, farmer, tool, monster, origin, box, speedMultiplier) is not { } aim)
                continue;

            if (monster == focus)
                return aim;

            best = aim;
            distanceLimit = distanceSquared;
            bestPriority = priority;
        }

        return best;
    }

    private static Aim? AimAt(GameLocation location, Farmer farmer, Slingshot tool, Monster monster,
        Vector2 origin, Rectangle box, float speedMultiplier)
    {
        Vector2 center = box.Center.ToVector2();
        float distanceSquared = Vector2.DistanceSquared(origin, center);
        if (speedMultiplier <= 0 || distanceSquared >= MaxTargetDistance * MaxTargetDistance)
            return null;

        Vector2 movement = new(monster.xVelocity, -monster.yVelocity);
        if (movement == Vector2.Zero && !monster.isGlider.Value && monster.movementPause <= 0 && monster.isMoving())
            movement = Navigation.Directions[monster.FacingDirection].ToVector2() * (monster.speed + monster.addedSpeed);

        Vector2 target = center + movement * (MathF.Sqrt(distanceSquared) / (19.5f * speedMultiplier));
        Vector2 heading = Utility.getVelocityTowardPoint(origin, target, MaxTargetDistance);
        if (heading == Vector2.Zero)
            return null;

        bool legacy = Game1.options.useLegacySlingshotFiring;
        Point cursor = (legacy ? origin - heading + new Vector2(0f, ShotGeometry.OriginLift) : origin + heading).ToPoint();
        Vector2 adjusted = tool.AdjustForHeight(cursor.ToVector2());
        Vector2 slower = Utility.getVelocityTowardPoint(origin, adjusted, 19f * speedMultiplier);
        Vector2 faster = Utility.getVelocityTowardPoint(origin, adjusted, 20f * speedMultiplier);
        if (legacy)
        {
            slower = -slower;
            faster = -faster;
        }

        int frameMs = Math.Max(1, Game1.currentGameTime.ElapsedGameTime.Milliseconds);
        int graceUpdates = Projectile.travelTimeBeforeCollisionPossible / frameMs;
        return CanHit(location, farmer, monster, box, movement, origin, slower, graceUpdates)
            && CanHit(location, farmer, monster, box, movement, origin, faster, graceUpdates)
            ? new Aim(monster, cursor, target) : null;
    }

    private static bool CanHit(GameLocation location, Farmer farmer, Monster target, Rectangle targetBox,
        Vector2 movement, Vector2 origin, Vector2 velocity, int graceUpdates)
    {
        Vector2 position = origin - new Vector2(ShotGeometry.TileSize / 2);
        for (int tick = 1; tick <= MaxFlightUpdates; tick++)
        {
            position += velocity;
            Point center = position.ToPoint() + new Point(ShotGeometry.TileSize / 2);
            Rectangle area = new(center.X - ProjectileWidth / 2, center.Y - ProjectileWidth / 2, ProjectileWidth, ProjectileWidth);
            Rectangle forecast = targetBox;
            forecast.Offset((movement * tick).ToPoint());
            // Preserve the native collision order and account for the target moving during the shot.
            foreach (NPC npc in location.characters)
            {
                if (!(npc == target ? forecast : npc.GetBoundingBox()).Intersects(area))
                    continue;

                if (npc.IsInvisible)
                    break;
                if (npc != target)
                    return false;
                if (tick > graceUpdates)
                    return true;
                break;
            }

            // Require clear terrain even before the projectile starts registering hits.
            if (!location.isTileOnMap(position / ShotGeometry.TileSize)
                || Utility.getListOfTileLocationsForBordersOfNonTileRectangle(area)
                    .Any(tile => location.terrainFeatures.TryGetValue(tile, out var terrain) && !terrain.isPassable())
                || location.isCollidingPosition(area, Game1.viewport, isFarmer: false, 0, glider: true,
                    farmer, pathfinding: false, projectile: true, skipCollisionEffects: true))
                return false;
        }

        return false;
    }
}
