using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Numerics;

namespace AutoStaircase;

internal sealed class PickupRoutePlanner
{
    internal readonly record struct Cell(int X, int Y)
    {
        internal Vector2 Center => new(X * TileSize + TileSize / 2, Y * TileSize + TileSize / 2);
    }

    internal readonly record struct Node(byte DirectionMask, int? ExitDistance);
    internal readonly record struct Chunk(Vector2 Position, Vector2 Velocity);
    internal readonly record struct Step(Cell Tile, int WaitUpdates);
    internal sealed record Drop(int Id, IReadOnlyList<Chunk> Chunks, double Value, bool Required, bool Special, bool Essential, bool Ready);
    internal sealed record Plan(IReadOnlyList<Step> Steps, IReadOnlySet<int> CoveredIds, IReadOnlySet<int> FirstLegCoveredIds, double Score);

    private const int TileSize = 64;
    private const int CenterTolerance = 7;
    private const int PickupRadius = 64;
    private const float PullAcceleration = 0.8f;
    private const float PullSpeed = 8f;
    private const int PullDeadZone = 12;
    private const int WaitStep = 6;
    private const int MaxWaitUpdates = 66;
    private const int MaxActions = 80;
    private const int BeamWidth = 20;
    private const int ExitSeedWaitSteps = 5;
    private const int ExitSeedMoves = 16;
    private const int ExitForkMoves = 24;
    private const int WorkUnitsPerExpansion = 192;
    private static readonly Cell[] Directions = [new(0, -1), new(1, 0), new(0, 1), new(-1, 0)];
    private static readonly Comparer<BeamEntry> RouteOrder = Comparer<BeamEntry>.Create((a, b) =>
    {
        int required = b.Route.Required.CompareTo(a.Route.Required);
        if (required != 0)
            return required;
        int progress = b.Progress.CompareTo(a.Progress);
        if (progress != 0)
            return progress;
        int rank = b.Rank.CompareTo(a.Rank);
        return rank != 0 ? rank : a.Sequence.CompareTo(b.Sequence);
    });

    private sealed record Pile(Chunk?[] Chunks, Vector2 Center, bool Moving, int Signature);

    private sealed record Route(Route? Previous, Step Step, Vector2 Pixel, Node Node, Pile?[] Piles,
        int Moves, int Waited, int Elapsed, double Value, int Covered, int Required, int PriorityDetour, int Signature)
    {
        internal StateKey Key => new(Step.Tile, Pixel, PriorityDetour, Signature);
    }

    // Reaching one tile by another corridor can change both collected piles and their remaining motion.
    private readonly record struct StateKey(Cell Tile, Vector2 Pixel, int PriorityDetour, int Signature);
    private readonly record struct BeamEntry(double Progress, double Rank, int Sequence, Route Route);
    private readonly record struct Projection(Route Route, double Potential, double RequiredProgress);

    private readonly Func<Cell, Node?> getNode;
    private readonly float magnetRadius;
    private readonly float pixelsPerTick;
    private readonly double timeValuePerTick;
    private readonly int ordinaryDetourCap;
    private readonly int ticksPerTile;
    private readonly IEnumerator<bool> search;
    private readonly List<Drop> activeDrops = [];
    private int? directDistance;
    private int bestRequired;
    private int bestTotalUpdates;
    private int bestElapsed;
    private bool finished;

    internal PickupRoutePlanner(Func<Cell, Node?> getNode, Cell start, Vector2 standingPixel, Cell? exit,
        IReadOnlyList<Drop> drops, float magnetRadius, float pixelsPerTick, double timeValuePerTick, int ordinaryDetourCap)
    {
        this.getNode = getNode;
        this.magnetRadius = magnetRadius;
        this.pixelsPerTick = Math.Max(0.25f, pixelsPerTick);
        this.timeValuePerTick = timeValuePerTick;
        this.ordinaryDetourCap = ordinaryDetourCap;
        ticksPerTile = WalkUpdates(TileSize);
        search = Search(start, standingPixel, exit, drops).GetEnumerator();
    }

