using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Input;
using StardewModdingAPI;
using StardewModdingAPI.Events;
using StardewModdingAPI.Utilities;
using StardewValley;
using StardewValley.Locations;

namespace AutoStaircase;

public sealed class ModEntry : Mod
{
    // Vanilla movement and SMAPI direction events test each axis independently.
    private const float LeftStickDeadZone = 0.2f;
    private ModConfig config = null!;
    private PerScreen<MiningController> runs = null!;
    private readonly PerScreen<double> lastUpdateMs = new();

    private readonly PerScreen<bool> yieldInput = new();

    public override object GetApi() => new AutomationStatus(
        () => Context.IsWorldReady ? runs.Value.MiningActivity : null,
        TryStartContinuous,
        StopAutomation,
        () => lastUpdateMs.Value,
        EstimateItemValue);

    private double EstimateItemValue(Item item)
    {
        if (!Context.IsWorldReady || item is null)
            return 0.0;

        Farmer farmer = Game1.player;
        GameLocation? loc = farmer.currentLocation;
        MiningItemPolicy policy = loc is not null
            ? config.ItemPolicy(loc)
            : new MiningItemPolicy(config.SkullCavernItems);
        return runs.Value.EstimateItemValue(farmer, config, policy, item);
    }

    private bool TryStartContinuous()
    {
        if (!Context.IsWorldReady || !config.Enabled || !Context.IsPlayerFree)
            return false;

        MiningController run = runs.Value;
        if (run.Active)
            return true;

        Farmer farmer = Game1.player;
        if (farmer.currentLocation is not { } mine || !MineExpedition.IsSupported(mine))
            return false;

        run.Start(mine, farmer, false);
        return run.Active;
    }

    private void StopAutomation()
    {
        if (!Context.IsWorldReady)
            return;

        MiningController run = runs.Value;
        if (run.Active)
        {
            yieldInput.Value = true;
            run.Stop(Game1.player);
        }
    }

    public override void Entry(IModHelper helper)
    {
        config = helper.ReadConfig<ModConfig>();
        config.Validate(helper.Translation);
        SlingshotFire.Install(ModManifest.UniqueID, Monitor);
        runs = new PerScreen<MiningController>(() => new MiningController(helper, Monitor));

        helper.Events.GameLoop.GameLaunched += OnGameLaunched;
        helper.Events.GameLoop.UpdateTicking += (_, _) =>
        {
            if (Context.IsWorldReady)
            {
                long start = System.Diagnostics.Stopwatch.GetTimestamp();
                MiningController run = runs.Value;
                string? device = run.Active || config.DailyPolicy.Enabled ? ManualInputDevice() : null;
                bool manual = device is not null;
                if (run.Active && manual)
                {
                    Monitor.Log($"Manual input from {device}, focused={Game1.game1.IsActive}.", LogLevel.Trace);
                    run.ResumeManually(Game1.player);
                }
                manual |= yieldInput.Value;
                yieldInput.Value = false;
                run.Update(Game1.player, config, manual);
                lastUpdateMs.Value = (System.Diagnostics.Stopwatch.GetTimestamp() - start) * 1000.0
                    / System.Diagnostics.Stopwatch.Frequency;
            }
            else
            {
                lastUpdateMs.Value = 0;
            }
        };
        helper.Events.GameLoop.ReturnedToTitle += (_, _) =>
        {
            yieldInput.Value = false;
            runs.Value.Reset();
            lastUpdateMs.Value = 0;
        };
        helper.Events.Input.ButtonsChanged += OnButtonsChanged;
        helper.Events.Input.MouseWheelScrolled += (_, _) =>
        {
            if (!Context.IsWorldReady)
                return;
            yieldInput.Value = true;
            if (runs.Value.Active)
                runs.Value.ResumeManually(Game1.player);
        };
    }

    private void OnGameLaunched(object? sender, GameLaunchedEventArgs e)
    {
        new ConfigMenu(Helper, Monitor, ModManifest, () => config, () => config = new ModConfig()).Register();
    }

    private void OnButtonsChanged(object? sender, ButtonsChangedEventArgs e)
    {
        if (!Context.IsWorldReady || !e.Pressed.Any())
            return;

        MiningController run = runs.Value;
        Farmer farmer = Game1.player;
        bool continuous = config.ContinuousDescent.JustPressed();
        // The continuous shortcut can include the single-descent key.
        bool single = !continuous && config.SingleDescent.JustPressed();
        if (single || continuous)
        {
            yieldInput.Value = true;
            Helper.Input.SuppressActiveKeybinds(single ? config.SingleDescent : config.ContinuousDescent);
            if (run.Active)
            {
                run.Stop(farmer, Helper.Translation.Get("status.stopped"));
                return;
            }
            if (!config.Enabled || !Context.IsPlayerFree)
                return;
            if (farmer.currentLocation is { } mine && MineExpedition.IsSupported(mine))
                run.Start(mine, farmer, single);
            else
                Game1.addHUDMessage(new HUDMessage(Helper.Translation.Get("status.mine-only")));
            return;
        }

        foreach (SButton button in e.Pressed)
        {
            if (!IsManualMovementOrAction(button)
                && !(run.ControlsMenu && IsPhysicalKeyboardPress(button)))
                continue;

            yieldInput.Value = true;
            if (run.Active)
                run.ResumeManually(farmer);
            break;
        }
    }

