using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.Xna.Framework;
using StardewValley;

namespace AutoStaircase;

internal sealed class RouteMap
{
    internal record struct Node(int Distance, Point FirstStep, Point Previous = default, byte Edges = 0, bool Scanned = false);

    private readonly Dictionary<Point, Node> nodes;
    private readonly Rectangle[] characterObstacles;
    private readonly bool directed;
    private readonly bool originCenterBlocked;
    private Dictionary<Point, Dictionary<Point, int>>? distancesBySource;

    internal RouteMap(Point origin, Dictionary<Point, Node> nodes, Rectangle[] characterObstacles,
        bool originCenterBlockedByCharacter, bool directed = false, bool originCenterBlocked = false,
        Point? permittedVolcanoWarp = null)
    {
        Origin = origin;
        this.nodes = nodes;
        this.characterObstacles = characterObstacles;
        this.directed = directed;
        this.originCenterBlocked = originCenterBlocked;
        OriginCenterBlockedByCharacter = originCenterBlockedByCharacter;
        PermittedVolcanoWarp = permittedVolcanoWarp;
    }

    public Point Origin { get; }
    public IEnumerable<Point> Tiles => OriginNeedsDeparture ? nodes.Keys.Where(tile => tile != Origin) : nodes.Keys;
    public bool HasCharacterObstacles => characterObstacles.Length > 0;
    public bool OriginCenterBlockedByCharacter { get; }
    public bool OriginNeedsDeparture => OriginCenterBlockedByCharacter || originCenterBlocked;
    public Point? PermittedVolcanoWarp { get; }

    public int? Distance(Point tile) => !(OriginNeedsDeparture && tile == Origin)
        && nodes.TryGetValue(tile, out var node) ? node.Distance : null;

    internal bool TryGetNode(Point tile, out int distance, out byte edges)
    {
        if (!(OriginNeedsDeparture && tile == Origin) && nodes.TryGetValue(tile, out Node node))
        {
            distance = node.Distance;
            edges = node.Edges;
            return true;
        }

        distance = 0;
        edges = 0;
        return false;
    }

    internal bool TryGetNode(Point tile, out int distance, out Point previous, out byte edges)
    {
        if (!(OriginNeedsDeparture && tile == Origin) && nodes.TryGetValue(tile, out Node node))
        {
            distance = node.Distance;
            previous = node.Previous;
            edges = node.Edges;
            return true;
        }

        distance = 0;
        previous = default;
        edges = 0;
        return false;
    }

    internal bool TryGetEdges(Point tile, out byte edges)
    {
        if (nodes.TryGetValue(tile, out Node node))
        {
            edges = node.Edges;
            return true;
        }

        edges = 0;
        return false;
    }

    internal bool ContainsNode(Point tile) => nodes.ContainsKey(tile);

    internal static bool HasEdge(byte edges, int direction) => (edges & (1 << direction)) != 0;

    public int? Distance(Point from, Point to)
    {
        if (from == Origin)
            return Distance(to);
        if (!nodes.ContainsKey(from) || Distance(to) is null)
            return null;
        if (!directed && to == Origin)
            return Distance(from);
        if (from == to)
            return 0;

        distancesBySource ??= new Dictionary<Point, Dictionary<Point, int>>();
        if (distancesBySource.TryGetValue(from, out var fromDistances))
            return fromDistances.TryGetValue(to, out int distance) ? distance : null;
        // Bug evasion permits some crossings only in the direction away from a bug.
        if (!directed && distancesBySource.TryGetValue(to, out var toDistances))
            return toDistances.TryGetValue(from, out int distance) ? distance : null;

        var distances = new Dictionary<Point, int> { [from] = 0 };
        var frontier = new Queue<Point>();
        frontier.Enqueue(from);
        while (frontier.TryDequeue(out Point current))
        {
            byte edges = nodes[current].Edges;
            int nextDistance = distances[current] + 1;
            for (int i = 0; i < Navigation.Directions.Length; i++)
            {
                if (!HasEdge(edges, i))
                    continue;

                Point neighbor = current + Navigation.Directions[i];
                if (distances.TryAdd(neighbor, nextDistance))
                    frontier.Enqueue(neighbor);
            }
        }

        distancesBySource.Add(from, distances);
        return distances.TryGetValue(to, out int result) ? result : null;
    }

    public Point? NextStep(Point tile) => nodes.TryGetValue(tile, out var node) && node.Distance > 0
        ? node.FirstStep
        : null;

    public bool HasStep(Point tile, int direction) => HasEdge(nodes[tile].Edges, direction);