    internal Plan? Best { get; private set; }

    internal bool Advance(long deadlineTimestamp, int expansions)
    {
        // Each yield charges a bounded unit of simulation/scanning. A candidate can span several calls.
        long workUnits = (long)expansions * WorkUnitsPerExpansion;
        while (!finished && expansions > 0 && workUnits-- > 0 && Stopwatch.GetTimestamp() < deadlineTimestamp)
        {
            if (!search.MoveNext())
            {
                search.Dispose();
                finished = true;
            }
            else if (search.Current)
                expansions--;
        }

        return finished;
    }

    private IEnumerable<bool> Search(Cell start, Vector2 standingPixel, Cell? exit, IReadOnlyList<Drop> drops)
    {
        if (getNode(start) is not Node startNode)
            yield break;

        directDistance = exit is null ? null : startNode.ExitDistance;
        bool hasPriority = false;
        bool canBuildPull = false;
        var startingPiles = new List<Pile?>();
        var startingSignature = new HashCode();
        foreach (Drop drop in drops)
        {
            yield return false;
            if (!drop.Ready || drop.Chunks.Count == 0)
                continue;

            var chunks = new Chunk?[drop.Chunks.Count];
            Vector2 sum = default;
            var signature = new HashCode();
            bool moving = false;
            for (int i = 0; i < chunks.Length; i++)
            {
                if ((i & 7) == 0)
                    yield return false;
                Chunk chunk = drop.Chunks[i];
                chunks[i] = chunk;
                sum += chunk.Position;
                moving |= chunk.Velocity != Vector2.Zero;
                signature.Add(chunk);
            }

            var pile = new Pile(chunks, sum / chunks.Length, moving, signature.ToHashCode());
            startingPiles.Add(pile);
            startingSignature.Add(pile.Signature);
            activeDrops.Add(drop);
            hasPriority |= drop.Required || drop.Special;
            Vector2 delta = pile.Center - standingPixel;
            canBuildPull |= (drop.Essential || InBox(delta, magnetRadius)) && !InBox(delta, PickupRadius);
        }

        if (activeDrops.Count == 0)
            yield break;

        var initial = new Route(null, new Step(start, 0), standingPixel, startNode, startingPiles.ToArray(),
            0, 0, 0, 0, 0, 0, 0, startingSignature.ToHashCode());

        using IEnumerator<bool> beam = SearchBeam(initial, hasPriority).GetEnumerator();
        using IEnumerator<bool> seed = (canBuildPull ? SearchExitSeed(initial) : SearchExitBranches(initial)).GetEnumerator();
        bool beamActive = true;
        bool seedActive = directDistance > 0;
        int seedBatch = canBuildPull ? 2 : 4;
        while (beamActive || seedActive)
        {
            // Both searches yield within trajectory work and consume the same frame budget.
            for (int attempt = 0; attempt < seedBatch && seedActive; attempt++)
            {
                while ((seedActive = seed.MoveNext()))
                {
                    yield return seed.Current;
                    if (seed.Current)
                        break;
                }
            }

            while (beamActive && (beamActive = beam.MoveNext()))
            {
                yield return beam.Current;
                if (beam.Current)
                    break;
            }
        }
    }

