using System;
using System.Collections.Generic;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Controls.Shapes;
using RenPyVisualScriptMVVM.Modules.GraphEditor.Models;
using RenPyVisualScriptMVVM.Modules.GraphEditor.Services;

namespace RenPyVisualScriptMVVM.Modules.GraphEditor.Controls;

public partial class GraphCanvas
{
    public List<GraphFileRegion> Regions { get; } = new();
    public event Action<bool>? FileRegionRequested;
    public event Action<GraphFileRegion>? OpenRegionRequested;
    public event Action<GraphFileRegion>? EditRegionColorRequested;
    public event Action<GraphFileRegion>? RenameRegionRequested;
    public event Action<GraphFileRegion>? RestoreMissingRegionRequested;
    public event Action<GraphFileRegion>? AcceptMissingRegionRequested;
    public event Action<GraphFileRegion>? DeleteRegionNodesRequested;
    public List<Node> DeletedScriptNodes { get; } = new();

    public bool StoryFlowLayout { get; set; }

    public void ArrangeStory(bool remember, bool byFile = false)
    {
        if (remember)
            BeginRegionEdit();
        RefreshStoryVisibility();
        StoryFlowLayout = !byFile;
        var visible = Nodes.Where(_shownNodes.Contains).ToArray();
        if (byFile)
            StoryGraphLayout.Arrange(visible, _shownEdges, Regions.Where(IsStoryRegionShown).ToArray());
        else
            StoryGraphLayout.ArrangeFlow(visible, _shownEdges);
        if (remember)
            RebuildChildren();
    }

    private sealed record RegionState(
        (GraphFileRegion Region, Rect Bounds, string Color, bool Hidden, string? RenameTo)[] Regions,
        (Node Node, Point Position, Guid? Target, string Name, bool Hidden)[] Nodes,
        Node[] Deleted, Edge[] Edges, StoryRoute[] Routes, bool StoryFlow);

    private readonly Stack<RegionState> _undoRegions = new();
    private readonly Stack<RegionState> _redoRegions = new();

    private RegionState CaptureRegionState() => new(
        Regions.Select(region => (region, RegionBounds(region), region.Color, region.Hidden, region.PendingRenameTo)).ToArray(),
        Nodes.Select(node => (node, node.Position, node.TargetDocumentId, node.Title, node.HiddenFromStoryGraph)).ToArray(),
        DeletedScriptNodes.ToArray(), Edges.ToArray(), BuildViewState().Routes.ToArray(), StoryFlowLayout);

    public void BeginRegionEdit()
    {
        _undoRegions.Push(CaptureRegionState());
        _redoRegions.Clear();
    }

    public void ClearRegionHistory()
    {
        _undoRegions.Clear();
        _redoRegions.Clear();
        DeletedScriptNodes.Clear();
    }

    public bool UndoRegionEdit(bool redo)
    {
        var source = redo ? _redoRegions : _undoRegions;
        var destination = redo ? _undoRegions : _redoRegions;
        if (!source.TryPop(out var state))
            return false;
        destination.Push(CaptureRegionState());
        StoryFlowLayout = state.StoryFlow;
        Regions.Clear();
        Nodes.Clear();
        Edges.Clear();
        DeletedScriptNodes.Clear();
        foreach (var item in state.Regions)
        {
            (item.Region.X, item.Region.Y, item.Region.Width, item.Region.Height) =
                (item.Bounds.X, item.Bounds.Y, item.Bounds.Width, item.Bounds.Height);
            item.Region.Color = item.Color;
            item.Region.Hidden = item.Hidden;
            item.Region.PendingRenameTo = item.RenameTo;
            Regions.Add(item.Region);
        }
        foreach (var item in state.Nodes)
        {
            (item.Node.X, item.Node.Y, item.Node.TargetDocumentId) = (item.Position.X, item.Position.Y, item.Target);
            item.Node.Title = item.Name;
            item.Node.HiddenFromStoryGraph = item.Hidden;
            Nodes.Add(item.Node);
        }
        Edges.AddRange(state.Edges);
        DeletedScriptNodes.AddRange(state.Deleted);
        LoadRoutes(state.Routes);
        ClearNodeSelection();
        NotifyGraphChanged();
        return true;
    }

    public void DeleteRegionNodes(GraphFileRegion region)
    {
        BeginRegionEdit();
        var members = Nodes.Where(node => node.TargetDocumentId == region.DocumentId).ToHashSet();
        DeletedScriptNodes.AddRange(members.Where(node => node.SourceFilePath is not null));
        Edges.RemoveAll(edge => members.Contains(edge.Start) || members.Contains(edge.End));
        Nodes.RemoveAll(members.Contains);
        if (region.PendingCreate)
            Regions.Remove(region);
        else
            region.Hidden = true;
        SyncRouteNodes();
        ClearNodeSelection();
        NotifyGraphChanged();
    }

