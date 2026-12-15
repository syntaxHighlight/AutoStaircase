using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Numerics;
using System.Runtime.CompilerServices;

namespace AutoStaircase;

internal sealed partial class TimelinePlanner
{
    private sealed class PlanContext
    {
        private enum BestExitKind : byte
        {
            None,
            Exit,
            Staircase,
            Volcano
        }

        private readonly Dictionary<(GridPoint A, GridPoint B), double?> distCache = new();
        private readonly Dictionary<GridPoint, ExitChoice> exitCache = new();
        private readonly Dictionary<string, int> itemTypeMap = new(StringComparer.Ordinal);
        private readonly List<int> stockLimits = new();
        private readonly List<PlanNode> allNodesBuf = new(64);
        private readonly List<PlanNode> keptNodesBuf = new(ShortlistLimit);
        private readonly HashSet<int> keptIndexBuf = new();
        private readonly HashSet<int> prevIdSetBuf = new();
        private readonly List<int> remainingIdxBuf = new(64);
        private readonly HashSet<(StoneMask Mask, bool IsSlingshot)> seenMasksBuf = new();
        private DetonationEntry[] detBuffer = new DetonationEntry[16];
        private ulong[] claimedOverflowBuf = Array.Empty<ulong>();
        private int[] usedStockOverflowBuf = Array.Empty<int>();
        private bool[] detSettledOverflowBuf = Array.Empty<bool>();
        private double magnetSlackSeconds;
        private bool pickupRingsSelected;
        private double ringSeconds;
        private double shaftDelaySeconds;
        private double pausedSeconds;
        private double exitCreationBonus;
        private double activeCommitmentBonus;
        private int previousPrimaryNodeId;
        private bool canSkipInfested;

        internal FloorSnapshot Snapshot { get; private set; } = null!;
        internal ShadowPrices Prices { get; private set; }
        internal ExitChoice BaselineExit { get; private set; }
        internal int TotalMandatoryCount { get; private set; }
        internal double ActiveCommitmentBonus => activeCommitmentBonus;
        internal int PreviousPrimaryNodeId => previousPrimaryNodeId;

        internal void Reset(FloorSnapshot snapshot, ShadowPrices prices, IReadOnlyList<int>? previousPlannedNodeIds)
        {
            distCache.Clear();
            exitCache.Clear();
            itemTypeMap.Clear();
            stockLimits.Clear();

            Snapshot = snapshot;
            Prices = prices;
            TotalMandatoryCount = 0;
            previousPrimaryNodeId = previousPlannedNodeIds is { Count: > 0 } ? previousPlannedNodeIds[0] : -1;
            activeCommitmentBonus = previousPrimaryNodeId >= 0
                ? Math.Max(120.0, prices.ValuePerSecond * 1.25)
                : 0.0;
            shaftDelaySeconds = TimeCost.Seconds(snapshot.ShaftDelay.Game, snapshot.ShaftDelay.Real, snapshot.TimePreference);
            ringSeconds = TimeCost.Seconds(snapshot.RingChange.Game, snapshot.RingChange.Real, snapshot.TimePreference);
            magnetSlackSeconds = snapshot.PickupTilesResolved ? 0 : (snapshot.MagnetRadiusTiles * 0.75) / Math.Max(1.0, snapshot.MoveTilesPerSecond);
            canSkipInfested = snapshot.IsInfested
                && snapshot.SkipInfestedWithStaircase
                && snapshot.Dungeon != DungeonKind.Volcano
                && snapshot.StaircasePlacements.Count > 0;

            int neededDet = snapshot.ActiveBlasts.Count + MaxSequenceLength + 2;
            if (detBuffer.Length < neededDet)
                detBuffer = new DetonationEntry[neededDet];

            BaselineExit = EvaluateExitFrom(snapshot.PlayerTile, materializeIntent: true);
            exitCreationBonus = ComputeExitCreationBonus(snapshot, prices);
        }

        private static (GridPoint A, GridPoint B) NormalizePair(GridPoint from, GridPoint to) =>
            from.X < to.X || (from.X == to.X && from.Y <= to.Y)
                ? (from, to)
                : (to, from);

        internal double? Distance(GridPoint from, GridPoint to)
        {
            if (from == to)
                return 0.0;

            var key = NormalizePair(from, to);
            if (distCache.TryGetValue(key, out double? cached))
                return cached;

            double? computed = Snapshot.DistanceSeconds(from, to);
            distCache[key] = computed;
            return computed;
        }