    private IEnumerable<bool> SearchBeam(Route initial, bool hasPriority)
    {
        var seen = new Dictionary<StateKey, (int Elapsed, int Moves)> { [initial.Key] = (0, 0) };
        var frontier = new List<Route> { initial };
        int sequence = 0;
        for (int layer = 0; layer < MaxActions && frontier.Count > 0; layer++)
        {
            var next = new SortedSet<BeamEntry>(RouteOrder);
            var nextByState = new Dictionary<StateKey, BeamEntry>();
            foreach (Route current in frontier)
            {
                Cell from = current.Step.Tile;
                for (int direction = 0; direction <= Directions.Length; direction++)
                {
                    bool wait = direction == Directions.Length;
                    if (wait && current.Waited >= MaxWaitUpdates || !wait && (current.Node.DirectionMask & (1 << direction)) == 0)
                        continue;

                    yield return false;
                    Cell offset = wait ? default : Directions[direction];
                    Cell destination = new(from.X + offset.X, from.Y + offset.Y);
                    if ((wait ? current.Node : getNode(destination)) is not Node node || directDistance.HasValue && !node.ExitDistance.HasValue)
                    {
                        yield return true;
                        continue;
                    }

                    int moves = current.Moves + (wait ? 0 : 1);
                    int extraMoves = ExtraMoves(moves, node);
                    if (!hasPriority && extraMoves > ordinaryDetourCap)
                    {
                        yield return true;
                        continue;
                    }

                    Projection projection = default;
                    foreach (Projection? update in Project(current, new Step(destination, wait ? WaitStep : 0), node))
                    {
                        if (update is Projection result)
                            projection = result;
                        else
                            yield return false;
                    }

                    Route route = projection.Route;
                    StateKey key = route.Key;
                    if (route.Covered < activeDrops.Count && (!seen.TryGetValue(key, out var earlier) || earlier.Elapsed > route.Elapsed || earlier.Moves > moves))
                    {
                        double rank = Score(route) + projection.Potential - route.Elapsed * 0.0001;
                        var entry = new BeamEntry(projection.RequiredProgress, rank, sequence++, route);
                        bool known = nextByState.TryGetValue(key, out BeamEntry duplicate);
                        if (!known || RouteOrder.Compare(entry, duplicate) < 0)
                        {
                            if (known)
                                next.Remove(duplicate);
                            next.Add(entry);
                            nextByState[key] = entry;
                            if (next.Count > BeamWidth)
                            {
                                BeamEntry worst = next.Max;
                                next.Remove(worst);
                                nextByState.Remove(worst.Route.Key);
                            }
                        }
                    }

                    yield return true;
                }
            }

            frontier.Clear();
            foreach (BeamEntry entry in next)
                frontier.Add(entry.Route);
            foreach (Route route in frontier)
                seen[route.Key] = (route.Elapsed, route.Moves);
        }
    }

    private IEnumerable<bool> SearchExitSeed(Route initial)
    {
        // Evaluate a shortest legal continuation with different amounts of stationary pull
        // at the start. Unlike the beam, this keeps every wait length until it can pay off.
        var prefixes = new List<Route> { initial };
        for (int waitStep = 0; waitStep < ExitSeedWaitSteps; waitStep++)
        {
            Route latest = prefixes[^1];
            Route settled = latest;
            foreach (Projection? update in Project(latest, new Step(initial.Step.Tile, WaitStep), initial.Node))
            {
                if (update is Projection result)
                    settled = result.Route;
                else
                    yield return false;
            }
            yield return true;
            if (settled.Signature == latest.Signature || settled.Covered == activeDrops.Count)
                break;

            prefixes.Add(settled);
        }

        Cell tile = initial.Step.Tile;
        Node node = initial.Node;
        for (int move = 0; move < ExitSeedMoves && node.ExitDistance > 0 && prefixes.Count > 0; move++)
        {
            Cell next = tile;
            Node nextNode = node;
            for (int direction = 0; direction < Directions.Length; direction++)
            {
                if ((node.DirectionMask & (1 << direction)) == 0)
                    continue;

                yield return false;
                Cell offset = Directions[direction];
                Cell candidate = new(tile.X + offset.X, tile.Y + offset.Y);
                Node? candidateNode = getNode(candidate);
                yield return true;
                if (candidateNode is Node valid && valid.ExitDistance == node.ExitDistance - 1)
                {
                    next = candidate;
                    nextNode = valid;
                    break;
                }
            }
            if (next == tile)
                yield break;

            tile = next;
            node = nextNode;
            for (int i = prefixes.Count - 1; i >= 0; i--)
            {
                foreach (Projection? update in Project(prefixes[i], new Step(tile, 0), node))
                {
                    if (update is Projection result)
                        prefixes[i] = result.Route;
                    else
                        yield return false;
                }
                if (prefixes[i].Covered == activeDrops.Count)
                    prefixes.RemoveAt(i);
                yield return true;
            }
        }
    }

