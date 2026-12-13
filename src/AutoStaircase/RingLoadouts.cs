using System;
using System.Collections.Generic;
using StardewValley;
using StardewValley.Buffs;
using StardewValley.Objects;

namespace AutoStaircase;

internal sealed class RingLoadouts
{
    private readonly record struct Loadout(Ring? Left, Ring? Right)
    {
        public Loadout(Farmer farmer) : this(farmer.leftRing.Value, farmer.rightRing.Value) { }

        public int Count => (Left is null ? 0 : 1) + (Right is null ? 0 : 1);

        public int ChangesFrom(Loadout other) =>
            (ReferenceEquals(Left, other.Left) ? 0 : 1) + (ReferenceEquals(Right, other.Right) ? 0 : 1);
    }

    private readonly record struct Choice(Ring? Ring, float Luck, float Magnetism);

    private readonly List<Choice> choices = [];
    private readonly HashSet<Ring> seen = new(ReferenceEqualityComparer.Instance);
    private readonly BuffEffects effects = new();

    internal void SetScene(Farmer farmer, bool magnetism, AutomaticInventory inventory)
    {
        var current = new Loadout(farmer);
        Loadout best = Choose(farmer, current, magnetism).Gear;
        if (!ReferenceEquals(current.Left, best.Left))
            inventory.RequestRing(farmer, true, current.Left, best.Left);
        if (!ReferenceEquals(current.Right, best.Right))
            inventory.RequestRing(farmer, false, current.Right, best.Right);
    }

    internal int PickupClicks(Farmer farmer)
    {
        var current = new Loadout(farmer);
        Loadout next = Choose(farmer, current, magnetism: true).Gear;
        return Clicks(current.Left, next.Left) + Clicks(current.Right, next.Right);

        static int Clicks(Ring? old, Ring? ring) => ReferenceEquals(old, ring) ? 0 : old is null || ring is null ? 2 : 3;
    }

    internal int PickupRadius(Farmer farmer) => Choose(farmer, new Loadout(farmer), magnetism: true).MagneticRadius;

    private (Loadout Gear, int MagneticRadius) Choose(Farmer farmer, Loadout current, bool magnetism)
    {
        choices.Clear();
        choices.Add(default);
        seen.Clear();
        try
        {
            Choice left = AddChoice(current.Left);
            Choice right = AddChoice(current.Right);
            int capacity = Math.Min(farmer.MaxItems, farmer.Items.Count);
            int freeSlots = 0;
            for (int slot = 0; slot < capacity; slot++)
            {
                Item? item = farmer.Items[slot];
                if (item is null)
                    freeSlots++;
                else if (item is Ring ring)
                    AddChoice(ring);
            }

            // Use the same minimum and rounding rules as Farmer.LuckLevel and GetAppliedMagneticRadius.
            BuffEffects active = farmer.buffs.GetValues();
            float otherLuck = active.LuckLevel.Value - left.Luck - right.Luck;
            float otherMagnetism = active.MagneticRadius.Value - left.Magnetism - right.Magnetism;
            int minWorn = current.Count - freeSlots;
            Loadout best = current;
            var bestScore = Score(left, right, 0);
            int choiceCount = choices.Count;
            for (int i = 0; i < choiceCount; i++)
            {
                Choice first = choices[i];
                for (int j = 0; j < choiceCount; j++)
                {
                    Choice second = choices[j];
                    if (first.Ring is not null && ReferenceEquals(first.Ring, second.Ring))
                        continue;

                    // Swapping sides has no scoring benefit and would need an extra temporary slot.
                    if ((first.Ring is not null && ReferenceEquals(first.Ring, current.Right))
                        || (second.Ring is not null && ReferenceEquals(second.Ring, current.Left)))
                        continue;

                    var candidate = new Loadout(first.Ring, second.Ring);
                    if (candidate.Count < minWorn)
                        continue;

                    var score = Score(first, second, candidate.ChangesFrom(current));
                    if (score.CompareTo(bestScore) > 0)
                    {
                        best = candidate;
                        bestScore = score;
                    }
                }
            }
            return (best, magnetism ? bestScore.Primary : bestScore.Secondary);

            Choice AddChoice(Ring? ring)
            {
                if (ring is null || !seen.Add(ring))
                    return default;

                effects.Clear();
                // CombinedRing applies the effects of its component rings through this same native API.
                ring.AddEquipmentEffects(effects);
                var choice = new Choice(ring, effects.LuckLevel.Value, effects.MagneticRadius.Value);
                choices.Add(choice);
                return choice;
            }

            (int Primary, int Secondary, int Preserved) Score(Choice first, Choice second, int changed)
            {
                int luck = Math.Max(0, farmer.luckLevel.Value + (int)(otherLuck + first.Luck + second.Luck));
                int radius = Math.Max(128, farmer.BaseMagneticRadius + (int)(otherMagnetism + first.Magnetism + second.Magnetism));
                return magnetism ? (radius, luck, -changed) : (luck, radius, -changed);
            }
        }
        finally
        {
            choices.Clear();
            seen.Clear();
        }
    }
}
