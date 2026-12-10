using System.Collections.Generic;
using Microsoft.Xna.Framework;
using StardewValley;
using StardewValley.Locations;
using StardewValley.Monsters;

namespace AutoStaircase;

internal sealed class FloorState(GameLocation location)
{
    private (bool PredictDepth, int Levels, int Damage)? shaftForecast;

    public GameLocation Location { get; } = location;

    public HashSet<Point> TestedPlacements { get; } = [];
    public HashSet<Debris> ChestRewards { get; } = [];
    public Dictionary<(Point From, Point Stand), HashSet<Point?>> FailedDescentWalks { get; } = [];
    public HashSet<Monster> AttemptedFloorMonsters { get; } = [];
    public HashSet<(Point Tile, Point Stand)> FailedMineObstacleHits { get; } = [];
    public HashSet<Point> SkippedVolcanoForage { get; } = [];
    public HashSet<(Point Rock, Point Stand)> FailedCinderShardSwings { get; } = [];
    public HashSet<(VolcanoTraversal.ActionKind Kind, Point Stand, Point Tile)> FailedVolcanoActions { get; } = [];
    public Queue<Mining.Candidate> ProfitBlasts { get; } = [];
    public List<Mining.Pending> Explosions { get; } = [];

    public bool AllowProfitMining { get; set; }
    public bool SearchingTreasureShaft { get; set; }
    public bool FindingExitWithBlast { get; set; }
    public bool OverlapAttempted { get; set; }
    public bool BlastLootNeedsReview { get; set; } = true;
    public bool HoldForBlastLoot { get; set; }
    public bool PreferExitMonster { get; set; } = true;
    public bool InfestedClearFinished { get; set; }
    public bool ReplannedMummyBlast { get; set; }
    public bool LeadingPullsToExit { get; set; }
    public bool PickupDirectStep { get; set; }
    public bool PickupPauseUsed { get; set; }
    public Point? PickupPlanningPosition { get; set; }

    public (Dictionary<string, int?> Prices, MiningItemPolicy Policy, MiningValue Value)? MiningValuation { get; set; }
    public double? FloorOpeningThreshold { get; set; }

    public int BombsUsed { get; set; }
    public int Searches { get; set; }
    public int TreasureSearches { get; set; }
    public int ProfitPickaxeSwings { get; set; }
    public int FailedPlans { get; set; }
    public int TicksInPhase { get; set; }
    public int BlastLootGrace { get; set; }
    public int UpdatesUntilCombatExitScan { get; set; }

    public Point Stand { get; set; }
    public Point Target { get; set; }
    public Point VolcanoForageTile { get; set; }
    public Point? LastBugReplanOrigin { get; set; }
    public Point? PickupDestination { get; set; }
    public MineExit TargetExit { get; set; }
    public FloorCombat? FloorCombat { get; set; }
    public Mining.Candidate? Blast { get; set; }
    public Point? BlastRetreat { get; set; }
    public Mining.Pending? HarvestBomb { get; set; }
    public Point? HarvestStand { get; set; }

    public (int Levels, int Damage) GetShaftForecast(MineShaft mine, bool predictDepth)
    {
        if (shaftForecast is { } cached && cached.PredictDepth == predictDepth)
            return (cached.Levels, cached.Damage);

        var (levels, damage) = Stairs.ForecastShaft(mine, predictDepth);
        shaftForecast = (predictDepth, levels, damage);
        return (levels, damage);
    }
}
