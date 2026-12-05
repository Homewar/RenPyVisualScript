using Avalonia;
using Avalonia.Threading;
using RenPyVisualScriptMVVM.Modules.Editors.Services;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Input;
using RenPyVisualScriptMVVM.Core.Models;
using RenPyVisualScriptMVVM.Modules.Editors.Services.Interfaces;
using RenPyVisualScriptMVVM.Modules.GraphEditor.Models;
using RenPyVisualScriptMVVM.Modules.GraphEditor.Services;
using RenPyVisualScriptMVVM.Modules.GraphEditor.ViewModels;
using RenPyVisualScriptMVVM.Modules.Shell.Services.Interfaces;
using RenPyVisualScriptMVVM.Modules.Shell.ViewModels;
using Splat;

namespace RenPyVisualScriptMVVM.Modules.GraphEditor.Views
{
    public partial class GraphEditorView : UserControl
    {
        private const string InProgressStatus = "В разработке";
        private const string ReadyStatus = "Готов";
        private const int FallbackTextCps = 30;
        private static readonly Regex SayLineRegex = new(@"^\s*(?:(?<speaker>[A-Za-z_][A-Za-z0-9_]*)\b(?<attributes>(?:\s+@?[A-Za-z_][A-Za-z0-9_]*)*)\s*)?(?<quote>['""])(?<text>(?:\\.|(?!\k<quote>).)*)\k<quote>(?<suffix>.*)$", RegexOptions.Compiled);
        private static readonly Regex WordRegex = new(@"\S+", RegexOptions.Compiled);
        private static readonly Regex TextTagRegex = new(@"\{[^{}]*\}", RegexOptions.Compiled);
        private static readonly Regex TextCpsRegex = new(@"(?m)^(?!\s*#)\s*(?:define|default)\s+preferences\.text_cps\s*=\s*(?<value>\d+)\s*$", RegexOptions.Compiled);
        private static readonly HashSet<string> NonSpeakerKeywords = new(StringComparer.OrdinalIgnoreCase)
        {
            "call",
            "define",
            "default",
            "extend",
            "hide",
            "image",
            "jump",
            "menu",
            "play",
            "queue",
            "return",
            "scene",
            "show",
            "stop",
            "voice",
            "window",
            "with"
        };

        private bool _isUpdatingLabelInspector;
        private bool _fitAfterLayout;
        private bool _fitStoryAfterLayout;
        private bool _compactLayout;
        private GridLength _routesWidth = new(245);
        private GridLength _detailsWidth = new(265);

        internal Window Owner => (Window)TopLevel.GetTopLevel(this)!;
        internal bool IsSaving => _saving;
        internal event Action? CloseRequested;

        public GraphEditorView()
        {
            InitializeComponent();
            SizeChanged += (_, e) =>
            {
                if (e.NewSize.Width <= 0 || _compactLayout == (e.NewSize.Width < 780))
                    return;
                _compactLayout = e.NewSize.Width < 780;
                SetGraphSidebarVisible(routes: true, !_compactLayout);
                SetGraphSidebarVisible(routes: false, !_compactLayout);
            };
            AttachedToVisualTree += (_, _) => StartMonitor();
            GraphCanvas.SizeChanged += (_, _) =>
            {
                if (!_fitAfterLayout || GraphCanvas.Bounds.Width <= 0 || GraphCanvas.Bounds.Height <= 0)
                    return;
                _fitAfterLayout = false;
                if (_fitStoryAfterLayout)
                    GraphCanvas.FitStory();
                else
                    GraphCanvas.FitNodes();
            };
            GraphCanvas.RestoreMissingRegionRequested += async region => await RestoreMissingRegionAsync(region);
            GraphCanvas.AcceptMissingRegionRequested += async region => await AcceptMissingRegionAsync(region);
            GraphCanvas.RenameRegionRequested += async region => await RenameRegionAsync(region);
            GraphCanvas.EditRegionColorRequested += async region => await EditRegionColorAsync(region);
            GraphCanvas.DeleteRegionNodesRequested += async region => await ConfirmRegionDeletionAsync(region);
            GraphCanvas.FileRegionRequested += async create => await EditRegionAsync(create);
            GraphCanvas.OpenRegionRequested += region =>
            {
                if (_subscribedViewModel?.ProjectPath is { } root && !region.PendingCreate && !region.Missing)
                    Locator.Current.GetService<IEditorNavigationService>()?.NavigateTo(Path.Combine(root, region.Path), 1);
            };
            DataContextChanged += OnDataContextChanged;
            KeyDown += OnWindowKeyDown;
            GraphCanvas.GraphChanged += (_, _) => UpdateStats();
            GraphCanvas.SelectionChanged += (_, _) => UpdateLabelInspector();
            RoutesListBox.SelectionChanged += (_, _) => OnRouteSelectionChanged();
            RoutesListBox.DoubleTapped += OnRoutesListBoxDoubleTapped;
        }

        private GraphEditorWindowViewModel? _subscribedViewModel;
        private readonly HashSet<Edge> _originalEdges = new();
        private readonly Dictionary<string, ScriptDocument> _missingSources = new(StringComparer.Ordinal);
        private FileSystemWatcher? _monitor;
        private readonly DispatcherTimer _debounce = new() { Interval = TimeSpan.FromMilliseconds(350) };
        private bool _saving;
        private bool _closed;
        private bool _openingConflict;
        private bool _closeAfterSave;
        private int _originalNodeCount;

        private bool HasPendingChanges() =>
            GraphCanvas.Regions.Any(region => region.PendingCreate || region.PendingRenameTo is not null)
            || GraphCanvas.Nodes.Any(node => !node.IsScreenConnector && !node.IsMenuConnector &&
                (node.SourceFilePath is null || node.Title != node.OriginalName ||
                node.SourceDocumentId != node.TargetDocumentId))
            || !_originalEdges.SetEquals(GraphCanvas.Edges)
            || _originalNodeCount !=
                GraphCanvas.Nodes.Count(node => !node.IsGeneratedManually && !node.IsScreenConnector && !node.IsMenuConnector);

        private void ToggleRoutes_OnClick(object? sender, RoutedEventArgs e) =>
            SetGraphSidebarVisible(routes: true, !RoutesPanel.IsVisible);

        private void ToggleDetails_OnClick(object? sender, RoutedEventArgs e) =>
            SetGraphSidebarVisible(routes: false, !DetailsPanel.IsVisible);

        private void SetGraphSidebarVisible(bool routes, bool visible)
        {
            var panel = routes ? RoutesPanel : DetailsPanel;
            if (panel.IsVisible == visible)
                return;

            if (visible && _compactLayout)
                SetGraphSidebarVisible(!routes, false);

            var column = GraphLayout.ColumnDefinitions[routes ? 0 : 4];
            ref var width = ref (routes ? ref _routesWidth : ref _detailsWidth);
            if (!visible)
                width = column.Width;

            panel.IsVisible = visible;
            var tab = routes ? RoutesTab : DetailsTab;
            tab.Content = routes == visible ? "‹" : "›";
            var label = (visible ? "Скрыть " : "Показать ") + (routes ? "маршруты" : "сведения");
            ToolTip.SetTip(tab, label);
            Avalonia.Automation.AutomationProperties.SetName(tab, label);
            (routes ? RoutesSplitter : DetailsSplitter).IsVisible = visible;
            GraphLayout.ColumnDefinitions[routes ? 1 : 3].Width = new GridLength(visible ? 8 : 0);
            column.MinWidth = visible ? (_compactLayout ? 140 : routes ? 205 : 220) : 0;
            column.MaxWidth = _compactLayout ? Math.Max(140, Bounds.Width * .57) : double.PositiveInfinity;
            column.Width = visible ? width : new GridLength(0);
        }

