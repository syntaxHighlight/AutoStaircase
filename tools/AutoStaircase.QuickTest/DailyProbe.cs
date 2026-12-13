using System.Reflection;
using StardewModdingAPI;
using StardewValley;
using StardewValley.Menus;

namespace AutoStaircase.QuickTest;

// AUTOSTAIRCASE_DAILY_PROBE=1. The controller and its config are private to this isolated test.
internal sealed class DailyProbe(IModHelper helper, IMonitor monitor, string mode)
{
    private const int InitialHealth = 20;
    private const int FoodSlot = 9;
    private const int ManualTicks = 5;
    private int tick;
    private int started;
    private int settled;
    private bool sawQuestion;
    private DialogueBox? interrupted;
    private DialogueBox? declined;
    private int interruptedAt;
    private int declines;
    private GameMenu? playerMenu;
    private int heldSlot;
    private Item held = null!;
    private Microsoft.Xna.Framework.Point menuSlot;
    private Microsoft.Xna.Framework.Vector2 menuPosition;
    private string OtherSetting => phase == 0 ? "DailyDrinkBuff" : "DailyHealing";
    private bool sawEating;
    private bool done;
    private bool enteringMine;
    private bool mining;
    private Action<bool> setMining = null!;
    private Item supply = null!;
    private object config = null!;
    private int phase;
    private int startHealth;
    private int originalSlot;
    private int shifted;
    private int selected;
    private Item?[] inventory = [];
    private static readonly (string Setting, string ItemId, Func<Farmer, bool> Success)[] Cases =
    [
        ("DailyHealing", "(O)424", p => p.health >= 40),
        ("DailyFoodBuff", "(O)226", p => p.hasBuff("food") && !p.hasBuff("drink")),
        ("DailyDrinkBuff", "(O)253", p => p.hasBuff("food") && p.hasBuff("drink")),
        ("DailyDebuffRemedy", "(O)829", p => !p.hasBuff(Buff.nauseous))
    ];
    private Action<bool>? update;

