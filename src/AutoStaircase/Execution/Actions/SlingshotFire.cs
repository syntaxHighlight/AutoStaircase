using System.Diagnostics;
using HarmonyLib;
using Microsoft.Xna.Framework;
using StardewModdingAPI;
using StardewModdingAPI.Utilities;
using StardewValley;
using StardewValley.Projectiles;
using StardewValley.Tools;
using SObject = StardewValley.Object;

namespace AutoStaircase;

/// <summary>Owns one local draw from BeginUsingTool through native release or cancellation.</summary>
internal sealed class SlingshotFire : IDisposable
{
    internal const int RangeTiles = 32;
    private const int DrawTimeoutUpdates = 120;
    private static readonly PerScreen<SlingshotFire?> Active = new();
    private static bool installed;

    private readonly ToolControls.Selection selection;
    private readonly Farmer farmer;
    private readonly GameLocation location;
    private readonly Slingshot tool;
    private readonly SObject ammo;
    private readonly int rounds;
    private readonly bool legacy;
    private readonly Point cursor;
    private readonly int startedAt;
    private readonly long startedTimestamp;
    private bool sampled;

    private SlingshotFire(ToolControls.Selection selection, Point cursor, SObject ammo)
    {
        this.selection = selection;
        farmer = selection.Farmer;
        location = farmer.currentLocation;
        tool = (Slingshot)selection.Tool;
        this.ammo = ammo;
        rounds = ammo.Stack;
        legacy = Game1.options.useLegacySlingshotFiring;
        this.cursor = cursor;
        startedAt = Game1.ticks;
        startedTimestamp = Stopwatch.GetTimestamp();
    }

    internal static void Install(string modId, IMonitor monitor)
    {
        try
        {
            var sample = AccessTools.DeclaredMethod(typeof(Slingshot), "updateAimPos", Type.EmptyTypes);
            if (sample is null || sample.ReturnType != typeof(void) || sample.IsStatic)
                throw new MissingMethodException(nameof(Slingshot), "updateAimPos");
            new Harmony(modId).Patch(sample, prefix: new HarmonyMethod(typeof(SlingshotFire), nameof(SampleAim)));
            installed = true;
        }
        catch (Exception ex)
        {
            monitor.Log($"Automatic explosive ammo disabled. Could not hook native aim sampling: {ex}", LogLevel.Warn);
        }
    }

    internal static bool Supports(Slingshot tool) => installed && tool.GetType() == typeof(Slingshot)
        && ModConfig.IsSlingshot(tool.QualifiedItemId) && !tool.CanAutoFire() && tool.attachments.Count == 1;

    private bool OwnsDraw => Active.Value == this && selection.OwnsSelection
        && farmer == Game1.player && farmer.IsLocalPlayer && farmer.usingSlingshot && farmer.UsingTool
        && tool.lastUser == farmer;

    // Vanilla samples on begin, on each tool update and again inside PerformFire.
    // A reverse draw must still move on the fifth sample to trigger the native latch.
    private static bool SampleAim(Slingshot __instance)
    {
        if (Active.Value is not { } draw || !ReferenceEquals(draw.tool, __instance)
            || !draw.OwnsDraw || draw.location != draw.farmer.currentLocation)
            return true;

        Point aim = draw.legacy && __instance.mouseDragAmount < VanillaActionTiming.LegacyDrawUpdates - 1
            ? draw.farmer.StandingPixel : draw.cursor;
        __instance.aimPos.X = aim.X;
        __instance.aimPos.Y = aim.Y;
        draw.sampled = true;
        return false;
    }

    internal static SlingshotFire? Begin(ToolControls.Selection selection, Point cursor)
    {
        Farmer farmer = selection.Farmer;
        if (Active.Value is not null || !selection.OwnsSelection || farmer != Game1.player || !farmer.IsLocalPlayer
            || farmer.UsingTool || farmer.usingSlingshot || selection.Tool is not Slingshot tool
            || !Supports(tool) || tool.lastUser != farmer
            || tool.attachments[0] is not { QualifiedItemId: Mining.ExplosiveAmmo, Stack: > 0 } ammo)
        {
            selection.Dispose();
            return null;
        }

        var draw = new SlingshotFire(selection, cursor, ammo);
        Active.Value = draw;
        try
        {
            selection.PrepareUse(cursor.ToVector2());
            selection.BeginUse();
            if (draw.OwnsDraw && draw.sampled)
                return draw;
        }
        catch
        {
            draw.Dispose();
            throw;
        }

        draw.Dispose();
        return null;
    }

    internal Point Cursor => cursor;

    internal bool TimedOut => Game1.ticks - startedAt >= DrawTimeoutUpdates
        && (Stopwatch.GetTimestamp() - startedTimestamp) >= 2L * Stopwatch.Frequency;

    internal bool AmmoUnchanged => tool.attachments.Count == 1 && ReferenceEquals(tool.attachments[0], ammo)
        && ammo.Stack == rounds && ammo.QualifiedItemId == Mining.ExplosiveAmmo;

    internal bool CanContinue => OwnsDraw && location == farmer.currentLocation && ToolControls.AllowsToolInput(farmer)
        && Game1.options.useLegacySlingshotFiring == legacy && Supports(tool) && AmmoUnchanged && !TimedOut;

    internal bool Ready => tool.aimPos.X == cursor.X && tool.aimPos.Y == cursor.Y
        && VanillaActionTiming.CanReleaseShot(legacy, tool.mouseDragAmount, tool.GetSlingshotChargeTime(),
            tool.GetBackArmDistance(farmer), tool.canPlaySound);

    internal bool Matches(Slingshot plannedTool, Point plannedCursor) =>
        ReferenceEquals(plannedTool, tool) && cursor == plannedCursor && CanContinue && Ready;

    // Only native release may consume the stack and create a projectile. If another
    // mod changes either result the caller must hand control back, never retry.
    internal Projectile? Release()
    {
        var existing = location.projectiles.ToHashSet();
        sampled = false;
        try
        {
            tool.onRelease(location, cursor.X, cursor.Y, farmer);
        }
        finally
        {
            Dispose();
        }
        if (!sampled || tool.attachments.Count != 1 || (tool.attachments[0]?.Stack ?? 0) != rounds - 1)
            return null;

        Projectile? launched = null;
        foreach (Projectile shot in location.projectiles)
        {
            if (existing.Contains(shot) || !ModConfig.ItemMatches(shot.itemId.Value, Mining.ExplosiveAmmo)
                || shot.theOneWhoFiredMe.Get(location) != farmer)
                continue;
            if (launched is not null)
                return null;
            launched = shot;
        }
        return launched;
    }

    public void Dispose()
    {
        if (Active.Value != this)
            return;
        bool cancel = OwnsDraw;
        Active.Value = null;
        selection.Dispose();
        if (cancel)
            tool.finish();
    }
}