        internal void Finish()
        {
            if (_closed)
                return;
            try { SaveViewState(); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                System.Diagnostics.Debug.WriteLine(error);
            }
            StopMonitor();
            if (_subscribedViewModel is { } vm)
            {
                vm.SnapshotRefreshed -= OnSnapshotRefreshed;
                vm.Detach();
                vm.Closed?.Invoke();
            }
        }

        private void StartMonitor()
        {
            if (_closed || _monitor is not null || _subscribedViewModel?.ProjectPath is not { } path || !Directory.Exists(Path.Combine(path, "game")))
                return;
            _debounce.Tick += OnDebounceTick;
            _monitor = new FileSystemWatcher(Path.Combine(path, "game")) { IncludeSubdirectories = true };
            _monitor.Changed += OnFileEvent;
            _monitor.Created += OnFileEvent;
            _monitor.Deleted += OnFileEvent;
            _monitor.Renamed += OnFileEvent;
            _monitor.Error += (_, _) => Dispatcher.UIThread.Post(ScheduleRefresh);
            _monitor.EnableRaisingEvents = true;
        }

        private void OnFileEvent(object sender, FileSystemEventArgs e)
        {
            if (e.ChangeType != WatcherChangeTypes.Changed ||
                Path.GetExtension(e.FullPath).Equals(".rpy", StringComparison.OrdinalIgnoreCase))
                Dispatcher.UIThread.Post(ScheduleRefresh);
        }

        private void ScheduleRefresh()
        {
            if (_closed || _monitor is null)
                return;
            _debounce.Stop();
            _debounce.Start();
        }

        private async void OnDebounceTick(object? sender, EventArgs e)
        {
            _debounce.Stop();
            if (_saving || _closed || _subscribedViewModel is not { } vm)
                return;
            try
            {
                if (HasPendingChanges())
                {
                    var baseline = vm.Snapshot;
                    var changed = await Task.Run(() => baseline is not null && (!ScriptDocument.Enumerate(vm.ProjectPath!)
                        .ToHashSet(StringComparer.Ordinal).SetEquals(baseline.Documents.Select(document => document.Path)) ||
                        baseline.Documents.Any(document => ScriptDocument.ComputeHash(File.ReadAllBytes(Path.Combine(vm.ProjectPath!, document.Path))) != document.Hash)));
                    if (!changed || _closed)
                        return;
                    StatsTextBlock.Text = "Внешние изменения · Ctrl+Shift+R для перечитывания";
                    return;
                }
                await vm.RefreshSnapshotFromProjectAsync();
            }
            catch (Exception error)
            {
                StatsTextBlock.Text = error.Message;
            }
        }

        private void StopMonitor()
        {
            _closed = true;
            _debounce.Stop();
            _debounce.Tick -= OnDebounceTick;
            _monitor?.Dispose();
            _monitor = null;
        }

        private async void OnCreateRegionClick(object? sender, Avalonia.Interactivity.RoutedEventArgs e) => await EditRegionAsync(true);
        private async void OnAddRegionClick(object? sender, Avalonia.Interactivity.RoutedEventArgs e) => await EditRegionAsync(false);
        private async void OnSaveClick(object? sender, Avalonia.Interactivity.RoutedEventArgs e) => await SaveGraphAsync();

        private async Task EditRegionAsync(bool create)
        {
            if (_saving || _subscribedViewModel?.ProjectPath is not { } root ||
                Locator.Current.GetService<IEditorDialogService>() is not { } dialogs)
                return;
            var path = await dialogs.ShowTextInputDialogAsync(Owner, create ? "Создать файловую область" : "Добавить файл",
                create ? "Имя файла или путь внутри game/. Расширение .rpy можно опустить." : "Путь относительно проекта", "game/");
            if (path is null)
                return;
            try
            {
                path = create ? ScriptDocument.GetNewRegionPath(path) : path.Replace('\\', '/');
                var fullPath = ScriptDocument.ResolvePath(root, path);
                var existing = GraphCanvas.Regions.Find(region => region.Path.Equals(path, StringComparison.Ordinal));
                if (existing is not null)
                {
                    GraphCanvas.BeginRegionEdit();
                    existing.Hidden = false;
                    TechnicalItemsToggle.IsChecked = true;
                    foreach (var node in GraphCanvas.Nodes.Where(node => node.SourceDocumentId == existing.DocumentId && node.TargetDocumentId is null))
                        node.TargetDocumentId = existing.DocumentId;
                    if (GraphCanvas.StoryFlowLayout)
                        GraphCanvas.ArrangeStory(remember: false, byFile: true);
                    GraphCanvas.FocusWorldPoint(new Point(existing.X + existing.Width / 2, existing.Y + existing.Height / 2));
                    return;
                }
                if (!create)
                {
                    if (!File.Exists(fullPath))
                        throw new IOException($"Файл отсутствует: {path}");
                    await _subscribedViewModel.RefreshSnapshotFromProjectAsync();
                    return;
                }
                if (File.Exists(fullPath) || Directory.Exists(fullPath) ||
                    GraphCanvas.Regions.Any(region => region.Path.Equals(path, StringComparison.OrdinalIgnoreCase)))
                    throw new IOException($"Путь уже занят: {path}");
                var color = await dialogs.ShowTextInputDialogAsync(Owner, "Цвет области", "Цвет в формате #RRGGBB", "#78ADEC");
                if (color is null)
                    return;
                if (!Avalonia.Media.Color.TryParse(color, out _))
                    throw new InvalidOperationException($"Недопустимый цвет: {color}");
                GraphCanvas.BeginRegionEdit();
                var region = AddRegion(path);
                region.Color = color;
                region.PendingCreate = true;
                if (GraphCanvas.StoryFlowLayout)
                    GraphCanvas.ArrangeStory(remember: false, byFile: true);
                GraphCanvas.FocusWorldPoint(new Point(region.X + region.Width / 2, region.Y + region.Height / 2));
            }
            catch (Exception error)
            {
                await dialogs.ShowMessageAsync(Owner, "Файловая область", error.Message);
            }
        }

        private async Task RestoreMissingRegionAsync(GraphFileRegion region)
        {
            if (_saving || _subscribedViewModel is not { ProjectPath: { } root } vm ||
                Locator.Current.GetService<IEditorDialogService>() is not { } dialogs)
                return;
            if (HasPendingChanges() || vm.IsDocumentDirty?.Invoke(region.Path) == true)
            {
                await dialogs.ShowMessageAsync(Owner, "Восстановить файл", "Сначала разрешите несохранённые изменения.");
                return;
            }
            if (!_missingSources.TryGetValue(region.Path, out var document) || document.Diagnostic is not null)
            {
                await dialogs.ShowMessageAsync(Owner, "Восстановить файл", $"Исходник для восстановления недоступен: {region.Path}");
                return;
            }
            if (!await dialogs.ShowConfirmDialogAsync(Owner, "Восстановить файл",
                $"Записать последнюю прочитанную версию файла {region.Path}?", "Восстановить"))
                return;
            _saving = true;
            GraphCanvas.IsEnabled = false;
            try
            {
                var patch = new ScriptPatch(region.Path, null, document.Encode(document.Text), "", document.Text);
                await Task.Run(() => ScriptFileWriter.Apply(root, new[] { patch }));
                var refreshed = await Task.Run(() => new RenPyStructureReader().Read(root));
                vm.ReloadSnapshot(refreshed);
                ApplyGraph(preserveCurrentViewport: true);
                vm.NotifyGraphSaved(new[] { region.Path });
            }
            catch (Exception error)
            {
                await dialogs.ShowMessageAsync(Owner, "Восстановить файл", error.Message);
            }
            finally
            {
                _saving = false;
                GraphCanvas.IsEnabled = true;
                if (_closeAfterSave) CloseRequested?.Invoke();
            }
        }