    internal void Update(bool ready)
    {
        if (done)
            return;
        try
        {
            if (++tick > 3600)
                throw new TimeoutException("Farm did not become playable.");
            if (update is null)
            {
                if (!ready)
                    return;
                if (mode == "switch")
                {
                    if (!enteringMine)
                    {
                        enteringMine = true;
                        Game1.enterMine(1);
                        return;
                    }
                    if (Game1.currentLocation is not StardewValley.Locations.MineShaft { mineLevel: 1 })
                        return;
                }
                Prepare(Game1.player);
                return;
            }

            Farmer player = Game1.player;
            int elapsed = tick - started;
            if (playerMenu is not null)
            {
                // No manual flag while the player is thinking with the stack on the cursor.
                update(false);
                Require(ReferenceEquals(Game1.activeClickableMenu, playerMenu)
                    && ReferenceEquals(player.CursorSlotItem, held) && held.Stack == 17 && player.Items[heldSlot] is null
                    && ReferenceEquals(player.Items[originalSlot], supply)
                    && player.CurrentToolIndex == 0 && !player.isEating && supply.Stack == 3
                    && player.Position == menuPosition && player.health == startHealth);
                if (elapsed < 12)
                    return;
                playerMenu.receiveLeftClick(menuSlot.X, menuSlot.Y);
                Require(ReferenceEquals(player.Items[heldSlot], held) && player.CursorSlotItem is null);
                playerMenu.receiveKeyPress(Microsoft.Xna.Framework.Input.Keys.Escape);
                Require(Game1.activeClickableMenu is null);
                Log($"PASS {Cases[phase].Setting} left player menu and held stack untouched");
                playerMenu = null;
                started = tick;
                return;
            }
            if (elapsed > 600)
                throw new TimeoutException($"{Cases[phase].Setting} did not finish: slot={player.CurrentToolIndex} question={sawQuestion} eating={sawEating} hp={player.health} stack={supply.Stack} menu={Game1.activeClickableMenu?.GetType().Name}.");

            if (interrupted is not null)
            {
                CheckInterruption(player, interrupted);
                return;
            }

            bool manual = elapsed <= ManualTicks;
            update(manual);
            VerifySelection(player, manual);
            Require(supply.Stack is 2 or 3);
            if (manual)
            {
                Require(player.CurrentToolIndex == 0 && player.health == startHealth && supply.Stack == 3);
                Require(!player.isEating && Game1.activeClickableMenu is null && !Game1.dialogueUp);
                if (elapsed == ManualTicks)
                    Log("manual input retained control");
                return;
            }

            if (mode == "switch" && tick == selected)
            {
                Require(!mining && supply.Stack == 3);
                setMining(true);
                Log("started mining after daily selection");
            }
            if (!sawQuestion && Game1.activeClickableMenu is DialogueBox question && !ReferenceEquals(question, declined))
            {
                Require(selected > 0 && tick > selected && player.CurrentToolIndex == FoodSlot
                    && Game1.currentLocation.lastQuestionKey == "Eat");
                if (mode == "interrupt" && declines < 2)
                {
                    interrupted = question;
                    interruptedAt = tick;
                    if (declines == 0)
                    {
                        Set(OtherSetting, true);
                        Set(Cases[phase].Setting, false);
                    }
                    return;
                }
                sawQuestion = true;
                Log("eat question");
            }
            if (!sawEating && player.isEating)
            {
                Require(sawQuestion);
                sawEating = true;
                if (mode == "switch")
                {
                    Require(mining);
                    setMining(false);
                    Require(player.isEating);
                    Log("returned to daily during native eating animation");
                }
                Log("eating");
            }
            if (!sawEating || player.isEating || !Cases[phase].Success(player) || !Context.CanPlayerMove)
                return;

            Require(supply.Stack == 2 && player.health >= 40);
            Require(Game1.activeClickableMenu is null && !Game1.dialogueUp && player.CursorSlotItem is null);
            if (++settled == 10)
            {
                Log($"PASS {Cases[phase].Setting} hp={startHealth}->{player.health} supply=3->{supply.Stack} mining=false menu=none");
                Set(Cases[phase].Setting, false);
                if (mode == "switch" || ++phase == Cases.Length)
                    Finish();
                else
                    StartCase(player);
            }
        }
        catch (Exception ex)
        {
            monitor.Log($"[DailyProbe] FAIL tick={tick}: {ex}", LogLevel.Error);
            Finish();
        }
    }

    private void Set(string setting, bool enabled) => config.GetType().GetProperty(setting)!.SetValue(config, enabled);

    private void CheckInterruption(Farmer player, DialogueBox question)
    {
        int elapsed = tick - interruptedAt;
        update!(declines == 1 && elapsed == 1);
        if (declines == 0 && elapsed == 2)
        {
            Set(Cases[phase].Setting, true);
            Set(OtherSetting, false);
        }

        Require(ReferenceEquals(Game1.activeClickableMenu, question) && !player.isEating);
        Require(player.health == startHealth && ReferenceEquals(player.Items[FoodSlot], supply) && supply.Stack == 3);
        if (elapsed < 30 || question.transitioning)
            return;

        Log($"PASS {Cases[phase].Setting} {(declines == 0 ? "toggle" : "manual")} left question to player");
        question.receiveKeyPress(Microsoft.Xna.Framework.Input.Keys.N);
        declined = question;
        interrupted = null;
        declines++;
    }