    private GraphFileRegion? _dragRegion;
    private Rect _regionStart;
    private Point _regionPointer;
    private Point _nodeStart;
    private const double ResizeGripSize = 18;
    private Cursor? _regionResizeCursor;
    private bool _resizeRegion;
    private RegionState? _preDrag;

    private static Rect RegionBounds(GraphFileRegion region) => new(region.X, region.Y, region.Width, region.Height);
    private readonly List<(GraphFileRegion Region, Rect Bounds)> _fileDropZones = new();
    private (GraphFileRegion Region, Rect Bounds)[] _dragDropZones = [];
    private Point _dropPointer;

    private GraphFileRegion? DropRegionAt(Point point) => _dragDropZones
        .LastOrDefault(zone => !zone.Region.Missing && zone.Bounds.Contains(point)).Region;

    private GraphFileRegion? RegionAt(Point point) =>
        Regions.FirstOrDefault(region => HasVisibleFileBox(region) && RegionBounds(region).Contains(point));

    private bool HasVisibleFileBox(GraphFileRegion region) => IsStoryRegionShown(region) &&
        (!StoryFlowLayout || !_shownDocuments.Contains(region.DocumentId));

    private bool IsResizeGrip(GraphFileRegion region, Point point)
    {
        var bounds = RegionBounds(region);
        var size = ResizeGripSize / _viewportScale;
        return bounds.Contains(point) && point.X >= bounds.Right - size && point.Y >= bounds.Bottom - size;
    }

    private void UpdateRegionCursor(Point point)
    {
        var resizing = _dragRegion is not null
            ? _resizeRegion
            : _draggingNode is null && _draggingNote is null && !_isPanning &&
              RegionAt(point) is { } region && IsResizeGrip(region, point) &&
              !HitTestNode(point, out _) && !HitTestNote(point, out _);
        if (resizing)
            Cursor = _regionResizeCursor ??= new Cursor(StandardCursorType.BottomRightCorner);
        else
            ClearRegionCursor();
    }

    private void ClearRegionCursor()
    {
        if (_regionResizeCursor is not null && Cursor == _regionResizeCursor)
            ClearValue(CursorProperty);
    }

