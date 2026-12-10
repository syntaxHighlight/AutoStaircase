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

    private sealed class Pile
    {
        internal readonly Chunk SingleChunk;
        internal readonly Chunk?[]? Chunks;
        internal readonly Vector2 Center;
        internal readonly bool Moving;
        internal readonly int Signature;

        internal Pile(Chunk single, bool moving, int signature)
        {
            SingleChunk = single;
            Chunks = null;
            Center = single.Position;
            Moving = moving;
            Signature = signature;
        }

        internal Pile(Chunk?[] chunks, Vector2 center, bool moving, int signature)
        {
            Chunks = chunks;
            Center = center;
            Moving = moving;
            Signature = signature;
        }
    }

    private sealed record Route(Route? Previous, Step Step, Vector2 Pixel, Node Node, Pile?[] Piles,
        int Moves, int Waited, int Elapsed, double Value, int Covered, int Required, int PriorityCovered,
        int PriorityDetour, ulong CoveredMask, int Signature)
    {
        internal StateKey Key => new(Step.Tile, Pixel, PriorityDetour, CoveredMask, Signature);
    }

    // Reaching one tile by another corridor can change both collected piles and their remaining motion.
    private readonly record struct StateKey(Cell Tile, Vector2 Pixel, int PriorityDetour, ulong CoveredMask, int Signature);
    private readonly record struct BeamEntry(double Progress, double Rank, int Sequence, Route Route);
    private readonly record struct Projection(Route Route, double Potential, double RequiredProgress);

    private readonly Func<Cell, Node?> getNode;
    private readonly Dictionary<Cell, Node?> nodeCache = [];
    private readonly Cell start;
    private readonly Vector2 standingPixel;
    private readonly Cell? exit;
    private readonly float magnetRadius;
    private readonly float pixelsPerTick;
    private readonly double timeValuePerTick;
    private readonly int ordinaryDetourCap;
    private readonly int ticksPerTile;
    private readonly List<Drop> activeDrops = [];
    private IReadOnlyList<Drop>? initialDrops;
    private Pile?[] initialPiles = [];
    private IEnumerator<bool>? beam;
    private IEnumerator<bool>? seed;
    private int seedBatch;
    private int seedBatchRemaining;
    private int totalPriority;
    private int? directDistance;
    private int bestRequired;
    private int bestTotalUpdates;
    private int bestElapsed;
    private bool initialized;
    private bool finished;

    internal PickupRoutePlanner(Func<Cell, Node?> getNode, Cell start, Vector2 standingPixel, Cell? exit,
        IReadOnlyList<Drop> drops, float magnetRadius, float pixelsPerTick, double timeValuePerTick, int ordinaryDetourCap)
    {
        this.getNode = getNode;
        this.start = start;
        this.standingPixel = standingPixel;
        this.exit = exit;
        initialDrops = drops;
        this.magnetRadius = magnetRadius;
        this.pixelsPerTick = Math.Max(0.25f, pixelsPerTick);
        this.timeValuePerTick = timeValuePerTick;
        this.ordinaryDetourCap = ordinaryDetourCap;
        ticksPerTile = WalkUpdates(TileSize);
    }

    internal Plan? Best { get; private set; }

    internal bool Advance(long deadlineTimestamp, int expansions)
    {
        while (!finished && expansions > 0 && Stopwatch.GetTimestamp() < deadlineTimestamp)
        {
            if (!initialized)
            {
                Initialize();
                if (finished)
                    return true;
            }

            if (seed is not null && seedBatchRemaining > 0)
            {
                if (seed.MoveNext())
                {
                    expansions--;
                    seedBatchRemaining--;
                    if (seedBatchRemaining == 0 && beam is null)
                        seedBatchRemaining = seedBatch;
                }
                else
                {
                    seed.Dispose();
                    seed = null;
                    if (beam is null)
                        finished = true;
                }
            }
            else if (beam is not null)
            {
                if (beam.MoveNext())
                {
                    expansions--;
                    if (seed is not null)
                        seedBatchRemaining = seedBatch;
                }
                else
                {
                    beam.Dispose();
                    beam = null;
                    if (seed is not null)
                        seedBatchRemaining = seedBatch;
                    else
                        finished = true;
                }
            }
            else
            {
                finished = true;
            }
        }

        return finished;
    }

    private Node? GetNode(Cell cell)
    {
        if (nodeCache.TryGetValue(cell, out Node? cached))
            return cached;

        Node? node = getNode(cell);
        nodeCache.Add(cell, node);
        return node;
    }

    private void Initialize()
    {
        initialized = true;
        IReadOnlyList<Drop> drops = initialDrops!;
        initialDrops = null;

        if (GetNode(start) is not Node startNode)
        {
            finished = true;
            return;
        }

        directDistance = exit is null ? null : startNode.ExitDistance;
        bool canBuildPull = false;
        var startingPiles = new List<Pile?>(drops.Count);
        for (int d = 0; d < drops.Count; d++)
        {
            Drop drop = drops[d];
            if (!drop.Ready || drop.Chunks.Count == 0)
                continue;

            Pile pile;
            if (drop.Chunks.Count == 1)
            {
                Chunk chunk = drop.Chunks[0];
                bool moving = chunk.Velocity != Vector2.Zero;
                pile = new Pile(chunk, moving, ComputeSingleSignature(chunk));
            }
            else
            {
                var chunks = new Chunk?[drop.Chunks.Count];
                Vector2 sum = default;
                bool moving = false;
                for (int i = 0; i < chunks.Length; i++)
                {
                    Chunk chunk = drop.Chunks[i];
                    chunks[i] = chunk;
                    sum += chunk.Position;
                    moving |= chunk.Velocity != Vector2.Zero;
                }

                pile = new Pile(chunks, sum / chunks.Length, moving, ComputeMultiSignature(chunks));
            }

            startingPiles.Add(pile);
            activeDrops.Add(drop);
            if (drop.Required || drop.Special)
                totalPriority++;
            Vector2 delta = pile.Center - standingPixel;
            canBuildPull |= (drop.Essential || InBox(delta, magnetRadius)) && !InBox(delta, PickupRadius);
        }

        if (activeDrops.Count == 0)
        {
            finished = true;
            return;
        }

        initialPiles = startingPiles.ToArray();
        var initial = new Route(null, new Step(start, 0), standingPixel, startNode, initialPiles,
            0, 0, 0, 0, 0, 0, 0, 0, 0, 0);

        beam = SearchBeam(initial).GetEnumerator();
        if (directDistance > 0)
        {
            seed = (canBuildPull ? SearchExitSeed(initial) : SearchExitBranches(initial)).GetEnumerator();
            seedBatch = canBuildPull ? 2 : 4;
            seedBatchRemaining = seedBatch;
        }
    }

    private IEnumerable<bool> SearchBeam(Route initial)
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

                    Cell offset = wait ? default : Directions[direction];
                    Cell destination = new(from.X + offset.X, from.Y + offset.Y);
                    if ((wait ? current.Node : GetNode(destination)) is not Node node || directDistance.HasValue && !node.ExitDistance.HasValue)
                    {
                        yield return true;
                        continue;
                    }

                    int moves = current.Moves + (wait ? 0 : 1);
                    int extraMoves = ExtraMoves(moves, node);
                    if (current.PriorityCovered == totalPriority && extraMoves > Math.Max(ordinaryDetourCap, current.PriorityDetour))
                    {
                        yield return true;
                        continue;
                    }

                    Projection projection = Project(current, new Step(destination, wait ? WaitStep : 0), node);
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
            Route settled = Project(latest, new Step(initial.Step.Tile, WaitStep), initial.Node).Route;
            yield return true;
            if (ReferenceEquals(settled.Piles, latest.Piles) || settled.Covered == activeDrops.Count)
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

                Cell offset = Directions[direction];
                Cell candidate = new(tile.X + offset.X, tile.Y + offset.Y);
                Node? candidateNode = GetNode(candidate);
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
                Route advanced = Project(prefixes[i], new Step(tile, 0), node).Route;
                prefixes[i] = advanced;
                if (advanced.Covered == activeDrops.Count)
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

                    if (GetNode(tile) is not Node node || node.ExitDistance != remaining - 1)
                    {
                        yield return true;
                        continue;
                    }

                    Route advanced = Project(route, new Step(tile, 0), node).Route;
                    if (advanced.Covered < activeDrops.Count)
                        next.Add(advanced);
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

    private Projection Project(Route current, Step step, Node node)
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
        int priorityCovered = current.PriorityCovered;
        int priorityDetour = current.PriorityDetour;
        ulong coveredMask = current.CoveredMask;
        double potential = 0;
        double requiredDistance = double.PositiveInfinity;
        Pile?[]? piles = null;
        var signature = new HashCode();
        bool hasSignature = false;
        Pile?[] currentPiles = current.Piles;
        for (int i = 0; i < currentPiles.Length; i++)
        {
            Drop drop = activeDrops[i];
            if (currentPiles[i] is not Pile before)
            {
                if (i >= 64)
                {
                    signature.Add(-(i + 1));
                    hasSignature = true;
                }
                continue;
            }

            Pile? after = before;
            if (before.Moving || drop.Essential || motion.Contains(before.Center, magnetRadius))
                after = Pull(before, motion, drop.Essential, current.Moves == 0 && wait);

            if (!ReferenceEquals(after, before))
            {
                piles ??= (Pile?[])currentPiles.Clone();
                piles[i] = after;
            }

            if (after is null)
            {
                covered++;
                value += drop.Value;
                if (i < 64)
                    coveredMask |= 1UL << i;
                else
                {
                    signature.Add(-(i + 1));
                    hasSignature = true;
                }
                if (drop.Required)
                    required++;
                if (drop.Required || drop.Special)
                {
                    priorityCovered++;
                    priorityDetour = Math.Max(priorityDetour, extraMoves);
                }
                continue;
            }

            if (!ReferenceEquals(after, initialPiles[i]) && after.Signature != initialPiles[i]!.Signature)
            {
                signature.Add(i);
                signature.Add(after.Signature);
                hasSignature = true;
            }

            Vector2 delta = Vector2.Abs(after.Center - end);
            double distance = Math.Max(0, delta.X - PickupRadius) + Math.Max(0, delta.Y - PickupRadius);
            potential = Math.Max(potential, drop.Value / (1 + distance / TileSize));
            if (drop.Required)
                requiredDistance = Math.Min(requiredDistance, distance);
        }

        Pile?[] nextPiles = piles ?? currentPiles;
        int routeSignature = hasSignature ? signature.ToHashCode() : 0;
        var route = new Route(current, step, end, node, nextPiles, moves, current.Waited + step.WaitUpdates,
            current.Elapsed + motion.Updates, value, covered, required, priorityCovered, priorityDetour,
            coveredMask, routeSignature);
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
                for (int i = 0; i < nextPiles.Length; i++)
                {
                    if (nextPiles[i] is null)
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
        return new Projection(route, potential, requiredProgress);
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

    private Pile? Pull(Pile pile, Trajectory motion, bool essential, bool knownPosition)
    {
        float allowance = knownPosition ? 0 : CenterTolerance;
        float attractionRadius = Math.Max(0, magnetRadius - allowance);
        float pickupRadius = PickupRadius - allowance;
        int updates = motion.Updates;

        if (pile.Chunks is null)
        {
            Vector2 position = pile.SingleChunk.Position;
            Vector2 velocity = pile.SingleChunk.Velocity;
            bool moving = pile.Moving;
            bool modified = false;
            for (int tick = 1; tick <= updates; tick++)
            {
                Vector2 player = motion.At(tick);
                bool attached = essential || InBox(position - player, attractionRadius);
                if (!attached && !moving)
                    continue;

                modified = true;
                if (attached)
                {
                    Vector2 delta = player - position;
                    velocity.X = Accelerate(velocity.X, delta.X);
                    velocity.Y = Accelerate(velocity.Y, delta.Y);
                }

                position += velocity;
                if (attached && InBox(position - player, pickupRadius))
                    return null;

                // Without a pull the original chunk can hit its resting line. Approximate a short coast
                // to rest, retaining the motion already gained before the player left its radius.
                if (!attached)
                {
                    velocity *= 0.5f;
                    if (InBox(velocity, 0.25f))
                        velocity = default;
                }

                moving = velocity != Vector2.Zero;
            }

            if (!modified)
                return pile;

            var updated = new Chunk(position, velocity);
            return new Pile(updated, moving, ComputeSingleSignature(updated));
        }

        Chunk?[]? chunks = null;
        Vector2 center = pile.Center;
        bool multiMoving = pile.Moving;
        int activeCount = 0;
        for (int tick = 1; tick <= updates; tick++)
        {
            Vector2 player = motion.At(tick);
            bool attached = essential || InBox(center - player, attractionRadius);
            if (!attached && !multiMoving)
                continue;

            multiMoving = false;
            Vector2 sum = default;
            int count = 0;
            chunks ??= (Chunk?[])pile.Chunks.Clone();
            for (int i = 0; i < chunks.Length; i++)
            {
                if (chunks[i] is not Chunk chunk)
                    continue;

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
                    continue;
                }

                if (!attached)
                {
                    velocity *= 0.5f;
                    if (InBox(velocity, 0.25f))
                        velocity = default;
                }

                chunks[i] = new Chunk(position, velocity);
                sum += position;
                multiMoving |= velocity != Vector2.Zero;
                count++;
            }

            if (count == 0)
                return null;

            activeCount = count;
            center = sum / count;
        }

        if (chunks is null)
            return pile;

        if (activeCount == 1)
        {
            for (int i = 0; i < chunks.Length; i++)
            {
                if (chunks[i] is Chunk sole)
                    return new Pile(sole, multiMoving, ComputeSingleSignature(sole));
            }
        }

        return new Pile(chunks, center, multiMoving, ComputeMultiSignature(chunks));
    }

    private static int ComputeSingleSignature(Chunk chunk)
    {
        int qx = (int)MathF.Floor(chunk.Position.X * 0.5f);
        int qy = (int)MathF.Floor(chunk.Position.Y * 0.5f);
        int qvx = (int)MathF.Round(chunk.Velocity.X * 2f);
        int qvy = (int)MathF.Round(chunk.Velocity.Y * 2f);
        return HashCode.Combine(1, qx, qy, qvx, qvy);
    }

    private static int ComputeMultiSignature(Chunk?[] chunks)
    {
        var hc = new HashCode();
        hc.Add(chunks.Length);
        for (int i = 0; i < chunks.Length; i++)
        {
            if (chunks[i] is Chunk chunk)
            {
                hc.Add((int)MathF.Floor(chunk.Position.X * 0.5f));
                hc.Add((int)MathF.Floor(chunk.Position.Y * 0.5f));
                hc.Add((int)MathF.Round(chunk.Velocity.X * 2f));
                hc.Add((int)MathF.Round(chunk.Velocity.Y * 2f));
            }
            else
            {
                hc.Add(0);
            }
        }
        return hc.ToHashCode();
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
            {
                float distance = MathF.Abs(along);
                int outward = distance > 0 ? (int)MathF.Ceiling(distance / speed) : 0;
                return new Trajectory(start, end, end, end, outward, 0, 0);
            }

            // Navigation departs through the legal edge before aligning across the next tile.
            float outwardDistance = Math.Max(0f, along - CenterTolerance);
            Vector2 beforeAlign = start + axis * outwardDistance;
            Vector2 afterAlign = beforeAlign + sideways;
            float finishDistance = MathF.Abs(along - outwardDistance);
            int outwardUpdates = outwardDistance > 0 ? (int)MathF.Ceiling(outwardDistance / speed) : 0;
            int alignUpdates = (int)MathF.Ceiling(sideways.Length() / speed);
            int finishUpdates = finishDistance > 0 ? (int)MathF.Ceiling(finishDistance / speed) : 0;
            return new Trajectory(start, beforeAlign, afterAlign, end, outwardUpdates, alignUpdates, finishUpdates);
        }

        internal Vector2 At(int update)
        {
            if (Outward > 0 && update <= Outward)
                return Vector2.Lerp(Start, BeforeAlign, (float)update / Outward);
            update -= Outward;
            if (Align > 0 && update <= Align)
                return Vector2.Lerp(BeforeAlign, AfterAlign, (float)update / Align);
            update -= Align;
            if (Finish > 0)
                return Vector2.Lerp(AfterAlign, End, (float)update / Finish);
            return End;
        }

        internal bool Contains(Vector2 center, float radius)
        {
            Vector2 nearest = Vector2.Clamp(center, Vector2.Min(Start, End), Vector2.Max(Start, End));
            return InBox(center - nearest, radius);
        }
    }
}