        internal ExitChoice EvaluateExitFrom(GridPoint pos, bool materializeIntent = false)
        {
            if (exitCache.TryGetValue(pos, out ExitChoice cached) && (!materializeIntent || !cached.HasExit || cached.Intent is not null))
                return cached;

            BestExitKind bestKind = BestExitKind.None;
            ExitNode? bestExitNode = null;
            StaircasePlacementNode? bestStairNode = null;
            VolcanoNode? bestVolcanoNode = null;
            GridPoint? bestExitTile = null;
            double bestScore = double.NegativeInfinity;
            bool bestIsDirect = false;
            bool bestIsStair = false;
            bool bestIsExitNode = false;

            // 1. Existing exits (ladders, safe shafts, volcano exit warps).
            for (int i = 0; i < Snapshot.Exits.Count; i++)
            {
                ExitNode exit = Snapshot.Exits[i];
                if (exit.IsShaft && !exit.SafeForHealth)
                    continue;
                if (Distance(pos, exit.Stand) is not double walk)
                    continue;

                double fallLevels = exit.ExpectedFallLevels > 0.0 ? exit.ExpectedFallLevels : 1.0;
                double extraFloors = Math.Max(0.0, fallLevels - 1.0);
                double delay = exit.IsShaft ? shaftDelaySeconds : 0;
                double score = extraFloors * Prices.ExtraFloorBonus - (walk + delay) * Prices.ValuePerSecond;

                if (!bestIsDirect || score > bestScore)
                {
                    bestKind = BestExitKind.Exit;
                    bestExitNode = exit;
                    bestStairNode = null;
                    bestVolcanoNode = null;
                    bestExitTile = exit.Stand;
                    bestScore = score;
                    bestIsDirect = true;
                    bestIsStair = false;
                    bestIsExitNode = true;
                }
            }

            // 2. Backpack staircases (Skull Cavern & Mines).
            if (Snapshot.Dungeon != DungeonKind.Volcano && Snapshot.StaircasePlacements.Count > 0)
            {
                StaircasePlacementNode? bestStair = null;
                double bestStairWalk = double.PositiveInfinity;
                for (int i = 0; i < Snapshot.StaircasePlacements.Count; i++)
                {
                    StaircasePlacementNode p = Snapshot.StaircasePlacements[i];
                    if (Distance(pos, p.Stand) is double walk && walk < bestStairWalk)
                    {
                        bestStairWalk = walk;
                        bestStair = p;
                    }
                }

                if (bestStair is not null)
                {
                    // At remote sequence endpoints, a staircase can be placed locally near pos rather than
                    // walking back to an initial-position placement sample.
                    double remoteWalkCap = 1.0 / Math.Max(1.0, Snapshot.MoveTilesPerSecond);
                    double effectiveStairWalk = pos == Snapshot.PlayerTile
                        ? bestStairWalk
                        : Math.Min(bestStairWalk, remoteWalkCap);
                    double score = -(effectiveStairWalk + StaircaseActionSeconds + Snapshot.StaircaseSelectionSeconds) * Prices.ValuePerSecond
                        - Prices.StaircaseShadowCost;
                    if (!bestIsDirect || score > bestScore)
                    {
                        bestKind = BestExitKind.Staircase;
                        bestExitNode = null;
                        bestStairNode = bestStair;
                        bestVolcanoNode = null;
                        bestExitTile = bestStair.Stand;
                        bestScore = score;
                        bestIsDirect = true;
                        bestIsStair = true;
                        bestIsExitNode = false;
                    }
                }
            }

            // 3. Volcano exit warp or mandatory main-path progression (button / watering lava).
            if (Snapshot.Dungeon == DungeonKind.Volcano && Snapshot.VolcanoActions.Count > 0)
            {
                for (int i = 0; i < Snapshot.VolcanoActions.Count; i++)
                {
                    VolcanoNode action = Snapshot.VolcanoActions[i];
                    if (action.Kind == VolcanoActionKind.ExitWarp)
                    {
                        if (Distance(pos, action.Stand) is not double walk)
                            continue;
                        double score = action.Value - (walk + action.ActionSeconds) * Prices.ValuePerSecond;
                        if (!bestIsDirect || score > bestScore)
                        {
                            bestKind = BestExitKind.Volcano;
                            bestExitNode = null;
                            bestStairNode = null;
                            bestVolcanoNode = action;
                            bestExitTile = action.Stand;
                            bestScore = score;
                            bestIsDirect = true;
                            bestIsStair = false;
                            bestIsExitNode = true;
                        }
                    }
                    else if (!bestIsDirect && (action.RequiredForExit || action.AdvancesMainPath))
                    {
                        if (Distance(pos, action.Stand) is not double walk)
                            continue;
                        double progressBonus = action.AdvancesMainPath ? Prices.ExtraFloorBonus * 0.25 : 0.0;
                        double score = action.Value + progressBonus
                            - (walk + action.ActionSeconds) * Prices.ValuePerSecond;
                        if (bestKind == BestExitKind.None || score > bestScore)
                        {
                            bestKind = BestExitKind.Volcano;
                            bestExitNode = null;
                            bestStairNode = null;
                            bestVolcanoNode = action;
                            bestExitTile = action.Stand;
                            bestScore = score;
                            bestIsDirect = false;
                            bestIsStair = false;
                            bestIsExitNode = false;
                        }
                    }
                }
            }

            bool hasExit = bestKind != BestExitKind.None;
            FloorIntent? intent = materializeIntent
                ? bestKind switch
                {
                    BestExitKind.Exit => new TakeExitIntent(bestExitNode!),
                    BestExitKind.Staircase => new PlaceStaircaseIntent(bestStairNode!.Tile, bestStairNode.Stand),
                    BestExitKind.Volcano => new VolcanoActionIntent(bestVolcanoNode!),
                    _ => null
                }
                : null;

            var best = new ExitChoice(intent, bestExitTile, bestScore, hasExit, bestIsDirect, bestIsStair, bestIsExitNode);
            exitCache[pos] = best;
            return best;
        }

        private static double EstimateBlastRadiusTiles(BlastActionNode blast)
        {
            if (blast.IsSlingshot)
                return 3.0;

            double itemRadius = blast.ItemId switch
            {
                "(O)286" or "286" => 4.0,
                "(O)287" or "287" => 6.0,
                "(O)288" or "288" => 8.0,
                _ => 6.0
            };

            if (blast.RetreatTile != blast.Stand)
            {
                double retreatDist = blast.Center.ChebyshevTo(blast.RetreatTile);
                if (retreatDist > 0.0 && retreatDist < itemRadius)
                    return Math.Max(1.0, retreatDist - 0.05);
            }

            return itemRadius;
        }

