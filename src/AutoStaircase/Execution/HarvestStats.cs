using System;
using System.Collections.Generic;
using Microsoft.Xna.Framework;
using StardewModdingAPI;
using StardewValley;
using StardewValley.Locations;
using StardewValley.Monsters;

namespace AutoStaircase;

internal sealed partial class MiningController
{
    private void ObserveHarvestFloor(GameLocation mine, Farmer farmer, ModConfig config, bool completedFloor)
    {
        int minutes = Game1.timeOfDay / 100 * 60 + Game1.timeOfDay % 100;
        int millisecondsPerTenMinutes = Game1.realMilliSecondsPerGameTenMinutes + mine.ExtraMillisecondsPerInGameMinute * 10;
        double seconds = (minutes / 10 * (double)millisecondsPerTenMinutes + Game1.gameTimeInterval) / 1000.0;
        int ticks = Game1.ticks;

        MiningItemPolicy policy = config.ItemPolicy(mine);
        MiningValue valuation = GetMiningValue(farmer, config, policy);
        bool targetItemsMode = config.Goal == MiningGoal.TargetItems && policy.HasTargets;
        var stock = CaptureHarvestStock(farmer, policy, valuation, targetItemsMode);
        double explosiveCost = CaptureExplosiveStockCost(farmer, config);

        if (completedFloor && harvestFloorEntry is { } entry && seconds >= entry.Seconds)
        {
            double collected = ComputeCollectedValue(entry.Stock, stock);
            double spentExplosives = Math.Max(0.0, entry.ExplosiveCost - explosiveCost);
            double netCollected = Math.Max(0.0, collected - spentExplosives);
            double elapsed = seconds - entry.Seconds;
            if (elapsed <= 0.001 && ticks > entry.Ticks)
                elapsed = (ticks - entry.Ticks) / 60.0;

            if (elapsed > 0.0 || netCollected > 0.0)
            {
                harvestRate.Observe(netCollected, Math.Max(0.05, elapsed));
                observedHarvestFloors++;
            }
        }

        harvestFloorEntry = (config.Goal, policy, config.ItemValues, stock, explosiveCost, seconds, ticks);
    }

    private static double CaptureExplosiveStockCost(Farmer farmer, ModConfig config)
    {
        double total = 0.0;
        var items = farmer.Items;
        for (int i = 0; i < items.Count; i++)
        {
            Item? item = items[i];
            if (item is null || item.Stack <= 0)
                continue;

            string qid = item.QualifiedItemId;
            if (qid is Mining.CherryBombId or Mining.BombId or Mining.MegaBombId or Mining.ExplosiveAmmo)
            {
                total += item.Stack * config.BombCost(qid);
            }
            else if (item is StardewValley.Tools.Slingshot tool && tool.attachments.Count > 0
                && tool.attachments[0] is { QualifiedItemId: Mining.ExplosiveAmmo, Stack: > 0 } loaded)
            {
                total += loaded.Stack * config.BombCost(Mining.ExplosiveAmmo);
            }
        }
        return total;
    }

    private static double ComputeValuationYieldScale(
        DungeonKind dungeon,
        int depth,
        ModConfig config,
        MiningItemPolicy policy,
        MiningValue valuation)
    {
        bool targetItems = config.Goal == MiningGoal.TargetItems && policy.HasTargets;
        Func<string, double> price = targetItems ? valuation.HarvestScoreObject : valuation.GetObject;

        static double BaselinePrice(string id) => id switch
        {
            "386" => 197.0,
            "384" => 47.0,
            "380" => 21.0,
            "378" => 9.0,
            "382" => 15.0,
            "909" => 597.0,
            "848" => 50.0,
            "72" => 750.0,
            "74" => 2000.0,
            "749" => 115.0,
            "390" => 2.0,
            _ => 0.0
        };

        if (dungeon == DungeonKind.SkullCavern)
        {
            var drops = new SkullCavernDrops(Floor: 100);
            double current = drops.ValueOf("765", price) + drops.ValueOf("764", price) + 4.0 * drops.ValueOf("668", price);
            double baseline = drops.ValueOf("765", BaselinePrice) + drops.ValueOf("764", BaselinePrice) + 4.0 * drops.ValueOf("668", BaselinePrice);
            return StrategicMdp.ComputeYieldScale(current, baseline);
        }

        if (dungeon == DungeonKind.Volcano)
        {
            double current = 2.0 * price("848") + price("384") + 0.5 * price("386");
            double baseline = 2.0 * BaselinePrice("848") + BaselinePrice("384") + 0.5 * BaselinePrice("386");
            return StrategicMdp.ComputeYieldScale(current, baseline);
        }

        string oreId = depth < 40 ? "378" : depth < 80 ? "380" : "384";
        double minesCurrent = 2.0 * price(oreId) + price("382");
        double minesBaseline = 2.0 * BaselinePrice(oreId) + BaselinePrice("382");
        return StrategicMdp.ComputeYieldScale(minesCurrent, minesBaseline);
    }

    private static Dictionary<(string Id, int Quality), (int Count, double UnitValue)> CaptureHarvestStock(
        Farmer farmer, MiningItemPolicy policy, MiningValue valuation, bool targetItemsMode)
    {
        var stock = new Dictionary<(string Id, int Quality), (int Count, double UnitValue)>();
        var items = farmer.Items;

        if (targetItemsMode)
        {
            var prices = valuation.HarvestPrices;
            for (int i = 0; i < items.Count; i++)
            {
                Item? item = items[i];
                if (item is null || item.Stack <= 0)
                    continue;
                if (!prices.TryGetValue(item.QualifiedItemId, out double unitPrice) || unitPrice <= 0.0)
                    continue;

                var key = (item.QualifiedItemId, 0);
                if (stock.TryGetValue(key, out var existing))
                    stock[key] = (existing.Count + item.Stack, unitPrice);
                else
                    stock[key] = (item.Stack, unitPrice);
            }
            return stock;
        }

        for (int i = 0; i < items.Count; i++)
        {
            Item? item = items[i];
            if (item is null || item.Stack <= 0)
                continue;

            string id = item.QualifiedItemId;
            if (policy.HandlingFor(id) == ItemHandling.Discard)
                continue;

            double unitValue = valuation.Get(item);
            if (unitValue <= 0.0)
                continue;

            var key = (id, item.Quality);
            if (stock.TryGetValue(key, out var existing))
                stock[key] = (existing.Count + item.Stack, Math.Max(existing.UnitValue, unitValue));
            else
                stock[key] = (item.Stack, unitValue);
        }

        return stock;
    }

    private static double ComputeCollectedValue(
        Dictionary<(string Id, int Quality), (int Count, double UnitValue)> previous,
        Dictionary<(string Id, int Quality), (int Count, double UnitValue)> current)
    {
        double collected = 0.0;
        foreach (var (key, entry) in current)
        {
            int prevCount = previous.TryGetValue(key, out var prev) ? prev.Count : 0;
            int gained = entry.Count - prevCount;
            if (gained > 0)
                collected += gained * entry.UnitValue;
        }
        return collected;
    }
}