        private async Task AcceptMissingRegionAsync(GraphFileRegion region)
        {
            if (_saving || _subscribedViewModel?.Snapshot is not { } snapshot ||
                Locator.Current.GetService<IEditorDialogService>() is not { } dialogs)
                return;
            if (HasPendingChanges())
            {
                await dialogs.ShowMessageAsync(Owner, "Принять удаление", "Сначала разрешите несохранённые изменения.");
                return;
            }
            var members = GraphCanvas.Nodes.Where(node => node.SourceDocumentId == region.DocumentId).ToHashSet();
            var names = members.Select(node => node.OriginalName).ToHashSet(StringComparer.Ordinal);
            var incoming = snapshot.Symbols?.References.FirstOrDefault(reference => reference.Path != region.Path &&
                (names.Contains(reference.Name) || reference.Resolution == ReferenceResolution.Dynamic));
            if (incoming is not null || GraphCanvas.Edges.Any(edge => !members.Contains(edge.Start) && members.Contains(edge.End)))
            {
                await dialogs.ShowMessageAsync(Owner, "Принять удаление", "Остались входящие или динамические ссылки на узлы файла.");
                return;
            }
            if (!await dialogs.ShowConfirmDialogAsync(Owner, "Принять удаление", $"Убрать область {region.Path} и её узлы из графа?", "Убрать"))
                return;
            GraphCanvas.Regions.Remove(region);
            GraphCanvas.Nodes.RemoveAll(members.Contains);
            GraphCanvas.Edges.RemoveAll(edge => members.Contains(edge.Start) || members.Contains(edge.End));
            _missingSources.Remove(region.Path);
            ApplyGraph(preserveCurrentViewport: true);
            SaveViewState();
        }

        private async Task RenameRegionAsync(GraphFileRegion region)
        {
            if (_saving || _subscribedViewModel?.ProjectPath is not { } root ||
                Locator.Current.GetService<IEditorDialogService>() is not { } dialogs)
                return;
            var value = await dialogs.ShowTextInputDialogAsync(Owner, "Переименовать файл",
                "Новый путь относительно проекта", region.PendingRenameTo ?? region.Path);
            if (value is null)
                return;
            var path = value.Replace('\\', '/');
            try
            {
                var fullPath = ScriptDocument.ResolvePath(root, path);
                if (path != region.Path && (File.Exists(fullPath) || Directory.Exists(fullPath) ||
                    GraphCanvas.Regions.Any(other => other.Path.Equals(path, StringComparison.OrdinalIgnoreCase) ||
                        other.PendingRenameTo?.Equals(path, StringComparison.OrdinalIgnoreCase) == true)))
                    throw new IOException($"Путь уже занят: {path}");
                GraphCanvas.BeginRegionEdit();
                region.PendingRenameTo = path == region.Path ? null : path;
                GraphCanvas.RebuildChildren();
            }
            catch (Exception error)
            {
                await dialogs.ShowMessageAsync(Owner, "Переименовать файл", error.Message);
            }
        }

        private async Task EditRegionColorAsync(GraphFileRegion region)
        {
            if (Locator.Current.GetService<IEditorDialogService>() is not { } dialogs)
                return;
            var color = await dialogs.ShowTextInputDialogAsync(Owner, "Цвет области", "Цвет в формате #RRGGBB", region.Color);
            if (color is null)
                return;
            if (!Avalonia.Media.Color.TryParse(color, out _))
            {
                await dialogs.ShowMessageAsync(Owner, "Цвет области", "Введите корректный цвет.");
                return;
            }
            GraphCanvas.BeginRegionEdit();
            region.Color = color;
            GraphCanvas.RebuildChildren();
        }

        private async Task ConfirmRegionDeletionAsync(GraphFileRegion region)
        {
            if (_saving || Locator.Current.GetService<IEditorDialogService>() is not { } dialogs)
                return;
            var nodes = GraphCanvas.Nodes.Where(node => node.TargetDocumentId == region.DocumentId).ToHashSet();
            var incoming = GraphCanvas.Edges.Where(edge => !nodes.Contains(edge.Start) && nodes.Contains(edge.End)).ToArray();
            if (incoming.Length > 0)
            {
                await dialogs.ShowMessageAsync(Owner, "Удаление области", "Сначала устраните входящие ссылки.\n" +
                    string.Join(Environment.NewLine, incoming.Select(edge => $"{edge.Start.Title} → {edge.End.Title}")));
                return;
            }
            var routes = GraphCanvas.Routes.Where(route => route.NodeTitles.Any(title => nodes.Any(node => node.Title == title)));
            var preview = $"Файл останется на диске. При сохранении удаляются только перечисленные label после проверки ссылок.\n\n" +
                $"Узлы: {string.Join(", ", nodes.Select(node => node.Title))}\n" +
                $"Маршруты: {string.Join(", ", routes.Select(route => route.Name))}";
            if (await dialogs.ShowConfirmDialogAsync(Owner, "Удалить область с узлами", preview, "Удалить"))
                GraphCanvas.DeleteRegionNodes(region);
        }

        private GraphFileRegion AddRegion(string path)
        {
            var region = new GraphFileRegion
            {
                Path = path,
                X = GraphCanvas.Regions.Select(item => item.X + item.Width).Append(0).Max() + 80,
                Y = 0
            };
            GraphCanvas.Regions.Add(region);
            return region;
        }

        private void OnDataContextChanged(object? sender, EventArgs e)
        {
            if (_subscribedViewModel is not null)
                _subscribedViewModel.SnapshotRefreshed -= OnSnapshotRefreshed;

            _subscribedViewModel = DataContext as GraphEditorWindowViewModel;
            if (_subscribedViewModel is not null)
            {
                _subscribedViewModel.SnapshotRefreshed += OnSnapshotRefreshed;
                _subscribedViewModel.HasPendingGraphChanges = HasPendingChanges;
                _subscribedViewModel.CloseRequested = () =>
                {
                    if (_saving)
                        _closeAfterSave = true;
                    else
                        CloseRequested?.Invoke();
                };
            }

            ApplyGraph(preserveCurrentViewport: false);
        }

