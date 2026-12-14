using System;
using Microsoft.Xna.Framework;
using StardewValley;
using StardewValley.Enchantments;
using StardewValley.Monsters;
using StardewValley.Tools;
using SObject = StardewValley.Object;

namespace AutoStaircase;

internal static class MeleeGeometry
{
    // Conservative bound for the native swipe rectangles below, before weapon-specific extra area.
    internal const int BaseMeleeReach = 148;
    internal const int GuardLookaheadUpdates = 8;
    internal const int ClubSlamRadius = 192;
    internal const int ClubWindupMargin = 24;

    // Damage rectangles from Stardew 1.6.15 MeleeWeapon.getAreaOfEffect. Its tile-position outputs consume
    // Game1.random, so preview only the deterministic rectangles. The actual swing still uses the game.
    internal static readonly Rectangle[][] SwipeFrames =
    [
        [new(-92, -76, 64, 64), new(-80, -120, 64, 96), new(-44, -132, 64, 112),
            new(8, -124, 64, 112), new(24, -96, 64, 96), new(44, -96, 64, 64)],
        [new(-44, -148, 64, 64), new(4, -108, 64, 64), new(12, -68, 64, 64),
            new(12, -27, 64, 64), new(-28, -4, 64, 64), new(-60, 8, 64, 64)],
        [new(40, -92, 64, 96), new(24, -32, 64, 96), new(8, -28, 64, 96),
            new(-44, -8, 64, 96), new(-112, -24, 96, 96), new(-100, -44, 96, 96)],
        [new(-8, -140, 64, 64), new(-72, -120, 64, 64), new(-80, -68, 64, 64),
            new(-64, -27, 64, 64), new(-40, -4, 64, 64), new(0, 0, 64, 64)]
    ];

    internal static readonly Rectangle[] DaggerFrames =
        [new(-17, -106, 57, 106), new(-4, -56, 71, 74), new(-25, -8, 53, 84), new(-67, -56, 71, 74)];

    internal static bool CanDamageNow(Monster monster) =>
        monster is not Spiker && monster is not LavaLurk { currentState.Value: LavaLurk.State.Submerged };

    internal static int ShellHealth(Monster? monster) =>
        monster is RockCrab { shellGone.Value: false } crab ? crab.shellHealth.Value : 0;

    internal static bool HasClosedShell(Monster monster) =>
        monster is RockCrab crab && !crab.shellGone.Value && crab.Sprite.currentFrame % 4 == 0;

    internal static bool RequiresBugKiller(Monster monster) =>
        monster is Bug bug && bug.isArmoredBug.Value;

    internal static Vector2 MonsterVelocity(Monster monster)
    {
        // Native Stardew monster yVelocity is inverted (+Y up); convert to screen space (+Y down).
        Vector2 velocity = new(monster.xVelocity, -monster.yVelocity);
        if (velocity == Vector2.Zero && !monster.isGlider.Value && monster.isMoving())
        {
            int facing = monster.FacingDirection;
            if ((uint)facing < (uint)Navigation.Directions.Length)
                velocity = Navigation.Directions[facing].ToVector2() * (monster.speed + monster.addedSpeed);
        }
        return velocity;
    }

    internal static bool HasBugKiller(Farmer player)
    {
        var items = player.Items;
        for (int i = 0; i < items.Count; i++)
        {
            if (items[i] is MeleeWeapon { maxDamage.Value: > 0 } weapon
                && weapon.hasEnchantmentOfType<BugKillerEnchantment>())
                return true;
        }

        return false;
    }

    internal static int? SpecialCooldown(MeleeWeapon weapon) => weapon.type.Value switch
    {
        MeleeWeapon.defenseSword when !weapon.isScythe() && !weapon.Name.Contains("Scythe") => MeleeWeapon.defenseCooldown,
        MeleeWeapon.dagger => MeleeWeapon.daggerCooldown,
        MeleeWeapon.club => MeleeWeapon.clubCooldown,
        _ => null
    };

