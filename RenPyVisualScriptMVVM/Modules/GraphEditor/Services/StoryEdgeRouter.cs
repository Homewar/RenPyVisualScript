using System;
using System.Collections.Generic;
using System.Linq;
using Avalonia;
using RenPyVisualScriptMVVM.Modules.GraphEditor.Models;

namespace RenPyVisualScriptMVVM.Modules.GraphEditor.Services;

internal static class StoryEdgeRouter
{
    internal readonly record struct Connection(Edge Edge, Node Start, Node End, bool StartRight, bool EndRight);
    private readonly record struct Port(Connection Connection, bool Outgoing)
    {
        public Node Node => Outgoing ? Connection.Start : Connection.End;
        public Node Opposite => Outgoing ? Connection.End : Connection.Start;
        public bool Right => Outgoing ? Connection.StartRight : Connection.EndRight;
    }

    private readonly record struct Segment(Point A, Point B)
    {
        public bool Horizontal => A.Y == B.Y;
        public double Axis => Horizontal ? A.Y : A.X;
        public double Min => Horizontal ? Math.Min(A.X, B.X) : Math.Min(A.Y, B.Y);
        public double Max => Horizontal ? Math.Max(A.X, B.X) : Math.Max(A.Y, B.Y);

        public bool Crosses(Rect bounds) => Horizontal
            ? Axis > bounds.Top && Axis < bounds.Bottom && Min < bounds.Right && Max > bounds.Left
            : Axis > bounds.Left && Axis < bounds.Right && Min < bounds.Bottom && Max > bounds.Top;
    }

    public static Dictionary<Edge, Point[]> Route(IReadOnlyList<Node> nodes, IReadOnlyList<Connection> connections, bool separateTracks)
    {
        var obstacles = nodes.Select(node => new Rect(node.LeftPoint.X, node.UpPoint.Y, node.Size.Width, node.Size.Height).Inflate(10)).ToArray();
        var ports = new Dictionary<Port, (Point Point, double Stub)>();
        foreach (var group in connections.SelectMany(edge => new[] { new Port(edge, true), new Port(edge, false) })
                     .GroupBy(port => (port.Node, port.Right)))
        {
            var ordered = group.OrderBy(port => port.Opposite.Y).ThenBy(port => port.Opposite.X).ToArray();
            var center = group.Key.Right ? group.Key.Node.RightPoint : group.Key.Node.LeftPoint;
            var spacing = ordered.Length <= 1 ? 0 : Math.Min(16, (group.Key.Node.Size.Height - 16) / (ordered.Length - 1));
            for (var i = 0; i < ordered.Length; i++)
                ports[ordered[i]] = (center + new Vector(0, (i - (ordered.Length - 1) / 2d) * spacing), 20 + (i % 6) * 6);
        }

        var channelY = obstacles.SelectMany(rect => new[] { rect.Top - 6, rect.Bottom + 6 }).Distinct().ToArray();
        var used = new Dictionary<(bool Horizontal, double Axis), List<Segment>>();
        var result = new Dictionary<Edge, Point[]>();
        foreach (var connection in connections.OrderBy(link => link.End.X <= link.Start.X))
        {
            var (start, startStub) = ports[new Port(connection, true)];
            var (end, endStub) = ports[new Port(connection, false)];
            var exit = start + new Vector(connection.StartRight ? startStub : -startStub, 0);
            var entry = end + new Vector(connection.EndRight ? endStub : -endStub, 0);
            Point[] best = [];
            var fewestObstacles = int.MaxValue;
            var bestCost = double.PositiveInfinity;

            var gap = entry.X - exit.X;
            var left = Math.Min(entry.X, exit.X);
            var right = Math.Max(entry.X, exit.X);
            var nearbyObstacles = obstacles.Where(rect => rect.Left < right && rect.Right > left).ToArray();
            var facing = gap != 0 && (gap > 0) == connection.StartRight && (gap < 0) == connection.EndRight;
            if (facing && exit.Y == entry.Y)
                Offer(exit, entry);

            if (fewestObstacles != 0 || bestCost > Math.Abs(gap) + 12)
            {
                if (facing)
                {
                    foreach (var fraction in new[] { .50, .32, .68 })
                    {
                        var x = exit.X + gap * fraction;
                        Offer(exit, new Point(x, exit.Y), new Point(x, entry.Y), entry);
                    }
                }

                var middleY = (exit.Y + entry.Y) / 2;
                var candidates = channelY.OrderBy(y => Math.Abs(y - middleY)).Take(separateTracks ? 48 : 16);
                foreach (var y in candidates.Prepend(entry.Y).Prepend(exit.Y))
                {
                    // A same-height bridge that doubles back would cross one of its own ports.
                    if (exit.Y == entry.Y && y == exit.Y && connection.End.X <= connection.Start.X)
                        continue;
                    var shortest = Math.Abs(gap) + Math.Abs(exit.Y - y) + Math.Abs(entry.Y - y) + 12;
                    if (fewestObstacles > 0 || shortest < bestCost)
                        Offer(exit, new Point(exit.X, y), new Point(entry.X, y), entry);
                }
            }

            result[connection.Edge] = Simplify(best);
            foreach (var segment in Segments(best))
            {
                var key = (segment.Horizontal, segment.Axis);
                if (!used.TryGetValue(key, out var track))
                    used[key] = track = new List<Segment>();
                track.Add(segment);
            }

            void Offer(params Point[] points)
            {
                var cost = 0d;
                var collisions = 0;
                foreach (var segment in Segments(points))
                {
                    collisions += nearbyObstacles.Count(segment.Crosses);
                    if (collisions > fewestObstacles)
                        return;
                    cost += segment.Max - segment.Min + 12;
                    if (separateTracks && used.TryGetValue((segment.Horizontal, segment.Axis), out var track))
                        foreach (var previous in track)
                            cost += 1.4 * Math.Max(0, Math.Min(previous.Max, segment.Max) - Math.Max(previous.Min, segment.Min));
                }
                if (collisions == fewestObstacles && cost >= bestCost)
                    return;
                fewestObstacles = collisions;
                bestCost = cost;
                best = [start, .. points, end];
            }
        }

        return result;
    }

    private static IEnumerable<Segment> Segments(IReadOnlyList<Point> points)
    {
        for (var index = 1; index < points.Count; index++)
            if (points[index - 1] != points[index])
                yield return new Segment(points[index - 1], points[index]);
    }

    private static Point[] Simplify(IEnumerable<Point> points)
    {
        var result = new List<Point>();
        foreach (var point in points)
        {
            if (result.Count > 0 && result[^1] == point)
                continue;
            if (result.Count >= 2)
            {
                var a = result[^2];
                var b = result[^1];
                if (a.X == b.X && b.X == point.X && (b.Y - a.Y) * (point.Y - b.Y) > 0 ||
                    a.Y == b.Y && b.Y == point.Y && (b.X - a.X) * (point.X - b.X) > 0)
                {
                    result[^1] = point;
                    continue;
                }
            }
            result.Add(point);
        }
        return result.ToArray();
    }
}