        internal PlanNode[] BuildCandidates(IReadOnlyList<int>? previousPlannedNodeIds)
        {
            List<PlanNode> all = allNodesBuf;
            all.Clear();
            int stoneCount = Snapshot.StoneValues.Length;
            int healthMargin = Snapshot.HealthMargin;

            // Blasts (bombs & slingshot explosive ammo).
            double maxActiveFuseSeconds = 0.0;
            for (int i = 0; i < Snapshot.ActiveBlasts.Count; i++)
            {
                double rem = Snapshot.ActiveBlasts[i].RemainingSeconds;
                if (rem > maxActiveFuseSeconds)
                    maxActiveFuseSeconds = rem;
            }

            if (Snapshot.RemainingFloorBlasts > 0)
            {
                for (int i = 0; i < Snapshot.Blasts.Count; i++)
                {
                    BlastActionNode blast = Snapshot.Blasts[i];
                    if (blast.Damage > healthMargin)
                        continue;

                    int stock = Snapshot.Stock.TryGetValue(blast.ItemId, out int s) ? s : 0;
                    if (stock <= 0)
                        continue;
                    if (Distance(Snapshot.PlayerTile, blast.Stand) is not double fromPlayer)
                        continue;

                    int itemTypeIdx = RegisterItemType(blast.ItemId, stock);
                    StoneMask mask = StoneMask.FromIndices(blast.StoneIndices, stoneCount);
                    double rawValue = mask.UnclaimedValue(ReadOnlySpan<ulong>.Empty, Snapshot.StoneValues, out int totalStones);
                    double bonusValue = Math.Max(0.0, blast.BonusValue);
                    if (totalStones == 0 && blast.ExitCreationProbability <= 0.0 && !blast.GuaranteedExit
                        && bonusValue <= 0.0 && !blast.IsMandatory)
                        continue;

                    double exitProb = blast.GuaranteedExit ? 1.0 : Math.Clamp(blast.ExitCreationProbability, 0.0, 1.0);
                    if (Distance(blast.Stand, blast.RetreatTile) is not double retreat)
                        continue;
                    double? lootWalk = Distance(blast.RetreatTile, blast.WeightedLootCenter);
                    if (lootWalk.HasValue)
                        lootWalk += blast.ScatterSweepSeconds;
                    double pickupNet = blast.CanCollect ? BlastCandidateFilter.PickupNet(rawValue,
                        lootWalk, magnetSlackSeconds, Prices.ValuePerSecond, ringSeconds) : 0;
                    if (pickupNet <= 0 && bonusValue <= 0 && !blast.IsMandatory && exitProb * exitCreationBonus <= 0)
                        continue;

                    double standalone = BlastCandidateFilter.Estimate(blast, pickupNet, fromPlayer, retreat,
                        maxActiveFuseSeconds, Prices.ValuePerSecond, exitCreationBonus);
                    if (!blast.GuaranteedExit)
                        standalone += exitProb * exitCreationBonus;

                    all.Add(new PlanNode
                    {
                        NodeId = blast.Id,
                        Kind = PlanNodeKind.Blast,
                        SourceIndex = i,
                        Center = blast.Center,
                        Stand = blast.Stand,
                        End = blast.RetreatTile,
                        LootCenter = blast.WeightedLootCenter,
                        SafeEdgeTile = blast.RetreatTile,
                        RadiusTiles = EstimateBlastRadiusTiles(blast),
                        BaseValue = pickupNet > 0 ? rawValue : 0,
                        BonusValue = bonusValue,
                        Cost = blast.Cost,
                        Damage = blast.Damage,
                        ItemTypeIndex = itemTypeIdx,
                        StoneIndex = -1,
                        ActionSeconds = Math.Max(0.0, blast.ActionSeconds),
                        FuseSeconds = Math.Max(0.0, blast.FuseSeconds),
                        ScatterSweepSeconds = Math.Max(0.0, blast.ScatterSweepSeconds),
                        ExitProb = exitProb,
                        GuaranteedExit = blast.GuaranteedExit,
                        CanOverlapFuse = blast.CanOverlapFuse,
                        IsSlingshot = blast.IsSlingshot,
                        IsMandatory = blast.IsMandatory,
                        IsPriority = blast.IsMandatory || bonusValue > 0.0,
                        Mask = mask,
                        StoneCount = totalStones,
                        StandaloneScore = standalone
                    });
                }
            }

            // Pickaxe actions (ore swings, cinder shards, 1-tile obstacle clears unlocking rich clusters).
            for (int i = 0; i < Snapshot.Pickaxes.Count; i++)
            {
                PickaxeActionNode pick = Snapshot.Pickaxes[i];
                if (Distance(Snapshot.PlayerTile, pick.Stand) is not double fromPlayer)
                    continue;

                StoneMask mask = StoneMask.FromSingle(pick.StoneIndex, stoneCount);
                double stoneVal = pick.StoneIndex >= 0 && pick.StoneIndex < stoneCount
                    ? Math.Max(pick.Value, Snapshot.StoneValues[pick.StoneIndex])
                    : pick.Value;
                double unlockVal = Math.Max(0.0, pick.UnlocksClusterValue);
                double exitProb = pick.GuaranteedExit ? 1.0 : Math.Clamp(pick.ExitCreationProbability, 0.0, 1.0);
                double pullSeconds = stoneVal > 0 ? BlastLootPullSeconds : 0;
                if (stoneVal <= pullSeconds * Prices.ValuePerSecond)
                {
                    stoneVal = 0;
                    pullSeconds = 0;
                }
                if (stoneVal <= 0 && unlockVal <= 0 && exitProb * exitCreationBonus <= 0 && !pick.IsObstacleClear)
                    continue;
                double standalone = stoneVal + unlockVal + exitProb * exitCreationBonus
                    - (fromPlayer + pick.ActionSeconds + pullSeconds) * Prices.ValuePerSecond;

                all.Add(new PlanNode
                {
                    NodeId = pick.Id,
                    Kind = PlanNodeKind.Pickaxe,
                    SourceIndex = i,
                    Stand = pick.Stand,
                    End = pick.Stand,
                    LootCenter = pick.Rock,
                    SafeEdgeTile = pick.Stand,
                    BaseValue = stoneVal,
                    UnlocksClusterValue = unlockVal,
                    UnlockedClusterId = pick.UnlockedClusterId,
                    ItemTypeIndex = -1,
                    StoneIndex = pick.StoneIndex,
                    ActionSeconds = Math.Max(0.0, pick.ActionSeconds) + pullSeconds,
                    ExitProb = exitProb,
                    GuaranteedExit = pick.GuaranteedExit,
                    Mask = mask,
                    StandaloneScore = standalone
                });
            }

            // Ground loot clusters.
            for (int i = 0; i < Snapshot.Loot.Count; i++)
            {
                LootClusterNode loot = Snapshot.Loot[i];
                if (!loot.CanAccept && !loot.CanMakeRoom)
                    continue;
                if (Distance(Snapshot.PlayerTile, loot.Tile) is not double fromPlayer)
                    continue;

                double effectiveWalk = Math.Max(0.0, fromPlayer - magnetSlackSeconds);
                bool priority = loot.Priority || loot.Special || loot.Required;
                MenuTiming menu = Snapshot.RingChange == default ? loot.Menu : loot.WithRingChange;
                double pricedSeconds = loot.PullSeconds + TimeCost.Seconds(menu.Game, menu.Real, Snapshot.TimePreference);
                double standalone = loot.Value + (priority ? PriorityLootTieBreaker : 0.0)
                    - (effectiveWalk + pricedSeconds) * Prices.ValuePerSecond;

                if (!priority && !BaselineExit.IsDirectExit && standalone <= 0)
                    continue;

                all.Add(new PlanNode
                {
                    NodeId = loot.Id,
                    Kind = PlanNodeKind.Loot,
                    SourceIndex = i,
                    Stand = loot.Tile,
                    End = loot.Tile,
                    LootCenter = loot.Tile,
                    SafeEdgeTile = loot.Tile,
                    BaseValue = loot.Value,
                    ItemTypeIndex = -1,
                    StoneIndex = -1,
                    ActionSeconds = loot.PullSeconds,
                    NeedsSlot = !loot.CanAccept,
                    IsMandatory = loot.Required,
                    IsPriority = priority,
                    StandaloneScore = standalone
                });
            }

            // Volcano actions (forage, lava watering, gate buttons; ExitWarp handled by EvaluateExitFrom).
            for (int i = 0; i < Snapshot.VolcanoActions.Count; i++)
            {
                VolcanoNode action = Snapshot.VolcanoActions[i];
                if (action.Kind == VolcanoActionKind.ExitWarp)
                    continue;
                if (Distance(Snapshot.PlayerTile, action.Stand) is not double fromPlayer)
                    continue;

                bool mandatory = action.RequiredForExit && (!BaselineExit.IsDirectExit || action.Value >= 4000.0);
                if (action.Kind != VolcanoActionKind.Forage && !mandatory && action.Value <= 0.0 && BaselineExit.IsDirectExit)
                    continue;

                double standalone = action.Value
                    + (action.AdvancesMainPath ? Prices.ExtraFloorBonus * 0.2 : 0.0)
                    - (fromPlayer + action.ActionSeconds) * Prices.ValuePerSecond;

                all.Add(new PlanNode
                {
                    NodeId = action.Id,
                    Kind = PlanNodeKind.Volcano,
                    SourceIndex = i,
                    Stand = action.Stand,
                    End = action.Stand,
                    LootCenter = action.TargetTile,
                    SafeEdgeTile = action.Stand,
                    BaseValue = action.Value,
                    ItemTypeIndex = -1,
                    StoneIndex = -1,
                    ActionSeconds = Math.Max(0.0, action.ActionSeconds),
                    IsMandatory = mandatory,
                    AdvancesMainPath = action.AdvancesMainPath,
                    StandaloneScore = standalone
                });
            }

            // Combat targets (priority/special monsters or mandatory clear on infested floors without staircase).
            bool mustClearToAdvance = Snapshot.MustClearMonsters && !Snapshot.HasExistingExit && !canSkipInfested;
            for (int i = 0; i < Snapshot.CombatTargets.Count; i++)
            {
                CombatTargetNode target = Snapshot.CombatTargets[i];
                if (Distance(Snapshot.PlayerTile, target.ApproachTile) is not double fromPlayer)
                    continue;

                bool mandatory = target.RequiredToAdvance && mustClearToAdvance;
                double standalone = target.Value
                    + (target.Priority ? PriorityLootTieBreaker : 0.0)
                    - (fromPlayer + target.EstimatedSeconds) * Prices.ValuePerSecond;

                all.Add(new PlanNode
                {
                    NodeId = target.Id,
                    Kind = PlanNodeKind.Combat,
                    SourceIndex = i,
                    Stand = target.ApproachTile,
                    End = target.ApproachTile,
                    LootCenter = target.Tile,
                    SafeEdgeTile = target.ApproachTile,
                    BaseValue = target.Value,
                    ItemTypeIndex = -1,
                    StoneIndex = -1,
                    ActionSeconds = Math.Max(0.0, target.EstimatedSeconds),
                    IsMandatory = mandatory,
                    IsPriority = target.Priority || mandatory,
                    StandaloneScore = standalone
                });
            }

            PlanNode[] result = Shortlist(all, previousPlannedNodeIds);
            int mandatoryTotal = 0;
            for (int i = 0; i < result.Length; i++)
            {
                if (result[i].IsMandatory)
                    mandatoryTotal++;
            }
            TotalMandatoryCount = mandatoryTotal;
            return result;
        }

