using Microsoft.Xna.Framework;
using StardewValley;
using StardewValley.Projectiles;

namespace AutoStaircase;

internal static class SlingshotFire
{
    // Native PerformFire samples the live cursor on release. SMAPI exposes button
    // holds, but no per-input cursor override. Don't reserve ammo or begin a draw
    // until both the release aim and manual handoff can be guaranteed.
    internal const int RangeTiles = 0;
    internal static bool Available => false;

    internal static Projectile? TryFire(GameLocation location, ToolControls.Selection selection,
        Point aim, Vector2 faceToward) => null;
}
