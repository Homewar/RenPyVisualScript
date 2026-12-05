using System;
using System.Collections.Generic;
using System.Linq;
using Avalonia;
using RenPyVisualScriptMVVM.Modules.GraphEditor.Models;

namespace RenPyVisualScriptMVVM.Modules.GraphEditor.Services;

internal static class StoryGraphLayout
{
    private const double ColumnGap = 135;
    private const double RowGap = 62;
    private const double Padding = 34;
    private const double Header = 50;

    private sealed class Group(GraphFileRegion? region)
    {
        public GraphFileRegion? Region { get; } = region;
        public List<Node> Nodes { get; } = new();
        public Dictionary<Node, Point> Positions { get; } = new();
        public Size Size { get; set; }
    }

    public static void ArrangeFlow(IReadOnlyList<Node> nodes, IReadOnlyList<Edge> edges)
    {
        if (nodes.Count == 0)
            return;
        var roots = nodes.OrderBy(node => node.Title == "start" ? 0 : 1)
            .ThenBy(node => node.SourceFilePath, StringComparer.Ordinal)
            .ThenBy(node => node.SourceStartLine).ThenBy(node => node.Title, StringComparer.Ordinal).ToArray();
        var outgoing = edges.OrderBy(edge => edge.SourceLink?.Kind switch
            {
                "fallthrough" => 0, "jump" => 1, "branch" or "menu" => 3, _ => 2
            })
            .ThenBy(edge => edge.SourceLink?.Line).ToLookup(edge => edge.Start, edge => edge.End);
        var incoming = edges.ToLookup(edge => edge.End, edge => edge.Start);
        var columns = new Dictionary<Node, int>();
        var lanes = new Dictionary<Node, int>();
        var width = nodes.Max(node => node.Size.Width) + ColumnGap;
        var height = nodes.Max(node => node.Size.Height) + RowGap;
        var nextLane = 0;
        var visited = new HashSet<Node>();
        foreach (var root in roots.Where(node => node.Title == "start" || !incoming.Contains(node)).Concat(roots))
        {
            if (!visited.Add(root))
                continue;
            // Visit the entire component so that merging entry paths share the same ranks.
            var component = new List<Node> { root };
            for (var i = 0; i < component.Count; i++)
                foreach (var neighbor in outgoing[component[i]].Concat(incoming[component[i]]))
                    if (visited.Add(neighbor))
                        component.Add(neighbor);
            if (component.Count == 1 && !incoming.Contains(root) && !outgoing.Contains(root))
                continue;

            var ranks = BuildColumns(component, outgoing, incoming, root);
            for (var col = 0; col < ranks.Length; col++)
                foreach (var node in ranks[col])
                    columns[node] = col;

            var occupied = new HashSet<(int Column, int Lane)>();
            var pending = new Stack<(Node Node, int Lane)>();
            foreach (var seed in component)
            {
                pending.Push((seed, 0));
                while (pending.TryPop(out var item))
                {
                    if (lanes.ContainsKey(item.Node))
                        continue;
                    var col = columns[item.Node];
                    var lane = item.Lane;
                    while (!occupied.Add((col, lane)))
                        lane += item.Lane < 0 ? -1 : 1;
                    lanes[item.Node] = lane;
                    var children = outgoing[item.Node].Distinct().Where(node => columns[node] > col).ToArray();
                    for (var i = children.Length - 1; i >= 0; i--)
                    {
                        var offset = i % 2 == 0 ? i / 2 : -(i + 1) / 2;
                        pending.Push((children[i], lane + offset));
                    }
                }
            }
            var top = component.Min(node => lanes[node]);
            foreach (var node in component)
                Place(node, columns[node], nextLane + lanes[node] - top);
            nextLane += component.Max(node => lanes[node]) - top + 2;
        }

        var loose = roots.Where(node => !lanes.ContainsKey(node)).ToArray();
        var looseWidth = Math.Max(1, (int)Math.Ceiling(Math.Sqrt(loose.Length)));
        for (var i = 0; i < loose.Length; i++)
            Place(loose[i], i % looseWidth, nextLane + i / looseWidth);

        void Place(Node node, int col, int lane) =>
            (node.X, node.Y) = (72 + width / 2 + col * width, 52 + height / 2 + lane * height);
    }