        private Span<ulong> RentClaimedBuffer(int wordCount)
        {
            if (claimedOverflowBuf.Length < wordCount)
                claimedOverflowBuf = new ulong[wordCount];
            return claimedOverflowBuf.AsSpan(0, wordCount);
        }

        private Span<int> RentUsedStockBuffer(int count)
        {
            if (usedStockOverflowBuf.Length < count)
                usedStockOverflowBuf = new int[count];
            return usedStockOverflowBuf.AsSpan(0, count);
        }

        private Span<bool> RentDetSettledBuffer(int count)
        {
            if (detSettledOverflowBuf.Length < count)
                detSettledOverflowBuf = new bool[count];
            return detSettledOverflowBuf.AsSpan(0, count);
        }

        private double WalkOrFallback(GridPoint from, GridPoint to) =>
            Distance(from, to) ?? from.DistanceTo(to) / Math.Max(1.0, Snapshot.MoveTilesPerSecond);

        private bool IsTileThreatenedByPending(
            GridPoint tile,
            double atTime,
            int excludeIndex,
            int detCount,
            ReadOnlySpan<bool> detSettled)
        {
            for (int j = 0; j < detCount; j++)
            {
                if (j == excludeIndex || detSettled[j])
                    continue;
                ref readonly DetonationEntry other = ref detBuffer[j];
                if (other.DetonateAt <= atTime)
                    continue;
                if (IsInsideBlastSquare(tile, other.Center, other.RadiusTiles))
                    return true;
            }
            return false;
        }

        // Menu pauses consume real time but never advance a pending fuse.
        private void ApplyPickupMenu(ref double t, MenuTiming menu)
        {
            t += menu.Game;
            pausedSeconds += menu.Real - menu.Game;
            pickupRingsSelected = true;
        }

        private void ApplyDetonationLoot(
            int idx,
            ref GridPoint pos,
            ref double t,
            ref double grossValue,
            ref double exitProb,
            Span<bool> detSettled)
        {
            ref readonly DetonationEntry det = ref detBuffer[idx];
            detSettled[idx] = true;

            if (det.IsInitial)
            {
                // Only waiting for the initial blast earns its exit chance.
                if (det.GuaranteedExit)
                    exitProb = 1.0;
                else if (det.ExitProb > 0.0)
                    exitProb = 1.0 - (1.0 - exitProb) * (1.0 - det.ExitProb);
            }

            if (det.ExpectedValue > 0.0)
            {
                double? directWalk = Distance(pos, det.LootCenter);
                double lootWalk = (directWalk ?? WalkOrFallback(pos, det.LootCenter)) + det.ScatterSweepSeconds;
                if (BlastCandidateFilter.PickupNet(det.ExpectedValue, lootWalk, magnetSlackSeconds,
                        Prices.ValuePerSecond, pickupRingsSelected ? 0 : ringSeconds) <= 0)
                    return;
                if (!pickupRingsSelected)
                    ApplyPickupMenu(ref t, Snapshot.RingChange);
                grossValue += det.ExpectedValue;
                double effectiveSweep = Math.Max(0.0, lootWalk - magnetSlackSeconds);
                t += effectiveSweep + BlastLootPullSeconds;
                if (directWalk.HasValue)
                    pos = det.LootCenter;
            }
        }

