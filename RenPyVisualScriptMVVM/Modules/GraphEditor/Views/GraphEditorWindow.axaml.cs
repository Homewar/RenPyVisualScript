using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Avalonia.Controls;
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
    public partial class GraphEditorWindow : Window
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

        public GraphEditorWindow()
        {
            InitializeComponent();
            Opened += (_, _) => ApplyGraph(preserveCurrentViewport: false);
            DataContextChanged += OnDataContextChanged;
            Closing += (_, _) => SaveViewState();
            KeyDown += OnWindowKeyDown;
            GraphCanvas.GraphChanged += (_, _) => UpdateStats();
            GraphCanvas.SelectionChanged += (_, _) => UpdateLabelInspector();
            RoutesListBox.SelectionChanged += (_, _) => OnRouteSelectionChanged();
            RoutesListBox.DoubleTapped += OnRoutesListBoxDoubleTapped;
        }

        private GraphEditorWindowViewModel? _subscribedViewModel;

        private void OnDataContextChanged(object? sender, EventArgs e)
        {
            if (_subscribedViewModel is not null)
                _subscribedViewModel.SnapshotRefreshed -= OnSnapshotRefreshed;

            _subscribedViewModel = DataContext as GraphEditorWindowViewModel;
            if (_subscribedViewModel is not null)
                _subscribedViewModel.SnapshotRefreshed += OnSnapshotRefreshed;

            ApplyGraph(preserveCurrentViewport: false);
        }

        private void OnSnapshotRefreshed()
        {
            ApplyGraph(preserveCurrentViewport: true);
        }

        private void ApplyGraph(bool preserveCurrentViewport)
        {
            if (DataContext is not GraphEditorWindowViewModel vm)
                return;

            Title = vm.Title;
            var currentViewState = preserveCurrentViewport
                ? GraphCanvas.BuildViewState()
                : null;

            var (nodes, edges) = vm.BuildGraph();
            GraphCanvas.Nodes.Clear();
            GraphCanvas.Edges.Clear();
            GraphCanvas.Nodes.AddRange(nodes);
            GraphCanvas.Edges.AddRange(edges);
            var viewState = GraphViewStateStore.Load(vm.ProjectPath);
            GraphCanvas.LoadRoutes(viewState.Routes);
            GraphCanvas.LoadNotes(viewState.Notes);
            GraphCanvas.ApplySavedNodeMetadata(viewState.NodePositions);
            var ideSettings = Locator.Current.GetService<IDESettings>();
            if (ideSettings?.AutoLayoutGraphLabels == false)
            {
                GraphCanvas.ApplySavedNodePositions(viewState.NodePositions);
            }
            GraphCanvas.RebuildChildren();
            if (currentViewState?.HasViewport == true)
            {
                GraphCanvas.ApplyViewport(currentViewState.ViewportOffsetX, currentViewState.ViewportOffsetY, currentViewState.ViewportScale);
            }
            else if (viewState.HasViewport)
            {
                GraphCanvas.ApplyViewport(viewState.ViewportOffsetX, viewState.ViewportOffsetY, viewState.ViewportScale);
            }
            else
            {
                GraphCanvas.FocusWorldPoint(new Avalonia.Point(-400, 200));
            }
            GraphCanvas.NotifyGraphChanged();
            UpdateRoutesPanel();
            UpdateLabelInspector();
        }

        private async void OnWindowKeyDown(object? sender, KeyEventArgs e)
        {
            if (e.Source is TextBox)
                return;

            if (e.Key == Key.Escape)
            {
                GraphCanvas.ClearRouteHighlight();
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

        private async Task SaveGraphAsync()
        {
            if (DataContext is not GraphEditorWindowViewModel vm)
                return;

            try
            {
                GraphCanvas.SyncRouteNodes();
                SaveViewState();
                var result = GraphRpyExporter.SynchronizeGraph(vm.ProjectPath, vm.Snapshot, GraphCanvas.Nodes, GraphCanvas.Edges);
                await vm.RefreshSnapshotFromProjectAsync();
                vm.NotifyGraphSaved(result.UpdatedFiles);
                var windows = Locator.Current.GetService<IWindowService>();
                if (windows != null)
                {
                    var fileList = result.UpdatedFiles.Count == 0
                        ? "Файлы не изменились."
                        : string.Join("\n", result.UpdatedFiles.Select(path => $"• {path}"));

                    var renameInfo = result.RenamedNodeMap.Count == 0
                        ? string.Empty
                        : "\n\nПереименованы узлы:\n" + string.Join("\n", result.RenamedNodeMap.Select(pair => $"• {pair.Key} → {pair.Value}"));

                    await windows.ShowDialogAsync(new MessageDialogViewModel(
                        "Синхронизация завершена",
                        $"Обновлено файлов: {result.UpdatedFiles.Count}\nСинхронизировано узлов: {result.SyncedNodeCount}\nУдалено label: {result.DeletedNodeCount}\nСвязей обработано: {result.SyncedEdgeCount}\n\n{fileList}{renameInfo}"));
                }
            }
            catch (Exception ex)
            {
                var windows = Locator.Current.GetService<IWindowService>();
                if (windows != null)
                {
                    await windows.ShowDialogAsync(new MessageDialogViewModel(
                        "Ошибка синхронизации",
                        ex.Message));
                }
            }
        }

        private void UpdateStats()
        {
            StatsTextBlock.Text = $"Nodes: {GraphCanvas.Nodes.Count}   Edges: {GraphCanvas.Edges.Count}";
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
            RouteNodesListBox.ItemsSource = selectedRoute?.NodeTitles?.OrderBy(title => title).ToList()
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

            var newName = await dialogs.ShowTextInputDialogAsync(this, "Переименовать route", "Новое имя", route.Name);
            if (string.IsNullOrWhiteSpace(newName)
                || string.Equals(route.Name, newName.Trim(), StringComparison.Ordinal))
            {
                return;
            }

            if (!GraphCanvas.RenameRoute(route, newName))
            {
                await dialogs.ShowMessageAsync(this, "Переименовать route", "Не удалось переименовать route. Проверь, что имя не пустое и не повторяется.");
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
            GraphViewStateStore.Save(vm.ProjectPath, GraphCanvas.BuildViewState());
        }
    }
}