    public static void Arrange(IReadOnlyList<Node> nodes, IReadOnlyList<Edge> edges, IReadOnlyList<GraphFileRegion> regions)
    {
        var groups = regions.Where(region => !region.Hidden)
            .OrderBy(region => region.Path, StringComparer.Ordinal).Select(region => new Group(region)).ToList();
        var byDocument = groups.ToDictionary(group => group.Region!.DocumentId);
        var unassigned = new Group(null);
        var owner = edges.Where(edge => !IsConnector(edge.Start) && IsConnector(edge.End)).ToLookup(edge => edge.End, edge => edge.Start);
        var byNode = new Dictionary<Node, Group>();

        foreach (var node in nodes)
        {
            var document = IsConnector(node) ? owner[node].FirstOrDefault()?.TargetDocumentId : node.TargetDocumentId;
            var group = document is { } id && byDocument.TryGetValue(id, out var file) ? file : unassigned;
            group.Nodes.Add(node);
            byNode.Add(node, group);
        }
        if (unassigned.Nodes.Count > 0)
            groups.Add(unassigned);

        var start = nodes.FirstOrDefault(node => node.Title == "start" && !IsConnector(node));
        if (start is not null)
        {
            var first = byNode[start];
            groups.Remove(first);
            groups.Insert(0, first);
        }

        var localEdges = edges.Where(edge => byNode[edge.Start] == byNode[edge.End])
            .ToLookup(edge => byNode[edge.Start]);
        var boundaryEdges = edges.Where(edge => byNode[edge.Start] != byNode[edge.End]).ToArray();
        var arrivals = boundaryEdges.ToLookup(edge => byNode[edge.End], edge => edge.End);
        var departures = boundaryEdges.ToLookup(edge => byNode[edge.Start], edge => edge.Start);
        foreach (var group in groups)
            ArrangeGroup(group, localEdges[group], arrivals[group], departures[group], start);

        var transitions = boundaryEdges.Select(edge => (From: byNode[edge.Start], To: byNode[edge.End]))
            .Where(link => link.From != link.To).Distinct().ToArray();
        var outgoing = transitions.ToLookup(link => link.From, link => link.To);
        var incoming = transitions.ToLookup(link => link.To, link => link.From);
        var connected = groups.Where(group => outgoing.Contains(group) || incoming.Contains(group) ||
            start is not null && byNode[start] == group).ToArray();
        var x = 72d;
        var bottom = 52d;
        foreach (var column in BuildColumns(connected, outgoing, incoming, start is null ? null : byNode[start]))
        {
            var y = 52d;
            foreach (var group in column)
            {
                Place(group, x, y);
                y += group.Size.Height + 118;
            }
            x += column.Max(group => group.Size.Width) + 175;
            bottom = Math.Max(bottom, y);
        }

        // Files outside the connected story are packed in rows below it.
        var widthLimit = Math.Max(1250, Math.Min(2700, x - 72));
        x = 72;
        var top = bottom;
        foreach (var group in groups.Except(connected))
        {
            if (x > 72 && x + group.Size.Width > 72 + widthLimit)
            {
                top = bottom + 118;
                x = 72;
            }
            Place(group, x, top);
            bottom = Math.Max(bottom, top + group.Size.Height);
            x += group.Size.Width + 118;
        }
    }

