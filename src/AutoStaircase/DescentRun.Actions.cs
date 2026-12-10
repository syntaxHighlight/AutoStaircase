using Microsoft.Xna.Framework;
using StardewModdingAPI;
using StardewValley;
using StardewValley.Locations;
using StardewValley.Menus;
using StardewValley.Tools;

namespace AutoStaircase;

internal sealed partial class DescentRun
{
    private enum StonePurpose { Profit, Exit, TreasureShaft, VolcanoShard }

    private const int TreasureTimeout = 480;
    private const int StardropTreasureTimeout = 1020;

    // A walking action supplies a destination. An action waiting on native game state
    // has no destination and can be observed while the farmer's input is locked.
    private abstract class RunAction(bool isMining)
    {
        public bool IsMining { get; } = isMining;
        public abstract Point? WalkTarget { get; }
        public abstract void Advance(DescentRun run, GameLocation mine, Farmer farmer, ModConfig config);
    }

    private sealed class StoneAction(Point rock, Point standing, StonePurpose purpose) : RunAction(isMining: true)
    {
        public Point Rock { get; } = rock;
        public Point Stand { get; } = standing;
        public StonePurpose Purpose { get; } = purpose;
        public ToolSwing? Swing { get; set; }
        public int StartAttempts { get; set; }
        public override Point? WalkTarget => Swing is null ? Stand : null;

        public override void Advance(DescentRun run, GameLocation mine, Farmer farmer, ModConfig config)
        {
            if (Swing is null)
                run.BreakStone(this, mine, farmer, config);
            else
                run.FinishStoneSwing(this, mine, farmer, config);
        }
    }

    private sealed class MineObstacleAction(MineObstacle.Approach path, Tool tool) : RunAction(isMining: true)
    {
        public MineObstacle.Approach Path { get; } = path;
        public Tool Tool { get; } = tool;
        public ToolSwing? Swing { get; set; }
        public float BeforeHit { get; set; }
        public int FallUpdates { get; set; }
        public override Point? WalkTarget => Swing is not null || Path.Obstacle.IsFalling ? null : Path.Stand;

        public override void Advance(DescentRun run, GameLocation mine, Farmer farmer, ModConfig config)
        {
            if (Swing is null)
                run.ClearMineObstacle(this, (MineShaft)mine, farmer, config);
            else
                run.FinishObstacleSwing(this, (MineShaft)mine);
        }
    }

    private sealed class TreasureAction(TreasureChest reward, Point standing) : RunAction(isMining: false)
    {
        public TreasureChest Reward { get; } = reward;
        public Point Stand { get; } = standing;
        public TreasureReceipt? Receipt { get; set; }
        public int WaitUpdates { get; set; }
        public override Point? WalkTarget => Receipt is null ? Stand : null;

        public override void Advance(DescentRun run, GameLocation mine, Farmer farmer, ModConfig config)
        {
            if (Receipt is null)
                run.OpenTreasure(this, mine, farmer, config);
            else
                run.WaitForTreasure(this, farmer);
        }
    }

    private abstract class FloorTransition : RunAction
    {
        private const int WarpTimeout = 420;
        private int updates;

        protected FloorTransition(string timeoutStatus) : base(isMining: false) => TimeoutStatus = timeoutStatus;

        private string TimeoutStatus { get; }
        public sealed override Point? WalkTarget => null;
        public abstract bool Matches(GameLocation origin, GameLocation destination);

        public override void Advance(DescentRun run, GameLocation mine, Farmer farmer, ModConfig config)
        {
            if (++updates >= WarpTimeout)
                run.Handoff(farmer, run.helper.Translation.Get(TimeoutStatus));
        }

