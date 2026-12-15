using StardewValley;
using StardewValley.Menus;
using StardewValley.Objects;
using StardewValley.Tools;
using SObject = StardewValley.Object;

namespace AutoStaircase;

internal enum HoldDecision { Wait, Abort, Return, Trash }

internal sealed partial class AutomaticInventory
{
    private readonly HashSet<int> reserved = new();
    private bool holdPending;

    private readonly record struct StackSnapshot(Item Item, int Count, int Quality, string Id)
    {
        internal StackSnapshot(Item item) : this(item, item.Stack, item.Quality, item.QualifiedItemId) { }

        internal bool Matches(Item? item) => ReferenceEquals(Item, item) && item.Stack == Count
            && item.Quality == Quality && item.QualifiedItemId == Id;
    }

    internal bool RequestDiscard(Farmer farmer, Item item, Func<bool> canDiscard)
    {
        int slot = FindSlot(farmer, item);
        if (slot < 0 || !canDiscard() || !Begin(farmer, slot))
            return false;

        var stack = new StackSnapshot(item);
        Take(farmer, slot, stack, canDiscard);
        // The authorized incoming drop (or another nearby drop) can fill the vacated slot
        // between take and trash. If the slot is still empty and the request is no longer
        // valid, return the item to its slot; if another drop already claimed the slot,
        // finish trashing the approved discard item so the cursor is never left stranded.
        batch.Add(() =>
        {
            if (!stack.Matches(farmer.CursorSlotItem) || !IsMyPage)
                return MenuStep.Abort;
            if (!canDiscard() && At(farmer, slot, null))
                return Confirm(ClickSlot(slot) && farmer.CursorSlotItem is null && At(farmer, slot, item));
            return Confirm(item.canBeTrashed() && Click(page!.trashCan) && farmer.CursorSlotItem is null);
        });
        return true;
    }

    internal bool RequestLoad(Farmer farmer, Slingshot tool, SObject ammo)
    {
        int slot = FindSlot(farmer, ammo);
        int target = FindSlot(farmer, tool);
        SObject? old = tool.attachments[0];
        StackSnapshot? previous = old is null ? null : new(old);
        bool CanLoad() => At(farmer, target, tool) && ammo.QualifiedItemId == Mining.ExplosiveAmmo
            && (previous?.Matches(tool.attachments[0]) ?? tool.attachments[0] is null)
            && old?.QualifiedItemId != Mining.ExplosiveAmmo && tool.canThisBeAttached(ammo);
        if (slot < 0 || target < 0 || reserved.Contains(target) || !CanLoad() || !Begin(farmer, slot))
            return false;

        reserved.Add(target);
        var stack = new StackSnapshot(ammo);
        Take(farmer, slot, stack, CanLoad);
        batch.Add(() => Confirm(At(farmer, slot, null) && stack.Matches(farmer.CursorSlotItem)
            && CanLoad() && ClickSlot(target, right: true) && stack.Matches(tool.attachments[0])
            && ReferenceEquals(farmer.CursorSlotItem, old)), right: true);
        if (previous is { } outgoing)
            PutBack(farmer, slot, outgoing, () => At(farmer, target, tool) && stack.Matches(tool.attachments[0]));
        return true;
    }

    internal void RequestRing(Farmer farmer, bool left, Ring? old, Ring? next)
    {
        Ring? Equipped() => left ? farmer.leftRing.Value : farmer.rightRing.Value;
        bool Unchanged() => ReferenceEquals(Equipped(), old);
        int slot = FindSlot(farmer, next);
        if (slot < 0 || !Unchanged() || !Begin(farmer, slot))
            return;

        if (next is not null)
            Take(farmer, slot, new(next), Unchanged);
        // A magnet pickup can occupy the vacated slot between clicks. Never overwrite it.
        int ReturnSlot() => At(farmer, slot, null) ? slot : FindSlot(farmer, null);
        batch.Add(() => Confirm((old is null || ReturnSlot() >= 0) && ReferenceEquals(farmer.CursorSlotItem, next)
            && Unchanged() && Click(page!.equipmentIcons.Find(icon => icon.name == (left ? "Left Ring" : "Right Ring")))
            && ReferenceEquals(Equipped(), next) && ReferenceEquals(farmer.CursorSlotItem, old)));
        if (old is not null)
            batch.Add(() =>
            {
                int destination = ReturnSlot();
                return Confirm(destination >= 0 && ReferenceEquals(Equipped(), next)
                    && ReferenceEquals(farmer.CursorSlotItem, old) && ClickSlot(destination)
                    && farmer.CursorSlotItem is null && ReferenceEquals(farmer.Items[destination], old));
            });
    }

