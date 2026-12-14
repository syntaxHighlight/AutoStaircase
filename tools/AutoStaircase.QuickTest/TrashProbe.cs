using System.Collections;
using System.Reflection;
using Microsoft.Xna.Framework.Input;
using StardewModdingAPI;
using StardewValley;
using StardewValley.Locations;
using StardewValley.Menus;

namespace AutoStaircase.QuickTest;

// Opt in with AUTOSTAIRCASE_TRASH_PROBE=1 (vanilla) or production on the isolated QuickTest launch.
// Only the fixture writes inventory. From Open onward, use vanilla menu clicks and natural pickup.
internal sealed class TrashProbe(IModHelper helper, IMonitor monitor, string mode)
{
    private enum Step { Prepare, EnterMine, Pickup, Open, Production, HandedBack, Hold, WaitForPickup, Swap, Trash, Close, Verify, Batch, Replacement, CheckPickup, HostPickup, Done }

    private IAutomationStatus? automation;
    private bool Coop => mode is "coop" or "coop-production" or "claimed";
    private bool Production => mode is not ("1" or "coop");
    private Step step;
    private Func<bool> advancePickup = null!;
    private Func<bool> advanceBatch = null!;
    private Action verifyBatch = null!;
    private bool observedHold;
    private Farmer? competingFarmer;
    private bool returnedDuringClaim;
    private bool observedSwap;
    private Item? unexpected;
    private int tick;
    private int started;
    private GameMenu menu = null!;
    private Debris debris = null!;
    private Item target = null!;
    private (Item Item, int Stack, int Quality)[] before = [];
    private int money;
    private int price;
    private int Slot => before.Length - 1;

    internal bool AdvanceCoop()
    {
        Require(Coop && Context.IsMultiplayer && !Context.IsMainPlayer);
        tick++;
        if (step == Step.Prepare)
            Prepare(Game1.player);
        else
            Advance(Game1.player);
        return step == Step.Done;
    }

    internal void Update(bool ready)
    {
        if (step == Step.Done)
            return;

        try
        {
            tick++;
            if (tick > 3600)
                throw new TimeoutException($"Timed out at {step}.");
            if (step == Step.Prepare)
            {
                if (ready && Production)
                {
                    Game1.enterMine(1);
                    step = Step.EnterMine;
                }
                else if (ready)
                    Prepare(Game1.player);
                return;
            }
            if (step == Step.EnterMine)
            {
                // SMAPI does not forward movement keys to an unfocused game.
                if (ready && Game1.currentLocation is MineShaft { mineLevel: 1 }
                    && (mode != "pickup" || Game1.game1.IsActive))
                    Prepare(Game1.player);
                return;
            }

            if (step == Step.Pickup)
            {
                if (advancePickup())
                {
                    monitor.Log("[TrashProbe] PASS shared stands, separate stops, boundary, stack capacity, quality, drift, replan, late drops, timeout and native pickup", LogLevel.Info);
                    Finish();
                }
                return;
            }
            Advance(Game1.player);
        }
        catch (Exception ex)
        {
            monitor.Log($"[TrashProbe] FAIL {step} tick={tick}: {ex}", LogLevel.Error);
            Finish();
        }
    }

    private void Prepare(Farmer player)
    {
        Require(Game1.activeClickableMenu is null && player.CursorSlotItem is null && Context.IsMultiplayer == Coop);
        if (mode == "pickup")
        {
            advancePickup = PickupProbe.Start(player, helper, monitor);
            step = Step.Pickup;
            return;
        }
        player.trashCanLevel = Tool.iridium;
        player.Equip(ItemRegistry.Create<StardewValley.Objects.Ring>("(O)527"), player.leftRing);
        for (int i = 0; i < player.MaxItems; i++)
            player.Items[i] = ItemRegistry.Create("(O)390", i == player.MaxItems - 1 ? 17 : 999);
        player.CurrentToolIndex = 0;
        before = player.Items.Select(item => (item, item.Stack, item.Quality)).ToArray();
        money = player.Money;
        target = ItemRegistry.Create("(O)766", 5);
        price = Utility.getTrashReclamationPrice(target, player);
        Require(price > 0 && !player.couldInventoryAcceptThisItem(target));
        debris = Game1.createItemDebris(target, player.getStandingPosition(), 2);
        started = tick;
        Log($"fixture game={Game1.version} SMAPI={Constants.ApiVersion} location={Game1.currentLocation.Name} slots={before.Length} magnet={player.MagneticRadius} trash={player.trashCanLevel} expected={price}");
        step = Step.Open;
    }