        private void OnSnapshotRefreshed()
        {
            if (_subscribedViewModel is { PreviousSnapshot: { } previous, Snapshot: { } current, ProjectPath: { } root } vm)
            {
                var removed = previous.Documents.Where(old => current.Documents.All(document => document.Path != old.Path)).ToArray();
                var added = current.Documents.Where(document => previous.Documents.All(old => old.Path != document.Path)).ToArray();
                foreach (var old in removed)
                {
                    var candidates = added.Where(document => document.Hash == old.Hash).ToArray();
                    if (candidates.Length != 1 || removed.Count(document => document.Hash == old.Hash) != 1)
                    {
                        _missingSources[old.Path] = old;
                        continue;
                    }
                    if (GraphCanvas.Regions.Find(region => region.Path == old.Path) is { } existing)
                        existing.Path = candidates[0].Path;
                    foreach (var node in GraphCanvas.Nodes.Where(node => node.SourceFilePath is not null &&
                        RelativePath(vm, node.SourceFilePath) == old.Path))
                        node.SourceFilePath = Path.Combine(root, candidates[0].Path);
                    vm.DocumentRenamed?.Invoke(Path.Combine(root, old.Path), Path.Combine(root, candidates[0].Path));
                }
                var versions = previous.Documents.ToDictionary(document => document.Path, document => document.Hash, StringComparer.Ordinal);
                var changed = removed.Select(document => document.Path).Concat(current.Documents
                    .Where(document => !versions.TryGetValue(document.Path, out var hash) || hash != document.Hash)
                    .Select(document => document.Path)).Distinct(StringComparer.Ordinal).ToArray();
                vm.NotifyExternalDocumentsChanged(changed);
            }
            ApplyGraph(preserveCurrentViewport: true);
        }

        private void ApplyGraph(bool preserveCurrentViewport)
        {
            if (DataContext is not GraphEditorWindowViewModel vm)
                return;

            var currentViewState = preserveCurrentViewport
                ? GraphCanvas.BuildViewState()
                : null;

            var oldNodes = preserveCurrentViewport ? GraphCanvas.Nodes.ToArray() : Array.Empty<Node>();
            var oldEdges = preserveCurrentViewport ? GraphCanvas.Edges.ToArray() : Array.Empty<Edge>();
            var (nodes, edges) = vm.BuildGraph();
            var knownDocuments = vm.Snapshot?.Documents.Select(document => document.Path).ToHashSet(StringComparer.Ordinal);
            var missingNodes = oldNodes.Where(node => node.SourceFilePath is not null &&
                knownDocuments?.Contains(RelativePath(vm, node.SourceFilePath)) == false).ToHashSet();
            nodes.AddRange(missingNodes);
            var rebuilt = nodes.Where(node => node.SourceFilePath is not null)
                .ToLookup(node => (node.SourceFilePath, node.OriginalName));
            foreach (var edge in oldEdges.Where(edge => missingNodes.Contains(edge.Start) || missingNodes.Contains(edge.End)))
            {
                var start = rebuilt[(edge.Start.SourceFilePath, edge.Start.OriginalName)].Take(2).ToArray();
                var end = rebuilt[(edge.End.SourceFilePath, edge.End.OriginalName)].Take(2).ToArray();
                if (start.Length == 1 && end.Length == 1)
                    edges.Add(new Edge(start[0], end[0]) { SourceLink = edge.SourceLink });
            }
            GraphCanvas.ResetGraphInteraction();
            GraphCanvas.ClearRegionHistory();
            GraphCanvas.Nodes.Clear();
            GraphCanvas.Edges.Clear();
            GraphCanvas.Nodes.AddRange(nodes);
            GraphCanvas.Edges.AddRange(edges);
            _originalNodeCount = nodes.Count(node => !node.IsScreenConnector && !node.IsMenuConnector);
            _originalEdges.Clear();
            _originalEdges.UnionWith(edges);
            if (currentViewState is not null)
                foreach (var position in currentViewState.NodePositions.Where(position => position.SourcePath is not null))
                    position.SourcePath = RelativePath(vm, position.SourcePath!);
            var viewState = currentViewState ?? GraphViewStateStore.Load(vm.ProjectPath);
            GraphCanvas.Regions.Clear();
            GraphCanvas.Regions.AddRange(viewState.Regions);
            var files = vm.Snapshot?.Documents.Where(document => document.IsStoryFile)
                .ToDictionary(document => document.Path, StringComparer.Ordinal) ?? new Dictionary<string, ScriptDocument>();
            var paths = files.Keys.ToHashSet(StringComparer.Ordinal);
            foreach (var region in GraphCanvas.Regions)
                region.Missing = !region.PendingCreate && !paths.Contains(region.Path);
            var nodesByPath = nodes.Where(node => node.SourceFilePath is not null)
                .ToLookup(node => RelativePath(vm, node.SourceFilePath!));
            var nodeCounts = nodes.GroupBy(node => node.Title, StringComparer.Ordinal)
                .ToDictionary(group => group.Key, group => group.Count(), StringComparer.Ordinal);
            var positions = viewState.NodePositions.ToLookup(position => (position.SourcePath, position.NodeTitle));
            GraphNodePosition? ReadPosition(string path, Node node)
            {
                var exact = positions[(path, node.Title)].Take(2).ToArray();
                if (exact.Length == 1)
                    return exact[0];
                if (exact.Length == 0 && nodeCounts[node.Title] == 1)
                {
                    var legacy = positions[(null, node.Title)].Take(2).ToArray();
                    if (legacy.Length == 1)
                        return legacy[0];
                }
                return null;
            }

            GraphCanvas.StoryFlowLayout = viewState.StoryFlowLayout == true;
            var legacyColumns = viewState.StoryFlowLayout is null && viewState.NodePositions
                .Where(position => position.ConnectorKey is null)
                .GroupBy(position => (position.SourcePath, Column: Math.Round(position.X / 32)))
                .Any(column => column.Count() >= 3);
            var autoLayout = vm.AutoLayoutNewGraphs && (legacyColumns ||
                viewState.NodePositions.Count == 0 && viewState.Regions.Count == 0);
            var unplaced = new List<(GraphFileRegion Region, Node Node)>();
            var positioned = new HashSet<Node>();
            foreach (var path in paths.OrderBy(path => path, StringComparer.Ordinal))
            {
                var knownRegion = GraphCanvas.Regions.Find(item => item.Path == path);
                var region = knownRegion ?? AddRegion(path);
                region.Diagnostic = files[path].Diagnostic;
                var members = nodesByPath[path].ToArray();
                var saved = members.ToDictionary(node => node, node => ReadPosition(path, node));
                var previous = saved.Values.OfType<GraphNodePosition>().ToArray();
                var shift = knownRegion is null && previous.Length > 0
                    ? new Point(region.X + 130 - previous.Min(position => position.X), region.Y + 90 - previous.Min(position => position.Y))
                    : new Point();
                foreach (var node in members)
                {
                    node.SourceDocumentId = region.DocumentId;
                    node.TargetDocumentId = region.Hidden ? null : region.DocumentId;
                    if (saved[node] is not { } position)
                    {
                        unplaced.Add((region, node));
                        continue;
                    }
                    if (position.NodeId != Guid.Empty)
                        node.NodeId = position.NodeId;
                    (node.X, node.Y) = (position.X + shift.X, position.Y + shift.Y);
                    node.LabelStatus = position.LabelStatus;
                    node.HiddenFromStoryGraph = position.HiddenFromStoryGraph;
                    positioned.Add(node);
                }
                if (knownRegion is null && previous.Length > 0)
                    FitRegion(region, members.Where(positioned.Contains).ToArray());
            }

            foreach (var (region, node) in unplaced)
            {
                if (GraphCanvas.StoryFlowLayout)
                {
                    var before = edges.FirstOrDefault(edge => edge.End == node && positioned.Contains(edge.Start))?.Start;
                    var after = edges.FirstOrDefault(edge => edge.Start == node && positioned.Contains(edge.End))?.End;
                    var neighbor = before ?? after;
                    var x = neighbor is null ? 245 : neighbor.X + (before is null ? -1 : 1) *
                        (135 + (neighbor.Size.Width + node.Size.Width) / 2);
                    var y = neighbor?.Y ?? 132;
                    while (OverlapsNode(node, x, y, positioned))
                        y += node.Size.Height + 62;
                    (node.X, node.Y) = (x, y);
                }
                else
                    PlaceNewNode(region, node, positioned);
                positioned.Add(node);
            }

            var savedConnectors = viewState.NodePositions.Where(position => position.ConnectorKey is not null)
                .ToLookup(position => position.ConnectorKey, StringComparer.Ordinal);
            var owners = edges.Where(edge => !edge.Start.IsScreenConnector && !edge.Start.IsMenuConnector)
                .ToLookup(edge => edge.End, edge => edge.Start);
            foreach (var node in nodes.Where(node => node.IsScreenConnector || node.IsMenuConnector))
            {
                var saved = savedConnectors[node.ConnectorKey].FirstOrDefault();
                if (saved is not null)
                    (node.X, node.Y) = (saved.X, saved.Y);
                else
                {
                    var owner = owners[node].FirstOrDefault();
                    var x = owner is null ? 125 : owner.X + (owner.Size.Width + node.Size.Width) / 2 + 42;
                    var y = owner?.Y ?? 50;
                    while (OverlapsNode(node, x, y, positioned))
                        y += node.Size.Height + 28;
                    (node.X, node.Y) = (x, y);
                }
                positioned.Add(node);
            }
            GraphCanvas.LoadRoutes(viewState.Routes);
            if (autoLayout)
                GraphCanvas.ArrangeStory(remember: legacyColumns);
            GraphCanvas.LoadNotes(viewState.Notes);
            GraphCanvas.RebuildChildren();
            if (currentViewState?.HasViewport == true)
            {
                GraphCanvas.ApplyViewport(currentViewState.ViewportOffsetX, currentViewState.ViewportOffsetY, currentViewState.ViewportScale);
            }
            else if (viewState.HasViewport && !autoLayout)
            {
                GraphCanvas.ApplyViewport(viewState.ViewportOffsetX, viewState.ViewportOffsetY, viewState.ViewportScale);
            }
            else
            {
                if (GraphCanvas.Bounds.Width > 0 && GraphCanvas.Bounds.Height > 0)
                {
                    if (autoLayout)
                        GraphCanvas.FitStory();
                    else
                        GraphCanvas.FitNodes();
                }
                else
                {
                    _fitAfterLayout = true;
                    _fitStoryAfterLayout = autoLayout;
                }
            }
            GraphCanvas.NotifyGraphChanged();
            UpdateRoutesPanel();
            UpdateLabelInspector();
        }

