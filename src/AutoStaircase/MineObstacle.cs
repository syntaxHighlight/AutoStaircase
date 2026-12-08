using Microsoft.Xna.Framework;
using StardewValley;
using StardewValley.Locations;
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
        Axe? axe = ordinaryMine && farmer.Stamina > 2
            ? farmer.Items.OfType<Axe>().Where(tool => !tool.InstantUse).MaxBy(tool => tool.UpgradeLevel + tool.additionalPower.Value)
            : null;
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
            else if (ordinaryMine && item.IsTwig() && axe is not null)
                tool = axe;
            else if (ordinaryMine && item.IsWeeds() && ((Tool?)pickaxe ?? axe) is { } cutter)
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
                600 when AxeLevel(axe) >= 1 => axe,
                602 when AxeLevel(axe) >= 2 => axe,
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

    private static int AxeLevel(Axe? axe) => axe is null ? -1 : axe.UpgradeLevel + axe.additionalPower.Value;
}
