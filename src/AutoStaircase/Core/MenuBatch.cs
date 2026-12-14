using System;
using System.Collections.Generic;

namespace AutoStaircase;

internal enum MenuStep { Wait, Confirmed, Abort }

internal sealed class MenuBatch
{
    private readonly Queue<(Func<MenuStep> Click, bool Right)> pending = new();
    private bool? lastButton;

    internal bool HasWork => pending.Count > 0;

    internal void Add(Func<MenuStep> click, bool right = false) => pending.Enqueue((click, right));

    internal void Clear()
    {
        pending.Clear();
        lastButton = null;
    }

    internal MenuStep Advance()
    {
        var next = pending.Peek();
        if (lastButton == next.Right)
        {
            // Consecutive presses of the same button need a release update.
            lastButton = null;
            return MenuStep.Wait;
        }

        MenuStep result = next.Click();
        lastButton = null;
        if (result == MenuStep.Abort)
            Clear();
        else if (result == MenuStep.Confirmed)
        {
            pending.Dequeue();
            lastButton = next.Right;
        }
        return result;
    }

    // Reuse only the measured cost per update. A long wait for debris should not
    // inflate the predicted number of updates for an unrelated ring swap.
    private static MenuTiming solo = new(0, 1d / 60);
    private static MenuTiming multiplayer = new(1d / 60, 1d / 60);

    internal static void Calibrate(bool singlePlayer, MenuTiming sample)
    {
        if (singlePlayer)
            solo = sample;
        else
            multiplayer = sample;
    }

    // One right-click can replace a left-button release between two left clicks.
    internal static double Cost(int clicks, bool alreadyOpen, bool clockPaused, int preference, int rightClicks = 0)
    {
        if (clicks == 0)
            return 0;
        int releases = Math.Max(0, clicks - 1 - 2 * rightClicks);
        if (alreadyOpen)
            releases++; // Include the boundary between two requests in the same menu.
        int inMenu = clicks + releases + (alreadyOpen ? 0 : 1);
        int outside = alreadyOpen ? 0 : 1;
        MenuTiming timing = clockPaused ? solo : multiplayer;
        return outside / 60d + inMenu * TimeCost.Seconds(timing.Game, timing.Real, preference);
    }
}

internal readonly record struct MenuTiming(double Game, double Real)
{
    internal MenuTiming Observe(double gameSeconds, double realSeconds, bool clockRunning) =>
        new(Game + (clockRunning ? gameSeconds : 0), Real + realSeconds);

    internal MenuTiming PerUpdate(int updates) => new(Game / updates, Real / updates);
}