    private static string? ManualInputDevice()
    {
        var mouse = Mouse.GetState();
        if (mouse.LeftButton == ButtonState.Pressed || mouse.RightButton == ButtonState.Pressed)
            return "mouse";
        var keyboard = Keyboard.GetState();
        var options = Game1.options;
        if (keyboard.GetPressedKeyCount() > 0 && (Down(options.moveUpButton) || Down(options.moveDownButton) || Down(options.moveLeftButton)
            || Down(options.moveRightButton) || Down(options.useToolButton) || Down(options.actionButton)
            || Down(options.toolbarSwap) || Down(options.menuButton) || Down(options.inventorySlot1)
            || Down(options.inventorySlot2) || Down(options.inventorySlot3) || Down(options.inventorySlot4)
            || Down(options.inventorySlot5) || Down(options.inventorySlot6) || Down(options.inventorySlot7)
            || Down(options.inventorySlot8) || Down(options.inventorySlot9) || Down(options.inventorySlot10)
            || Down(options.inventorySlot11) || Down(options.inventorySlot12)))
            return "keyboard";

        if (Game1.playerOneIndex < PlayerIndex.One)
            return null;
        GamePadState pad = GamePad.GetState(Game1.playerOneIndex);
        Vector2 left = pad.ThumbSticks.Left;
        return Math.Abs(left.X) > LeftStickDeadZone || Math.Abs(left.Y) > LeftStickDeadZone
            || pad.IsButtonDown(Buttons.A)
            || pad.IsButtonDown(Buttons.X) || pad.IsButtonDown(Buttons.LeftShoulder)
            || pad.IsButtonDown(Buttons.RightShoulder) || pad.Triggers.Left > 0.2f || pad.Triggers.Right > 0.2f
            || pad.IsButtonDown(Buttons.DPadUp) || pad.IsButtonDown(Buttons.DPadDown)
            || pad.IsButtonDown(Buttons.DPadLeft) || pad.IsButtonDown(Buttons.DPadRight)
            ? "controller" : null;

        bool Down(InputButton[] bindings)
        {
            foreach (InputButton binding in bindings)
                if (binding.ToSButton().TryGetKeyboard(out Keys key) && keyboard.IsKeyDown(key))
                    return true;
            return false;
        }
    }

    private static bool IsManualMovementOrAction(SButton button)
    {
        if (button == SButton.MouseLeft)
            return Mouse.GetState().LeftButton == ButtonState.Pressed;
        if (button == SButton.MouseRight)
            return Mouse.GetState().RightButton == ButtonState.Pressed;

        if (button.TryGetKeyboard(out Keys key))
            return Keyboard.GetState().IsKeyDown(key) && ManualInputDevice() is not null;

        if (Game1.playerOneIndex < PlayerIndex.One || !button.TryGetController(out Buttons padButton))
            return false;

        GamePadState physicalPad = GamePad.GetState(Game1.playerOneIndex);
        return button switch
        {
            SButton.LeftThumbstickUp => physicalPad.ThumbSticks.Left.Y > LeftStickDeadZone,
            SButton.LeftThumbstickDown => physicalPad.ThumbSticks.Left.Y < -LeftStickDeadZone,
            SButton.LeftThumbstickRight => physicalPad.ThumbSticks.Left.X > LeftStickDeadZone,
            SButton.LeftThumbstickLeft => physicalPad.ThumbSticks.Left.X < -LeftStickDeadZone,
            _ => physicalPad.IsButtonDown(padButton)
        };
    }

    private static bool IsPhysicalKeyboardPress(SButton button) =>
        button.TryGetKeyboard(out Keys key) && Keyboard.GetState().IsKeyDown(key);
}

public sealed class AutomationStatus
{
    private readonly Func<bool?> getMiningActivity;
    private readonly Func<bool> startContinuous;
    private readonly Action stopAutomation;
    private readonly Func<double> getLastUpdateMs;
    private readonly Func<Item, double> estimateItemValue;

    internal AutomationStatus(Func<bool?> getMiningActivity, Func<bool> startContinuous,
        Action stopAutomation, Func<double> getLastUpdateMs, Func<Item, double> estimateItemValue)
    {
        this.getMiningActivity = getMiningActivity;
        this.startContinuous = startContinuous;
        this.stopAutomation = stopAutomation;
        this.getLastUpdateMs = getLastUpdateMs;
        this.estimateItemValue = estimateItemValue;
    }

    /// <summary>Returns true during mining, false during descent, or null when automation is idle.</summary>
    public bool? GetMiningActivity() => getMiningActivity();

    /// <summary>Starts continuous automation if the player is free in a supported mine.</summary>
    public bool StartContinuous() => startContinuous();

    /// <summary>Stops automation if currently active.</summary>
    public void StopAutomation() => stopAutomation();

    /// <summary>Returns the CPU milliseconds spent inside AutoStaircase on the latest update tick.</summary>
    public double GetLastUpdateMilliseconds() => getLastUpdateMs();

    /// <summary>Estimates an item's unit value under the current AutoStaircase pricing and policy.</summary>
    public double EstimateItemValue(Item item) => estimateItemValue(item);
}
