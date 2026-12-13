using System.Net;
using System.Reflection.Emit;
using HarmonyLib;
using StardewModdingAPI;
using StardewValley;
using StardewValley.Locations;
using StardewValley.Menus;
using StardewValley.Network;

namespace AutoStaircase.QuickTest;

// Two temporary local processes. The host is instrumented, not a vanilla compatibility test.
internal sealed class CoopProbe(IModHelper helper, IMonitor monitor, bool host)
{
    private enum Step { Title, Farm, Listening, Select, Join, Mine, Verify, Returned, Recovery, Meet, Descend, Done }
    private Step step;
    private int ticks;
    private bool connected;
    private bool observedReturn;
    private int initialMoney;
    private int observedRefund;
    private int enterMineAt;
    private bool collected;
    private readonly Queue<string> scenarios = new(["coop", "coop-production", "claimed"]);
    private TrashProbe recovery = null!;
    private int stopped;
    private int clock;
    private Action verify = null!;
    private CoopDescentProbe? descent;

    // Restrict the native LAN server before the game creates its socket.
    private static IEnumerable<CodeInstruction> BindLoopback(IEnumerable<CodeInstruction> instructions)
    {
        bool found = false;
        foreach (var op in instructions)
        {
            yield return op;
            if (op.opcode != OpCodes.Newobj || op.operand is not System.Reflection.ConstructorInfo ctor
                || ctor.DeclaringType?.FullName != "Lidgren.Network.NetPeerConfiguration")
                continue;
            yield return new CodeInstruction(OpCodes.Dup);
            yield return new CodeInstruction(OpCodes.Ldsfld, AccessTools.Field(typeof(IPAddress), nameof(IPAddress.Loopback)));
            yield return new CodeInstruction(OpCodes.Callvirt, AccessTools.PropertySetter(ctor.DeclaringType, "LocalAddress"));
            found = true;
        }
        if (!found)
            throw new InvalidOperationException("Cannot restrict test host to loopback.");
    }