    public Dictionary<Point, int> DistancesTo(Point destination)
    {
        var distances = new Dictionary<Point, int>();
        if (Distance(destination) is null)
            return distances;

        distances.Add(destination, 0);
        var frontier = new Queue<Point>();
        frontier.Enqueue(destination);
        while (frontier.TryDequeue(out Point tile))
        {
            int distance = distances[tile] + 1;
            for (int direction = 0; direction < Navigation.Directions.Length; direction++)
            {
                Point predecessor = tile - Navigation.Directions[direction];
                if (nodes.TryGetValue(predecessor, out Node node) && HasEdge(node.Edges, direction)
                    && distances.TryAdd(predecessor, distance))
                    frontier.Enqueue(predecessor);
            }
        }
        return distances;
    }

    public RouteMap FilterCrossings(Func<Point, Point, bool> canCross)
    {
        var filtered = new Dictionary<Point, Node>();
        if (nodes.ContainsKey(Origin))
        {
            var frontier = new Queue<Point>();
            filtered.Add(Origin, new Node(0, Origin));
            frontier.Enqueue(Origin);
            while (frontier.TryDequeue(out Point current))
            {
                Node node = filtered[current];
                byte edges = nodes[current].Edges;
                for (int i = 0; i < Navigation.Directions.Length; i++)
                {
                    if (!HasEdge(edges, i))
                        continue;

                    Point next = current + Navigation.Directions[i];
                    if (!canCross(current, next))
                        continue;

                    node.Edges |= (byte)(1 << i);
                    Point first = current == Origin ? next : node.FirstStep;
                    if (filtered.TryAdd(next, new Node(node.Distance + 1, first, current)))
                        frontier.Enqueue(next);
                }

                filtered[current] = node;
            }
        }

        return new RouteMap(Origin, filtered, characterObstacles, OriginCenterBlockedByCharacter, directed: true,
            originCenterBlocked, PermittedVolcanoWarp);
    }

    internal RouteMap Reroot(Point newOrigin)
    {
        if (newOrigin == Origin)
            return this;

        var rerooted = new Dictionary<Point, Node>(nodes.Count);
        var frontier = new Queue<Point>();
        byte originEdges = nodes[newOrigin].Edges;
        rerooted.Add(newOrigin, new Node(0, newOrigin, default, originEdges, Scanned: true));
        frontier.Enqueue(newOrigin);
        while (frontier.TryDequeue(out Point current))
        {
            Node currentNode = rerooted[current];
            byte edges = currentNode.Edges;
            int nextDistance = currentNode.Distance + 1;
            for (int i = 0; i < Navigation.Directions.Length; i++)
            {
                if (!HasEdge(edges, i))
                    continue;

                Point neighbor = current + Navigation.Directions[i];
                if (rerooted.ContainsKey(neighbor))
                    continue;

                Point firstStep = current == newOrigin ? neighbor : currentNode.FirstStep;
                byte neighborEdges = nodes[neighbor].Edges;
                rerooted.Add(neighbor, new Node(nextDistance, firstStep, current, neighborEdges, Scanned: true));
                frontier.Enqueue(neighbor);
            }
        }

        return new RouteMap(newOrigin, rerooted, characterObstacles, OriginCenterBlockedByCharacter, directed,
            originCenterBlocked, PermittedVolcanoWarp);
    }

    public Queue<Point>? PathTo(Point target)
    {
        if (Distance(target) is not > 0)
            return null;

        var path = new Stack<Point>();
        for (Point tile = target; tile != Origin; tile = nodes[tile].Previous)
            path.Push(tile);
        return new Queue<Point>(path);
    }

    internal bool ContainsPath(Queue<Point> path)
    {
        Point from = Origin;
        foreach (Point to in path)
        {
            if (to == from)
                continue;

            int direction = Array.IndexOf(Navigation.Directions, to - from);
            if (direction < 0 || !nodes.TryGetValue(from, out Node node) || !HasEdge(node.Edges, direction))
                return false;

            from = to;
        }
        return true;
    }

    public bool MatchesCharacterObstacles(GameLocation location, Farmer farmer) =>
        Navigation.MatchesRouteObstacles(location, farmer, characterObstacles);

    public Point? NearestAdjacent(Point tile, Func<Point, bool>? accepts = null)
    {
        Point? nearest = null;
        int best = int.MaxValue;
        foreach (Point offset in Navigation.Directions)
        {
            Point candidate = tile + offset;
            if (Distance(candidate) is int distance && distance < best && (accepts is null || accepts(candidate)))
            {
                nearest = candidate;
                best = distance;
            }
        }

        return nearest;
    }
}
