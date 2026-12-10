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

        public bool Wears(Ring ring) => ReferenceEquals(Left, ring) || ReferenceEquals(Right, ring);

        public int ChangesFrom(Loadout other) =>
            (ReferenceEquals(Left, other.Left) ? 0 : 1) + (ReferenceEquals(Right, other.Right) ? 0 : 1);
    }

    private readonly record struct Choice(Ring? Ring, float Luck, float Magnetism);

    private readonly List<Choice> choices = [];
    private readonly HashSet<Ring> seen = new(ReferenceEqualityComparer.Instance);
    private readonly BuffEffects effects = new();
    private readonly List<int> freedSlots = new(2);
    private readonly List<Ring> removed = new(2);

    private Loadout? original;
    private Loadout expected;
    private bool? scene;
    private bool relinquished;

    internal void SetScene(Farmer farmer, bool magnetism)
    {
        if (relinquished || farmer.currentLocation is null)
            return;

        var current = new Loadout(farmer);
        if (original is null)
            original = expected = current;
        else if (current.ChangesFrom(expected) > 0)
        {
            relinquished = true;
            return;
        }

        if (scene == magnetism)
            return;

        Loadout best = Choose(farmer, current, magnetism).Gear;
        if (best.ChangesFrom(current) == 0 || TryApply(farmer, current, best))
        {
            expected = best;
            scene = magnetism;
        }
    }

    internal int PickupRadius(Farmer farmer)
    {
        var current = new Loadout(farmer);
        return relinquished || scene is true || (original is not null && current.ChangesFrom(expected) > 0)
            ? farmer.GetAppliedMagneticRadius()
            : Choose(farmer, current, magnetism: true).MagneticRadius;
    }

    internal void Restore(Farmer farmer) => TryRestore(farmer);

    internal bool TryRestore(Farmer farmer)
    {
        if (original is not Loadout target)
            return true;

        Loadout lastExpected = expected;
        original = null;
        scene = null;
        bool restore = !relinquished;
        relinquished = false;
        expected = default;

        var current = new Loadout(farmer);
        if (!restore || current.ChangesFrom(lastExpected) != 0 || target.ChangesFrom(current) == 0)
            return true;

        return farmer.currentLocation is not null && TryApply(farmer, current, target);
    }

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

    private bool TryApply(Farmer farmer, Loadout current, Loadout desired)
    {
        freedSlots.Clear();
        removed.Clear();
        try
        {
            int capacity = Math.Min(farmer.MaxItems, farmer.Items.Count);
            if (!FindIncoming(desired.Left) || !FindIncoming(desired.Right))
                return false;

            int incomingCount = freedSlots.Count;
            if (current.Left is Ring left && !desired.Wears(left))
                removed.Add(left);
            if (current.Right is Ring right && !desired.Wears(right))
                removed.Add(right);

            for (int slot = 0; slot < capacity && freedSlots.Count < removed.Count; slot++)
            {
                if (farmer.Items[slot] is null)
                    freedSlots.Add(slot);
            }
            if (freedSlots.Count < removed.Count)
                return false;

            // Reserve every destination before detaching anything, including a slot freed by each incoming ring.
            for (int index = 0; index < incomingCount; index++)
                farmer.Items[freedSlots[index]] = null;

            bool changeLeft = !ReferenceEquals(current.Left, desired.Left);
            bool changeRight = !ReferenceEquals(current.Right, desired.Right);
            if (changeLeft && current.Left is not null)
                farmer.Equip(null, farmer.leftRing);
            if (changeRight && current.Right is not null)
                farmer.Equip(null, farmer.rightRing);

            if (changeLeft && desired.Left is not null)
                farmer.Equip(desired.Left, farmer.leftRing);
            if (changeRight && desired.Right is not null)
                farmer.Equip(desired.Right, farmer.rightRing);

            for (int index = 0; index < removed.Count; index++)
                farmer.Items[freedSlots[index]] = removed[index];

            return true;

            bool FindIncoming(Ring? ring)
            {
                if (ring is null || current.Wears(ring))
                    return true;

                for (int slot = 0; slot < capacity; slot++)
                {
                    if (ReferenceEquals(farmer.Items[slot], ring))
                    {
                        freedSlots.Add(slot);
                        return true;
                    }
                }
                return false;
            }
        }
        finally
        {
            freedSlots.Clear();
            removed.Clear();
        }
    }
}