        private void SettleBeforeStep(
            ref GridPoint pos,
            ref double t,
            ref double grossValue,
            ref double exitProb,
            int detCount,
            Span<bool> detSettled,
            GridPoint nextStand)
        {
            if (detCount == 0)
                return;

            // Loop until no more detonations should be settled before heading to nextStand.
            while (true)
            {
                // 1. Settle any already-detonated, unthreatened detonation that is zero-value or closer to pos than nextStand.
                int bestReadyIdx = -1;
                double bestReadyWalk = double.PositiveInfinity;
                for (int d = 0; d < detCount; d++)
                {
                    if (detSettled[d])
                        continue;
                    ref readonly DetonationEntry det = ref detBuffer[d];
                    if (det.DetonateAt > t)
                        continue;

                    if (det.ExpectedValue <= 0.0)
                    {
                        bestReadyIdx = d;
                        bestReadyWalk = -1.0;
                        break;
                    }

                    if (IsTileThreatenedByPending(det.LootCenter, t, d, detCount, detSettled))
                        continue;

                    double fromPos = WalkOrFallback(pos, det.LootCenter);
                    double fromNext = WalkOrFallback(nextStand, det.LootCenter);
                    if (fromPos <= fromNext + 0.25 && fromPos < bestReadyWalk)
                    {
                        bestReadyWalk = fromPos;
                        bestReadyIdx = d;
                    }
                }

                if (bestReadyIdx >= 0)
                {
                    ApplyDetonationLoot(bestReadyIdx, ref pos, ref t, ref grossValue, ref exitProb, detSettled);
                    continue;
                }

                // 2. If walking to a distant nextStand would cross an upcoming detonation that is closer to pos
                //    than to nextStand, check whether waiting & looting locally beats walking there and backtracking later.
                double walkToNext = WalkOrFallback(pos, nextStand);
                if (walkToNext <= 0.0)
                    break;

                double arrivalAtNext = t + walkToNext;
                int bestLocalWaitIdx = -1;
                double bestLocalDetAt = double.PositiveInfinity;
                for (int d = 0; d < detCount; d++)
                {
                    if (detSettled[d])
                        continue;
                    ref readonly DetonationEntry det = ref detBuffer[d];
                    if (det.ExpectedValue <= 0.0 || det.DetonateAt <= t || det.DetonateAt > arrivalAtNext)
                        continue;
                    if (IsTileThreatenedByPending(det.LootCenter, det.DetonateAt, d, detCount, detSettled))
                        continue;

                    double fromPos = WalkOrFallback(pos, det.LootCenter);
                    double fromNext = WalkOrFallback(nextStand, det.LootCenter);
                    if (fromPos >= fromNext)
                        continue;

                    bool safeEdgeThreatened = IsTileThreatenedByPending(det.SafeEdgeTile, t, d, detCount, detSettled);
                    double afterWaitTime;
                    GridPoint afterWaitPos;
                    if (!safeEdgeThreatened)
                    {
                        double edgeWalk = WalkOrFallback(pos, det.SafeEdgeTile);
                        afterWaitTime = Math.Max(t + edgeWalk, det.DetonateAt);
                        afterWaitPos = det.SafeEdgeTile;
                    }
                    else
                    {
                        afterWaitTime = det.DetonateAt;
                        afterWaitPos = pos;
                    }

                    double sweepWalk = Math.Max(0.0, WalkOrFallback(afterWaitPos, det.LootCenter) - magnetSlackSeconds);
                    double waitAndLootThenGo = afterWaitTime + sweepWalk + BlastLootPullSeconds + fromNext;
                    double skipAndBacktrack = arrivalAtNext + Math.Max(0.0, fromNext - magnetSlackSeconds) + BlastLootPullSeconds;
                    if (waitAndLootThenGo < skipAndBacktrack && det.DetonateAt < bestLocalDetAt)
                    {
                        bestLocalDetAt = det.DetonateAt;
                        bestLocalWaitIdx = d;
                    }
                }

                if (bestLocalWaitIdx < 0)
                    break;

                ref readonly DetonationEntry chosen = ref detBuffer[bestLocalWaitIdx];
                if (!IsTileThreatenedByPending(chosen.SafeEdgeTile, t, bestLocalWaitIdx, detCount, detSettled))
                {
                    double edgeWalk = WalkOrFallback(pos, chosen.SafeEdgeTile);
                    t = Math.Max(t + edgeWalk, chosen.DetonateAt);
                    pos = chosen.SafeEdgeTile;
                }
                else
                {
                    t = chosen.DetonateAt;
                }

                ApplyDetonationLoot(bestLocalWaitIdx, ref pos, ref t, ref grossValue, ref exitProb, detSettled);
            }
        }

        private void SettleAllUnsettledDetonations(
            ref GridPoint pos,
            ref double t,
            ref double grossValue,
            ref double exitProb,
            int detCount,
            Span<bool> detSettled)
        {
            int unsettled = 0;
            for (int d = 0; d < detCount; d++)
            {
                if (!detSettled[d])
                    unsettled++;
            }

            while (unsettled > 0)
            {
                // 1. Settle any already-detonated entry that is safe to sweep (nearest-first).
                int bestReadyIdx = -1;
                double bestReadyWalk = double.PositiveInfinity;
                for (int d = 0; d < detCount; d++)
                {
                    if (detSettled[d])
                        continue;
                    ref readonly DetonationEntry det = ref detBuffer[d];
                    if (det.DetonateAt > t)
                        continue;

                    if (det.ExpectedValue <= 0.0)
                    {
                        bestReadyIdx = d;
                        bestReadyWalk = -1.0;
                        break;
                    }

                    if (IsTileThreatenedByPending(det.LootCenter, t, d, detCount, detSettled))
                        continue;

                    double walk = WalkOrFallback(pos, det.LootCenter);
                    if (walk < bestReadyWalk)
                    {
                        bestReadyWalk = walk;
                        bestReadyIdx = d;
                    }
                }

                if (bestReadyIdx >= 0)
                {
                    ApplyDetonationLoot(bestReadyIdx, ref pos, ref t, ref grossValue, ref exitProb, detSettled);
                    unsettled--;
                    continue;
                }

                // 2. No already-detonated entry is currently safe to sweep; advance time to the earliest pending detonation.
                int earliestIdx = -1;
                double earliestTime = double.PositiveInfinity;
                for (int d = 0; d < detCount; d++)
                {
                    if (detSettled[d])
                        continue;
                    double detAt = detBuffer[d].DetonateAt;
                    if (detAt > t && detAt < earliestTime)
                    {
                        earliestTime = detAt;
                        earliestIdx = d;
                    }
                }

                if (earliestIdx < 0)
                {
                    // Defensive fallback: all remaining entries have DetonateAt <= t (should not happen since no pending remain).
                    for (int d = 0; d < detCount; d++)
                    {
                        if (!detSettled[d])
                        {
                            ApplyDetonationLoot(d, ref pos, ref t, ref grossValue, ref exitProb, detSettled);
                            unsettled--;
                        }
                    }
                    break;
                }

                ref readonly DetonationEntry earliest = ref detBuffer[earliestIdx];
                bool safeEdgeThreatened = IsTileThreatenedByPending(earliest.SafeEdgeTile, t, earliestIdx, detCount, detSettled);
                bool posAlreadyOutside = !IsInsideBlastSquare(pos, earliest.Center, earliest.RadiusTiles);
                if (!safeEdgeThreatened)
                {
                    double edgeWalk = WalkOrFallback(pos, earliest.SafeEdgeTile);
                    double viaEdgeAt = Math.Max(t + edgeWalk, earliest.DetonateAt);
                    double viaEdgeFinish = viaEdgeAt + (earliest.ExpectedValue > 0.0
                        ? Math.Max(0.0, WalkOrFallback(earliest.SafeEdgeTile, earliest.LootCenter) - magnetSlackSeconds)
                        : 0.0);
                    double stayFinish = earliest.DetonateAt + (earliest.ExpectedValue > 0.0
                        ? Math.Max(0.0, WalkOrFallback(pos, earliest.LootCenter) - magnetSlackSeconds)
                        : 0.0);

                    if (posAlreadyOutside && stayFinish <= viaEdgeFinish)
                    {
                        t = earliest.DetonateAt;
                    }
                    else
                    {
                        t = viaEdgeAt;
                        pos = earliest.SafeEdgeTile;
                    }
                }
                else
                {
                    // SafeEdgeTile lies inside another pending bomb's radius; wait in place until detonation advances.
                    t = earliest.DetonateAt;
                }
            }
        }