    internal static int? GetMeleeEndFrame(FarmerSprite sprite, int weaponType) => weaponType switch
    {
        MeleeWeapon.dagger when sprite.currentSingleAnimation is
            FarmerSprite.punchUp or FarmerSprite.punchRight or FarmerSprite.punchDown or FarmerSprite.punchLeft => 2,
        MeleeWeapon.club or MeleeWeapon.defenseSword when sprite.currentSingleAnimation is
            FarmerSprite.swordswipeUp or FarmerSprite.swordswipeRight or FarmerSprite.swordswipeDown or FarmerSprite.swordswipeLeft => 6,
        _ => null
    };

    internal static long DamageScore(MeleeWeapon weapon) =>
        (long)weapon.minDamage.Value + weapon.maxDamage.Value;

    internal static int ManhattanDistance(Point first, Point second) =>
        Math.Abs(first.X - second.X) + Math.Abs(first.Y - second.Y);

    internal static bool WithinMeleeReach(MeleeWeapon weapon, Rectangle wielder, Monster monster)
    {
        int margin = BaseMeleeReach + Math.Max(0, weapon.addedAreaOfEffect.Value);
        wielder.Inflate(margin, margin);
        return monster.TakesDamageFromHitbox(wielder);
    }

    internal static bool CanSwingFrom(MeleeWeapon weapon, Rectangle wielder, Monster monster) =>
        WithinMeleeReach(weapon, wielder, monster) && FindSwing(weapon, wielder, monster, toward: 0).HasValue;

    internal static Rectangle GetFirstSwipeBox(MeleeWeapon weapon, Rectangle playerBox, int facing)
    {
        Rectangle swipe = weapon.type.Value == MeleeWeapon.dagger ? DaggerFrames[facing] : SwipeFrames[facing][0];
        swipe.Offset(MeleeAnchor(playerBox, facing));
        int addedArea = weapon.addedAreaOfEffect.Value;
        swipe.Inflate(addedArea, addedArea);
        return swipe;
    }

    internal static (int Facing, int Frame)? FindSwing(MeleeWeapon weapon, Rectangle playerBox, Monster monster, int toward)
    {
        int addedArea = weapon.addedAreaOfEffect.Value;
        bool dagger = weapon.type.Value == MeleeWeapon.dagger;
        int? bestFacing = null;
        int firstHitFrame = SwipeFrames[0].Length;
        foreach (int turn in (ReadOnlySpan<int>)[0, 1, 3, 2])
        {
            int facing = (toward + turn) % 4;
            Point anchor = MeleeAnchor(playerBox, facing);
            if (dagger)
            {
                if (Intersects(monster, DaggerFrames[facing], anchor, addedArea))
                    return (facing, 0);
                continue;
            }

            Rectangle[] frames = SwipeFrames[facing];
            for (int frame = 0; frame < firstHitFrame; frame++)
            {
                if (!Intersects(monster, frames[frame], anchor, addedArea))
                    continue;

                if (frame == 0)
                    return (facing, 0);
                bestFacing = facing;
                firstHitFrame = frame;
                break;
            }
        }

        return bestFacing is int direction ? (direction, firstHitFrame) : null;
    }

    internal static Point MeleeAnchor(Rectangle box, int facing) => facing switch
    {
        0 => new Point(box.Center.X, box.Top),
        1 => new Point(box.Right, box.Center.Y),
        2 => new Point(box.Center.X, box.Bottom),
        _ => new Point(box.Left, box.Center.Y)
    };

    private static bool Intersects(Monster monster, Rectangle frame, Point anchor, int addedArea)
    {
        frame.Offset(anchor);
        frame.Inflate(addedArea, addedArea);
        return monster.TakesDamageFromHitbox(frame);
    }

