using System;
using System.Collections.Generic;
using Microsoft.Xna.Framework;
using StardewValley;

namespace AutoStaircase;

internal sealed class PullTracker
{
    private const int TileCenterOffset = 32;
    private const int PullGraceTicks = 8;
    private const int PausedPullGraceTicks = 12;

    private readonly record struct PullProgress(DropGeometry Geometry, int LastProgressTick);

    private readonly record struct PickupWait(DropGeometry Best, int Chunks, int Updates);
    private readonly Dictionary<Debris, PickupWait> waitingUpdates = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<Debris, PullProgress> pullProgress = [];
    private readonly HashSet<Debris> pullPauseAttempted = [];
    private readonly HashSet<Debris> approachDrops = [];
    private readonly List<Debris> unsettled = [];
    private readonly HashSet<Debris> activeDebris = [];

    internal bool ShouldApproach(Debris debris) => approachDrops.Contains(debris);

    internal static bool HasNativePull(Farmer farmer, Debris debris) =>
        debris.chunksMoveTowardPlayer && ReferenceEquals(debris.player.Value, farmer);

    internal static bool IsPulledByOtherPlayer(Farmer farmer, Debris debris) =>
        debris.chunksMoveTowardPlayer && debris.player.Value is { } owner && !ReferenceEquals(owner, farmer);

    internal static bool IsInRange(Vector2 center, Point position, int radius) =>
        Math.Abs(center.X - position.X) <= radius && Math.Abs(center.Y - position.Y) <= radius;

    internal static bool CanPullFrom(in LootDrop drop, Point position, int radius) =>
        drop.Debris.isEssentialItem() || IsInRange(drop.Geometry.Center, position, radius);

    internal static DropGeometry GetGeometry(Debris debris)
    {
        // The game averages a pile for attraction, but tests every chunk for collection.
        Vector2 sum = Vector2.Zero;
        var min = new Vector2(float.PositiveInfinity);
        var max = new Vector2(float.NegativeInfinity);
        int count = debris.Chunks.Count;
        for (int i = 0; i < count; i++)
        {
            Vector2 position = debris.Chunks[i].position.Value + new Vector2(TileCenterOffset);
            sum += position;
            min = Vector2.Min(min, position);
            max = Vector2.Max(max, position);
        }

        return new DropGeometry(sum / count, min, max);
    }

    internal bool IsPullingTo(Farmer farmer, Debris debris, DropGeometry geometry, Point position, bool inRange,
        bool holding = false)
    {
        if (!inRange || !HasNativePull(farmer, debris))
        {
            pullProgress.Remove(debris);
            return false;
        }

        // Give a new native attachment time to start moving. After that, compare both samples
        // from the current farmer position so walking closer does not count as movement of the drop.
        // Keep the closest sample on both active and paused checks so oscillations cannot reset grace.
        if (pullProgress.TryGetValue(debris, out PullProgress previous))
        {
            float currentDistance = geometry.PullDistanceFrom(position);
            float previousDistance = previous.Geometry.PullDistanceFrom(position);
            bool progressed = holding
                ? currentDistance + 1f <= previousDistance
                : currentDistance < previousDistance;
            if (!progressed)
                return Game1.ticks - previous.LastProgressTick <= (holding ? PausedPullGraceTicks : PullGraceTicks);
        }

        pullProgress[debris] = new PullProgress(geometry, Game1.ticks);
        return true;
    }

    internal void SetUnsettled(List<LootDrop> drops)
    {
        unsettled.Clear();
        for (int i = 0; i < drops.Count; i++)
            unsettled.Add(drops[i].Debris);
    }

    internal bool CanBeginPullPause(GameLocation location, Farmer farmer) =>
        IsPullingUnsettled(location, farmer, starting: true);

    internal void BeginPullPause()
    {
        for (int i = 0; i < unsettled.Count; i++)
        {
            Debris debris = unsettled[i];
            pullPauseAttempted.Add(debris);
            pullProgress.Remove(debris);
        }
    }

    internal bool ContinuePullPause(GameLocation location, Farmer farmer, out bool retryOnFoot)
    {
        retryOnFoot = false;
        if (IsPullingUnsettled(location, farmer, starting: false))
            return true;

        if (unsettled.Count == 0)
            return false;

        for (int i = 0; i < unsettled.Count; i++)
        {
            Debris debris = unsettled[i];
            if (activeDebris.Contains(debris))
                retryOnFoot |= approachDrops.Add(debris);
        }

        return false;
    }

    // Replanning may split a sweep, change its ID, or bind new drops to the same stand.
    // Only charge updates actually spent waiting for this particular pile.
    internal DecisionRules.PickupAction ObserveWait(in LootDrop drop, Point standing)
    {
        Debris debris = drop.Debris;
        if (!waitingUpdates.TryGetValue(debris, out PickupWait wait)
            || debris.Chunks.Count < wait.Chunks
            || drop.Geometry.PullDistanceFrom(standing) + 1f <= wait.Best.PullDistanceFrom(standing))
            wait = new PickupWait(drop.Geometry, debris.Chunks.Count, 0);

        wait = wait with { Updates = wait.Updates + 1 };
        waitingUpdates[debris] = wait;
        var action = DecisionRules.StalledPickup(wait.Updates, drop.Required || drop.Special, ShouldApproach(debris));
        if (action == DecisionRules.PickupAction.Approach)
            approachDrops.Add(debris);
        return action;
    }

    internal void ForgetDrop(Debris drop)
    {
        pullProgress.Remove(drop);
        waitingUpdates.Remove(drop);
        pullPauseAttempted.Remove(drop);
        approachDrops.Remove(drop);
    }

    internal void Reset()
    {
        waitingUpdates.Clear();
        pullProgress.Clear();
        pullPauseAttempted.Clear();
        approachDrops.Clear();
        unsettled.Clear();
        activeDebris.Clear();
    }

    private bool IsPullingUnsettled(GameLocation location, Farmer farmer, bool starting)
    {
        if (unsettled.Count == 0)
            return false;

        RefreshActiveDebris(location);
        Point position = farmer.StandingPixel;
        int radius = farmer.GetAppliedMagneticRadius();
        bool pulling = false;
        for (int i = 0; i < unsettled.Count; i++)
        {
            Debris debris = unsettled[i];
            if (!activeDebris.Contains(debris) || (starting && pullPauseAttempted.Contains(debris)))
                continue;

            DropGeometry geometry = GetGeometry(debris);
            bool inRange = debris.isEssentialItem() || IsInRange(geometry.Center, position, radius);
            pulling |= IsPullingTo(farmer, debris, geometry, position, inRange, holding: !starting);
        }

        return pulling;
    }

    private void RefreshActiveDebris(GameLocation location)
    {
        activeDebris.Clear();
        foreach (Debris debris in location.debris)
        {
            if (debris.Chunks.Count > 0)
                activeDebris.Add(debris);
        }
    }
}