    private void Advance(Farmer player)
    {
        Item original = before[Slot].Item;
        bool onGround = Game1.currentLocation.debris.Contains(debris);
        if (step == Step.HostPickup)
        {
            CheckInventory(player, original, null, money);
            Require(Game1.activeClickableMenu is null);
            if (!onGround && Game1.MasterPlayer.Items.Any(item => item is { QualifiedItemId: "(O)766", Stack: 5 }))
            {
                Log("PASS host collected remaining drop, guest inventory and balance unchanged");
                step = Step.Done;
            }
            return;
        }
        if (step == Step.Open)
        {
            if (tick - started < 60)
                return;
            CheckInventory(player, original, null, money);
            Require(onGround && Game1.activeClickableMenu is null && Context.CanPlayerMove);
            if (Production)
            {
                Log($"production request type={debris.debrisType.Value} chunks={debris.Chunks.Count}");
                advanceBatch = RequestProduction(player, replace: false);
                step = Step.Production;
                return;
            }
            Game1.activeClickableMenu = menu = new GameMenu(GameMenu.inventoryTab);
            Log("open");
            step = Step.Hold;
            return;
        }

        if (step == Step.HandedBack)
        {
            Require(automation!.GetMiningActivity() is null && !advanceBatch());
            Require(ReferenceEquals(menu, Game1.activeClickableMenu) && menu.GetCurrentPage() is InventoryPage);
            CheckInventory(player, mode == "hold" ? (onGround ? null : target) : original,
                mode == "hold" ? original : target, money);
            Require(target.Stack == 5);
            if (tick - started >= 12)
            {
                Log($"PASS {mode} handoff, menu and cursor preserved without trash or refund");
                Finish();
            }
            return;
        }

        if (step == Step.Production)
        {
            bool pending;
            if (competingFarmer is not null && ReferenceEquals(player.CursorSlotItem, original))
            {
                Require(onGround && player.Items[Slot] is null);
                var previousOwner = debris.player.Value;
                bool pulling = debris.chunksMoveTowardPlayer;
                try
                {
                    debris.player.Value = competingFarmer;
                    debris.chunksMoveTowardPlayer = true;
                    Require(ReferenceEquals(debris.player.Value, competingFarmer));
                    pending = advanceBatch();
                    returnedDuringClaim = ReferenceEquals(player.Items[Slot], original);
                }
                finally
                {
                    debris.player.Value = previousOwner;
                    debris.chunksMoveTowardPlayer = pulling;
                }
            }
            else
                pending = advanceBatch();
            if (automation is not null)
            {
                Require(pending && automation.GetMiningActivity().HasValue);
                Item cursor = mode == "hold" ? original : target;
                if (!ReferenceEquals(player.CursorSlotItem, cursor))
                    return;

                menu = (GameMenu)Game1.activeClickableMenu;
                Item? slotItem = mode == "hold" ? (onGround ? null : target) : original;
                CheckInventory(player, slotItem, cursor, money);
                automation.StopAutomation();
                Require(automation.GetMiningActivity() is null && !advanceBatch());
                Require(ReferenceEquals(menu, Game1.activeClickableMenu));
                CheckInventory(player, slotItem, cursor, money);
                Log($"stopped during {mode}");
                step = Step.HandedBack;
                started = tick;
                return;
            }
            if (mode is "missing" or "unexpected" or "claimed")
            {
                if (!observedHold && ReferenceEquals(player.CursorSlotItem, original))
                {
                    CheckInventory(player, null, original, money);
                    Require(onGround && pending);
                    observedHold = true;
                    // Inject an external change in the tick between taking and swapping.
                    if (mode == "claimed")
                    {
                        // Keep the pile inside attraction range but outside immediate pickup range.
                        debris.Chunks[0].position.Value = player.getStandingPosition()
                            + new Microsoft.Xna.Framework.Vector2(-32, player.GetAppliedMagneticRadius() / 2 - 32);
                        competingFarmer = Game1.MasterPlayer;
                    }
                    else
                        Game1.currentLocation.debris.Remove(debris);
                    if (mode == "unexpected")
                        player.Items[Slot] = unexpected = ItemRegistry.Create(target.QualifiedItemId, target.Stack);
                    Log($"injected {mode}");
                }
                if (!pending)
                {
                    Require(observedHold && (mode == "claimed" || !onGround));
                    if (mode is "missing" or "claimed")
                    {
                        CheckInventory(player, original, null, money);
                        Require(Game1.activeClickableMenu is null);
                        if (mode == "claimed")
                            Require(returnedDuringClaim && onGround && target.Stack == 5);
                    }
                    else
                    {
                        Require(unexpected is { Stack: 5 } && Game1.activeClickableMenu is GameMenu);
                        CheckInventory(player, unexpected, original, money);
                    }
                    Log($"PASS {mode}, no trash or refund");
                    if (Coop)
                        step = Step.HostPickup;
                    else
                        Finish();
                }
                return;
            }
            Log($"production update pending={pending}");
            if (ReferenceEquals(player.CursorSlotItem, original))
            {
                CheckInventory(player, onGround ? null : target, original, money);
                observedHold = true;
            }
            else if (ReferenceEquals(player.CursorSlotItem, target))
            {
                Require(observedHold && !onGround);
                CheckInventory(player, original, target, money);
                observedSwap = true;
            }
            else
                CheckInventory(player, original, null, observedSwap ? money + price : money);
            if (!pending)
            {
                Require(observedHold && observedSwap);
                step = Step.Verify;
            }
            return;
        }

        if (step == Step.Batch)
        {
            bool pending = advanceBatch();
            if (pending)
            {
                menu ??= (GameMenu)Game1.activeClickableMenu;
                Require(menu is not null && ReferenceEquals(menu, Game1.activeClickableMenu));
                return;
            }
            verifyBatch();
            Log("PASS single menu for ring swap and discard");
            // A cheaper unit (stone) costs more to lose as a stack than the slime.
            player.Items[2] = ItemRegistry.Create("(O)390", 999);
            player.Items[Slot] = ItemRegistry.Create("(O)766", 5);
            before = player.Items.Select(item => (item, item.Stack, item.Quality)).ToArray();
            money = player.Money;
            target = ItemRegistry.Create("(O)72");
            Require(!player.couldInventoryAcceptThisItem(target));
            debris = Game1.createItemDebris(target, player.getStandingPosition(), 2);
            started = tick;
            step = Step.Replacement;
            return;
        }

        if (step == Step.Replacement)
        {
            int elapsed = tick - started;
            if (elapsed < 60)
                return;
            if (elapsed == 60)
            {
                CheckInventory(player, original, null, money);
                Require(onGround && Context.CanPlayerMove);
                advanceBatch = RequestProduction(player, replace: true);
            }
            if (advanceBatch())
                return;
            Require(Game1.activeClickableMenu is null && player.CursorSlotItem is null);
            step = Step.CheckPickup;
            return;
        }

        if (step == Step.CheckPickup)
        {
            if (onGround && tick - started < 240)
                return;
            Require(!onGround && Game1.activeClickableMenu is null);
            CheckInventory(player, target, null, money + price);
            Log("PASS ordinary diamond replaced slime, full stone stacks preserved");
            Finish();
            return;
        }

        if (step == Step.Verify)
        {
            Require(!onGround && Game1.activeClickableMenu is null);
            CheckInventory(player, original, null, money + price);
            if (Coop && tick - started < 120)
                return;
            Log($"PASS reclaimed={player.Money - money}");
            if (Coop)
                step = Step.Done;
            else if (Production)
            {
                StartCombinedBatch(player);
                step = Step.Batch;
            }
            else
                Finish();
            return;
        }

        Require(ReferenceEquals(Game1.activeClickableMenu, menu) && menu.GetCurrentPage() is InventoryPage);
        var page = (InventoryPage)menu.GetCurrentPage();
        var slot = page.inventory.inventory[Slot].bounds.Center;
        switch (step)
        {
            case Step.Hold:
                CheckInventory(player, original, null, money);
                Require(onGround);
                menu.receiveLeftClick(slot.X, slot.Y);
                CheckInventory(player, null, original, money);
                Log("hold");
                started = tick;
                step = Step.WaitForPickup;
                break;
            case Step.WaitForPickup:
                if (player.Items[Slot] is null)
                {
                    CheckInventory(player, null, original, money);
                    if (tick - started >= 120)
                        throw new TimeoutException($"No pickup within 120 ticks, onGround={onGround}, readyToClose={menu.readyToClose()}.");
                    return;
                }
                CheckInventory(player, target, original, money);
                Require(!onGround);
                Log($"pickup wait={tick - started}");
                step = Step.Swap;
                break;
            case Step.Swap:
                CheckInventory(player, target, original, money);
                menu.receiveLeftClick(slot.X, slot.Y);
                CheckInventory(player, original, target, money);
                Log("restore");
                step = Step.Trash;
                break;
            case Step.Trash:
                CheckInventory(player, original, target, money);
                Require(!onGround && target.canBeTrashed() && target.Stack == 5 && target.QualifiedItemId == "(O)766");
                var trash = page.trashCan.bounds.Center;
                menu.receiveLeftClick(trash.X, trash.Y);
                CheckInventory(player, original, null, money + price);
                Log("trash");
                step = Step.Close;
                break;
            case Step.Close:
                CheckInventory(player, original, null, money + price);
                Require(menu.readyToClose());
                menu.receiveKeyPress(Keys.Escape);
                Log("close");
                step = Step.Verify;
                break;
        }
    }