        internal EvalResult EvaluateTimeline(int[] seq, int len, PlanNode[] nodes)
        {
            if (len == 0 && Snapshot.ActiveBlasts.Count == 0)
                return new EvalResult(false, double.NegativeInfinity, 0.0, 0, default);

            GridPoint pos = Snapshot.PlayerTile;
            double t = 0.0;
            pausedSeconds = 0;
            pickupRingsSelected = Snapshot.RingChange == default;
            bool slotReplaced = false;
            int freeSlots = Snapshot.FreeSlots;
            double sweepSeconds = 0;
            int healthMargin = Snapshot.HealthMargin;
            int stoneWordCount = (Snapshot.StoneValues.Length + 63) >> 6;
            Span<ulong> claimed = stoneWordCount <= 32
                ? stackalloc ulong[stoneWordCount]
                : RentClaimedBuffer(stoneWordCount);
            claimed.Clear();
            double grossValue = 0.0;
            double consumableCost = 0.0;
            double priorityBonus = 0.0;
            double exitProb = 0.0;
            int floorBlastsUsed = 0;
            int mandatorySatisfied = 0;
            bool executedMainPathVolcano = false;

            Span<int> usedStock = stockLimits.Count <= 16
                ? stackalloc int[stockLimits.Count]
                : RentUsedStockBuffer(stockLimits.Count);
            usedStock.Clear();

            int maxDetCount = Snapshot.ActiveBlasts.Count + len;
            Span<bool> detSettled = maxDetCount <= 32
                ? stackalloc bool[maxDetCount]
                : RentDetSettledBuffer(maxDetCount);
            detSettled.Clear();

            Span<int> claimedUnlockClusters = stackalloc int[8];
            int claimedUnlockCount = 0;

            int detCount = 0;
            for (int i = 0; i < Snapshot.ActiveBlasts.Count; i++)
            {
                ActiveBlastNode ab = Snapshot.ActiveBlasts[i];
                detBuffer[detCount++] = new DetonationEntry
                {
                    DetonateAt = Math.Max(0.0, ab.RemainingSeconds),
                    Center = ab.Center,
                    RadiusTiles = ab.RadiusTiles,
                    Damage = ab.Damage,
                    LootCenter = ab.ExpectedLootCenter,
                    SafeEdgeTile = ab.SafeEdgeTile,
                    ExpectedValue = Math.Max(0.0, ab.ExpectedValue),
                    ScatterSweepSeconds = Math.Max(0.0, ab.ScatterSweepSeconds),
                    ExitProb = ab.GuaranteedExit ? 1.0 : Math.Clamp(ab.ExitCreationProbability, 0.0, 1.0),
                    GuaranteedExit = ab.GuaranteedExit,
                    IsInitial = true
                };
            }

            for (int k = 0; k < len; k++)
            {
                PlanNode node = nodes[seq[k]];

                if (node.Kind == PlanNodeKind.Blast)
                {
                    if (floorBlastsUsed >= Snapshot.RemainingFloorBlasts)
                        return new EvalResult(false, double.NegativeInfinity, t, mandatorySatisfied, default);
                    if (node.Damage > healthMargin)
                        return new EvalResult(false, double.NegativeInfinity, t, mandatorySatisfied, default);
                    if (usedStock[node.ItemTypeIndex] >= stockLimits[node.ItemTypeIndex])
                        return new EvalResult(false, double.NegativeInfinity, t, mandatorySatisfied, default);

                    // Never emit an immediate step-0 blast when active blasts forbid overlap or already saturate concurrency.
                    if (k == 0 && Snapshot.ActiveBlasts.Count > 0
                        && (!node.CanOverlapFuse || Snapshot.ActiveBlasts.Count >= Snapshot.MaxPendingBlasts))
                    {
                        return new EvalResult(false, double.NegativeInfinity, t, mandatorySatisfied, default);
                    }

                    // When fuse overlap is forbidden, settle pending detonations in place before walking to the next blast.
                    if (!node.CanOverlapFuse && detCount > 0)
                    {
                        bool hasPending = false;
                        for (int d = 0; d < detCount; d++)
                        {
                            if (!detSettled[d] && detBuffer[d].DetonateAt > t)
                            {
                                hasPending = true;
                                break;
                            }
                        }

                        if (hasPending)
                        {
                            SettleAllUnsettledDetonations(ref pos, ref t, ref grossValue, ref exitProb, detCount, detSettled);
                        }
                    }
                }

                // Event-driven settlement of already-detonated or locally completing blasts before moving to node.Stand.
                if (detCount > 0)
                {
                    SettleBeforeStep(ref pos, ref t, ref grossValue, ref exitProb, detCount, detSettled, node.Stand);
                }

                double? rawWalk = Distance(pos, node.Stand);
                if (rawWalk is not double walkSec)
                    return new EvalResult(false, double.NegativeInfinity, t, mandatorySatisfied, default);

                if (node.Kind == PlanNodeKind.Loot)
                    walkSec = Math.Max(0.0, walkSec - magnetSlackSeconds);

                // Ensure walking to and performing a non-blast (or any) action at node.Stand does not enter
                // an untankable undetonated blast square before it detonates.
                if (detCount > 0)
                {
                    double latestThreatDetonation = t;
                    for (int d = 0; d < detCount; d++)
                    {
                        if (detSettled[d])
                            continue;
                        ref readonly DetonationEntry pendingDet = ref detBuffer[d];
                        if (pendingDet.DetonateAt <= t + walkSec)
                            continue;
                        if (pendingDet.Damage > healthMargin
                            && IsInsideBlastSquare(node.Stand, pendingDet.Center, pendingDet.RadiusTiles))
                        {
                            if (pendingDet.DetonateAt > latestThreatDetonation)
                                latestThreatDetonation = pendingDet.DetonateAt;
                        }
                    }

                    if (latestThreatDetonation > t)
                    {
                        t = latestThreatDetonation;
                        SettleBeforeStep(ref pos, ref t, ref grossValue, ref exitProb, detCount, detSettled, node.Stand);
                        rawWalk = Distance(pos, node.Stand);
                        if (rawWalk is not double updatedWalk)
                            return new EvalResult(false, double.NegativeInfinity, t, mandatorySatisfied, default);
                        walkSec = node.Kind == PlanNodeKind.Loot
                            ? Math.Max(0.0, updatedWalk - magnetSlackSeconds)
                            : updatedWalk;
                    }
                }

                t += walkSec;

                switch (node.Kind)
                {
                    case PlanNodeKind.Blast:
                    {
                        int pendingCount = 0;
                        for (int d = 0; d < detCount; d++)
                        {
                            if (!detSettled[d] && detBuffer[d].DetonateAt > t)
                                pendingCount++;
                        }

                        if (pendingCount >= Snapshot.MaxPendingBlasts)
                            return new EvalResult(false, double.NegativeInfinity, t, mandatorySatisfied, default);

                        double unclaimed = node.Mask.UnclaimedValue(claimed, Snapshot.StoneValues, out int unclaimedCount);
                        if (!node.Mask.IsEmpty)
                        {
                            if (unclaimedCount == 0 && node.BonusValue <= 0.0 && !node.IsMandatory)
                                return new EvalResult(false, double.NegativeInfinity, t, mandatorySatisfied, default);
                        }
                        else if (node.ExitProb <= 0.0 && !node.GuaranteedExit && node.BonusValue <= 0.0 && !node.IsMandatory)
                        {
                            return new EvalResult(false, double.NegativeInfinity, t, mandatorySatisfied, default);
                        }

                        double marginalExitProb;
                        bool marginalGuaranteedExit;
                        if (!node.Mask.IsEmpty && node.StoneCount > 0)
                        {
                            double ratio = (double)unclaimedCount / node.StoneCount;
                            marginalExitProb = node.ExitProb * ratio;
                            marginalGuaranteedExit = node.GuaranteedExit && unclaimedCount == node.StoneCount;
                        }
                        else
                        {
                            marginalExitProb = node.ExitProb;
                            marginalGuaranteedExit = node.GuaranteedExit;
                        }

                        node.Mask.OrInto(claimed);
                        if (node.BaseValue <= 0)
                            unclaimed = 0;
                        if (unclaimed <= 0 && node.BonusValue <= 0 && !node.IsMandatory && marginalExitProb * exitCreationBonus <= 0)
                            return new EvalResult(false, double.NegativeInfinity, t, mandatorySatisfied, default);
                        grossValue += node.BonusValue;
                        if (node.IsMandatory)
                            mandatorySatisfied++;
                        consumableCost += node.Cost;
                        healthMargin -= node.Damage;
                        usedStock[node.ItemTypeIndex]++;
                        floorBlastsUsed++;

                        t += node.ActionSeconds;
                        double detonateAt = t + node.FuseSeconds;
                        detBuffer[detCount++] = new DetonationEntry
                        {
                            DetonateAt = detonateAt,
                            Center = node.Center,
                            RadiusTiles = node.RadiusTiles,
                            Damage = node.Damage,
                            LootCenter = node.LootCenter,
                            SafeEdgeTile = node.SafeEdgeTile,
                            ExpectedValue = unclaimed,
                            ScatterSweepSeconds = node.ScatterSweepSeconds,
                            IsInitial = false
                        };

                        // Skip forced detour to RetreatTile when the next action's Stand is already outside
                        // this bomb's safe radius (and does not forbid fuse overlap).
                        bool skipRetreat = false;
                        if (node.End != node.Stand && k + 1 < len)
                        {
                            PlanNode nextNode = nodes[seq[k + 1]];
                            bool nextForbidsOverlap = nextNode.Kind == PlanNodeKind.Blast && !nextNode.CanOverlapFuse;
                            if (!nextForbidsOverlap && !IsInsideBlastSquare(nextNode.Stand, node.Center, node.RadiusTiles))
                                skipRetreat = true;
                        }

                        if (!skipRetreat && node.End != node.Stand)
                        {
                            if (Distance(node.Stand, node.End) is not double retreatSec)
                                return new EvalResult(false, double.NegativeInfinity, t, mandatorySatisfied, default);
                            t += retreatSec;
                            pos = node.End;
                        }
                        else
                        {
                            pos = node.Stand;
                        }

                        exitProb = marginalGuaranteedExit
                            ? 1.0
                            : 1.0 - (1.0 - exitProb) * (1.0 - marginalExitProb);
                        break;
                    }

                    case PlanNodeKind.Pickaxe:
                    {
                        if (node.StoneIndex >= 0 && StoneMask.ContainsBit(claimed, node.StoneIndex))
                            return new EvalResult(false, double.NegativeInfinity, t, mandatorySatisfied, default);

                        t += node.ActionSeconds;
                        pos = node.End;
                        if (node.StoneIndex >= 0)
                            StoneMask.SetBit(claimed, node.StoneIndex);

                        double unlockCredit = 0.0;
                        if (node.UnlocksClusterValue > 0.0)
                        {
                            int clusterId = node.UnlockedClusterId;
                            bool alreadyUnlocked = false;
                            for (int c = 0; c < claimedUnlockCount; c++)
                            {
                                if (claimedUnlockClusters[c] == clusterId)
                                {
                                    alreadyUnlocked = true;
                                    break;
                                }
                            }
                            if (!alreadyUnlocked)
                            {
                                unlockCredit = node.UnlocksClusterValue;
                                if (claimedUnlockCount < claimedUnlockClusters.Length)
                                    claimedUnlockClusters[claimedUnlockCount++] = clusterId;
                            }
                        }
                        grossValue += node.BaseValue + unlockCredit;
                        exitProb = node.GuaranteedExit ? 1.0 : 1.0 - (1.0 - exitProb) * (1.0 - node.ExitProb);
                        break;
                    }

                    case PlanNodeKind.Loot:
                    {
                        if (node.NeedsSlot && slotReplaced)
                            return new EvalResult(false, double.NegativeInfinity, t, mandatorySatisfied, default);
                        slotReplaced |= node.NeedsSlot;
                        LootClusterNode loot = Snapshot.Loot[node.SourceIndex];
                        if (loot.Stack is { Quantity: > 0 } stack)
                        {
                            // The horizon is at most eight stops. Reuse the chosen prefix
                            // instead of allocating a per-evaluation inventory dictionary.
                            int prior = 0;
                            for (int j = 0; j < k; j++)
                            {
                                PlanNode previous = nodes[seq[j]];
                                if (previous.Kind != PlanNodeKind.Loot)
                                    continue;
                                PickupStack earlier = Snapshot.Loot[previous.SourceIndex].Stack;
                                if (earlier.Group == stack.Group)
                                    prior += earlier.Quantity;
                            }
                            freeSlots -= stack.SlotsFor(prior + stack.Quantity) - stack.SlotsFor(prior);
                            if (freeSlots < 0)
                                return new EvalResult(false, double.NegativeInfinity, t, mandatorySatisfied, default);
                        }
                        ApplyPickupMenu(ref t, pickupRingsSelected ? loot.Menu : loot.WithRingChange);
                        if (k == 0 || walkSec > 0 || !SharesSweep(nodes[seq[k - 1]], node))
                            sweepSeconds = 0;
                        t += Math.Max(0, node.ActionSeconds - sweepSeconds);
                        sweepSeconds = Math.Max(sweepSeconds, node.ActionSeconds);
                        pos = node.End;
                        grossValue += node.BaseValue;
                        if (node.IsMandatory)
                            mandatorySatisfied++;
                        if (node.IsPriority)
                            priorityBonus += PriorityLootTieBreaker;
                        break;
                    }

                    case PlanNodeKind.Volcano:
                    {
                        t += node.ActionSeconds;
                        pos = node.End;
                        grossValue += node.BaseValue;
                        if (node.AdvancesMainPath)
                        {
                            priorityBonus += Prices.ExtraFloorBonus * 0.15;
                            if (node.IsMandatory)
                                executedMainPathVolcano = true;
                        }
                        if (node.IsMandatory)
                            mandatorySatisfied++;
                        break;
                    }

                    case PlanNodeKind.Combat:
                    {
                        t += node.ActionSeconds;
                        pos = node.End;
                        grossValue += node.BaseValue;
                        if (node.IsMandatory)
                            mandatorySatisfied++;
                        if (node.IsPriority)
                            priorityBonus += PriorityLootTieBreaker;
                        break;
                    }
                }
            }

            // Settle any remaining unsettled detonations while respecting unexploded minefields.
            if (detCount > 0)
            {
                SettleAllUnsettledDetonations(ref pos, ref t, ref grossValue, ref exitProb, detCount, detSettled);
            }

            ExitChoice endExit = EvaluateExitFrom(pos, materializeIntent: false);
            double endExitScore;
            if (executedMainPathVolcano && !endExit.IsDirectExit)
            {
                // Avoid double-counting the same non-direct Volcano main-path step in EvaluateExitFrom
                // (which otherwise biases scheduling back-of-floor optional nodes before the main path).
                endExitScore = 0.0;
            }
            else if (endExit.HasExit)
            {
                endExitScore = endExit.Score;
            }
            else if (!BaselineExit.IsDirectExit)
            {
                // No direct exit on the floor yet; breaking stones/clearing path is how we create one.
                endExitScore = 0.0;
            }
            else
            {
                return new EvalResult(false, double.NegativeInfinity, t, mandatorySatisfied, default);
            }

            // Pure net score (activeCommitmentBonus is strictly excluded and applied only as final first-step debounce).
            double totalScore = grossValue
                - consumableCost
                - TimeCost.Seconds(t, t + pausedSeconds, Snapshot.TimePreference) * Prices.ValuePerSecond
                + exitProb * exitCreationBonus
                + endExitScore
                + priorityBonus;

            return new EvalResult(true, totalScore, t, mandatorySatisfied, endExit);
        }