    private IEnumerable<bool> SearchExitBranches(Route initial)
    {
        // Follow one shortest continuation for each legal first edge. This compares the
        // opening corridors before the general beam has expanded waits and return trips.
        var frontier = new List<Route> { initial };
        var next = new List<Route>(Directions.Length);
        for (int move = 0; move < ExitForkMoves && frontier.Count > 0; move++)
        {
            foreach (Route route in frontier)
            {
                int? remaining = route.Node.ExitDistance;
                if (remaining == 0)
                    continue;

                Cell from = route.Step.Tile;
                for (int direction = 0; direction < Directions.Length; direction++)
                {
                    if ((route.Node.DirectionMask & (1 << direction)) == 0)
                        continue;

                    Cell offset = Directions[direction];
                    Cell tile = new(from.X + offset.X, from.Y + offset.Y);
                    if (route.Previous?.Step.Tile == tile)
                        continue;

                    yield return false;
                    if (getNode(tile) is not Node node || node.ExitDistance != remaining - 1)
                    {
                        yield return true;
                        continue;
                    }

                    foreach (Projection? update in Project(route, new Step(tile, 0), node))
                    {
                        if (update is Projection result)
                        {
                            if (result.Route.Covered < activeDrops.Count)
                                next.Add(result.Route);
                        }
                        else
                            yield return false;
                    }
                    yield return true;
                    if (move > 0)
                        break;
                }
            }

            if (move == 0 && next.Count <= 1)
                yield break;
            (frontier, next) = (next, frontier);
            next.Clear();
        }
    }

