using System.Runtime.InteropServices;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Input;
using StardewModdingAPI;
using StardewValley;
using StardewValley.Locations;
using StardewValley.Menus;

namespace AutoStaircase.QuickTest;

// SDL virtual devices exist only inside this isolated process. Exercise the actual
// MonoGame -> SMAPI -> mod input path, without patching the production controller.
internal sealed class GamePadProbe(IModHelper helper, IMonitor monitor)
{
    private enum Step { Prepare, Start, Pressed, Release, Done }
    private enum Input { NativeDown, Down, Drift, Stick, Action }
    private const string Sdl = "libSDL2-2.0.0.dylib";
    [DllImport(Sdl)] private static extern int SDL_JoystickAttachVirtual(int type, int axes, int buttons, int hats);
    [DllImport(Sdl)] private static extern IntPtr SDL_JoystickOpen(int index);
    [DllImport(Sdl)] private static extern int SDL_JoystickSetVirtualAxis(IntPtr device, int axis, short value);
    [DllImport(Sdl)] private static extern int SDL_JoystickSetVirtualButton(IntPtr device, int button, byte state);
    [DllImport(Sdl)] private static extern void SDL_JoystickUpdate();
    [DllImport(Sdl)] private static extern void SDL_JoystickClose(IntPtr device);
    [DllImport(Sdl)] private static extern int SDL_JoystickDetachVirtual(int index);

    private Step step;
    private Input input;
    private int tick, started;
    private int index = -1;
    private IntPtr device;
    private IAutomationStatus api = null!;
    private float startY, nativeDelta;
    private Vector2 start;

    internal void Update(bool ready)
    {
        if (step == Step.Done)
            return;
        try
        {
            if (++tick > 1800 || step != Step.Prepare && tick - started > 240)
                throw new TimeoutException($"step={step} player={Game1.playerOneIndex}");
            switch (step)
            {
                case Step.Prepare when ready:
                    api = helper.ModRegistry.GetApi<IAutomationStatus>("unlikely.AutoStaircase")!;
                    Require(!GamePad.GetState(PlayerIndex.One).IsConnected);
                    index = SDL_JoystickAttachVirtual(1, 6, 21, 0);
                    Require(index >= 0);
                    device = SDL_JoystickOpen(index);
                    Require(device != IntPtr.Zero);
                    // SDL triggers rest at the negative end of the axis range.
                    Require(SDL_JoystickSetVirtualAxis(device, 4, short.MinValue) == 0);
                    Require(SDL_JoystickSetVirtualAxis(device, 5, short.MinValue) == 0);
                    Game1.enterMine(1);
                    started = tick;
                    step = Step.Start;
                    break;
                case Step.Start when ready && Game1.currentLocation is MineShaft { mineLevel: 1 }:
                    Require(Game1.playerOneIndex == PlayerIndex.One && GamePad.GetState(PlayerIndex.One).IsConnected);
                    if (input == Input.NativeDown)
                        start = Game1.player.Position;
                    else
                        Game1.player.Position = start;
                    if (input == Input.Action)
                    {
                        Game1.player.faceDirection(2);
                        Game1.player.Items[9] = ItemRegistry.Create("(O)424", 3);
                        Game1.player.CurrentToolIndex = 9;
                    }
                    if (input != Input.NativeDown)
                        Require(api.StartContinuous() && api.GetMiningActivity().HasValue);
                    startY = Game1.player.Position.Y;
                    Press(true);
                    started = tick;
                    step = Step.Pressed;
                    break;
                case Step.Pressed:
                    CheckPressed();
                    break;
                case Step.Release:
                    Require(api.GetMiningActivity() is null);
                    if (ready && tick - started >= 12)
                    {
                        input++;
                        step = Step.Start;
                    }
                    break;
            }
        }
        catch (Exception ex)
        {
            monitor.Log($"[GamePadProbe] FAIL {step} {input} tick={tick}: {ex}", LogLevel.Error);
            Finish();
        }
    }

