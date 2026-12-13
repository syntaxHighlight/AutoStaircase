using System.Reflection;
using HarmonyLib;
using Microsoft.Xna.Framework.Input;
using StardewModdingAPI;
using StardewValley;
using StardewValley.Locations;
using StardewValley.Menus;
using StardewValley.Objects;

namespace AutoStaircase.QuickTest;

// AUTOSTAIRCASE_HANDOFF_PROBE=1. Only use the public automation API on the live run.
internal sealed class HandoffProbe(IModHelper helper, IMonitor monitor, bool receipt = false)
{
    private enum Step { Prepare, Start, Failure, CheckInput, Decline, Release, Night, Restart, Stop, Verify, HoldUp, Receipt, Unknown, Done }
    private DialogueBox? unknown;
    private bool sawReceipt;

    private Step step;
    private bool checkedFailure;
    private int tick;
    private IAutomationStatus api = null!;
    private Action verify = null!;

    // Isolated process only. Inject one key below SMAPI without sending OS events or
    // changing any of the mod's input handlers. Preserve any other real key presses.
    private SButton simulated;
    private static SButton mouseButton;
    private List<Keys> keys = null!;
    private SButton[] cases = [];
    private int index;
    private float startY;
    private InputButton[]? originalDown;
    private int checkedTicks;
    private Microsoft.Xna.Framework.Vector2 stoppedAt;
    private int stoppedSlot;
    private Item?[] stoppedInventory = [];
    private Ring? stoppedRing;
    private GameMenu? pauseMenu;
    private Toolbar? toolbar;
    private int toolbarIndex;

    internal void EnableInputProbe()
    {
        cases = [SButton.U, SButton.D2, SButton.S, SButton.K, SButton.C, SButton.MouseLeft, SButton.MouseRight, SButton.X];
        new Harmony("unlikely.AutoStaircase.QuickTest.Mouse").Patch(
            AccessTools.DeclaredMethod(typeof(Mouse), "PlatformGetState"),
            postfix: new HarmonyMethod(typeof(HandoffProbe), nameof(IncludeMouseButton)));
        keys = (List<Keys>)AccessTools.Field(typeof(Keyboard), "_keys").GetValue(null)!;
    }

    private static void IncludeMouseButton(ref MouseState __result)
    {
        if (mouseButton == SButton.None)
            return;
        // Aim in the game world, away from HUD elements. Do not move the system pointer.
        var center = (Game1.GlobalToLocal(Game1.viewport, Game1.player.getStandingPosition())
            * Game1.options.zoomLevel).ToPoint();
        __result = new MouseState(center.X, center.Y, __result.ScrollWheelValue,
            mouseButton == SButton.MouseLeft ? ButtonState.Pressed : __result.LeftButton,
            __result.MiddleButton, mouseButton == SButton.MouseRight ? ButtonState.Pressed : __result.RightButton,
            __result.XButton1, __result.XButton2);
    }

    private void CheckInput()
    {
        Farmer farmer = Game1.player;
        bool interaction = simulated is SButton.X or SButton.MouseRight;
        // MonoGame exposes the raw key before SMAPI publishes Pressed. Manual input
        // must already have stopped mining, while the shortcut is an SMAPI binding.
        Require(simulated switch
        {
            SButton.MouseLeft => Mouse.GetState().LeftButton == ButtonState.Pressed,
            SButton.MouseRight => Mouse.GetState().RightButton == ButtonState.Pressed,
            _ => simulated.TryGetKeyboard(out Keys key) && Keyboard.GetState().IsKeyDown(key)
        });
        if (simulated != SButton.U)
            Require(api.GetMiningActivity() is null);
        if (helper.Input.GetState(simulated) == SButtonState.None && ++checkedTicks < 6)
            return;
        Require(api.GetMiningActivity() is null);
        if (!interaction)
            Require(Game1.activeClickableMenu is null);
        if (simulated != SButton.U)
            Require(helper.Input.IsDown(simulated) && !helper.Input.IsSuppressed(simulated));
        if (simulated is SButton.S or SButton.K && farmer.Position.Y <= startY && ++checkedTicks < 8)
            return;
        Log($"received {simulated} slot={farmer.CurrentToolIndex} item={farmer.CurrentItem?.QualifiedItemId} canMove={farmer.CanMove} using={farmer.UsingTool} menu={Game1.activeClickableMenu?.GetType().Name}");
        Require(simulated switch
        {
            SButton.U => helper.Input.IsSuppressed(simulated),
            SButton.D2 => farmer.CurrentToolIndex == 1,
            SButton.S or SButton.K => farmer.Position.Y > startY,
            SButton.X or SButton.MouseRight => Game1.activeClickableMenu is DialogueBox && Game1.currentLocation.lastQuestionKey == "Eat",
            SButton.C or SButton.MouseLeft => farmer.UsingTool,
            _ => false
        });
        Log($"PASS input={simulated} selected={farmer.CurrentToolIndex} deltaY={farmer.Position.Y - startY} using={farmer.UsingTool}");
        if (simulated == SButton.U)
        {
            stoppedAt = farmer.Position;
            stoppedSlot = farmer.CurrentToolIndex;
            stoppedInventory = farmer.Items.ToArray();
            stoppedRing = farmer.leftRing.Value;
        }
        step = interaction ? Step.Decline : Step.Release;
        ClearInput();
        index++;
    }