    private void StartCombinedBatch(Farmer player)
    {
        Type type = AppDomain.CurrentDomain.GetAssemblies().Select(a => a.GetType("AutoStaircase.AutomaticInventory")).Single(t => t is not null)!;
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        object inventory = Activator.CreateInstance(type)!;
        var old = player.leftRing.Value;
        var next = ItemRegistry.Create<StardewValley.Objects.Ring>("(O)516");
        var stack = ItemRegistry.Create<StardewValley.Object>("(O)766", 5);
        player.Items[1] = next;
        player.Items[2] = stack;
        type.GetMethod("RequestRing", flags)!.Invoke(inventory, [player, true, old, next]);
        Require(type.GetMethod("RequestDiscard", flags)!.Invoke(inventory, [player, stack, (Func<bool>)(() => stack.Stack == 5)]) is true);
        advanceBatch = BatchUpdates(player, type, inventory);
        verifyBatch = () =>
        {
            Require(menu is not null && Game1.activeClickableMenu is null && player.CursorSlotItem is null);
            Require(ReferenceEquals(player.leftRing.Value, next) && ReferenceEquals(player.Items[1], old));
            Require(player.Items[2] is null && player.Money == money + 2 * price);
            for (int i = 0; i < before.Length; ++i)
                if (i != 1 && i != 2)
                    Require(ReferenceEquals(player.Items[i], before[i].Item) && player.Items[i].Stack == before[i].Stack);
        };
    }