        internal sealed class Mine(bool isShaft, int? level) :
            FloorTransition(isShaft ? "status.shaft-timeout" : "status.descent-timeout")
        {
            public bool IsShaft { get; } = isShaft;
            public int? Level { get; private set; } = level;

            public void ObserveRequest(GameLocation origin)
            {
                if (IsShaft && Level is null && Game1.locationRequest is { } request
                    && MineShaft.IsGeneratedLevel(request.Name, out int requestedFloor)
                    && requestedFloor > MineExpedition.Level(origin))
                    Level = requestedFloor;
            }

            public override bool Matches(GameLocation origin, GameLocation destination)
            {
                if (destination is not MineShaft mine || origin is not MineShaft source
                    || MineExpedition.IsSkullCavern(mine) != MineExpedition.IsSkullCavern(source))
                    return false;

                if (Level is int expected)
                    return mine.mineLevel == expected;

                if (!IsShaft)
                    return false;

                int delta = mine.mineLevel - source.mineLevel;
                return delta is >= 1 and <= 15;
            }

            public override void Advance(DescentRun run, GameLocation mine, Farmer farmer, ModConfig config)
            {
                // The native fall dialogue can hold the warp request on the old floor.
                if (IsShaft && Level is int level)
                    Stairs.TryDismissShaftLanding(level - MineExpedition.Level(mine));
                base.Advance(run, mine, farmer, config);
            }

            public override string ToString() => Level?.ToString() ?? "shaft destination pending";
        }

        internal sealed class Volcano(string destination) : FloorTransition("status.volcano-route-blocked")
        {
            public override bool Matches(GameLocation origin, GameLocation location) =>
                location.NameOrUniqueName == destination;

            public override string ToString() => destination;
        }
    }

    private RunAction? currentAction;
    // After handoff, an already started native swing can settle without advancing the run.
    private ToolSwing? settlingSwing;

    private FloorTransition? PendingDescent => currentAction switch
    {
        FloorTransition transition => transition,
        VolcanoStep step => step.Warp,
        _ => null
    };

    private ToolSwing? ActionSwing => currentAction switch
    {
        StoneAction stone => stone.Swing,
        MineObstacleAction obstacle => obstacle.Swing,
        VolcanoStep step => step.Swing,
        _ => null
    };

    private void StartAction(RunAction action)
    {
        ChangePhase(Phase.PerformAction);
        currentAction = action;
    }

    private void ReleaseAction()
    {
        ToolSwing? swing = ActionSwing;
        if (currentAction is VolcanoStep volcano)
            volcano.CancelWater();
        currentAction = null;
        if (swing is not null && !swing.ReleaseIfComplete())
            settlingSwing = swing;
    }

    private void ReleaseCompletedPickaxe()
    {
        if (settlingSwing is { } swing && swing.ReleaseIfComplete())
            settlingSwing = null;
    }

    private void OpenTreasure(TreasureAction action, GameLocation mine, Farmer farmer, ModConfig config)
    {
        if (!action.Reward.Chest.Items.HasAny() || !config.AutoCollectTreasure)
        {
            ChangePhase(Phase.FindTreasure);
            return;
        }
        MoveStatus move = mine is VolcanoDungeon && Stairs.IsWithinReach(farmer, action.Reward.Tile)
            ? MoveStatus.Arrived : Walk(mine, farmer, action.Stand);
        if (MovementPending(move))
            return;
        if (move is MoveStatus.Blocked or MoveStatus.TimedOut)
        {
            if (mine is VolcanoDungeon volcano)
            {
                RetryVolcanoWalk(volcano, farmer, action.Stand);
                ChangePhase(Phase.FindTreasure);
            }
            else
                Handoff(farmer, helper.Translation.Get("status.treasure-route-blocked"));
            return;
        }

        TreasureOpenResult outcome = Treasure.TryOpen(mine, farmer, action.Reward, out var receipt);
        if (outcome == TreasureOpenResult.Started)
        {
            action.Receipt = receipt!;
            ResetMovement();
        }
        else if (outcome == TreasureOpenResult.InventoryFull
            && Treasure.FirstItem(action.Reward.Chest) is { } blockedItem
            && InventoryCleanup.TryFreeSlot(farmer, config, ItemPolicy(config), [blockedItem.QualifiedItemId]))
            return;
        else
            Handoff(farmer, helper.Translation.Get(outcome == TreasureOpenResult.InventoryFull
                ? "status.treasure-inventory-full"
                : "status.treasure-open-failed"));
    }