    private void ClearInput()
    {
        if (simulated != SButton.None && simulated.TryGetKeyboard(out Keys key))
            keys.Remove(key);
        simulated = mouseButton = SButton.None;
        if (toolbar is not null)
        {
            Game1.onScreenMenus.Insert(toolbarIndex, toolbar);
            toolbar = null;
        }
        if (originalDown is not null)
        {
            Game1.options.moveDownButton = originalDown;
            originalDown = null;
        }
    }

    internal void Update(bool ready)
    {
        if (step == Step.Done)
            return;
        try
        {
            if (++tick > 3600)
                throw new TimeoutException($"Timed out at {step}.");
            switch (step)
            {
                case Step.Prepare when ready:
                    api = helper.ModRegistry.GetApi<IAutomationStatus>("unlikely.AutoStaircase")
                        ?? throw new InvalidOperationException("Missing automation API.");
                    Farmer player = Game1.player;
                    player.Equip(ItemRegistry.Create<Ring>("(O)527"), player.leftRing);
                    player.Items[player.MaxItems - 1] = ItemRegistry.Create("(O)390", 17);
                    Game1.enterMine(1);
                    step = Step.Start;
                    break;
                case Step.Start when ready && Context.IsPlayerFree && Game1.currentLocation is MineShaft { mineLevel: 1 }:
                    if (index == cases.Length && cases.Length > 0 && !checkedFailure)
                    {
                        CheckAutomaticFailure(Game1.player);
                        step = Step.Failure;
                        break;
                    }
                    if (index < cases.Length && cases[index] is SButton.X or SButton.MouseRight)
                    {
                        Game1.player.Items[9] ??= ItemRegistry.Create("(O)424", 3);
                        Game1.player.CurrentToolIndex = 9;
                    }
                    Require(api.StartContinuous() && api.GetMiningActivity().HasValue);
                    Log($"started game={Game1.version} SMAPI={Constants.ApiVersion} mine=1");
                    if (receipt)
                    {
                        Game1.player.holdUpItemThenMessage(ItemRegistry.Create("(O)96"));
                        step = Step.HoldUp;
                    }
                    else if (cases.Length == 0)
                        step = Step.Stop;
                    else if (index == cases.Length)
                    {
                        Game1.timeOfDay = 2530;
                        step = Step.Night;
                    }
                    else
                    {
                        Require(Keyboard.GetState().GetPressedKeyCount() == 0);
                        startY = Game1.player.Position.Y;
                        simulated = cases[index];
                        if (simulated.TryGetKeyboard(out Keys key))
                            keys.Add(key);
                        else
                            mouseButton = simulated;
                        // C also counts as a left click. Keep a real cursor over the HUD
                        // from turning the tool-use fixture into a second slot selection.
                        if (simulated == SButton.C)
                        {
                            toolbar = Game1.onScreenMenus.OfType<Toolbar>().Single();
                            toolbarIndex = Game1.onScreenMenus.IndexOf(toolbar);
                            Game1.onScreenMenus.RemoveAt(toolbarIndex);
                        }
                        if (simulated == SButton.K)
                        {
                            originalDown = Game1.options.moveDownButton;
                            Game1.options.moveDownButton = [new InputButton(Keys.K)];
                        }
                        checkedTicks = 0;
                        step = Step.CheckInput;
                    }
                    break;
                case Step.CheckInput:
                    CheckInput();
                    break;
                case Step.Decline:
                    Require(api.GetMiningActivity() is null && Game1.player.Items[9].Stack == 3);
                    if (Game1.activeClickableMenu is DialogueBox { transitioning: false } dialogue)
                    {
                        dialogue.receiveKeyPress(Keys.N);
                        step = Step.Release;
                    }
                    break;
                case Step.Release:
                    Require(api.GetMiningActivity() is null);
                    if (cases[index - 1] == SButton.U)
                    {
                        Require(Game1.player.Position == stoppedAt && Game1.player.CurrentToolIndex == stoppedSlot);
                        Require(ReferenceEquals(Game1.player.leftRing.Value, stoppedRing));
                        Require(Game1.player.Items.SequenceEqual(stoppedInventory, ReferenceEqualityComparer.Instance));
                        Require(Game1.activeClickableMenu is null && Game1.player.CursorSlotItem is null);
                    }
                    if (ready && !Game1.player.UsingTool)
                        step = Step.Start;
                    break;
                case Step.Failure:
                    Require(ReferenceEquals(Game1.activeClickableMenu, pauseMenu) && Game1.player.CursorSlotItem is null);
                    pauseMenu!.receiveKeyPress(Keys.Escape);
                    pauseMenu = null;
                    checkedFailure = true;
                    step = Step.Start;
                    break;
                case Step.Night:
                    Require(api.GetMiningActivity() is null && Game1.activeClickableMenu is GameMenu current && current.currentTab == GameMenu.inventoryTab);
                    if (pauseMenu is null)
                    {
                        pauseMenu = (GameMenu)Game1.activeClickableMenu;
                        return;
                    }
                    Require(ReferenceEquals(pauseMenu, Game1.activeClickableMenu));
                    Log("PASS night cutoff opened a single inventory");
                    pauseMenu.receiveKeyPress(Keys.Escape);
                    step = Step.Restart;
                    break;
                case Step.Restart when ready:
                    Require(api.StartContinuous());
                    verify = HoldCursor(Game1.player, api);
                    Log("inventory open, cursor=(O)390x17");
                    step = Step.Verify;
                    break;
                case Step.HoldUp when Game1.player.FarmerSprite.PauseForSingleAnimation && Game1.player.freezePause > 0:
                    Require(Game1.player.mostRecentlyGrabbedItem?.QualifiedItemId == "(O)96");
                    Game1.player.mostRecentlyGrabbedItem = Game1.player.Items[Game1.player.MaxItems - 1];
                    Log("replaced latest item with stone during native artifact animation");
                    step = Step.Receipt;
                    break;
                case Step.Receipt:
                    Require(api.GetMiningActivity().HasValue);
                    if (Game1.activeClickableMenu is DialogueBox box)
                    {
                        Require(!box.isQuestion && box.characterDialogue is null);
                        sawReceipt = true;
                    }
                    else if (sawReceipt && ready)
                    {
                        Game1.drawObjectDialogue("QuickTest: unrelated dialogue");
                        unknown = (DialogueBox)Game1.activeClickableMenu;
                        step = Step.Unknown;
                    }
                    break;
                case Step.Unknown:
                    Require(ReferenceEquals(unknown, Game1.activeClickableMenu));
                    if (api.GetMiningActivity() is null)
                    {
                        Log("PASS artifact receipt advanced, unrelated dialogue handed back");
                        Finish();
                    }
                    break;
                case Step.Stop:
                    verify = HoldCursor(Game1.player, api);
                    Log("inventory open, cursor=(O)390x17");
                    api.StopAutomation();
                    verify();
                    Log("stopped, state unchanged");
                    step = Step.Verify;
                    break;
                case Step.Verify:
                    verify();
                    Log("next update inactive, state unchanged");
                    CheckDailyDefaults();
                    Log("PASS");
                    Finish();
                    break;
            }
        }
        catch (Exception ex)
        {
            ClearInput();
            monitor.Log($"[HandoffProbe] FAIL {step} tick={tick}: {ex}", LogLevel.Error);
            Finish();
        }
    }