    private void DrawRegions()
    {
        var duplicates = Regions.GroupBy(region => System.IO.Path.GetFileName(region.Path), StringComparer.OrdinalIgnoreCase)
            .Where(group => group.Count() > 1).Select(group => group.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var assigned = _shownNodes.Where(node => node.TargetDocumentId.HasValue).ToLookup(node => node.TargetDocumentId);
        _fileDropZones.Clear();
        var hovered = _draggingNode is null ? null : DropRegionAt(_dropPointer);
        foreach (var region in Regions.Where(HasVisibleFileBox))
            DrawBox(region, RegionBounds(region), assigned[region.DocumentId].Count(), editable: true);

        if (!StoryFlowLayout)
            return;

        // A file can occur several times along a route. Enclose consecutive cards on each lane
        // separately so that a return to the same file never encloses the intervening chapter.
        var owners = _shownEdges.Where(edge => IsDerivedNode(edge.End) && edge.Start.TargetDocumentId.HasValue)
            .ToLookup(edge => edge.End, edge => edge.Start.TargetDocumentId);
        var files = Regions.Where(IsStoryRegionShown).ToDictionary(region => region.DocumentId);
        if (_draggingNode is not null)
        {
            foreach (var zone in _dragDropZones.Where(zone => !HasVisibleFileBox(zone.Region)))
                DrawBox(zone.Region, zone.Bounds, assigned[zone.Region.DocumentId].Count(), editable: false);
            return;
        }
        foreach (var lane in _shownNodes.GroupBy(node => node.Y))
        {
            GraphFileRegion? current = null;
            var run = default(Rect);
            var count = 0;
            foreach (var node in lane.OrderBy(node => node.X))
            {
                var id = node.TargetDocumentId ?? owners[node].FirstOrDefault();
                var file = id.HasValue ? files.GetValueOrDefault(id.Value) : null;
                var card = new Rect(node.LeftPoint.X, node.UpPoint.Y, node.Size.Width, node.Size.Height);
                if (current != file || card.Left - run.Right > 245)
                {
                    Flush();
                    count = 0;
                }
                current = file;
                run = count++ == 0 ? card : run.Union(card);
            }
            Flush();

            void Flush()
            {
                if (current is not null && count > 0)
                    DrawBox(current, new Rect(run.X - 15, run.Y - 31, run.Width + 30, run.Height + 44), count, editable: false);
            }
        }

        void DrawBox(GraphFileRegion region, Rect bounds, int count, bool editable)
        {
            if (_draggingNode is null || !StoryFlowLayout || editable)
                _fileDropZones.Add((region, bounds));
            var origin = ToScreen(bounds.Position);
            var width = bounds.Width * _viewportScale;
            var height = bounds.Height * _viewportScale;
            if (!new Rect(origin, new Size(width, height)).Intersects(new Rect(Bounds.Size)))
                return;
            var color = Color.TryParse(region.Color, out var parsed) ? parsed : Colors.LightBlue;
            var highlight = hovered == region;
            var box = new Rectangle
            {
                Width = width, Height = height,
                Fill = new SolidColorBrush(color, highlight ? .26 : .10),
                Stroke = new SolidColorBrush(color),
                StrokeThickness = highlight ? 2 : 1,
                IsHitTestVisible = false
            };
            SetLeft(box, origin.X);
            SetTop(box, origin.Y);
            Children.Add(box);
            if (editable)
            {
                var grip = new Polyline
                {
                    Points = new[] { new Point(2, ResizeGripSize - 2), new Point(ResizeGripSize - 2, ResizeGripSize - 2),
                        new Point(ResizeGripSize - 2, 2) },
                    Stroke = Brushes.White,
                    StrokeThickness = 2,
                    IsHitTestVisible = false
                };
                SetLeft(grip, origin.X + width - ResizeGripSize);
                SetTop(grip, origin.Y + height - ResizeGripSize);
                Children.Add(grip);
            }
            var labelScale = editable ? 1 : _viewportScale;
            var file = System.IO.Path.GetFileName(region.Path);
            var status = region.Missing ? " · отсутствует" : region.PendingCreate ? " · новый" : "";
            if (region.PendingRenameTo is { } renamed)
                status += $" → {renamed}";
            if (assigned[region.DocumentId].Any(node => node.SourceDocumentId != region.DocumentId))
                status += " · изменён";
            var header = new TextBlock
            {
                Text = $"{(duplicates.Contains(file) ? region.Path : file)} · {count}{status}",
                MaxWidth = Math.Max(1, width - 29 * labelScale), TextTrimming = TextTrimming.CharacterEllipsis,
                FontSize = 12 * labelScale,
                Foreground = new SolidColorBrush(color)
            };
            if (!editable)
                header.DoubleTapped += (_, e) => { OpenRegionRequested?.Invoke(region); e.Handled = true; };
            if (region.Diagnostic is not null)
                header.Text += " · ошибка чтения";
            ToolTip.SetTip(header, region.Diagnostic is null ? region.Path : region.Path + Environment.NewLine + region.Diagnostic);
            if (this.TryFindResource("WorkbenchCodeIcon", out var icon) && icon is Geometry geometry)
            {
                var marker = new PathIcon
                {
                    Data = geometry, Width = 12 * labelScale, Height = 12 * labelScale, Foreground = new SolidColorBrush(color), IsHitTestVisible = false
                };
                SetLeft(marker, origin.X + 7 * labelScale);
                SetTop(marker, origin.Y + 5 * labelScale);
                Children.Add(marker);
            }
            SetLeft(header, origin.X + 23 * labelScale);
            SetTop(header, origin.Y + 3 * labelScale);
            Children.Add(header);
        }
    }

    private bool BeginRegionDrag(Point point, IPointer pointer)
    {
        if (HitTestNode(point, out _) || HitTestNote(point, out _))
            return false;
        var region = RegionAt(point);
        if (region is null)
            return false;
        _resizeRegion = IsResizeGrip(region, point);
        if (!_resizeRegion && point.Y > region.Y + 32)
            return false;
        _preDrag = CaptureRegionState();
        _dragRegion = region;
        _regionStart = RegionBounds(region);
        _regionPointer = point;
        pointer.Capture(this);
        UpdateRegionCursor(point);
        return true;
    }

    private void UpdateRegionDrag(Point point)
    {
        var region = _dragRegion!;
        var delta = point - _regionPointer;
        var attached = Nodes.Where(node => node.TargetDocumentId == region.DocumentId).ToArray();
        var candidate = _resizeRegion
            ? new Rect(_regionStart.X, _regionStart.Y,
                Math.Max(attached.Select(node => node.X + node.Size.Width / 2 + 12 - region.X).Append(250).Max(), _regionStart.Width + delta.X),
                Math.Max(attached.Select(node => node.Y + node.Size.Height / 2 + 12 - region.Y).Append(150).Max(), _regionStart.Height + delta.Y))
            : new Rect(_regionStart.Position + delta, _regionStart.Size);
        if (Regions.Any(other => other != region && IsStoryRegionShown(other) && RegionBounds(other).Intersects(candidate)))
            return;
        foreach (var node in attached)
        {
            node.X += candidate.X - region.X;
            node.Y += candidate.Y - region.Y;
        }
        region.X = candidate.X;
        region.Y = candidate.Y;
        region.Width = candidate.Width;
        region.Height = candidate.Height;
        RebuildChildren();
    }

    public void CancelFileDrag()
    {
        if (_dragRegion is { } region)
        {
            foreach (var node in Nodes.Where(node => node.TargetDocumentId == region.DocumentId))
            {
                node.X += _regionStart.X - region.X;
                node.Y += _regionStart.Y - region.Y;
            }
            (region.X, region.Y, region.Width, region.Height) = (_regionStart.X, _regionStart.Y, _regionStart.Width, _regionStart.Height);
            _dragRegion = null;
        }
        if (_draggingNode is { } dragging)
        {
            (dragging.X, dragging.Y) = (_nodeStart.X, _nodeStart.Y);
            _draggingNode = null;
        }
        _preDrag = null;
        ClearRegionCursor();
        RebuildChildren();
    }

    private void AssignNodes(IReadOnlyList<Node> nodes, GraphFileRegion? region)
    {
        if (nodes.Any(IsDerivedNode) || region?.Missing == true)
            return;
        foreach (var node in nodes)
        {
            node.TargetDocumentId = region?.DocumentId;
            if (region is null || StoryFlowLayout)
                continue;
            var halfWidth = node.Size.Width / 2;
            var halfHeight = node.Size.Height / 2;
            node.X = Math.Clamp(node.X, region.X + halfWidth + 8, region.X + region.Width - halfWidth - 8);
            node.Y = Math.Clamp(node.Y, region.Y + halfHeight + 34, region.Y + region.Height - halfHeight - 8);
        }
    }

    private MenuItem BuildMoveMenu(List<Node> nodes)
    {
        var menu = new MenuItem { Header = "Переместить в файл…" };
        foreach (var region in Regions.Where(item => !item.Hidden && !item.Missing))
        {
            var item = new MenuItem { Header = region.Path };
            item.Click += (_, _) =>
            {
                BeginRegionEdit();
                AssignNodes(nodes, region);
                NotifyGraphChanged();
                RebuildChildren();
            };
            menu.Items.Add(item);
        }
        return menu;
    }

    private void ShowFileContextMenu(Point point)
    {
        var menu = new ContextMenu();
        void Add(string title, Action action)
        {
            var item = new MenuItem { Header = title };
            item.Click += (_, _) => action();
            menu.Items.Add(item);
        }

        if (RegionAt(point) is { } region)
        {
            if (region.Missing)
            {
                Add("Восстановить файл…", () => RestoreMissingRegionRequested?.Invoke(region));
                Add("Принять удаление файла…", () => AcceptMissingRegionRequested?.Invoke(region));
                menu.Items.Add(BuildMoveMenu(Nodes.Where(node => node.TargetDocumentId == region.DocumentId).ToList()));
            }
            else
                Add("Открыть файл", () => OpenRegionRequested?.Invoke(region));
            if (!region.PendingCreate && !region.Missing)
                Add("Переименовать или переместить файл…", () => RenameRegionRequested?.Invoke(region));
            Add("Изменить цвет", () => EditRegionColorRequested?.Invoke(region));
            Add("Выделить узлы области", () =>
            {
                _selectedNodes.Clear();
                _selectedNodes.UnionWith(Nodes.Where(node => node.TargetDocumentId == region.DocumentId));
                _selectedNode = _selectedNodes.FirstOrDefault();
                SelectionChanged?.Invoke(this, EventArgs.Empty);
                RebuildChildren();
            });
            Add("Удалить область с узлами…", () => DeleteRegionNodesRequested?.Invoke(region));
            Add("Удалить область, сохранив узлы", () =>
            {
                BeginRegionEdit();
                AssignNodes(Nodes.Where(node => node.TargetDocumentId == region.DocumentId).ToArray(), null);
                if (region.PendingCreate)
                    Regions.Remove(region);
                else
                    region.Hidden = true;
                NotifyGraphChanged();
                RebuildChildren();
            });
        }
        Add("Создать узел", () => AddNewNode(point));
        Add("Создать файловую область", () => FileRegionRequested?.Invoke(true));
        Add("Добавить существующий файл", () => FileRegionRequested?.Invoke(false));
        _activeContextMenu = menu;
        menu.Closed += (_, _) => { if (_activeContextMenu == menu) _activeContextMenu = null; };
        menu.Open(this);
    }
}