        private PlanNode[] Shortlist(List<PlanNode> all, IReadOnlyList<int>? previousPlannedNodeIds)
        {
            if (all.Count <= ShortlistLimit)
                return all.ToArray();

            List<PlanNode> kept = keptNodesBuf;
            kept.Clear();
            HashSet<int> keptIndex = keptIndexBuf;
            keptIndex.Clear();
            HashSet<int>? prevSet = null;
            if (previousPlannedNodeIds is { Count: > 0 })
            {
                prevSet = prevIdSetBuf;
                prevSet.Clear();
                for (int i = 0; i < previousPlannedNodeIds.Count; i++)
                    prevSet.Add(previousPlannedNodeIds[i]);
            }

            // Unconditionally retain all mandatory nodes first so priority/normal nodes never crowd them out.
            for (int i = 0; i < all.Count; i++)
            {
                if (all[i].IsMandatory)
                {
                    kept.Add(all[i]);
                    keptIndex.Add(i);
                }
            }

            // Fill remaining shortlist budget with priority, obstacle-clear, and warm-start nodes.
            for (int i = 0; i < all.Count && kept.Count < ShortlistLimit; i++)
            {
                if (keptIndex.Contains(i))
                    continue;

                PlanNode n = all[i];
                if (n.IsPriority || n.UnlocksClusterValue > 0.0
                    || (prevSet is not null && prevSet.Contains(n.NodeId)))
                {
                    kept.Add(n);
                    keptIndex.Add(i);
                }
            }

            if (kept.Count >= ShortlistLimit)
                return kept.ToArray();

            // Rank remaining candidates by standalone score and preserve stone-coverage diversity
            // plus slingshot/bomb consumable diversity.
            List<int> remaining = remainingIdxBuf;
            remaining.Clear();
            for (int i = 0; i < all.Count; i++)
            {
                if (!keptIndex.Contains(i))
                    remaining.Add(i);
            }
            remaining.Sort((a, b) => all[b].StandaloneScore.CompareTo(all[a].StandaloneScore));

            HashSet<(StoneMask Mask, bool IsSlingshot)> seenMasks = seenMasksBuf;
            seenMasks.Clear();
            for (int i = 0; i < kept.Count; i++)
            {
                if (kept[i].Kind == PlanNodeKind.Blast)
                    seenMasks.Add((kept[i].Mask, kept[i].IsSlingshot));
            }

            // First pass: distinct (stone mask, isSlingshot) & non-blast nodes.
            for (int i = 0; i < remaining.Count && kept.Count < ShortlistLimit - 6; i++)
            {
                int idx = remaining[i];
                PlanNode n = all[idx];
                if (n.Kind == PlanNodeKind.Blast && !seenMasks.Add((n.Mask, n.IsSlingshot)))
                    continue;

                kept.Add(n);
                keptIndex.Add(idx);
            }

            // Second pass: reserve slots for alternative consumables (e.g. slingshot vs bomb).
            for (int i = 0; i < remaining.Count && kept.Count < ShortlistLimit; i++)
            {
                int idx = remaining[i];
                if (keptIndex.Contains(idx))
                    continue;

                kept.Add(all[idx]);
                keptIndex.Add(idx);
            }

            return kept.ToArray();
        }