        private async void OnWindowKeyDown(object? sender, KeyEventArgs e)
        {
            if (e.Source is TextBox)
                return;

            if (e.Key == Key.L && e.KeyModifiers.HasFlag(KeyModifiers.Control) && e.KeyModifiers.HasFlag(KeyModifiers.Shift))
            {
                ArrangeGraph();
                e.Handled = true;
                return;
            }

            if (e.Key == Key.Escape)
            {
                GraphCanvas.CancelFileDrag();
                GraphCanvas.ClearRouteHighlight();
                e.Handled = true;
                return;
            }

            if ((e.Key == Key.Z || e.Key == Key.Y) && e.KeyModifiers.HasFlag(KeyModifiers.Control))
            {
                e.Handled = !_saving && GraphCanvas.UndoRegionEdit(e.Key == Key.Y || e.KeyModifiers.HasFlag(KeyModifiers.Shift));
                return;
            }

            if (e.Key == Key.R && e.KeyModifiers.HasFlag(KeyModifiers.Control) && e.KeyModifiers.HasFlag(KeyModifiers.Shift))
            {
                await ReloadGraphAsync();
                e.Handled = true;
                return;
            }

            if (e.Key == Key.R && e.KeyModifiers.HasFlag(KeyModifiers.Control))
            {
                e.Handled = GraphCanvas.TryBeginRenameSelectedNode();
                return;
            }

            if (e.Key == Key.S && e.KeyModifiers.HasFlag(KeyModifiers.Control))
            {
                await SaveGraphAsync();
                e.Handled = true;
            }
        }

        private async Task ReloadGraphAsync()
        {
            if (_saving || _openingConflict || _subscribedViewModel is not { ProjectPath: { } root } vm ||
                Locator.Current.GetService<IEditorDialogService>() is not { } dialogs)
                return;
            _openingConflict = true;
            try
            {
                if (!await dialogs.ShowConfirmDialogAsync(Owner, "Перечитать сценарий",
                    "Перечитать файлы с диска и отбросить несохранённые изменения сценария в графе?", "Перечитать"))
                    return;
                var snapshot = await Task.Run(() => new RenPyStructureReader().Read(root));
                if (_closed)
                    return;
                GraphCanvas.Regions.RemoveAll(region => region.PendingCreate);
                foreach (var region in GraphCanvas.Regions) region.PendingRenameTo = null;
                foreach (var region in GraphCanvas.Regions.Where(region => GraphCanvas.DeletedScriptNodes.Any(
                    node => node.SourceDocumentId == region.DocumentId)))
                    region.Hidden = false;
                GraphCanvas.Nodes.RemoveAll(node => node.IsGeneratedManually);
                vm.ReloadSnapshot(snapshot);
                ApplyGraph(preserveCurrentViewport: true);
            }
            catch (Exception error)
            {
                await dialogs.ShowMessageAsync(Owner, "Перечитать сценарий", error.Message);
            }
            finally
            {
                _openingConflict = false;
            }
        }

        private static string RelativePath(GraphEditorWindowViewModel vm, string path) =>
            Path.GetRelativePath(vm.ProjectPath!, path).Replace('\\', '/');

        private static void FitRegion(GraphFileRegion region, IReadOnlyCollection<Node> nodes)
        {
            region.Width = Math.Max(region.Width, nodes.Select(node => node.X - region.X + 120).Append(0).Max());
            region.Height = Math.Max(region.Height, nodes.Select(node => node.Y - region.Y + 65).Append(0).Max());
        }

        private void PlaceNewNode(GraphFileRegion region, Node node, IReadOnlyCollection<Node> placed)
        {
            var stepX = node.Size.Width + 68;
            var stepY = node.Size.Height + 50;
            var columns = Math.Clamp((int)((region.Width - 55) / stepX) + 1, 1, 12);
            var rowLimit = Math.Max(1, (int)(region.Height / stepY) + 2);
            for (var row = 0; row < rowLimit; row++)
            {
                for (var column = 0; column < columns; column++)
                {
                    var x = region.X + node.Size.Width / 2 + 30 + column * stepX;
                    var y = region.Y + node.Size.Height / 2 + 52 + row * stepY;
                    var bounds = new Rect(region.X, region.Y,
                        Math.Max(region.Width, x - region.X + node.Size.Width / 2 + 30),
                        Math.Max(region.Height, y - region.Y + node.Size.Height / 2 + 30));
                    if (OverlapsNode(node, x, y, placed) || (!region.Hidden &&
                        (bounds.Width > region.Width || bounds.Height > region.Height) &&
                        GraphCanvas.Regions.Any(other => other != region && !other.Hidden &&
                            new Rect(other.X, other.Y, other.Width, other.Height).Intersects(bounds))))
                        continue;
                    (node.X, node.Y) = (x, y);
                    if (!region.Hidden)
                        (region.Width, region.Height) = (bounds.Width, bounds.Height);
                    return;
                }
            }

            // A manually packed area may have no room to grow. Put the new label below the graph.
            node.X = region.X + node.Size.Width / 2 + 30;
            node.Y = Math.Max(GraphCanvas.Regions.Max(other => other.Y + other.Height),
                placed.Select(other => other.DownPoint.Y).DefaultIfEmpty(0).Max()) + node.Size.Height / 2 + 55;
        }