    private IEnumerable<Projection?> Project(Route current, Step step, Node node)
    {
        bool wait = step.WaitUpdates > 0;
        Cell from = current.Step.Tile;
        Cell destination = step.Tile;
        Cell offset = new(destination.X - from.X, destination.Y - from.Y);
        int moves = current.Moves + (wait ? 0 : 1);
        int extraMoves = ExtraMoves(moves, node);
        Vector2 end = wait ? current.Pixel : destination.Center;
        var motion = Trajectory.Create(current.Pixel, end, offset, step.WaitUpdates, pixelsPerTick);
        double value = current.Value;
        int required = current.Required;
        int covered = current.Covered;
        int priorityDetour = current.PriorityDetour;
        double potential = 0;
        double requiredDistance = double.PositiveInfinity;
        var piles = new Pile?[activeDrops.Count];
        var signature = new HashCode();
        for (int i = 0; i < piles.Length; i++)
        {
            yield return null;
            Drop drop = activeDrops[i];
            if (current.Piles[i] is not Pile before)
            {
                signature.Add(0);
                continue;
            }

            Pile? after = before;
            if (before.Moving || drop.Essential || motion.Contains(before.Center, magnetRadius))
            {
                Pile? result = null;
                foreach (bool _ in Pull(before, motion, drop.Essential, current.Moves == 0 && wait, pile => result = pile))
                    yield return null;
                after = result;
            }

            piles[i] = after;
            signature.Add(after?.Signature ?? 0);
            if (after is null)
            {
                covered++;
                value += drop.Value;
                required += drop.Required ? 1 : 0;
                if (drop.Required || drop.Special)
                    priorityDetour = extraMoves;
                continue;
            }

            Vector2 delta = Vector2.Abs(after.Center - end);
            double distance = Math.Max(0, delta.X - PickupRadius) + Math.Max(0, delta.Y - PickupRadius);
            potential = Math.Max(potential, drop.Value / (1 + distance / TileSize));
            if (drop.Required)
                requiredDistance = Math.Min(requiredDistance, distance);
        }

        var route = new Route(current, step, end, node, piles, moves, current.Waited + step.WaitUpdates,
            current.Elapsed + motion.Updates, value, covered, required, priorityDetour,
            signature.ToHashCode());
        // A priority pile can justify its own detour. An ordinary pickup may add value
        // along that detour, but cannot use it to justify more walking.
        if (covered > current.Covered && extraMoves <= Math.Max(ordinaryDetourCap, priorityDetour))
        {
            double score = Score(route);
            if (IsBetter(route, score))
            {
                var actions = new Stack<Route>();
                for (Route action = route; action.Previous is not null; action = action.Previous)
                    actions.Push(action);

                Route first = actions.Peek();
                Cell firstDirection = Direction(first);
                Route firstLeg = first;
                bool inFirstLeg = true;
                var steps = new Step[actions.Count];
                int index = 0;
                foreach (Route action in actions)
                {
                    steps[index++] = action.Step;
                    inFirstLeg &= Direction(action) == firstDirection;
                    if (inFirstLeg)
                        firstLeg = action;
                }

                var ids = new HashSet<int>();
                var firstLegIds = new HashSet<int>();
                for (int i = 0; i < piles.Length; i++)
                {
                    if ((i & 7) == 0)
                        yield return null;
                    if (piles[i] is null)
                        ids.Add(activeDrops[i].Id);
                    if (firstLeg.Piles[i] is null)
                        firstLegIds.Add(activeDrops[i].Id);
                }

                Best = new Plan(steps, ids, firstLegIds, score);
                bestRequired = required;
                bestTotalUpdates = TotalUpdates(route);
                bestElapsed = route.Elapsed;
            }
        }

        double requiredProgress = double.IsFinite(requiredDistance) ? 1 / (1 + requiredDistance / TileSize) : 0;
        yield return new Projection(route, potential, requiredProgress);
    }

    private int ExtraMoves(int moves, Node node) =>
        directDistance is int direct ? moves + node.ExitDistance!.Value - direct : moves;

    private double Score(Route route)
    {
        int directTicks = (directDistance ?? 0) * ticksPerTile;
        return route.Value - Math.Max(0, TotalUpdates(route) - directTicks) * timeValuePerTick;
    }

    private int TotalUpdates(Route route) => route.Elapsed + (directDistance.HasValue ? route.Node.ExitDistance!.Value * ticksPerTile : 0);

    private bool IsBetter(Route route, double score)
    {
        if (Best is null)
            return route.Required > 0 || score > 0;
        if (route.Required != bestRequired)
            return route.Required > bestRequired;
        if (score != Best.Score)
            return score > Best.Score;
        int totalUpdates = TotalUpdates(route);
        return totalUpdates < bestTotalUpdates || totalUpdates == bestTotalUpdates && route.Elapsed < bestElapsed;
    }

