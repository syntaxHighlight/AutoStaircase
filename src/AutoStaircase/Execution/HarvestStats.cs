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

        if (completedFloor && harvestFloorEntry is { } entry && seconds >= entry.Seconds)
        {
            double collected = ComputeCollectedValue(entry.Stock, stock);
            double elapsed = seconds - entry.Seconds;
            if (elapsed <= 0.001 && ticks > entry.Ticks)
                elapsed = (ticks - entry.Ticks) / 60.0;

            if (elapsed > 0.0 || collected > 0.0)
            {
                harvestRate.Observe(collected, Math.Max(0.05, elapsed));
                observedHarvestFloors++;
            }
        }

        harvestFloorEntry = (config.Goal, policy, config.ItemValues, stock, seconds, ticks);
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