        private static bool OverlapsNode(Node node, double x, double y, IEnumerable<Node> placed)
        {
            var bounds = new Rect(x - node.Size.Width / 2, y - node.Size.Height / 2, node.Size.Width, node.Size.Height).Inflate(16);
            return placed.Any(other =>
                new Rect(other.LeftPoint.X, other.UpPoint.Y, other.Size.Width, other.Size.Height).Intersects(bounds));
        }

        private async Task SaveGraphAsync()
        {
            if (_saving || _subscribedViewModel is not { ProjectPath: { } root, Snapshot: { } snapshot } vm ||
                Locator.Current.GetService<IEditorDialogService>() is not { } dialogs)
                return;
            _saving = true;
            GraphCanvas.IsEnabled = false;
            var scriptsWritten = false;
            try
            {
                var deleted = GraphCanvas.DeletedScriptNodes.ToHashSet();
                var affectedEdges = _originalEdges.Where(edge => !deleted.Contains(edge.Start) &&
                    !deleted.Contains(edge.End) && !GraphCanvas.Edges.Contains(edge))
                    .Concat(GraphCanvas.Edges.Where(edge => !_originalEdges.Contains(edge) && !edge.Start.IsGeneratedManually));
                var retargets = new List<JumpRetarget>();
                foreach (var group in affectedEdges.GroupBy(edge => edge.Start))
                {
                    var original = _originalEdges.Where(edge => edge.Start == group.Key).ToArray();
                    var current = GraphCanvas.Edges.Where(edge => edge.Start == group.Key).ToArray();
                    if (original.Length != 1 || current.Length != 1 ||
                        original[0].SourceLink is not { Kind: "jump" } link ||
                        current[0].End.IsMenuConnector || current[0].End.IsScreenConnector ||
                        group.Key.SourceDocumentId != group.Key.TargetDocumentId)
                        throw new InvalidOperationException("Разрешено перенаправить одиночный явный jump. Для других ветвей используйте редактор сценария.");
                    retargets.Add(new JumpRetarget(link.FileName, link.Line, link.Target, current[0].End.Title));
                }
                if (GraphCanvas.Edges.Where(edge => edge.Start.IsGeneratedManually)
                    .GroupBy(edge => edge.Start).Any(group => group.Count() > 1))
                    throw new InvalidOperationException("Новому узлу можно назначить один явный jump.");
                var nodes = GraphCanvas.Nodes.Where(node => !node.IsScreenConnector && !node.IsMenuConnector).ToList();
                var exportNodes = nodes.Select(node => new GraphExportNode(node.Title, node.OriginalName,
                    node.SourceFilePath is null ? null : RelativePath(vm, node.SourceFilePath), node.SourceStartLine,
                    GraphCanvas.Regions.Find(region => region.DocumentId == node.TargetDocumentId)?.Path,
                    node.IsGeneratedManually ? GraphCanvas.Edges.FirstOrDefault(edge => edge.Start == node)?.End.Title : null)).ToArray();
                var deletions = deleted.Select(node => new LabelDeletion(RelativePath(vm, node.SourceFilePath!),
                    node.SourceStartLine, node.OriginalName!)).ToArray();
                var pending = GraphCanvas.Regions.Where(region => region.PendingCreate).Select(region => region.Path).ToArray();
                var renames = GraphCanvas.Regions.Where(region => region.PendingRenameTo is not null)
                    .Select(region => new ScriptRename(region.Path, region.PendingRenameTo!)).ToArray();
                var patches = await Task.Run(() => GraphRpyExporter.Plan(root, snapshot, exportNodes, pending, deletions, renames, retargets));
                if (patches.Count == 0)
                {
                    SaveViewState();
                    return;
                }

                var preview = string.Join(Environment.NewLine + Environment.NewLine, patches.Select(DescribePatch));
                var orphaned = renames.Select(rename => Path.ChangeExtension(rename.SourcePath, ".rpyc"))
                    .Where(path => File.Exists(Path.Combine(root, path))).ToArray();
                if (orphaned.Length > 0)
                    preview += Environment.NewLine + Environment.NewLine +
                        "После перемещения могут исполняться устаревшие скомпилированные сценарии. Проверьте эти файлы перед запуском проекта:" +
                        Environment.NewLine + string.Join(Environment.NewLine, orphaned);
                if (!await dialogs.ShowConfirmDialogAsync(Owner, "Сохранить сценарий", preview, "Сохранить"))
                    return;
                if (_closed || _closeAfterSave)
                    return;
                var dirty = patches.FirstOrDefault(patch => vm.IsDocumentDirty?.Invoke(patch.Path) == true);
                if (dirty is not null)
                    throw new InvalidOperationException($"Сначала сохраните или отмените правки в открытом редакторе: {dirty.Path}");
                await Task.Run(() => GraphRpyExporter.Apply(root, patches, snapshot));
                scriptsWritten = true;

                var refreshed = await Task.Run(() => new RenPyStructureReader().Read(root));
                for (var index = 0; index < nodes.Count; index++)
                {
                    var target = exportNodes[index].TargetPath;
                    if (target is not null)
                        nodes[index].SourceFilePath = Path.Combine(root, renames.FirstOrDefault(rename => rename.SourcePath == target)?.TargetPath ?? target);
                }
                foreach (var region in GraphCanvas.Regions)
                {
                    region.PendingCreate = false;
                    if (region.PendingRenameTo is not { } renamed)
                        continue;
                    vm.DocumentRenamed?.Invoke(Path.Combine(root, region.Path), Path.Combine(root, renamed));
                    region.Path = renamed;
                    region.PendingRenameTo = null;
                }
                vm.ReloadSnapshot(refreshed);
                ApplyGraph(preserveCurrentViewport: true);
                SaveViewState();
                vm.NotifyGraphSaved(patches.Select(patch => patch.Path).ToArray());
            }
            catch (Exception error)
            {
                await dialogs.ShowMessageAsync(Owner, "Ошибка синхронизации", scriptsWritten
                    ? "Файлы записаны. Обновление графа или метаданных завершилось ошибкой. Перечитайте проект." +
                        Environment.NewLine + error.Message
                    : error.Message);
            }
            finally
            {
                _saving = false;
                GraphCanvas.IsEnabled = true;
                if (_closeAfterSave) CloseRequested?.Invoke();
            }
        }

        private static string DescribePatch(ScriptPatch patch)
        {
            var before = Regex.Split(patch.Before, @"\r\n|\r|\n");
            var after = Regex.Split(patch.After, @"\r\n|\r|\n");
            var first = 0;
            while (first < Math.Min(before.Length, after.Length) && before[first] == after[first])
                first++;
            var suffix = 0;
            while (suffix < Math.Min(before.Length, after.Length) - first && before[^(suffix + 1)] == after[^(suffix + 1)])
                suffix++;
            return string.Join(Environment.NewLine, new[] { $"{patch.Path}  ·  {first + 1}" }
                .Concat(before.Skip(first).Take(before.Length - first - suffix).Select(line => "- " + line))
                .Concat(after.Skip(first).Take(after.Length - first - suffix).Select(line => "+ " + line)));
        }