    // Keep the test dependency on internal production types inside this adapter. No live config is changed.
    private Func<bool> RequestProduction(Farmer player, bool replace)
    {
        const BindingFlags instance = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
        Type configType = AppDomain.CurrentDomain.GetAssemblies().Select(a => a.GetType("AutoStaircase.ModConfig")).Single(t => t is not null)!;
        Type Resolve(string name) => configType.Assembly.GetType($"AutoStaircase.{name}", throwOnError: true)!;
        object config = Activator.CreateInstance(configType)!;
        var items = (IDictionary)configType.GetProperty("MinesItems")!.GetValue(config)!;
        object discard = Enum.Parse(Resolve("ItemHandling"), "Discard");
        items["(O)766"] = discard;
        if (replace)
        {
            items.Remove(target.QualifiedItemId);
            items["(O)390"] = discard;
            var values = (Dictionary<string, int?>)configType.GetProperty("ItemValues")!.GetValue(config)!;
            values[target.QualifiedItemId] = 750;
            values["(O)390"] = 2;
            values["(O)766"] = 5;
        }
        object policy = configType.GetMethod("ItemPolicy", instance)!.Invoke(config, [Game1.currentLocation])!;

        Type inventoryType = Resolve("AutomaticInventory");
        object inventory;
        if (mode is "hold" or "takeover")
        {
            automation = helper.ModRegistry.GetApi<IAutomationStatus>("unlikely.AutoStaircase")!;
            Require(automation.StartContinuous());
            inventory = helper.Reflection.GetField<object>(ModEntry.CurrentController(helper), "automaticInventory").GetValue();
        }
        else
            inventory = Activator.CreateInstance(inventoryType)!;
        Type contextType = Resolve("AtomicExecutionContext");
        object context = Activator.CreateInstance(contextType)!;
        void Set(string name, object value) => contextType.GetProperty(name, instance)!.SetValue(context, value);
        Set("Mine", Game1.currentLocation);
        Set("Farmer", player);
        Set("Config", config);
        Set("Policy", policy);
        Set("ValuePerSecond", 1d);
        Set("IsPickupSafe", (Func<bool>)(() => true));
        Set("ChestRewards", new HashSet<Debris>());
        object loot = Activator.CreateInstance(Resolve("Loot"))!;
        Set("Loot", loot);
        Set("AutomaticInventory", inventory);

        const BindingFlags methods = BindingFlags.Static | BindingFlags.NonPublic;
        Type cleanup = Resolve("InventoryCleanup");
        if (Coop)
        {
            var hasWork = inventoryType.GetProperty("HasWork", instance)!.GetMethod!.CreateDelegate<Func<bool>>(inventory);
            var recover = cleanup.GetMethod("TryRecover", methods)!;
            Require(recover.Invoke(null, [context, debris]) is false && !hasWork());
            configType.GetProperty("AllowMultiplayerTrashRecovery")!.SetValue(config, true);
            Set("IsPickupSafe", (Func<bool>)(() => false));
            Require(recover.Invoke(null, [context, debris]) is false && !hasWork());
            Set("IsPickupSafe", (Func<bool>)(() => true));
            Log("PASS rejected opt-out and unsafe requests");
        }
        if (replace)
        {
            Set("Valuation", Activator.CreateInstance(Resolve("MiningValue"), instance, null, [player, config, policy], null)!);
            object?[] args = [debris, null];
            Require(loot.GetType().GetMethod("TryGetDropInfo", instance)!.Invoke(loot, args) is true);
            var free = cleanup.GetMethods(methods).Single(m => m.Name == "TryFreeSlot" && m.GetParameters()[1].ParameterType == typeof(Debris));
            Require(free.Invoke(null, [context, debris, args[1], Array.Empty<string>(), false]) is true);
        }
        else
            Require(cleanup.GetMethod("TryRecover", methods)!.Invoke(null, [context, debris]) is true);
        // A live controller advances its own batch in UpdateTicking. Only observe it here.
        if (automation is not null)
            return inventoryType.GetProperty("HasWork", instance)!.GetMethod!.CreateDelegate<Func<bool>>(inventory);
        return BatchUpdates(player, inventoryType, inventory, expectAbort: mode == "unexpected");
    }

