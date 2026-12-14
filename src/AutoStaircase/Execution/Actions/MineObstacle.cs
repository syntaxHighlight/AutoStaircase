using Microsoft.Xna.Framework;
using StardewValley;
using StardewValley.Locations;
using StardewValley.Objects;
using StardewValley.TerrainFeatures;
using StardewValley.Tools;
using SObject = StardewValley.Object;

namespace AutoStaircase;

internal sealed record MineObstacle(object Source, Point Anchor, Tool? Tool)
{
    internal sealed record Approach(MineObstacle Obstacle, Point Tile, Point Stand);

    internal bool IsPresent(MineShaft mine) => Source switch
    {
        SObject item => mine.Objects.TryGetValue(Anchor.ToVector2(), out var current) && ReferenceEquals(current, item),
        ResourceClump clump => mine.resourceClumps.Contains(clump),
        Tree tree => mine.terrainFeatures.TryGetValue(Anchor.ToVector2(), out var current) && ReferenceEquals(current, tree),
        _ => false
    };

    internal float Remaining => Source switch
    {
        SObject item => item.MinutesUntilReady,
        ResourceClump clump => clump.health.Value,
        Tree tree => tree.health.Value + (tree.stump.Value ? 0 : 20),
        _ => 0
    };

    internal bool IsFalling => Source is Tree { falling.Value: true };

    internal static Dictionary<Point, MineObstacle> Find(MineShaft mine, Farmer farmer, bool allowBlast)
    {
        bool ordinaryMine = MineExpedition.IsOrdinaryMine(mine);
        Pickaxe? pickaxe = farmer.Stamina > 2 ? ToolSwing.AvailablePickaxe(farmer) : null;
        Axe? axe = farmer.Stamina > 2 ? AvailableAxe(farmer) : null;
        MeleeWeapon? containerSword = AvailableMeleeCutter(farmer, allowScythe: false);
        MeleeWeapon? weedSword = containerSword ?? AvailableMeleeCutter(farmer, allowScythe: true);
        var obstacles = new Dictionary<Point, MineObstacle>();

        foreach (var (position, item) in mine.Objects.Pairs)
        {
            if (item.isPassable())
                continue;
            Tool? tool;
            if (item.IsBreakableStone())
            {
                tool = CanBreakStone(item, pickaxe) ? pickaxe : null;
                if (tool is null && !allowBlast)
                    continue;
            }
            else if (item is BreakableContainer)
            {
                // Non-scythe melee weapons are heavy hitters: 0 stamina, faster swing, and clubs deal double hits.
                tool = (Tool?)containerSword ?? (Tool?)pickaxe ?? axe;
                if (tool is null && !allowBlast)
                    continue;
            }
            else if (item.IsTwig() && axe is not null)
                tool = axe;
            else if (item.IsWeeds() && ((Tool?)weedSword ?? (Tool?)pickaxe ?? axe) is { } cutter)
                tool = cutter;
            else
                continue;

            Point tile = position.ToPoint();
            obstacles.Add(tile, new MineObstacle(item, tile, tool));
        }

        if (!ordinaryMine)
            return obstacles;

        if (axe is not null)
        {
            foreach (var (position, feature) in mine.terrainFeatures.Pairs)
            {
                if (feature is not Tree { tapped.Value: false } tree || tree.isPassable())
                    continue;
                Point tile = position.ToPoint();
                obstacles.TryAdd(tile, new MineObstacle(tree, tile, axe));
            }
        }

        foreach (ResourceClump clump in mine.resourceClumps)
        {
            Tool? tool = clump.parentSheetIndex.Value switch
            {
                600 when axe?.UpgradeLevel >= 1 => axe,
                602 when axe?.UpgradeLevel >= 2 => axe,
                672 when pickaxe?.UpgradeLevel >= 2 => pickaxe,
                148 or 622 when pickaxe?.UpgradeLevel >= 3 => pickaxe,
                752 or 754 or 756 or 758 => pickaxe,
                _ => null
            };
            if (tool is null)
                continue;

            Point anchor = clump.Tile.ToPoint();
            var obstacle = new MineObstacle(clump, anchor, tool);
            for (int y = anchor.Y; y < anchor.Y + clump.height.Value; y++)
            for (int x = anchor.X; x < anchor.X + clump.width.Value; x++)
                obstacles.TryAdd(new Point(x, y), obstacle);
        }

        return obstacles;
    }

    internal static bool CanBreakStone(SObject item, Pickaxe? pickaxe) => pickaxe is not null && item.QualifiedItemId switch
    {
        "(O)12" => pickaxe.UpgradeLevel >= 2,
        "(O)14" => pickaxe.UpgradeLevel >= 1,
        _ => true
    };

    internal static MeleeWeapon? AvailableMeleeCutter(Farmer farmer, bool allowScythe)
    {
        MeleeWeapon? held = null;
        MeleeWeapon? best = null;
        int currentSlot = farmer.CurrentToolIndex;
        var items = farmer.Items;
        for (int i = 0; i < items.Count; i++)
        {
            if (items[i] is not MeleeWeapon weapon)
                continue;
            if (!allowScythe && (weapon.isScythe() || weapon.maxDamage.Value <= 0))
                continue;

            if (i == currentSlot)
                held = weapon;
            if (best is null
                || (weapon.type.Value == MeleeWeapon.club && best.type.Value != MeleeWeapon.club)
                || MeleeGeometry.DamageScore(weapon) > MeleeGeometry.DamageScore(best))
                best = weapon;
        }

        return held ?? best;
    }

    private static Axe? AvailableAxe(Farmer farmer)
    {
        Axe? best = null;
        int bestUpgrade = int.MinValue;
        int bestPower = int.MinValue;
        var items = farmer.Items;
        for (int i = 0; i < items.Count; i++)
        {
            if (items[i] is not Axe tool || tool.InstantUse)
                continue;

            int upgrade = tool.UpgradeLevel;
            int power = tool.additionalPower.Value;
            if (best is null || upgrade > bestUpgrade || (upgrade == bestUpgrade && power > bestPower))
            {
                best = tool;
                bestUpgrade = upgrade;
                bestPower = power;
            }
        }

        return best;
    }
}