    internal void Update()
    {
        if (step == Step.Done)
            return;
        try
        {
            if (++ticks > (host ? 7200 : 1800))
                throw new TimeoutException($"menu={Game1.activeClickableMenu?.GetType().Name} sub={TitleMenu.subMenu?.GetType().Name}");
            if (step == Step.Title && Game1.activeClickableMenu is TitleMenu title && TitleMenu.subMenu is null)
            {
                bool installed = helper.ModRegistry.IsLoaded("unlikely.AutoStaircase");
                Log($"{(host ? "HOST" : "GUEST")} AutoStaircase={installed}");
                if (installed == host)
                    throw new InvalidOperationException("Co-op probe requires AutoStaircase on the guest only.");
                new Harmony("unlikely.AutoStaircase.QuickTest.Loopback").Patch(
                    host ? AccessTools.Method(typeof(LidgrenServer), "initialize")
                         : AccessTools.Method(typeof(LidgrenClient), "connectImpl"),
                    transpiler: new HarmonyMethod(typeof(CoopProbe), nameof(BindLoopback)));
                if (host)
                {
                    Game1.whichFarm = 0;
                    Game1.startingCabins = 1;
                    Game1.player.Name = "TestHost";
                    Game1.player.farmName.Value = "CoopProbe";
                    Game1.player.favoriteThing.Value = "Mining";
                    title.createdNewCharacter(skipIntro: true);
                    step = Step.Farm;
                }
                else
                {
                    TitleMenu.subMenu = new FarmhandMenu(new LidgrenClient("127.0.0.1"));
                    step = Step.Select;
                }
                return;
            }
            if (step == Step.Farm && Context.IsWorldReady && Context.CanPlayerMove && !Game1.fadeToBlack)
            {
                Game1.StartLocalMultiplayerIfNecessary();
                initialMoney = Game1.player.Money;
                step = Step.Listening;
                Log($"HOST ready pid={Environment.ProcessId} cabin={Game1.getAllFarmhands().Single().UniqueMultiplayerID}");
            }
            if (step == Step.Listening)
            {
                if (!connected && Game1.otherFarmers.Count > 0)
                {
                    connected = true;
                    Log("HOST connected");
                }
                if (!observedReturn && Game1.otherFarmers.Values.SingleOrDefault() is { currentLocation: MineShaft { mineLevel: 1 } } guest
                    && guest.Items[guest.MaxItems - 1] is { QualifiedItemId: "(O)390", Stack: 17 })
                {
                    observedReturn = true;
                    Log("HOST observed 17 stones in guest slot on mine level 1");
                }
                if (Game1.player.Money != initialMoney)
                {
                    int refund = Game1.player.Money - initialMoney;
                    if ((refund != observedRefund && refund != observedRefund + 15) || refund > 30)
                        throw new InvalidOperationException("Unexpected shared balance.");
                    if (refund != observedRefund && Game1.otherFarmers.Values.SingleOrDefault() is { } remote
                        && remote.Items[remote.MaxItems - 1] is { QualifiedItemId: "(O)390", Stack: 17 }
                        && remote.Items.Take(remote.MaxItems - 1).All(item => item is { QualifiedItemId: "(O)390", Stack: 999 }))
                    {
                        observedRefund = refund;
                        if (refund == 30)
                            enterMineAt = ticks + 180;
                        Log($"HOST observed full stone inventory and shared refund {initialMoney} -> {Game1.player.Money}");
                    }
                }
                if (ticks == enterMineAt)
                {
                    Game1.enterMine(1);
                    Log("HOST entering mine for remaining drop");
                }
                if (!collected && Game1.currentLocation is MineShaft { mineLevel: 1 }
                    && Game1.player.Items.Any(item => item is { QualifiedItemId: "(O)766", Stack: 5 }))
                {
                    collected = true;
                    Log("HOST collected remaining five slime");
                }
                if (collected && Game1.otherFarmers.Values.SingleOrDefault() is { } visitor)
                {
                    descent ??= new CoopDescentProbe(helper, Log);
                    descent.ObserveHost(visitor);
                }
                if (connected && Game1.otherFarmers.Count == 0)
                {
                    if (!observedReturn || descent?.Synced != true || observedRefund != 30 || Game1.player.Money != initialMoney + 30)
                        throw new InvalidOperationException("Guest disconnected before inventory sync.");
                    Finish("PASS host observed guest inventory and disconnect");
                }
                return;
            }
            if (step == Step.Select && TitleMenu.subMenu is FarmhandMenu menu)
            {
                var slots = helper.Reflection.GetField<List<LoadGameMenu.MenuSlot>>(menu, "menuSlots").GetValue();
                if (slots.Count == 1)
                {
                    if (slots[0] is not LoadGameMenu.SaveFileSlot cabin
                        || cabin.Farmer.UniqueMultiplayerID.ToString() != Environment.GetEnvironmentVariable("AUTOSTAIRCASE_TEST_CABIN"))
                        throw new InvalidOperationException("Unexpected test cabin.");
                    slots[0].Activate();
                    step = Step.Join;
                    Log("GUEST selected");
                }
                return;
            }
            if (step == Step.Join && Game1.activeClickableMenu is CharacterCustomization form)
            {
                helper.Reflection.GetField<TextBox>(form, "nameBox").GetValue().Text = "TestGuest";
                helper.Reflection.GetField<TextBox>(form, "favThingBox").GetValue().Text = "Mining";
                var ok = helper.Reflection.GetField<ClickableTextureComponent>(form, "okButton").GetValue().bounds.Center;
                form.receiveLeftClick(ok.X, ok.Y);
                return;
            }
            if (step == Step.Join && Context.IsWorldReady && Context.CanPlayerMove && !Game1.fadeToBlack)
            {
                if (!Context.IsMultiplayer || Context.IsMainPlayer || Game1.MasterPlayer.Name != "TestHost")
                    throw new InvalidOperationException("Expected test farmhand.");
                Game1.enterMine(1);
                step = Step.Mine;
                Log("GUEST joined");
                return;
            }
            if (step == Step.Mine && Game1.currentLocation is MineShaft { mineLevel: 1 }
                && Context.CanPlayerMove && !Game1.fadeToBlack)
            {
                var api = helper.ModRegistry.GetApi<IAutomationStatus>("unlikely.AutoStaircase")!;
                if (Game1.player.Items[Game1.player.MaxItems - 1] is not null)
                    throw new InvalidOperationException("Expected an empty test slot.");
                Game1.player.Items[Game1.player.MaxItems - 1] = ItemRegistry.Create("(O)390", 17);
                if (!api.StartContinuous())
                    throw new InvalidOperationException("Could not start.");
                verify = HandoffProbe.HoldCursor(Game1.player, api);
                api.StopAutomation();
                verify();
                clock = Game1.timeOfDay;
                stopped = ticks;
                step = Step.Verify;
                Log($"GUEST stopped with inventory open, cursor=(O)390x17 clock={clock}");
            }
            if (step == Step.Verify)
            {
                verify();
                if (!Context.IsMultiplayer || Context.IsMainPlayer)
                    throw new InvalidOperationException("Guest disconnected.");
                if (ticks - stopped >= 30 && clock != Game1.timeOfDay)
                {
                    Log($"GUEST cursor preserved for {ticks - stopped} updates, clock {clock} -> {Game1.timeOfDay}");
                    var inventoryMenu = (GameMenu)Game1.activeClickableMenu;
                    var page = (InventoryPage)inventoryMenu.GetCurrentPage();
                    var center = page.inventory.inventory[Game1.player.MaxItems - 1].bounds.Center;
                    inventoryMenu.receiveLeftClick(center.X, center.Y);
                    stopped = ticks;
                    step = Step.Returned;
                }
            }
            if (step == Step.Returned)
            {
                if (!Context.IsMultiplayer || Game1.player.CursorSlotItem is not null
                    || Game1.player.Items[Game1.player.MaxItems - 1] is not { QualifiedItemId: "(O)390", Stack: 17 })
                    throw new InvalidOperationException("Failed to return the stack.");
                if (ticks - stopped >= 90)
                {
                    Game1.activeClickableMenu.receiveKeyPress(Microsoft.Xna.Framework.Input.Keys.Escape);
                    recovery = new TrashProbe(helper, monitor, scenarios.Dequeue());
                    step = Step.Recovery;
                    Log("GUEST stack returned, starting native menu checks");
                }
            }
            else if (step == Step.Recovery && recovery.AdvanceCoop())
            {
                if (scenarios.TryDequeue(out string? scenario))
                {
                    Log($"GUEST starting {scenario}");
                    recovery = new TrashProbe(helper, monitor, scenario);
                }
                else
                {
                    descent = new CoopDescentProbe(helper, Log);
                    Game1.enterMine(121);
                    step = Step.Meet;
                }
            }
            else if (step == Step.Meet && descent!.StartGuest())
                step = Step.Descend;
            else if (step == Step.Descend && descent!.CheckGuest())
                Finish("PASS guest cursor, refunds, competing pickup and single descent");
        }
        catch (Exception ex)
        {
            monitor.Log($"[CoopProbe] FAIL {step} ticks={ticks}: {ex}", LogLevel.Error);
            Finish("aborted");
        }
    }

    private void Log(string text) => monitor.Log($"[CoopProbe] {text} ticks={ticks}", LogLevel.Info);

    private void Finish(string text)
    {
        Log(text);
        step = Step.Done;
        Game1.quit = true;
    }
}
