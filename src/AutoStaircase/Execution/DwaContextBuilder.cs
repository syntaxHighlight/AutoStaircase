using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using Microsoft.Xna.Framework;
using StardewValley;
using StardewValley.Locations;
using StardewValley.Monsters;

namespace AutoStaircase;

internal sealed partial class AtomicActionRunner
{
    internal DwaContext BuildDwaContext(
        AtomicExecutionContext ctx,
        Point? permittedVolcanoWarp = null,
        bool includeLootHints = true)
    {
        GameLocation mine = ctx.Mine;
        Farmer farmer = ctx.Farmer;
        ModConfig config = ctx.Config;

        // 1. Active blast hazards (reuses per-frame unified BlastThreatSummary)
        blastHazardBuf.Clear();
        if (ctx.BlastThreat.HasActiveUndetonated)
        {
            var active = ctx.ActiveBlasts;
            for (int i = 0; i < active.Count; i++)
            {
                Mining.Pending pending = active[i];
                if (pending.HasDetonated)
                    continue;

                int dmg = pending.PotentialDamage(farmer);
                bool canTank = ctx.BlastThreat.CanTank(pending, dmg);
                float remSec = (float)Math.Max(0.05, (pending.EvasionRemainingMilliseconds ?? 1500.0) / 1000.0);
                blastHazardBuf.Add(ActiveBlastHazard.FromTile(pending.Center, pending.Radius, remSec, dmg, canTank));
                if (pending.SecondaryCenter is Point altCenter)
                    blastHazardBuf.Add(ActiveBlastHazard.FromTile(altCenter, pending.Radius, remSec, dmg, canTank));
            }
        }

        // 2. Dynamic monster hazards (exclude active melee target / volcano ClearMonster blocker)
        Monster? meleeTarget = FocusMonster;
        if (meleeTarget is not null && FloorCombat.NeedsSeparation(farmer, meleeTarget))
            meleeTarget = null;

        Point? volcanoClearTile = null;
        Rectangle? volcanoClearZone = null;
        if (activeIntent is VolcanoActionIntent clearVolcanoIntent
            && bindings is not null
            && bindings.VolcanoActions.TryGetValue(clearVolcanoIntent.Action.Id, out VolcanoBinding? clearVb)
            && clearVb.TraversalAction is { Kind: VolcanoTraversal.ActionKind.ClearMonster } clearAction)
        {
            volcanoClearTile = clearAction.Tile;
            Rectangle destination = farmer.GetBoundingBox();
            destination.Offset(Navigation.TileCenter(clearAction.Tile) - farmer.StandingPixel);
            Rectangle midpoint = destination;
            midpoint.Offset((clearAction.Stand - clearAction.Tile) * new Point(Game1.tileSize / 2));
            volcanoClearZone = Rectangle.Union(midpoint, destination);
        }

        monsterHazardBuf.Clear();
        var characters = mine.characters;
        for (int i = 0; i < characters.Count; i++)
        {
            if (characters[i] is Monster { Health: > 0, IsInvisible: false } monster)
            {
                if (monster is Mummy { reviveTimer.Value: > 0 })
                    continue;
                if (ReferenceEquals(monster, meleeTarget))
                    continue;
                if (volcanoClearZone is Rectangle clearZone
                    && FloorCombat.CanDamageNow(monster)
                    && (monster.TilePoint == volcanoClearTile || monster.GetBoundingBox().Intersects(clearZone)))
                    continue;
                monsterHazardBuf.Add(MonsterHazard.FromMonster(monster));
            }
        }

        // 3. Projectile danger boxes
        projectileDangerBuf.Clear();
        ProjectileDefense? projectiles = ctx.Reflex.ActiveProjectiles;
        projectiles?.CopyUpcomingDangerBoxes(projectileDangerBuf, maxTick: 22);

        // 4. Opportunistic magnetic loot pull hints
        lootHintBuf.Clear();
        if (includeLootHints && mine.debris.Count > 0 && blastHazardBuf.Count == 0)
        {
            if (cachedPickupRadiusTick != Game1.ticks)
            {
                cachedPickupRadius = ctx.Reflex.PickupRadius(farmer, config);
                cachedPickupRadiusTick = Game1.ticks;
            }
            int radius = cachedPickupRadius;
            Point standing = farmer.StandingPixel;
            float broadSq = (radius + 256f) * (radius + 256f);
            foreach (Debris debris in mine.debris)
            {
                if (debris.Chunks.Count == 0 || ctx.Loot.IsSkipped(debris) || PullTracker.IsPulledByOtherPlayer(farmer, debris))
                    continue;
                if (!ctx.Loot.TryGetDropInfo(debris, out DropItemInfo info))
                    continue;
                if (ctx.Policy.HandlingFor(info.QualifiedItemId) == ItemHandling.Discard)
                    continue;

                Vector2 center = PullTracker.GetGeometry(debris).Center;
                if (Vector2.DistanceSquared(center, standing.ToVector2()) > broadSq)
                    continue;

                double val = ctx.Policy.HasTargets
                    ? Math.Max(ctx.Valuation.HarvestScore(info.QualifiedItemId), ctx.Valuation.Get(info.QualifiedItemId, info.Quality, info.PhysicalItem))
                    : ctx.Valuation.Get(info.QualifiedItemId, info.Quality, info.PhysicalItem);
                if (val <= 0)
                    continue;

                int qty = debris.item?.Stack ?? debris.Chunks.Count;
                lootHintBuf.Add(new LootPullHint(
                    center,
                    (float)(val * qty),
                    radius,
                    PullTracker.HasNativePull(farmer, debris)));
                if (lootHintBuf.Count >= 16)
                    break;
            }
        }

        WalkabilityGrid? activeGrid = ctx.Motion.Pathfinder.HasGrid ? ctx.Motion.Pathfinder.Grid : null;
        return new DwaContext
        {
            Location = mine,
            Farmer = farmer,
            AllowDiagonal = config.DiagonalMovement,
            ActiveBlasts = CollectionsMarshal.AsSpan(blastHazardBuf),
            Monsters = CollectionsMarshal.AsSpan(monsterHazardBuf),
            Projectiles = projectiles,
            ProjectileDangerBoxes = CollectionsMarshal.AsSpan(projectileDangerBuf),
            LootHints = CollectionsMarshal.AsSpan(lootHintBuf),
            PermittedVolcanoWarp = permittedVolcanoWarp,
            HasBugKiller = ctx.HasBugKiller,
            Grid = activeGrid,
            CharacterObstacles = activeGrid is not null ? activeGrid.CharacterObstacles : default
        };
    }

}