    private void WaitForTreasure(TreasureAction action, Farmer farmer)
    {
        if (Game1.activeClickableMenu is ItemGrabMenu)
        {
            Handoff(farmer, helper.Translation.Get("status.treasure-menu-open"));
            return;
        }
        TreasureReceipt receipt = action.Receipt!;
        if (!action.Reward.Chest.Items.HasAny())
        {
            if (receipt.DroppedItems is { } items)
            {
                // Native Volcano chests pass the actual item to createItemDebris.
                foreach (Debris debris in farmer.currentLocation.debris)
                {
                    if (debris.item is { } drop && items.Any(item => ReferenceEquals(item, drop)))
                        floor!.ChestRewards.Add(debris);
                }
            }
            else
                Treasure.TryDismissReceipt(receipt);
            if (Context.CanPlayerMove)
            {
                routeCache.InvalidateAll();
                ChangePhase(Phase.FindTreasure);
                return;
            }
        }
        if (++action.WaitUpdates >= (receipt.IsStardrop ? StardropTreasureTimeout : TreasureTimeout))
            Handoff(farmer, helper.Translation.Get("status.treasure-manual"));
    }

    private void HeadToStone(Point rock, Point standing, StonePurpose purpose) =>
        StartAction(new StoneAction(rock, standing, purpose));

    private void BreakStone(StoneAction action, GameLocation mine, Farmer farmer, ModConfig config)
    {
        bool treasureSearch = action.Purpose == StonePurpose.TreasureShaft;
        if (treasureSearch && !CanContinueTreasureShaftSearch(mine, farmer, config))
        {
            ChangePhase(Phase.PlanFloor);
            return;
        }
        if (mine is MineShaft shaft && action.Purpose != StonePurpose.Profit
            && TryRefreshMineExit(shaft, farmer, config, requireShaft: treasureSearch))
            return;
        if (!HasStone(mine, action.Rock))
        {
            ReplanFloor();
            return;
        }

        // Pickup can leave the farmer off-center in the approach tile. The
        // native pickaxe aim determines whether walking farther is necessary.
        bool triedFromCurrentTile = action.Purpose == StonePurpose.VolcanoShard && farmer.TilePoint == action.Stand && farmer.Stamina > 2;
        if (triedFromCurrentTile && (action.Swing = StartStoneSwing(mine, farmer, config, action.Rock)) is not null)
            return;

        MoveStatus move = Walk(mine, farmer, action.Stand);
        if (MovementPending(move))
            return;
        if (move == MoveStatus.Arrived)
        {
            if (mine is MineShaft && action.Purpose != StonePurpose.Profit
                && GetDescentPlan(mine, farmer, config, allowPlacement: !treasureSearch) is { } exit
                && (!treasureSearch || exit.Shaft))
            {
                ChangePhase(Phase.PlanFloor);
                return;
            }
        }
        if (move == MoveStatus.Arrived && farmer.Stamina > 2 && !triedFromCurrentTile
            && (action.Swing = StartStoneSwing(mine, farmer, config, action.Rock)) is not null)
            return;

        if (action.Purpose == StonePurpose.VolcanoShard && move == MoveStatus.Arrived)
        {
            // A failed tool start does not invalidate the walking route or
            // the other rocks that can be mined from this tile.
            if (farmer.Stamina > 2 && ToolSwing.AvailablePickaxe(farmer) is not null
                && ++action.StartAttempts <= CinderShardSwingRetryUpdates)
                return;

            floor!.FailedCinderShardSwings.Add((action.Rock, action.Stand));
            ReplanFloor();
        }
        else
        {
            RecordFailedWalk(mine, farmer, action.Stand);
            ReplanFloor();
        }
    }

    private ToolSwing? StartStoneSwing(GameLocation mine, Farmer farmer, ModConfig config, Point rock)
    {
        SetLuckRings(farmer, config);
        ToolSwing? swing = ToolSwing.Start(tools, mine, farmer, rock);
        if (swing is not null)
            ResetMovement();
        return swing;
    }

