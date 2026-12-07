using System.Linq;
using Microsoft.Xna.Framework;
using StardewValley;
using StardewValley.Projectiles;
using StardewValley.Tools;

namespace AutoStaircase;

internal static class SlingshotFire
{
    internal static Projectile? TryFire(GameLocation location, ToolControls.Selection selection, Point aim, Vector2 faceToward)
    {
        Farmer farmer = selection.Farmer;
        var tool = (Slingshot)selection.Tool;
        string ammoId = tool.attachments[0].QualifiedItemId;
        var existing = location.projectiles.ToHashSet();
        Farmer previousUser = tool.lastUser;
        Point previousAim = tool.aimPos.Value;
        double previousPull = tool.pullStartTime;
        bool previousSound = tool.canPlaySound;

        try
        {
            // Supply the aim in world coordinates and prevent the native mouse refresh.
            tool.lastUser = null;
            tool.aimPos.Value = aim;
            tool.pullStartTime = Game1.currentGameTime.TotalGameTime.TotalSeconds - tool.GetRequiredChargeTime();
            tool.canPlaySound = false;
            farmer.faceGeneralDirection(faceToward, 0, false, false);
            tool.PerformFire(location, farmer);
            return location.projectiles.FirstOrDefault(projectile => projectile.itemId.Value == ammoId
                && !existing.Contains(projectile) && projectile.theOneWhoFiredMe.Get(location) == farmer);
        }
        finally
        {
            tool.lastUser = previousUser;
            tool.aimPos.Value = previousAim;
            tool.pullStartTime = previousPull;
            tool.canPlaySound = previousSound;
        }
    }
}