        private int RegisterItemType(string itemId, int stock)
        {
            if (itemTypeMap.TryGetValue(itemId, out int idx))
                return idx;

            idx = stockLimits.Count;
            itemTypeMap[itemId] = idx;
            stockLimits.Add(stock);
            return idx;
        }

        private static double ComputeExitCreationBonus(FloorSnapshot snapshot, ShadowPrices prices)
        {
            if (snapshot.Dungeon == DungeonKind.Volcano)
                return 0.0;

            bool hasSafeShaft = false;
            for (int i = 0; i < snapshot.Exits.Count; i++)
            {
                if (snapshot.Exits[i].IsShaft && snapshot.Exits[i].SafeForHealth)
                {
                    hasSafeShaft = true;
                    break;
                }
            }

            if (snapshot.HasExistingExit)
            {
                if (snapshot.IsRewardFloor && snapshot.SearchTreasureShafts && !hasSafeShaft
                    && snapshot.Dungeon == DungeonKind.SkullCavern)
                {
                    // Searching treasure floor rocks for a hidden shaft (~20% chance of shaft on exit reveal).
                    return Math.Max(0.0, 0.25 * 4.5 * prices.ExtraFloorBonus);
                }
                return 0.0;
            }

            // No existing exit on the floor yet.
            if (snapshot.StaircasePlacements.Count > 0)
            {
                // Revealing an exit saves 1 staircase plus potential shaft bonus in Skull Cavern.
                double shaftExpected = snapshot.Dungeon == DungeonKind.SkullCavern ? 0.85 * prices.ExtraFloorBonus : 0.0;
                return Math.Max(0.0, prices.StaircaseShadowCost + shaftExpected - 0.4 * prices.ValuePerSecond);
            }

            // No staircases left: must break rocks to spawn an exit!
            return Math.Max(2000.0, prices.ValuePerSecond * 15.0 + prices.ExtraFloorBonus);
        }
    }
}