    internal bool RequestHold(Farmer farmer, SObject original, Func<SObject?, HoldDecision> decide)
    {
        int slot = FindSlot(farmer, original);
        if (slot < 0 || !Begin(farmer, slot))
            return false;

        // The conditional trash click is appended after pickup, so no later request may interleave.
        holdPending = true;
        var stack = new StackSnapshot(original);
        Take(farmer, slot, stack, () => decide(null) == HoldDecision.Wait);
        batch.Add(() =>
        {
            if (slot >= farmer.MaxItems || slot >= farmer.Items.Count || !stack.Matches(farmer.CursorSlotItem))
                return MenuStep.Abort;
            if (farmer.Items[slot] is null)
            {
                return decide(null) switch
                {
                    HoldDecision.Wait => MenuStep.Wait,
                    HoldDecision.Return => Confirm(ClickSlot(slot) && stack.Matches(farmer.Items[slot]) && farmer.CursorSlotItem is null),
                    _ => MenuStep.Abort
                };
            }
            if (farmer.Items[slot] is not SObject drop || drop.GetType() != typeof(SObject)
                || ReferenceEquals(original, drop) || drop.canStackWith(original) || !drop.canBeTrashed()
                || decide(drop) != HoldDecision.Trash)
                return MenuStep.Abort;

            var incoming = new StackSnapshot(drop);
            if (!ClickSlot(slot) || !stack.Matches(farmer.Items[slot]) || !incoming.Matches(farmer.CursorSlotItem))
                return MenuStep.Abort;
            batch.Add(() =>
            {
                if (!At(farmer, slot, original) || !stack.Matches(original) || !incoming.Matches(farmer.CursorSlotItem)
                    || decide(drop) != HoldDecision.Trash || !drop.canBeTrashed())
                    return MenuStep.Abort;
                int expectedMoney = farmer.Money + Utility.getTrashReclamationPrice(drop, farmer);
                return Confirm(Click(page!.trashCan) && farmer.CursorSlotItem is null && farmer.Money == expectedMoney
                    && At(farmer, slot, original) && stack.Matches(original));
            });
            return MenuStep.Confirmed;
        });
        return true;
    }

    private bool Begin(Farmer farmer, int slot)
    {
        if (RequestsBlocked || holdPending || !CanOpen())
            return false;
        origin ??= farmer.currentLocation;
        return ReferenceEquals(origin, farmer.currentLocation) && reserved.Add(slot);
    }

    private void Take(Farmer farmer, int slot, StackSnapshot stack, Func<bool> allowed) =>
        batch.Add(() => Confirm(farmer.CursorSlotItem is null && At(farmer, slot, stack.Item)
            && stack.Matches(stack.Item) && allowed() && ClickSlot(slot) && stack.Matches(farmer.CursorSlotItem)
            && At(farmer, slot, null)));

    private void PutBack(Farmer farmer, int slot, StackSnapshot stack, Func<bool> allowed) =>
        batch.Add(() => Confirm(stack.Matches(farmer.CursorSlotItem) && At(farmer, slot, null) && allowed()
            && ClickSlot(slot) && farmer.CursorSlotItem is null && At(farmer, slot, stack.Item)));

    private static MenuStep Confirm(bool success) => success ? MenuStep.Confirmed : MenuStep.Abort;

    private static int FindSlot(Farmer farmer, Item? item)
    {
        for (int slot = 0; slot < Math.Min(farmer.MaxItems, farmer.Items.Count); slot++)
            if (ReferenceEquals(farmer.Items[slot], item))
                return slot;
        return -1;
    }

    private static bool At(Farmer farmer, int slot, Item? item) => slot < farmer.MaxItems && slot < farmer.Items.Count
        && ReferenceEquals(farmer.Items[slot], item);

    private bool ClickSlot(int slot, bool right = false)
    {
        InventoryMenu grid = page!.inventory;
        if (!ReferenceEquals(grid.actualInventory, Game1.player.Items) || slot >= grid.inventory.Count)
            return false;
        ClickableComponent cell = grid.inventory[slot];
        var point = cell.bounds.Center;
        return grid.getInventoryPositionOfClick(point.X, point.Y) == slot && Click(cell, right);
    }

    private bool Click(ClickableComponent? component, bool right = false)
    {
        if (component is null || !component.visible || !IsMyPage)
            return false;
        var point = component.bounds.Center;
        if (point.X < 0 || point.X >= Game1.uiViewport.Width || point.Y < 0 || point.Y >= Game1.uiViewport.Height)
            return false;
        Game1.InUIMode(() =>
        {
            if (right)
                menu!.receiveRightClick(point.X, point.Y);
            else
                menu!.receiveLeftClick(point.X, point.Y);
        });
        return IsMyPage;
    }
}
