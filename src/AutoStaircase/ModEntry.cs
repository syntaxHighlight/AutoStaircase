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
    private ModConfig config = null!;
    private PerScreen<DescentRun> runs = null!;

    public override object GetApi() => new AutomationStatus(() => Context.IsWorldReady ? runs.Value.MiningActivity : null);

    public override void Entry(IModHelper helper)
    {
        config = helper.ReadConfig<ModConfig>();
        config.Validate(helper.Translation);
        runs = new PerScreen<DescentRun>(() => new DescentRun(helper, Monitor));

        helper.Events.GameLoop.GameLaunched += OnGameLaunched;
        helper.Events.GameLoop.UpdateTicking += (_, _) =>
        {
            if (Context.IsWorldReady)
                runs.Value.Update(Game1.player, config);
        };
        helper.Events.GameLoop.ReturnedToTitle += (_, _) => runs.Value.Reset();
        helper.Events.Input.ButtonsChanged += OnButtonsChanged;
    }

    private void OnGameLaunched(object? sender, GameLaunchedEventArgs e)
    {
        new ConfigMenu(Helper, Monitor, ModManifest, () => config, () => config = new ModConfig()).Register();
    }

    private void OnButtonsChanged(object? sender, ButtonsChangedEventArgs e)
    {
        if (!Context.IsWorldReady || !e.Pressed.Any())
            return;

        DescentRun run = runs.Value;
        Farmer farmer = Game1.player;
        bool continuous = config.ContinuousDescent.JustPressed();
        // The continuous shortcut can include the single-descent key.
        bool single = !continuous && config.SingleDescent.JustPressed();
        if (single || continuous)
        {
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

        if (run.Active)
        {
            bool ownsPickupMenu = run.OwnsPickupMenu;
            foreach (SButton button in e.Pressed)
            {
                if (IsManualMovementOrAction(button) || (ownsPickupMenu && IsPhysicalKeyboardPress(button)))
                {
                    run.ResumeManually(farmer);
                    break;
                }
            }
        }
    }

    private static bool IsManualMovementOrAction(SButton button)
    {
        if (button == SButton.MouseLeft)
            return Mouse.GetState().LeftButton == ButtonState.Pressed;
        if (button == SButton.MouseRight)
            return Mouse.GetState().RightButton == ButtonState.Pressed;

        if (button.TryGetKeyboard(out Keys key))
        {
            var options = Game1.options;
            return (ContainsButton(options.moveUpButton, button)
                || ContainsButton(options.moveDownButton, button)
                || ContainsButton(options.moveLeftButton, button)
                || ContainsButton(options.moveRightButton, button)
                || ContainsButton(options.useToolButton, button)
                || ContainsButton(options.actionButton, button))
                && Keyboard.GetState().IsKeyDown(key);
        }

        if (Game1.playerOneIndex < PlayerIndex.One || !button.TryGetController(out Buttons padButton))
            return false;

        GamePadState physicalPad = GamePad.GetState(Game1.playerOneIndex);
        // Match SMAPI's threshold for left-stick direction events.
        const float leftStickDeadZone = 0.2f;
        return button switch
        {
            SButton.LeftThumbstickUp => physicalPad.ThumbSticks.Left.Y > leftStickDeadZone,
            SButton.LeftThumbstickDown => physicalPad.ThumbSticks.Left.Y < -leftStickDeadZone,
            SButton.LeftThumbstickRight => physicalPad.ThumbSticks.Left.X > leftStickDeadZone,
            SButton.LeftThumbstickLeft => physicalPad.ThumbSticks.Left.X < -leftStickDeadZone,
            _ => physicalPad.IsButtonDown(padButton)
        };
    }

    private static bool ContainsButton(InputButton[] bindings, SButton button)
    {
        foreach (InputButton binding in bindings)
        {
            if (binding.ToSButton() == button)
                return true;
        }
        return false;
    }

    private static bool IsPhysicalKeyboardPress(SButton button) =>
        button.TryGetKeyboard(out Keys key) && Keyboard.GetState().IsKeyDown(key);
}

public sealed class AutomationStatus
{
    private readonly Func<bool?> getMiningActivity;

    internal AutomationStatus(Func<bool?> getMiningActivity) => this.getMiningActivity = getMiningActivity;

    /// <summary>Returns true during mining, false during descent, or null when automation is idle.</summary>
    public bool? GetMiningActivity() => getMiningActivity();
}