    private void CheckPressed()
    {
        var pad = GamePad.GetState(PlayerIndex.One);
        if (tick - started <= 2)
            Log($"input={input} active={api.GetMiningActivity().HasValue} leftY={pad.ThumbSticks.Left.Y} down={pad.DPad.Down} A={pad.Buttons.A} dy={Game1.player.Position.Y - startY}");
        if (input == Input.Drift)
        {
            Vector2 left = pad.ThumbSticks.Left;
            Log($"diagonal={left} active={api.GetMiningActivity().HasValue}");
            Require(Math.Abs(left.X) < 0.2f && Math.Abs(left.Y) < 0.2f && left.LengthSquared() > 0.04f);
            Require(api.GetMiningActivity().HasValue);
            api.StopAutomation();
            Press(false);
            Log("PASS Drift");
            started = tick;
            step = Step.Release;
            return;
        }
        Require(api.GetMiningActivity() is null);
        SButton button = input switch
        {
            Input.Stick => SButton.LeftThumbstickDown,
            Input.Down or Input.NativeDown => SButton.DPadDown,
            _ => SButton.ControllerA
        };
        float delta = Game1.player.Position.Y - startY;
        if (input is Input.NativeDown or Input.Down && tick - started < 8)
            return;
        if (!helper.Input.IsDown(button) && tick - started < 5)
            return;
        Log($"button={button} smapi={helper.Input.GetState(button)} suppressed={helper.Input.IsSuppressed(button)} dy={delta}");
        Require(helper.Input.IsDown(button) && !helper.Input.IsSuppressed(button));
        if (input == Input.NativeDown)
        {
            Require(delta > 0);
            nativeDelta = delta;
        }
        else if (input == Input.Down)
            Require(Math.Abs(nativeDelta - delta) < 0.01f);
        else if (input == Input.Stick)
            Require(delta > 0);
        else
        {
            Log($"action item={Game1.player.CurrentItem?.QualifiedItemId} facing={Game1.player.FacingDirection} menu={Game1.activeClickableMenu?.GetType().Name} question={Game1.currentLocation.lastQuestionKey}");
            Require(Game1.activeClickableMenu is DialogueBox && Game1.currentLocation.lastQuestionKey == "Eat");
        }
        Log($"PASS {input} deltaY={Game1.player.Position.Y - startY} menu={Game1.activeClickableMenu?.GetType().Name}");
        Press(false);
        if (input == Input.Action)
            Finish();
        else
        {
            started = tick;
            step = Step.Release;
        }
    }

    private void Press(bool pressed)
    {
        if (input == Input.Drift)
        {
            short offset = pressed ? (short)11840 : (short)0;
            Require(SDL_JoystickSetVirtualAxis(device, 0, offset) == 0);
            Require(SDL_JoystickSetVirtualAxis(device, 1, offset) == 0);
        }
        else if (input == Input.Stick)
            Require(SDL_JoystickSetVirtualAxis(device, 1, pressed ? short.MaxValue : (short)0) == 0);
        else
            Require(SDL_JoystickSetVirtualButton(device, input == Input.Action ? 0 : 12, (byte)(pressed ? 1 : 0)) == 0);
        SDL_JoystickUpdate();
    }

    private void Finish()
    {
        step = Step.Done;
        if (device != IntPtr.Zero)
            SDL_JoystickClose(device);
        if (index >= 0)
            SDL_JoystickDetachVirtual(index);
        Game1.quit = true;
    }

    private void Log(string message) => monitor.Log($"[GamePadProbe] tick={tick} {message}", LogLevel.Info);

    private static void Require(bool condition, [System.Runtime.CompilerServices.CallerArgumentExpression("condition")] string? check = null)
    {
        if (!condition)
            throw new InvalidOperationException(check);
    }
}