    private static Func<bool> BatchUpdates(Farmer player, Type inventoryType, object inventory, bool expectAbort = false)
    {
        const BindingFlags instance = BindingFlags.Instance | BindingFlags.NonPublic;
        var advance = inventoryType.GetMethod("Tick", instance)!.CreateDelegate<Func<Farmer, bool>>(inventory);
        var hasWork = inventoryType.GetProperty("HasWork", instance)!.GetMethod!.CreateDelegate<Func<bool>>(inventory);
        return () =>
        {
            bool ok = advance(player);
            bool pending = hasWork();
            Require(ok == (pending || !expectAbort));
            return pending;
        };
    }

    private void CheckInventory(Farmer player, Item? slot, Item? cursor, int expectedMoney)
    {
        Require(player.Money == expectedMoney && ReferenceEquals(player.CursorSlotItem, cursor));
        Require(player.Items.Count == before.Length && ReferenceEquals(player.Items[Slot], slot));
        for (int i = 0; i < before.Length; i++)
        {
            var (item, stack, quality) = before[i];
            Require(item.Stack == stack && item.Quality == quality && (i == Slot || ReferenceEquals(player.Items[i], item)));
        }
    }

    private void Log(string action)
    {
        Farmer player = Game1.player;
        monitor.Log($"[TrashProbe] {action} tick={tick} clock={Game1.timeOfDay}+{Game1.gameTimeInterval} money={player.Money} slot={Describe(player.Items[Slot])} cursor={Describe(player.CursorSlotItem)}", LogLevel.Info);
        static string Describe(Item? item) => item is null ? "-" : $"{item.QualifiedItemId}x{item.Stack}";
    }

    private static void Require(bool condition, [System.Runtime.CompilerServices.CallerArgumentExpression("condition")] string? check = null)
    {
        if (!condition)
            throw new InvalidOperationException(check);
    }

    private void Finish()
    {
        step = Step.Done;
        Game1.quit = true;
    }
}