    private void Prepare(Farmer player)
    {
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        Type configType = AppDomain.CurrentDomain.GetAssemblies().Select(a => a.GetType("AutoStaircase.ModConfig")).Single(t => t is not null)!;
        config = Activator.CreateInstance(configType)!;
        Type controllerType = configType.Assembly.GetType("AutoStaircase.MiningController", throwOnError: true)!;
        object controller = Activator.CreateInstance(controllerType, flags, null, [helper, monitor], null)!;
        var advance = controllerType.GetMethod("Update", flags)!;
        var active = controllerType.GetProperty("Active", flags)!.GetMethod!.CreateDelegate<Func<bool>>(controller);
        setMining = start =>
        {
            if (start)
                controllerType.GetMethod("Start", flags)!.Invoke(controller, [Game1.currentLocation, player, false]);
            else
                controllerType.GetMethod("Stop", flags)!.Invoke(controller, [player, null]);
            mining = start;
            Require(active() == mining);
        };
        update = manual =>
        {
            advance.Invoke(controller, [player, config, manual]);
            Require(active() == mining);
        };

        Require(player.Items[FoodSlot] is null && player.Items[0] is Tool && !Context.IsMultiplayer);
        player.health = InitialHealth;
        StartCase(player);
    }

    private void StartCase(Farmer player)
    {
        Set(Cases[phase].Setting, true);
        declines = 0;
        if (Cases[phase].Setting == "DailyDebuffRemedy")
            player.applyBuff(new Buff(Buff.nauseous));
        Require(!Cases[phase].Success(player));
        startHealth = player.health;
        settled = 0;
        sawQuestion = sawEating = false;
        supply = ItemRegistry.Create(Cases[phase].ItemId, 3);
        int capacity = phase switch { 0 => 12, 1 => 24, _ => 36 };
        if (player.MaxItems < capacity)
            player.increaseBackpackSize(capacity - player.MaxItems);
        originalSlot = FoodSlot + (phase switch { 0 => 0, 2 => 24, _ => 12 });
        if (phase > 0)
            player.Items[FoodSlot] = null;
        Require(player.Items.Count == capacity && player.Items[originalSlot] is null);
        player.Items[originalSlot] = supply;
        if (mode == "1")
        {
            if (phase == 0)
                player.Items[player.MaxItems - 1] = held = ItemRegistry.Create("(O)390", 17);
            heldSlot = player.Items.IndexOf(held);
            Require(heldSlot >= 0);
        }
        inventory = player.Items.ToArray();
        shifted = selected = 0;
        player.CurrentToolIndex = 0;
        if (mode == "1")
        {
            menuPosition = player.Position;
            Game1.activeClickableMenu = playerMenu = new GameMenu(GameMenu.inventoryTab);
            var page = (InventoryPage)playerMenu.GetCurrentPage();
            menuSlot = page.inventory.inventory[heldSlot].bounds.Center;
            playerMenu.receiveLeftClick(menuSlot.X, menuSlot.Y);
            Require(ReferenceEquals(player.CursorSlotItem, held));
        }
        started = tick;
        Log($"game={Game1.version} SMAPI={Constants.ApiVersion} location={Game1.currentLocation.Name} hp={player.health} supply={supply.Stack} selected={player.CurrentToolIndex}");
    }

    private void VerifySelection(Farmer player, bool manual)
    {
        if (originalSlot != FoodSlot && shifted == 0 && ReferenceEquals(player.Items[FoodSlot], supply))
        {
            Require(!manual && player.CurrentToolIndex == 0 && Game1.activeClickableMenu is null);
            shifted = tick;
            Log($"shift capacity={inventory.Length} slot={originalSlot} -> {FoodSlot}");
        }
        int offset = shifted == 0 ? 0 : originalSlot - FoodSlot;
        for (int slot = 0; slot < inventory.Length; slot++)
            Require(ReferenceEquals(player.Items[slot], inventory[(slot + offset) % inventory.Length]));

        if (selected == 0 && player.CurrentToolIndex == FoodSlot)
        {
            Require(!manual && Game1.activeClickableMenu is null);
            Require(originalSlot == FoodSlot || shifted > 0 && tick > shifted);
            selected = tick;
            Log($"selected slot={FoodSlot}");
        }
    }

    private void Log(string action) => monitor.Log($"[DailyProbe] tick={tick} {action}", LogLevel.Info);

    private static void Require(bool condition, [System.Runtime.CompilerServices.CallerArgumentExpression("condition")] string? check = null)
    {
        if (!condition)
            throw new InvalidOperationException(check);
    }

    private void Finish()
    {
        done = true;
        Game1.quit = true;
    }
}
