using Microsoft.Xna.Framework;
using StardewValley;
using StardewValley.Tools;
using SObject = StardewValley.Object;

namespace AutoStaircase;

internal sealed class ToolControls
{
    internal sealed class Selection(ToolControls controls, Farmer farmer, int slot, Tool tool, bool releaseWhenIdle) : IDisposable
    {
        internal Farmer Farmer => farmer;
        internal Tool Tool => tool;
        internal bool ReleaseWhenIdle => releaseWhenIdle;
        internal int PreviousSlot { get; } = farmer.CurrentToolIndex;
        internal bool WasStowed { get; } = farmer.netItemStowed.Value;

        internal bool OwnsSelection => controls.selection == this && farmer.CurrentToolIndex == slot
            && slot < farmer.Items.Count && ReferenceEquals(farmer.Items[slot], tool) && !farmer.netItemStowed.Value;

        internal void PrepareUse(Vector2 aim)
        {
            farmer.toolPower.Value = 0;
            farmer.toolHold.Value = 0;
            farmer.lastClick = aim;
        }

        internal void BeginUse() => farmer.BeginUsingTool();

        public void Dispose() => controls.Release(this);
    }

    private Selection? selection;

    internal Selection? TrySelect(Farmer farmer, int slot, Tool tool, bool releaseWhenIdle = false)
    {
        ReleaseFinished(farmer);
        if (selection is not null || slot < 0 || slot >= farmer.Items.Count || !ReferenceEquals(farmer.Items[slot], tool))
            return null;

        selection = new Selection(this, farmer, slot, tool, releaseWhenIdle);
        farmer.CurrentToolIndex = slot;
        farmer.UpdateItemStow();
        return selection;
    }

    internal bool TryStartAttack(Farmer farmer, int slot, MeleeWeapon weapon, int facing, bool special)
    {
        if (TrySelect(farmer, slot, weapon, releaseWhenIdle: true) is not { } selected)
            return false;

        farmer.faceDirection(facing);
        selected.PrepareUse(Vector2.Zero);
        if (!special)
        {
            selected.BeginUse();
            return true;
        }

        weapon.animateSpecialMove(farmer);
        if (farmer.UsingTool)
            return true;

        ReleaseFinished(farmer);
        return false;
    }

    internal bool TryRepeatAttack(Farmer farmer, MeleeWeapon weapon)
    {
        if (selection is not { OwnsSelection: true, ReleaseWhenIdle: true } selected
            || selected.Farmer != farmer || selected.Tool != weapon)
            return false;

        farmer.FireTool();
        return farmer.UsingTool && farmer.CurrentTool == weapon && farmer.FarmerSprite.currentAnimationIndex == 0;
    }

    internal bool TryEat(Farmer farmer, SObject food)
    {
        ReleaseFinished(farmer);
        if (selection is not null)
            return false;

        farmer.eatObject((SObject)food.getOne());
        if (!farmer.isEating)
            return false;

        if (ReferenceEquals(farmer.ActiveObject, food))
            farmer.reduceActiveItemByOne();
        else
            farmer.Items.Reduce(food, 1);

        return true;
    }

    internal void ReleaseFinished(Farmer farmer)
    {
        if (selection is not { } selected)
            return;

        if (selected.Farmer != farmer)
        {
            selection = null;
            return;
        }

        if (!selected.OwnsSelection || (selected.ReleaseWhenIdle && !farmer.UsingTool && !farmer.FarmerSprite.PauseForSingleAnimation))
            selected.Dispose();
    }

    internal void Reset() => selection = null;

    private void Release(Selection selected)
    {
        if (selection != selected)
            return;

        bool ownsSelection = selected.OwnsSelection;
        selection = null;
        if (!ownsSelection)
            return;

        Farmer farmer = selected.Farmer;
        if (farmer.CurrentToolIndex != selected.PreviousSlot)
            farmer.CurrentToolIndex = selected.PreviousSlot;
        farmer.netItemStowed.Value = selected.WasStowed;
        farmer.UpdateItemStow();
    }
}
