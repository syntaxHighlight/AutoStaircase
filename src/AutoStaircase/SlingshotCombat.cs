using System;
using System.Collections.Generic;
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
    private const int RetryMovementPixels = 64;
    private const int ProjectileWidth = 21 + 8; // Native projectile width plus the monster-hit allowance.

    internal readonly struct NpcCollision(NPC npc, Rectangle box, bool isInvisible)
    {
        internal readonly NPC Npc = npc;
        internal readonly Rectangle Box = box;
        internal readonly bool IsInvisible = isInvisible;
    }

    private readonly record struct Aim(Monster Target, Point Cursor, Vector2 FaceToward, Point TargetCenter);
    private readonly record struct MissRecord(int Count, Point FarmerPosition, Point TargetCenter);
    private sealed record PendingShot(Projectile Projectile, Monster Target, int InitialHealth, int TimeoutTick,
        Point FarmerPosition, Point TargetCenter);

    private readonly Dictionary<Monster, MissRecord> misses = new();
    private NpcCollision[] npcCache = [];
    private GameLocation? currentLocation;
    private PendingShot? pending;
    private int nextShotTick;

    internal void Reset()
    {
        currentLocation = null;
        pending = null;
        nextShotTick = 0;
        misses.Clear();
        if (npcCache.Length > 0)
            Array.Clear(npcCache);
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
        pending = new PendingShot(projectile, aim.Target, health, Game1.ticks + ShotTimeoutTicks,
            farmer.StandingPixel, aim.TargetCenter);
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
        {
            int count = misses.TryGetValue(shot.Target, out MissRecord previous) ? previous.Count + 1 : 1;
            misses[shot.Target] = new MissRecord(count, shot.FarmerPosition, shot.TargetCenter);
        }
        return true;
    }

    internal static bool IsLoaded(Slingshot tool) => SlingshotFire.Available && tool.GetType() == typeof(Slingshot)
        && tool.ItemId is Slingshot.basicSlingshotId or Slingshot.masterSlingshotId or Slingshot.galaxySlingshotId
        && tool.attachments.Count == 1
        && tool.attachments[0] is { Stack: > 0 } ammo && ammo.QualifiedItemId != "(O)441"
        && tool.canThisBeAttached(ammo);

    internal static Slingshot? FindLoadedWeapon(Farmer farmer, IReadOnlyList<string> weapons)
    {
        if (weapons.Count == 0)
            return farmer.CurrentTool is Slingshot held && IsLoaded(held) ? held : null;

        Slingshot? best = null;
        int bestPriority = int.MaxValue;
        int currentSlot = farmer.CurrentToolIndex;
        var items = farmer.Items;
        for (int slot = 0; slot < items.Count; slot++)
        {
            if (items[slot] is not Slingshot tool || !IsLoaded(tool))
                continue;

            string qualifiedId = tool.QualifiedItemId;
            int limit = Math.Min(weapons.Count, bestPriority);
            for (int priority = 0; priority < limit; priority++)
            {
                if (ModConfig.ItemMatches(weapons[priority], qualifiedId))
                {
                    best = tool;
                    bestPriority = priority;
                    break;
                }
            }

            if (slot == currentSlot && bestPriority < weapons.Count
                && ModConfig.ItemMatches(weapons[bestPriority], qualifiedId))
                best = tool;
        }

        return best;
    }

    internal static NpcCollision[] SnapshotNpcCollisions(GameLocation location)
    {
        var characters = location.characters;
        int count = characters.Count;
        if (count == 0)
            return [];

        var snapshot = new NpcCollision[count];
        for (int i = 0; i < count; i++)
        {
            NPC npc = characters[i];
            snapshot[i] = new NpcCollision(npc, npc.GetBoundingBox(), npc.IsInvisible);
        }

        return snapshot;
    }

    internal static bool CanAimFrom(GameLocation location, Farmer farmer, Slingshot tool, Monster monster, Point offset) =>
        CanAimFrom(location, farmer, tool, monster, offset, SnapshotNpcCollisions(location));

    internal static bool CanAimFrom(GameLocation location, Farmer farmer, Slingshot tool, Monster monster, Point offset,
        ReadOnlySpan<NpcCollision> npcs)
    {
        Vector2 origin = tool.GetShootOrigin(farmer) + offset.ToVector2();
        return AimAt(location, farmer, tool, monster, origin, monster.GetBoundingBox(),
            1f + farmer.buffs.WeaponSpeedMultiplier, npcs) is not null;
    }

    private Aim? FindAim(GameLocation location, Farmer farmer, Slingshot tool, bool prioritizeSpecialSlimes, Monster? focus)
    {
        Vector2 origin = tool.GetShootOrigin(farmer);
        float speedMultiplier = 1f + farmer.buffs.WeaponSpeedMultiplier;
        if (speedMultiplier <= 0f)
            return null;

        var characters = location.characters;
        int count = characters.Count;
        if (count == 0)
            return null;

        if (npcCache.Length < count)
            npcCache = new NpcCollision[count];
        for (int i = 0; i < count; i++)
        {
            NPC npc = characters[i];
            npcCache[i] = new NpcCollision(npc, npc.GetBoundingBox(), npc.IsInvisible);
        }

        try
        {
            ReadOnlySpan<NpcCollision> npcs = npcCache.AsSpan(0, count);
            Point farmerPosition = farmer.StandingPixel;
            float distanceLimit = MaxTargetDistance * MaxTargetDistance;
            Aim? best = null;
            int bestPriority = 0;

            for (int i = 0; i < count; i++)
            {
                ref readonly NpcCollision entry = ref npcs[i];
                if (entry.Npc is not Monster { Health: > 0, IsMonster: true } monster || entry.IsInvisible
                    || (monster is Bug bug && bug.isArmoredBug.Value)
                    || MeleeGeometry.HasClosedShell(monster)
                    || (monster is Mummy mummy && mummy.reviveTimer.Value > 0)
                    || !MeleeGeometry.CanDamageNow(monster) || monster.isInvincible())
                    continue;

                Rectangle box = entry.Box;
                if (misses.TryGetValue(monster, out MissRecord record))
                {
                    if (MeleeGeometry.ManhattanDistance(farmerPosition, record.FarmerPosition) >= RetryMovementPixels
                        || MeleeGeometry.ManhattanDistance(box.Center, record.TargetCenter) >= RetryMovementPixels)
                        misses.Remove(monster);
                    else if (record.Count >= MaxMissesPerTarget)
                        continue;
                }

                int priority = prioritizeSpecialSlimes ? FloorCombat.SpecialSlimePriority(monster) : 0;
                if (monster.DamageToFarmer <= 0 && priority == 0 && monster != focus)
                    continue;
                float distanceSquared = Vector2.DistanceSquared(origin, box.Center.ToVector2());
                if ((monster != focus && (priority < bestPriority || priority == bestPriority && distanceSquared >= distanceLimit))
                    || AimAt(location, farmer, tool, monster, origin, box, speedMultiplier, npcs) is not { } aim)
                    continue;

                if (monster == focus)
                    return aim;

                best = aim;
                distanceLimit = distanceSquared;
                bestPriority = priority;
            }

            return best;
        }
        finally
        {
            Array.Clear(npcCache, 0, count);
        }
    }

    private static Aim? AimAt(GameLocation location, Farmer farmer, Slingshot tool, Monster monster,
        Vector2 origin, Rectangle box, float speedMultiplier, ReadOnlySpan<NpcCollision> npcs)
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

        int frameMs = (int)Math.Clamp(Game1.currentGameTime.ElapsedGameTime.TotalMilliseconds, 16d, 33d);
        int graceUpdates = Projectile.travelTimeBeforeCollisionPossible / frameMs;
        return CanHit(location, farmer, monster, box, movement, origin, slower, graceUpdates, npcs)
            && CanHit(location, farmer, monster, box, movement, origin, faster, graceUpdates, npcs)
            ? new Aim(monster, cursor, target, box.Center) : null;
    }

    private static bool CanHit(GameLocation location, Farmer farmer, Monster target, Rectangle targetBox,
        Vector2 movement, Vector2 origin, Vector2 velocity, int graceUpdates, ReadOnlySpan<NpcCollision> npcs)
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
            for (int i = 0; i < npcs.Length; i++)
            {
                ref readonly NpcCollision entry = ref npcs[i];
                Rectangle npcBox = ReferenceEquals(entry.Npc, target) ? forecast : entry.Box;
                if (!npcBox.Intersects(area))
                    continue;

                if (entry.IsInvisible)
                    break;
                if (!ReferenceEquals(entry.Npc, target))
                    return false;
                if (tick > graceUpdates)
                    return true;
                break;
            }

            // Require clear terrain even before the projectile starts registering hits.
            if (!location.isTileOnMap(position / ShotGeometry.TileSize)
                || Navigation.HasImpassableBorderTerrain(location, area)
                || location.isCollidingPosition(area, Game1.viewport, isFarmer: false, 0, glider: true,
                    farmer, pathfinding: false, projectile: true, skipCollisionEffects: true))
                return false;
        }

        return false;
    }
}
