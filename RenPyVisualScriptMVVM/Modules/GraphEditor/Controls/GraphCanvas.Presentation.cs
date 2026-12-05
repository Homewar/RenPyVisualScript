using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using RenPyVisualScriptMVVM.Modules.GraphEditor.Models;

namespace RenPyVisualScriptMVVM.Modules.GraphEditor.Controls;

public partial class GraphCanvas
{
    private static readonly HashSet<string> TechnicalLabels = new(StringComparer.Ordinal)
    {
        "quit", "after_load", "before_load", "splashscreen", "before_main_menu", "main_menu", "after_warp",
        "hide_windows", "main_menu_screen", "load_screen", "save_screen", "preferences_screen", "joystick_preferences_screen"
    };

    private HashSet<Node> _shownNodes = new();
    private HashSet<Guid> _shownDocuments = new();
    private Edge[] _shownEdges = [];
    private Dictionary<Edge, Point[]> _drawnEdges = new();
    private ILookup<Node, Edge> _deferredIncoming = Enumerable.Empty<Edge>().ToLookup(edge => edge.End);
    private ILookup<Node, Edge> _deferredOutgoing = Enumerable.Empty<Edge>().ToLookup(edge => edge.Start);
    private bool _showTechnicalItems;

    public bool ShowAllConnections { get; set; } = true;
    public bool ShowTechnicalItems
    {
        get => _showTechnicalItems;
        set
        {
            if (_showTechnicalItems == value)
                return;
            _showTechnicalItems = value;
            CloseContextMenu();
            RefreshStoryVisibility();
            if (_selectedEdge is { } edge && !_shownEdges.Contains(edge))
                _selectedEdge = null;
            if (_selectedNodes.Any(node => !_shownNodes.Contains(node)))
                ClearNodeSelection();
            else
                RebuildChildren();
        }
    }

    public bool IsStoryNodeShown(Node node) => _shownNodes.Contains(node);
    public int VisibleLinkCount => _shownEdges.Length;

    private bool IsStoryRegionShown(GraphFileRegion region) => !region.Hidden &&
        (ShowTechnicalItems || region.PendingCreate || region.Missing || _shownDocuments.Contains(region.DocumentId));

    private static bool IsTechnicalLabel(Node node) =>
        !IsDerivedNode(node) && (node.HiddenFromStoryGraph || IsTechnicalName(node.OriginalName ?? node.Title));

    private static bool IsTechnicalName(string label)
    {
        var separator = label.IndexOf('.');
        return TechnicalLabels.Contains(separator < 0 ? label : label[..separator]);
    }

    private void RefreshStoryVisibility()
    {
        if (ShowTechnicalItems)
            _shownNodes = Nodes.ToHashSet();
        else
        {
            _shownNodes = Nodes.Where(node => !IsDerivedNode(node) && !IsTechnicalLabel(node)).ToHashSet();
            foreach (var edge in Edges)
            {
                if (IsDerivedNode(edge.End) && _shownNodes.Contains(edge.Start) ||
                    IsDerivedNode(edge.Start) && _shownNodes.Contains(edge.End))
                {
                    if (IsDerivedNode(edge.Start))
                        _shownNodes.Add(edge.Start);
                    if (IsDerivedNode(edge.End))
                        _shownNodes.Add(edge.End);
                }
            }
        }
        _shownDocuments = _shownNodes.Where(node => node.TargetDocumentId.HasValue)
            .Select(node => node.TargetDocumentId!.Value).ToHashSet();
        _shownEdges = Edges.Where(edge => _shownNodes.Contains(edge.Start) && _shownNodes.Contains(edge.End)).ToArray();
    }