    internal static bool PredictsContact(Rectangle playerBox, Monster monster, Rectangle monsterBox)
    {
        // Native monster velocity is in pixels per update, with positive Y pointing up.
        Vector2 velocity = new(monster.xVelocity, -monster.yVelocity);
        if (velocity == Vector2.Zero && !monster.isGlider.Value && monster.isMoving())
            velocity = Navigation.Directions[monster.FacingDirection].ToVector2() * (monster.speed + monster.addedSpeed);
        if (velocity == Vector2.Zero)
            return false;

        for (int update = 1; update <= GuardLookaheadUpdates; update++)
        {
            Rectangle projected = monsterBox;
            projected.Offset((int)(velocity.X * update), (int)(velocity.Y * update));
            if (projected.Intersects(playerBox))
                return true;
        }

        return false;
    }

    internal static bool WantsOffensiveSpecial(GameLocation location, Farmer player, MeleeWeapon weapon, Monster target, bool withinHitbox)
    {
        if (!withinHitbox)
            return false;

        if (weapon.type.Value == MeleeWeapon.dagger)
        {
            int damage = (int)(weapon.maxDamage.Value * (1f + player.buffs.AttackMultiplier)) + player.Attack * 3;
            if (player.professions.Contains(Farmer.fighter))
                damage = (int)Math.Ceiling(damage * 1.1f);
            if (player.professions.Contains(Farmer.brute))
                damage = (int)Math.Ceiling(damage * 1.15f);
            return target.Health > damage;
        }

        if (weapon.type.Value != MeleeWeapon.club)
            return false;

        Rectangle area = new((int)player.Position.X - ClubSlamRadius, player.GetBoundingBox().Y - ClubSlamRadius,
            2 * ClubSlamRadius, 2 * ClubSlamRadius);
        area.Inflate(-ClubWindupMargin, -ClubWindupMargin);
        if (!target.TakesDamageFromHitbox(area))
            return false;

        bool bugKiller = weapon.hasEnchantmentOfType<BugKillerEnchantment>();
        Point playerTile = player.TilePoint;
        var characters = location.characters;
        for (int i = 0; i < characters.Count; i++)
        {
            if (characters[i] is not Monster { Health: > 0, IsMonster: true, IsInvisible: false, DamageToFarmer: > 0 } other
                || other == target || !CanDamageNow(other)
                || (other is Mummy mummy && mummy.reviveTimer.Value > 0)
                || other.isInvincible() || HasClosedShell(other)
                || (RequiresBugKiller(other) && !bugKiller))
                continue;

            if (other.TakesDamageFromHitbox(area) && CanReachMonster(location, playerTile, other, allowDistantTarget: true))
                return true;
        }

        return false;
    }

    internal static bool CanReachMonster(GameLocation location, Point playerTile, Monster monster, bool allowDistantTarget = false)
    {
        if (monster.isGlider.Value || monster.ignoreDamageLOS.Value)
            return true;

        Point target = monster.TilePoint;
        int distance = ManhattanDistance(playerTile, target);
        if (distance <= 1)
            return true;

        return (allowDistantTarget || distance <= 2)
            && (HasMeleeLine(location, playerTile, target, horizontalFirst: true)
                || HasMeleeLine(location, playerTile, target, horizontalFirst: false));
    }

    private static bool HasMeleeLine(GameLocation location, Point tile, Point target, bool horizontalFirst)
    {
        // Vanilla tries both stair-step lines, changing which axis wins a tie.
        while (tile != target)
        {
            Point remaining = target - tile;
            int horizontal = Math.Abs(remaining.X);
            int vertical = Math.Abs(remaining.Y);
            if (horizontal > vertical || (horizontal == vertical && horizontalFirst))
                tile.X += Math.Sign(remaining.X);
            else
                tile.Y += Math.Sign(remaining.Y);
            if (BlocksMelee(location, tile))
                return false;
        }

        return true;
    }

    private static bool BlocksMelee(GameLocation location, Point tile) => location.BlocksDamageLOS(tile.X, tile.Y)
        || (location.Objects.TryGetValue(Utility.PointToVector2(tile), out SObject obj) && !obj.isPassable());
}