    private void CheckAutomaticFailure(Farmer player)
    {
        // Exercise both preferences without writing to the loaded mod's config.
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        Type configType = AppDomain.CurrentDomain.GetAssemblies().Select(a => a.GetType("AutoStaircase.ModConfig")).Single(t => t is not null)!;
        Type type = configType.Assembly.GetType("AutoStaircase.MiningController", throwOnError: true)!;
        object config = Activator.CreateInstance(configType)!;
        configType.GetProperty("HealingItemIds")!.SetValue(config, Array.Empty<string>());
        int health = player.health;
        player.health = 20;
        foreach (bool pause in new[] { false, true })
        {
            configType.GetProperty("PauseOnAutomaticStop")!.SetValue(config, pause);
            object controller = Activator.CreateInstance(type, flags, null, [helper, monitor], null)!;
            var active = type.GetProperty("Active", flags)!.GetMethod!.CreateDelegate<Func<bool>>(controller);
            type.GetMethod("Start", flags)!.Invoke(controller, [Game1.currentLocation, player, false]);
            Require(active());
            type.GetMethod("Update", flags)!.Invoke(controller, [player, config, false]);
            Require(!active() && player.health == 20 && player.Items[9].Stack == 3);
            if (pause)
            {
                pauseMenu = Game1.activeClickableMenu as GameMenu;
                Require(pauseMenu is not null && pauseMenu.currentTab == GameMenu.inventoryTab);
            }
            else
                Require(Game1.activeClickableMenu is null);
            Log($"PASS missing healing supply pause={pause}");
        }
        player.health = health;
    }