    private void PrepareConnectionDisplay()
    {
        if (ShowAllConnections)
        {
            EnsureEdgeRoutes();
            _drawnEdges = _edgeRoutes;
        }
        else
        {
            var documents = _shownNodes.ToDictionary(node => node, node => node.TargetDocumentId ?? node.SourceDocumentId);
            foreach (var edge in _shownEdges.Where(edge => !IsDerivedNode(edge.Start) && IsDerivedNode(edge.End)))
                documents[edge.End] ??= documents[edge.Start];

            _drawnEdges = new Dictionary<Edge, Point[]>();
            var occupied = new HashSet<(Node Node, bool Incoming, bool Vertical)>();
            foreach (var edge in _shownEdges.OrderBy(edge => Distance(edge.Start.Position, edge.End.Position)))
            {
                var from = edge.Start;
                var to = edge.End;
                if (from == to || documents[from] != documents[to])
                    continue;

                var rightGap = to.LeftPoint.X - from.RightPoint.X;
                var downGap = to.UpPoint.Y - from.DownPoint.Y;
                var right = rightGap is >= 18 and <= 175 && Math.Abs(to.Y - from.Y) <= 175;
                var down = downGap is >= 14 and <= 110 && Math.Abs(to.X - from.X) <= 56;
                if (!right && !down)
                    continue;
                var vertical = !right;
                var startPort = (from, false, vertical);
                var endPort = (to, true, vertical);
                if (occupied.Contains(startPort) || occupied.Contains(endPort))
                    continue;

                var start = vertical ? from.DownPoint : from.RightPoint;
                var end = vertical ? to.UpPoint : to.LeftPoint;
                var middle = vertical ? (start.Y + end.Y) / 2 : (start.X + end.X) / 2;
                Point[] route = vertical
                    ? [start, new Point(start.X, middle), new Point(end.X, middle), end]
                    : [start, new Point(middle, start.Y), new Point(middle, end.Y), end];
                if (route[1] == route[2])
                    route = [start, end];
                if (_shownNodes.Any(node => node != from && node != to && CrossesCard(node, route)))
                    continue;

                _drawnEdges.Add(edge, route);
                occupied.Add(startPort);
                occupied.Add(endPort);
            }
        }

        var deferred = _shownEdges.Where(edge => !_drawnEdges.ContainsKey(edge)).ToArray();
        _deferredIncoming = deferred.ToLookup(edge => edge.End);
        _deferredOutgoing = deferred.ToLookup(edge => edge.Start);

        if (!ShowAllConnections && _selectedEdge is { } selected && deferred.Contains(selected))
        {
            EnsureEdgeRoutes();
            if (_edgeRoutes.TryGetValue(selected, out var route))
                _drawnEdges.Add(selected, route);
        }
    }

    private static bool CrossesCard(Node node, Point[] route)
    {
        var bounds = new Rect(node.LeftPoint.X, node.UpPoint.Y, node.Size.Width, node.Size.Height).Inflate(8);
        for (var i = 1; i < route.Length; i++)
        {
            var a = route[i - 1];
            var b = route[i];
            if (a.Y == b.Y && a.Y > bounds.Top && a.Y < bounds.Bottom &&
                Math.Min(a.X, b.X) < bounds.Right && Math.Max(a.X, b.X) > bounds.Left ||
                a.X == b.X && a.X > bounds.Left && a.X < bounds.Right &&
                Math.Min(a.Y, b.Y) < bounds.Bottom && Math.Max(a.Y, b.Y) > bounds.Top)
                return true;
        }
        return false;
    }

    private bool HasConnectionBadges(Node node) => _viewportScale >= (IsDerivedNode(node) ? .62 : .52) && !_isViewportNavigating &&
        (_deferredIncoming.Contains(node) || _deferredOutgoing.Contains(node));

    private static readonly IBrush BadgeSurface = Brush.Parse("#192633");
    private static readonly IBrush BadgeBorder = Brush.Parse("#59758C");
    private static readonly IBrush BadgeText = Brush.Parse("#CDE7FB");