    private void ClearMineObstacle(MineObstacleAction action, MineShaft mine, Farmer farmer, ModConfig config)
    {
        if (TryRefreshMineExit(mine, farmer, config))
            return;

        var path = action.Path;
        if (!path.Obstacle.IsPresent(mine))
        {
            CompleteMineObstacle(action, failed: false);
            return;
        }
        if (path.Obstacle.IsFalling)
        {
            if (++action.FallUpdates >= MapChangeTimeout)
                CompleteMineObstacle(action, failed: true);
            return;
        }
        action.FallUpdates = 0;

        MoveStatus move = Walk(mine, farmer, path.Stand);
        if (MovementPending(move))
            return;
        if (move != MoveStatus.Arrived)
        {
            RecordFailedWalk(mine, farmer, path.Stand, navigation.FailedWaypoint);
            ReplanFloor();
            return;
        }

        SetLuckRings(farmer, config);
        action.BeforeHit = path.Obstacle.Remaining;
        if (farmer.Stamina <= 2 || ToolSwing.StartAdjacent(tools, mine, farmer, path.Tile, action.Tool,
            () => path.Obstacle.IsPresent(mine)) is not { } swing)
        {
            CompleteMineObstacle(action, failed: true);
            return;
        }
        action.Swing = swing;
        ResetMovement();
    }

    private void FinishObstacleSwing(MineObstacleAction action, MineShaft mine)
    {
        ToolSwing swing = action.Swing!;
        if (!swing.ReleaseIfComplete())
            return;

        action.Swing = null;
        if (!action.Path.Obstacle.IsPresent(mine))
            CompleteMineObstacle(action, failed: false);
        else if (!swing.ImpactApplied || action.Path.Obstacle.Remaining >= action.BeforeHit)
            CompleteMineObstacle(action, failed: true);
    }

    private void CompleteMineObstacle(MineObstacleAction action, bool failed)
    {
        if (failed)
            floor!.FailedMineObstacleHits.Add((action.Path.Tile, action.Path.Stand));
        floor!.Searches++;
        ReplanFloor();
    }

    private void FinishStoneSwing(StoneAction action, GameLocation mine, Farmer farmer, ModConfig config)
    {
        ToolSwing swing = action.Swing!;
        if (!swing.ReleaseIfComplete())
            return;

        action.Swing = null;
        FloorState currentFloor = floor!;
        if (swing.ImpactApplied)
        {
            switch (action.Purpose)
            {
                case StonePurpose.TreasureShaft: currentFloor.TreasureSearches++; break;
                case StonePurpose.Exit: currentFloor.Searches++; break;
                case StonePurpose.Profit or StonePurpose.VolcanoShard: currentFloor.ProfitPickaxeSwings++; break;
            }

            if (HasStone(mine, action.Rock) && farmer.Stamina > 2 && CanContinueStoneSwings(action.Purpose, mine, farmer, config))
            {
                action.StartAttempts = 0;
                return;
            }
        }
        else if (HasStone(mine, action.Rock))
        {
            if (action.Purpose == StonePurpose.VolcanoShard)
            {
                if (farmer.TilePoint == action.Stand)
                    currentFloor.FailedCinderShardSwings.Add((action.Rock, action.Stand));
            }
            else
                RecordFailedWalk(mine, farmer, action.Stand);
        }

        routeCache.InvalidateAll();
        ChangePhase(single && mine is VolcanoDungeon ? Phase.Inspect : Phase.PlanFloor);
    }

    private bool CanContinueStoneSwings(StonePurpose purpose, GameLocation mine, Farmer farmer, ModConfig config) => purpose switch
    {
        StonePurpose.TreasureShaft => CanContinueTreasureShaftSearch(mine, farmer, config),
        StonePurpose.Exit => floor!.Searches < config.FindExitAttempts,
        StonePurpose.Profit => floor!.ProfitPickaxeSwings < ProfitPickaxeLimit,
        StonePurpose.VolcanoShard => ItemPolicy(config).IsHarvestTarget(VolcanoDrops.CinderShardId),
        _ => false
    };
}