    internal static Action HoldCursor(Farmer player, IAutomationStatus api)
    {
        Require(api.GetMiningActivity().HasValue && Context.IsPlayerFree && Game1.activeClickableMenu is null);
        Require(player.CursorSlotItem is null && !player.UsingTool && !Game1.isWarping);
        var menu = new GameMenu(GameMenu.inventoryTab);
        Game1.activeClickableMenu = menu;
        var page = (InventoryPage)menu.GetCurrentPage();
        int slot = player.MaxItems - 1;
        Item held = player.Items[slot];
        Require(held is { QualifiedItemId: "(O)390", Stack: 17 });
        var center = page.inventory.inventory[slot].bounds.Center;
        menu.receiveLeftClick(center.X, center.Y);
        Require(ReferenceEquals(player.CursorSlotItem, held) && player.Items[slot] is null);

        var location = Game1.currentLocation;
        var position = player.Position;
        int selected = player.CurrentToolIndex;
        var equipment = (player.leftRing.Value, player.rightRing.Value, player.boots.Value, player.hat.Value);
        var inventory = player.Items.Select(item => (Item: item, Stack: item?.Stack)).ToArray();
        return () =>
        {
            Require(api.GetMiningActivity() is null);
            Require(ReferenceEquals(Game1.activeClickableMenu, menu) && ReferenceEquals(menu.GetCurrentPage(), page));
            Require(ReferenceEquals(player.CursorSlotItem, held) && held.Stack == 17);
            Require(ReferenceEquals(Game1.currentLocation, location) && player.Position == position);
            Require(player.CurrentToolIndex == selected && !player.UsingTool);
            Require(equipment == (player.leftRing.Value, player.rightRing.Value, player.boots.Value, player.hat.Value));
            Require(player.Items.Count == inventory.Length);
            for (int i = 0; i < inventory.Length; i++)
                Require(ReferenceEquals(inventory[i].Item, player.Items[i]) && inventory[i].Stack == player.Items[i]?.Stack);
        };
    }

    private void CheckDailyDefaults()
    {
        // Instantiate the loaded mod's config separately. Never read or change the player's live settings.
        Type type = AppDomain.CurrentDomain.GetAssemblies().Select(a => a.GetType("AutoStaircase.ModConfig")).Single(t => t is not null)!;
        object config = Activator.CreateInstance(type)!;
        string[] names = ["DailySelfDefense", "DailyHealing", "DailyFoodBuff", "DailyDrinkBuff", "DailyDebuffRemedy", "DailyProjectileDefense"];
        var flags = names.Select(name => type.GetProperty(name) ?? throw new MissingMemberException(type.Name, name)).ToArray();
        Require(flags.All(flag => flag.GetValue(config) is false));
        foreach (var flag in flags)
        {
            flag.SetValue(config, true);
            Require(flags.All(other => (bool)other.GetValue(config)! == (other == flag)));
            flag.SetValue(config, false);
        }
        Log("isolated config: six daily assists off by default and independently selectable");
    }

    private void Log(string action) => monitor.Log($"[HandoffProbe] tick={tick} {action}", LogLevel.Info);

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