        private void GraphZoomOut_OnClick(object? sender, Avalonia.Interactivity.RoutedEventArgs e) =>
            GraphCanvas.SetCenteredZoom(GraphCanvas.ViewportZoom / 1.2);

        private void GraphZoomIn_OnClick(object? sender, Avalonia.Interactivity.RoutedEventArgs e) =>
            GraphCanvas.SetCenteredZoom(GraphCanvas.ViewportZoom * 1.2);

        private void GraphResetZoom_OnClick(object? sender, Avalonia.Interactivity.RoutedEventArgs e) =>
            GraphCanvas.SetCenteredZoom(1);

        private void AutoLayout_OnClick(object? sender, RoutedEventArgs e) => ArrangeGraph();

        private void FileLayout_OnClick(object? sender, RoutedEventArgs e) => ArrangeGraph(byFile: true);

        private void ArrangeGraph(bool byFile = false)
        {
            if (_saving || GraphCanvas.Nodes.Count == 0)
                return;

            ViewOptionsButton.Flyout?.Hide();
            GraphCanvas.ArrangeStory(remember: true, byFile: byFile);
            GraphCanvas.FitStory();
            StatsTextBlock.Text = "Узлы разложены · Ctrl+Z для отмены";
        }

        private void GraphFit_OnClick(object? sender, Avalonia.Interactivity.RoutedEventArgs e) => GraphCanvas.FitNodes();

        private void GraphFocusStart_OnClick(object? sender, Avalonia.Interactivity.RoutedEventArgs e) => GraphCanvas.FocusEntryPoint();