    private static void ArrangeGroup(Group group, IEnumerable<Edge> edges, IEnumerable<Node> arrivals,
        IEnumerable<Node> departures, Node? start)
    {
        var pairs = edges.Where(edge => edge.Start != edge.End).Select(edge => (edge.Start, edge.End)).Distinct().ToArray();
        var outgoing = pairs.ToLookup(pair => pair.Start, pair => pair.End);
        var incoming = pairs.ToLookup(pair => pair.End, pair => pair.Start);
        var ordered = group.Nodes.OrderBy(node => node.SourceStartLine).ThenBy(node => node.Title, StringComparer.Ordinal).ToArray();
        var boundary = arrivals.Concat(departures).ToHashSet();
        var entry = start is not null && group.Nodes.Contains(start)
            ? start
            : arrivals.FirstOrDefault(node => !incoming.Contains(node));
        var linked = ordered.Where(node => node == entry || outgoing.Contains(node) ||
            incoming.Contains(node) || boundary.Contains(node)).ToArray();
        var columnWidth = ordered.Select(node => node.Size.Width).DefaultIfEmpty(Node.DefaultSize.Width).Max();
        var rowHeight = ordered.Select(node => node.Size.Height).DefaultIfEmpty(Node.DefaultSize.Height).Max();
        var columns = BuildColumns(linked, outgoing, incoming, entry);
        var rowCount = columns.Select(column => column.Count).DefaultIfEmpty(0).Max();

        for (var column = 0; column < columns.Length; column++)
        {
            var rows = columns[column];
            for (var row = 0; row < rows.Count; row++)
                PlaceAt(rows[row], column, row + (rowCount - rows.Count) / 2d);
        }

        var loose = ordered.Except(linked).ToArray();
        var looseColumns = Math.Min(4, Math.Max(1, (int)Math.Ceiling(Math.Sqrt(loose.Length))));
        for (var i = 0; i < loose.Length; i++)
            PlaceAt(loose[i], i % looseColumns, rowCount + i / looseColumns + (rowCount == 0 ? 0 : .25));

        var right = group.Positions.Select(entry => entry.Value.X + entry.Key.Size.Width / 2).DefaultIfEmpty(0).Max();
        var bottom = group.Positions.Select(entry => entry.Value.Y + entry.Key.Size.Height / 2).DefaultIfEmpty(0).Max();
        group.Size = new Size(Math.Max(360, right + Padding), Math.Max(185, bottom + Padding));

        void PlaceAt(Node node, int column, double row) =>
            group.Positions[node] = new Point(Padding + columnWidth / 2 + column * (columnWidth + ColumnGap),
                Header + rowHeight / 2 + row * (rowHeight + RowGap));
    }

    private static List<T>[] BuildColumns<T>(IReadOnlyList<T> items, ILookup<T, T> outgoing, ILookup<T, T> incoming,
        T? entry) where T : class
    {
        var order = items.Select((item, index) => (item, index)).ToDictionary(pair => pair.item, pair => pair.index);
        var pending = new SortedSet<int>(order.Values);
        var indegree = items.ToDictionary(item => item, item => incoming[item].Count());
        var ready = new SortedSet<int>(items.Where(item => indegree[item] == 0).Select(item => order[item]));
        var ranks = items.ToDictionary(item => item, _ => 0);
        var columns = new List<List<T>>();

        while (pending.Count > 0)
        {
            // The entry point wins ties and starts cyclic graphs. An edge to an already placed node is a return.
            var index = entry is not null && order.TryGetValue(entry, out var first) && pending.Contains(first)
                ? first : ready.Count > 0 ? ready.Min : pending.Min;
            var item = items[index];
            pending.Remove(index);
            ready.Remove(index);
            var rank = ranks[item];
            while (columns.Count <= rank)
                columns.Add(new List<T>());
            columns[rank].Add(item);

            foreach (var next in outgoing[item])
            {
                if (!pending.Contains(order[next]))
                    continue;
                ranks[next] = Math.Max(ranks[next], rank + 1);
                if (--indegree[next] == 0)
                    ready.Add(order[next]);
            }
        }

        var rows = items.ToDictionary(item => item, _ => .5);
        for (var pass = 0; pass < 4; pass++)
        {
            var forward = pass % 2 == 0;
            foreach (var column in forward ? columns : columns.AsEnumerable().Reverse())
            {
                var scores = column.ToDictionary(item => item, item =>
                    (forward ? incoming[item] : outgoing[item])
                    .Where(other => forward ? ranks[other] < ranks[item] : ranks[other] > ranks[item])
                    .Select(other => rows[other]).DefaultIfEmpty(rows[item]).Average());
                column.Sort((a, b) =>
                {
                    var result = scores[a].CompareTo(scores[b]);
                    return result == 0 ? order[a].CompareTo(order[b]) : result;
                });
                for (var i = 0; i < column.Count; i++)
                    rows[column[i]] = (i + .5) / column.Count;
            }
        }
        return columns.ToArray();
    }

    private static bool IsConnector(Node node) => node.IsMenuConnector || node.IsScreenConnector;

    private static void Place(Group group, double x, double y)
    {
        if (group.Region is { } region)
            (region.X, region.Y, region.Width, region.Height) = (x, y, group.Size.Width, group.Size.Height);
        foreach (var (node, point) in group.Positions)
            (node.X, node.Y) = (x + point.X, y + point.Y);
    }
}