    private void DrawConnectionBadges(Node node)
    {
        if (!HasConnectionBadges(node))
            return;

        var left = ToScreen(node.LeftPoint).X;
        var right = ToScreen(node.RightPoint).X;
        var bottom = ToScreen(node.DownPoint).Y;
        var incoming = _deferredIncoming[node].ToArray();
        var outgoing = _deferredOutgoing[node].ToArray();
        AddBadge(incoming, incomingDirection: true);
        AddBadge(outgoing, incomingDirection: false);

        void AddBadge(Edge[] edges, bool incomingDirection)
        {
            if (edges.Length == 0)
                return;
            var direction = incomingDirection ? "Входящие" : "Исходящие";
            var width = Math.Max(27, 44 * _viewportScale);
            var height = Math.Max(14, 19 * _viewportScale);
            var button = new Button
            {
                Classes = { "graphConnectionBadge" },
                DataContext = node, Width = width, Height = height,
                Content = incomingDirection ? $"← {edges.Length}" : $"{edges.Length} →",
                FontSize = Math.Max(9, 10.5 * _viewportScale), Background = BadgeSurface,
                BorderBrush = BadgeBorder, BorderThickness = new Thickness(1), Foreground = BadgeText,
                CornerRadius = new CornerRadius(4), Focusable = true
            };
            Avalonia.Automation.AutomationProperties.SetName(button, $"{direction} ({edges.Length}): {node.Title}");
            ToolTip.SetTip(button, $"{direction} · " + string.Join(", ", edges
                .Select(edge => incomingDirection ? edge.Start.Title : edge.End.Title).Distinct().Take(5)));

            var flyout = new MenuFlyout();
            foreach (var edge in edges)
                flyout.Items.Add(BuildTransitionMenuItem(edge, incomingDirection, showActions: false));
            button.Flyout = flyout;
            Children.Add(button);
            SetLeft(button, incomingDirection ? left + 8 * _viewportScale : right - width - 8 * _viewportScale);
            SetTop(button, bottom - height - 5 * _viewportScale);
        }
    }

    private MenuItem BuildTransitionMenuItem(Edge edge, bool incoming, bool showActions = true)
    {
        var other = incoming ? edge.Start : edge.End;
        var file = Path.GetFileName(other.SourceFilePath);
        var choice = edge.SourceLink is { Kind: "menu" or "branch" } link ? $" · {link.Description}" : "";
        var item = new MenuItem { Header = other.Title + (string.IsNullOrEmpty(file) ? "" : $" ({file})") + choice };
        if (!showActions)
        {
            item.Click += (_, _) => Follow();
            return item;
        }

        var follow = new MenuItem { Header = "Перейти к узлу" };
        follow.Click += (_, _) => Follow();
        var reveal = new MenuItem { Header = "Показать линию" };
        reveal.Click += (_, _) =>
        {
            CloseContextMenu();
            SelectedEdge = edge;
        };
        item.Items.Add(follow);
        item.Items.Add(reveal);
        return item;

        void Follow()
        {
            CloseContextMenu();
            SelectedNode = other;
            FocusWorldPoint(other.Position);
        }
    }

    private MenuItem BuildTransitionsMenu(Node node)
    {
        var item = new MenuItem { Header = "Переходы" };
        foreach (var edge in _shownEdges.Where(edge => edge.Start == node || edge.End == node))
            item.Items.Add(BuildTransitionMenuItem(edge, edge.End == node && edge.Start != node));
        item.IsEnabled = item.Items.Count > 0;
        return item;
    }

    private MenuItem BuildVisibilityMenu(Node node)
    {
        var item = new MenuItem
        {
            Header = node.HiddenFromStoryGraph
                ? "Вернуть в сюжетный вид"
                : "Скрыть из графа",
            IsEnabled = (node.OriginalName ?? node.Title) != "start" && !IsTechnicalName(node.OriginalName ?? node.Title)
        };
        item.Click += (_, _) =>
        {
            CloseContextMenu();
            BeginRegionEdit();
            node.HiddenFromStoryGraph = !node.HiddenFromStoryGraph;
            ClearNodeSelection();
            NotifyGraphChanged();
        };
        return item;
    }
}