        private void GraphGrid_OnChanged(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
        {
            if (GraphCanvas is null || sender is not Avalonia.Controls.Primitives.ToggleButton toggle)
                return;
            GraphCanvas.ShowGrid = toggle.IsChecked == true;
            GraphCanvas.RebuildChildren();
        }

        private void AllConnections_OnChanged(object? sender, RoutedEventArgs e)
        {
            if (GraphCanvas is null || AllConnectionsToggle is null)
                return;
            GraphCanvas.ShowAllConnections = AllConnectionsToggle.IsChecked == true;
            GraphCanvas.RebuildChildren();
        }

        private void TechnicalItems_OnChanged(object? sender, RoutedEventArgs e)
        {
            if (GraphCanvas is null || TechnicalItemsToggle is null)
                return;
            GraphCanvas.ShowTechnicalItems = TechnicalItemsToggle.IsChecked == true;
            UpdateStats();
        }

        public void FocusLabel(string name, string path)
        {
            var node = GraphCanvas.Nodes.FirstOrDefault(item => item.OriginalName == name &&
                string.Equals(item.SourceFilePath, Path.GetFullPath(path), OperatingSystem.IsWindows()
                    ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal));
            if (node is null)
                return;
            if (!GraphCanvas.IsStoryNodeShown(node))
                TechnicalItemsToggle.IsChecked = true;
            GraphCanvas.SelectedNode = node;
            GraphCanvas.FocusWorldPoint(node.Position);
        }

        private void UpdateStats()
        {
            var unassigned = GraphCanvas.Nodes.Count(node => GraphCanvas.IsStoryNodeShown(node) && node.TargetDocumentId is null &&
                !node.IsScreenConnector && !node.IsMenuConnector);
            var duplicateLabels = _subscribedViewModel?.Snapshot?.Symbols?.DuplicateLabels.Count() ?? 0;
            var missing = GraphCanvas.Regions.Count(region => region.Missing);
            StatsTextBlock.Text = $"Узлы: {GraphCanvas.Nodes.Count(GraphCanvas.IsStoryNodeShown)}   Связи: {GraphCanvas.VisibleLinkCount}" +
                (unassigned > 0 ? $"   Без назначения: {unassigned}" : "") +
                (missing > 0 ? $"   Отсутствуют файлы: {missing}" : "") +
                (duplicateLabels > 0 ? $"   Конфликты label: {duplicateLabels}" : "");
            UpdateRoutesPanel();
            UpdateLabelInspector();
        }

        private void UpdateLabelInspector()
        {
            _isUpdatingLabelInspector = true;
            try
            {
                var node = GraphCanvas.SelectedNode;
                var hasLabel = node is not null && !node.IsScreenConnector && !node.IsMenuConnector;

                LabelStatusComboBox.IsEnabled = hasLabel;
                SelectedLabelNameTextBlock.Text = hasLabel ? node!.Title : "No label selected";

                if (hasLabel)
                {
                    var status = string.Equals(node!.LabelStatus, ReadyStatus, StringComparison.Ordinal)
                        ? ReadyStatus
                        : InProgressStatus;
                    node.LabelStatus = status;
                    SelectLabelStatus(status);
                    UpdateLabelStats(node);
                }
                else
                {
                    SelectLabelStatus(null);
                    LabelSpeakersItemsControl.ItemsSource = new[] { "No speakers" };
                    TextLineCountTextBlock.Text = "0";
                    WordCountTextBlock.Text = "0";
                    CharacterCountTextBlock.Text = "0";
                    StatementCountTextBlock.Text = "0";
                    ReadTimeTextBlock.Text = "0s";
                    BodyLineCountTextBlock.Text = "0";
                    OutgoingLinkCountTextBlock.Text = "0";
                    LabelFileTextBlock.Text = "-";
                }
            }
            finally
            {
                _isUpdatingLabelInspector = false;
            }
        }

        private void SelectLabelStatus(string? status)
        {
            foreach (var item in LabelStatusComboBox.Items.OfType<ComboBoxItem>())
            {
                if (string.Equals(item.Content?.ToString(), status, StringComparison.Ordinal))
                {
                    LabelStatusComboBox.SelectedItem = item;
                    return;
                }
            }

            LabelStatusComboBox.SelectedItem = null;
        }

        private void UpdateLabelStats(Node node)
        {
            var bodyLines = node.BodyLines ?? new List<string>();
            var sayLines = bodyLines
                .Select(line => SayLineRegex.Match(line))
                .Where(match => match.Success)
                .Where(IsDialogueMatch)
                .ToList();

            var textLines = sayLines
                .Select(match => StripRenPyTextTags(Regex.Unescape(match.Groups["text"].Value)))
                .ToList();

            var speakers = sayLines
                .Select(match => match.Groups["speaker"].Success ? match.Groups["speaker"].Value : string.Empty)
                .Where(speaker => IsValidSpeaker(speaker))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(speaker => speaker, StringComparer.OrdinalIgnoreCase)
                .Select(FormatSpeaker)
                .ToList();

            LabelSpeakersItemsControl.ItemsSource = speakers.Count == 0
                ? new[] { "Narrator / no speaker" }
                : speakers;

            var plainText = string.Join(" ", textLines);
            TextLineCountTextBlock.Text = textLines.Count.ToString();
            WordCountTextBlock.Text = WordRegex.Matches(plainText).Count.ToString();
            CharacterCountTextBlock.Text = plainText.Length.ToString();
            ReadTimeTextBlock.Text = FormatReadTime(plainText.Length, GetEffectiveTextCps());
            BodyLineCountTextBlock.Text = bodyLines.Count.ToString();
            StatementCountTextBlock.Text = bodyLines.Count(line =>
            {
                var trimmed = line.Trim();
                return trimmed.Length > 0 && !trimmed.StartsWith('#');
            }).ToString();
            OutgoingLinkCountTextBlock.Text = GraphCanvas.Edges.Count(edge => edge.Start == node).ToString();
            LabelFileTextBlock.Text = string.IsNullOrWhiteSpace(node.SourceFilePath)
                ? "-"
                : Path.GetFileName(node.SourceFilePath);
        }

        private static string StripRenPyTextTags(string text)
        {
            return TextTagRegex.Replace(text, string.Empty);
        }

        private int GetEffectiveTextCps()
        {
            if (DataContext is not GraphEditorWindowViewModel vm)
                return FallbackTextCps;

            var optionsPath = ResolveOptionsRpyPath(vm.ProjectPath);
            if (string.IsNullOrWhiteSpace(optionsPath) || !File.Exists(optionsPath))
                return FallbackTextCps;

            try
            {
                var match = TextCpsRegex.Match(File.ReadAllText(optionsPath));
                if (match.Success
                    && int.TryParse(match.Groups["value"].Value, out var cps)
                    && cps > 0)
                {
                    return cps;
                }
            }
            catch
            {
                return FallbackTextCps;
            }

            return FallbackTextCps;
        }

        private static string? ResolveOptionsRpyPath(string? projectPath)
        {
            if (string.IsNullOrWhiteSpace(projectPath))
                return null;

            var direct = Path.Combine(projectPath, "game", "options.rpy");
            if (File.Exists(direct))
                return direct;

            try
            {
                return Directory.EnumerateFiles(projectPath, "options.rpy", SearchOption.AllDirectories)
                    .FirstOrDefault(path => path.EndsWith($"{Path.DirectorySeparatorChar}game{Path.DirectorySeparatorChar}options.rpy", StringComparison.OrdinalIgnoreCase));
            }
            catch
            {
                return null;
            }
        }

        private static string FormatReadTime(int characterCount, int cps)
        {
            if (characterCount <= 0)
                return "0s";

            var seconds = Math.Ceiling(characterCount / (double)Math.Max(1, cps));
            var time = TimeSpan.FromSeconds(seconds);
            var formatted = time.TotalMinutes >= 1
                ? $"{(int)time.TotalMinutes}m {time.Seconds}s"
                : $"{time.Seconds}s";

            return $"{formatted} @ {cps} CPS";
        }

        private string FormatSpeaker(string speaker)
        {
            if (DataContext is not GraphEditorWindowViewModel { Snapshot: not null } vm)
                return speaker;

            var character = vm.Snapshot.Characters.FirstOrDefault(character =>
                string.Equals(character.Name, speaker, StringComparison.OrdinalIgnoreCase));

            if (character is null || string.IsNullOrWhiteSpace(character.InGameName))
                return speaker;

            return $"{speaker} - {character.InGameName}";
        }

        private static bool IsValidSpeaker(string speaker)
        {
            return !string.IsNullOrWhiteSpace(speaker)
                   && !NonSpeakerKeywords.Contains(speaker);
        }

        private static bool IsDialogueMatch(Match match)
        {
            var suffix = match.Groups["suffix"].Value.TrimStart();
            if (suffix.StartsWith(':'))
                return false;

            var speaker = match.Groups["speaker"].Success ? match.Groups["speaker"].Value : string.Empty;
            return string.IsNullOrWhiteSpace(speaker)
                   || speaker.Equals("extend", StringComparison.OrdinalIgnoreCase)
                   || IsValidSpeaker(speaker);
        }

        private void OnLabelStatusSelectionChanged(object? sender, SelectionChangedEventArgs e)
        {
            if (_isUpdatingLabelInspector)
                return;

            if (GraphCanvas.SelectedNode is not { IsScreenConnector: false, IsMenuConnector: false } node)
                return;

            if (LabelStatusComboBox.SelectedItem is not ComboBoxItem item)
                return;

            var status = item.Content?.ToString();
            node.LabelStatus = string.Equals(status, ReadyStatus, StringComparison.Ordinal)
                ? ReadyStatus
                : InProgressStatus;
            SaveViewState();
            UpdateLabelInspector();
        }

        private void UpdateRoutesPanel()
        {
            var selectedRouteName = (RoutesListBox.SelectedItem as StoryRoute)?.Name;
            var routes = GraphCanvas.Routes
                .OrderBy(route => route.Name, StringComparer.OrdinalIgnoreCase)
                .ToList();

            RoutesListBox.ItemsSource = routes;

            if (!string.IsNullOrWhiteSpace(selectedRouteName))
            {
                RoutesListBox.SelectedItem = routes.FirstOrDefault(route =>
                    string.Equals(route.Name, selectedRouteName, StringComparison.OrdinalIgnoreCase));
            }

            if (RoutesListBox.SelectedItem is null && routes.Count > 0)
            {
                RoutesListBox.SelectedIndex = 0;
            }

            OnRouteSelectionChanged();
        }

        private void OnRouteSelectionChanged()
        {
            var selectedRoute = RoutesListBox.SelectedItem as StoryRoute;
            GraphCanvas.ActiveRouteName = selectedRoute?.Name;
            var visible = GraphCanvas.Nodes.Where(GraphCanvas.IsStoryNodeShown).Select(node => node.Title)
                .ToHashSet(StringComparer.Ordinal);
            RouteNodesListBox.ItemsSource = selectedRoute?.NodeTitles.Where(visible.Contains).OrderBy(title => title).ToList()
                ?? Enumerable.Empty<string>();
        }

        private void OnRoutesListBoxDoubleTapped(object? sender, TappedEventArgs e)
        {
            if (RoutesListBox.SelectedItem is not StoryRoute route)
                return;

            GraphCanvas.ToggleRouteHighlight(route);
            e.Handled = true;
        }

        private void OnClearRouteHighlightClick(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
        {
            GraphCanvas.ClearRouteHighlight();
            e.Handled = true;
        }

        private async void OnRenameRouteMenuItemClick(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
        {
            if (sender is not MenuItem { CommandParameter: StoryRoute route })
                return;

            RoutesListBox.SelectedItem = route;
            await RenameRouteAsync(route);
            e.Handled = true;
        }

        private async Task RenameRouteAsync(StoryRoute route)
        {
            var dialogs = Locator.Current.GetService<IEditorDialogService>();
            if (dialogs is null)
                return;

            var newName = await dialogs.ShowTextInputDialogAsync(Owner, "Переименовать route", "Новое имя", route.Name);
            if (string.IsNullOrWhiteSpace(newName)
                || string.Equals(route.Name, newName.Trim(), StringComparison.Ordinal))
            {
                return;
            }

            if (!GraphCanvas.RenameRoute(route, newName))
            {
                await dialogs.ShowMessageAsync(Owner, "Переименовать route", "Не удалось переименовать route. Проверь, что имя не пустое и не повторяется.");
                return;
            }

            SaveViewState();
            UpdateRoutesPanel();
            RoutesListBox.SelectedItem = GraphCanvas.Routes.FirstOrDefault(candidate =>
                string.Equals(candidate.Name, newName.Trim(), StringComparison.OrdinalIgnoreCase));
            OnRouteSelectionChanged();
        }

        private void SaveViewState()
        {
            if (DataContext is not GraphEditorWindowViewModel vm)
                return;

            GraphCanvas.SyncRouteNodes();
            var state = GraphCanvas.BuildViewState();
            if (GraphCanvas.DeletedScriptNodes.Count > 0)
                return;
            state.Regions.RemoveAll(region => region.PendingCreate);
            foreach (var position in state.NodePositions.Where(position => position.SourcePath is not null))
                position.SourcePath = RelativePath(vm, position.SourcePath!);
            GraphViewStateStore.Save(vm.ProjectPath, state);
        }
    }
}