    private IEnumerable<bool> Pull(Pile pile, Trajectory motion, bool essential, bool knownPosition, Action<Pile?> finish)
    {
        Chunk?[]? chunks = null;
        Vector2 center = pile.Center;
        bool moving = pile.Moving;
        float allowance = knownPosition ? 0 : CenterTolerance;
        float attractionRadius = Math.Max(0, magnetRadius - allowance);
        float pickupRadius = PickupRadius - allowance;
        var signature = new HashCode();
        for (int tick = 1; tick <= motion.Updates; tick++)
        {
            if ((tick & 7) == 0)
                yield return false;
            Vector2 player = motion.At(tick);
            bool attached = essential || InBox(center - player, attractionRadius);
            if (!attached && !moving)
                continue;

            signature = new HashCode();
            moving = false;
            Vector2 sum = default;
            int count = 0;
            chunks ??= (Chunk?[])pile.Chunks.Clone();
            for (int i = 0; i < chunks.Length; i++)
            {
                if ((i & 7) == 0)
                    yield return false;
                if (chunks[i] is not Chunk chunk)
                {
                    signature.Add(0);
                    continue;
                }

                Vector2 velocity = chunk.Velocity;
                if (attached)
                {
                    Vector2 delta = player - chunk.Position;
                    velocity.X = Accelerate(velocity.X, delta.X);
                    velocity.Y = Accelerate(velocity.Y, delta.Y);
                }

                Vector2 position = chunk.Position + velocity;
                if (attached && InBox(position - player, pickupRadius))
                {
                    chunks[i] = null;
                    signature.Add(0);
                    continue;
                }

                // Without a pull the original chunk can hit its resting line. Approximate a short coast
                // to rest, retaining the motion already gained before the player left its radius.
                if (!attached)
                {
                    velocity *= 0.5f;
                    if (InBox(velocity, 0.25f))
                        velocity = default;
                }

                var updated = new Chunk(position, velocity);
                chunks[i] = updated;
                signature.Add(updated);
                sum += position;
                moving |= velocity != Vector2.Zero;
                count++;
            }

            if (count == 0)
            {
                finish(null);
                yield break;
            }

            center = sum / count;
        }

        finish(chunks is null ? pile : new Pile(chunks, center, moving, signature.ToHashCode()));
    }

    private int WalkUpdates(float pixels) => (int)MathF.Ceiling(pixels / pixelsPerTick);

    private static Cell Direction(Route action) => new(action.Step.Tile.X - action.Previous!.Step.Tile.X,
        action.Step.Tile.Y - action.Previous.Step.Tile.Y);

    private static float Accelerate(float velocity, float toward) => toward switch
    {
        > PullDeadZone => Math.Min(velocity + PullAcceleration, PullSpeed),
        < -PullDeadZone => Math.Max(velocity - PullAcceleration, -PullSpeed),
        _ => velocity
    };

    private static bool InBox(Vector2 delta, float radius) => Math.Abs(delta.X) <= radius && Math.Abs(delta.Y) <= radius;

    private readonly record struct Trajectory(Vector2 Start, Vector2 BeforeAlign, Vector2 AfterAlign, Vector2 End,
        int Outward, int Align, int Finish)
    {
        internal int Updates => Outward + Align + Finish;

        internal static Trajectory Create(Vector2 start, Vector2 end, Cell direction, int wait, float speed)
        {
            if (wait > 0)
                return new Trajectory(start, start, start, start, 0, 0, wait);

            var axis = new Vector2(direction.X, direction.Y);
            Vector2 delta = end - start;
            float along = Vector2.Dot(delta, axis);
            Vector2 sideways = delta - along * axis;
            if (sideways == Vector2.Zero)
                return new Trajectory(start, end, end, end, (int)MathF.Ceiling(along / speed), 0, 0);

            // Navigation departs through the legal edge before aligning across the next tile.
            Vector2 beforeAlign = start + axis * (along - CenterTolerance);
            Vector2 afterAlign = beforeAlign + sideways;
            return new Trajectory(start, beforeAlign, afterAlign, end, (int)MathF.Ceiling((along - CenterTolerance) / speed),
                (int)MathF.Ceiling(sideways.Length() / speed), (int)MathF.Ceiling(CenterTolerance / speed));
        }

        internal Vector2 At(int update)
        {
            if (update <= Outward)
                return Vector2.Lerp(Start, BeforeAlign, (float)update / Outward);
            update -= Outward;
            if (update <= Align)
                return Vector2.Lerp(BeforeAlign, AfterAlign, (float)update / Align);
            return Vector2.Lerp(AfterAlign, End, (float)(update - Align) / Finish);
        }

        internal bool Contains(Vector2 center, float radius)
        {
            Vector2 nearest = Vector2.Clamp(center, Vector2.Min(Start, End), Vector2.Max(Start, End));
            return InBox(center - nearest, radius);
        }
    }
}
