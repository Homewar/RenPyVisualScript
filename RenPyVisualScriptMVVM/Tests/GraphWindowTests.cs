using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Themes.Fluent;
using RenPyVisualScriptMVVM.Modules.Editors.Services;
using RenPyVisualScriptMVVM.Modules.GraphEditor.Controls;
using RenPyVisualScriptMVVM.Modules.GraphEditor.Models;
using RenPyVisualScriptMVVM.Modules.GraphEditor.ViewModels;
using RenPyVisualScriptMVVM.Modules.GraphEditor.Views;
using Xunit;

[assembly: AvaloniaTestApplication(typeof(GraphSync.Tests.HeadlessGraphApp))]

namespace GraphSync.Tests;

public sealed class HeadlessGraphApp : Application
{
    public override void Initialize()
    {
        var root = new Uri("avares://RenPyVisualScriptMVVM/");
        Resources.MergedDictionaries.Add(new Avalonia.Markup.Xaml.Styling.ResourceInclude(root)
        {
            Source = new Uri(root, "Styles/WorkbenchResources.axaml")
        });
        Styles.Add(new FluentTheme());
        Styles.Add(new Avalonia.Markup.Xaml.Styling.StyleInclude(root)
        {
            Source = new Uri("avares://AvaloniaEdit/Themes/Fluent/AvaloniaEdit.xaml")
        });
        Styles.Add(new Avalonia.Markup.Xaml.Styling.StyleInclude(root)
        {
            Source = new Uri(root, "Styles/WorkbenchControls.axaml")
        });
    }

    public static AppBuilder BuildAvaloniaApp() =>
        AppBuilder.Configure<HeadlessGraphApp>().UseSkia()
            .UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false });
}

public sealed class GraphWindowTests
{
    [AvaloniaFact]
    public void CanvasControlsStayAccessibleWhenSidebarsAreCollapsed()
    {
        var view = new GraphEditorView();
        var window = new Window { Content = view, Width = 1250, Height = 700 };
        window.Show();
        try
        {
            var canvas = view.FindControl<GraphCanvas>("GraphCanvas")!;
            var originalWidth = canvas.Bounds.Width;
            foreach (var (tabName, panelName) in new[] { ("RoutesTab", "RoutesPanel"), ("DetailsTab", "DetailsPanel") })
            {
                var tab = view.FindControl<Button>(tabName)!;
                var panel = view.FindControl<Border>(panelName)!;
                Click(tab);
                Assert.False(panel.IsVisible);
                Assert.True(canvas.Bounds.Width > originalWidth);
                Click(tab);
                Assert.True(panel.IsVisible);
                Assert.Equal(originalWidth, canvas.Bounds.Width);
            }
            var options = view.FindControl<Button>("ViewOptionsButton")!;
            Assert.False(options.Flyout!.IsOpen);
            Click(options);
            Assert.True(options.Flyout.IsOpen);
            Assert.True(view.FindControl<Button>("FileLayoutButton")!.IsEffectivelyVisible);
        }
        finally { window.Close(); }

        void Click(Button button)
        {
            window.CaptureRenderedFrame()?.Dispose();
            var point = button.TranslatePoint(new Point(button.Bounds.Width / 2, button.Bounds.Height / 2), window)!.Value;
            window.MouseDown(point, MouseButton.Left);
            window.MouseUp(point, MouseButton.Left);
            window.CaptureRenderedFrame()?.Dispose();
        }
    }

    [AvaloniaTheory]
    [InlineData(true)]
    [InlineData(false)]
    public void DroppingCardInAnotherFileChangesItsAssignment(bool flow)
    {
        var canvas = new GraphCanvas { StoryFlowLayout = flow };
        var first = new GraphFileRegion { Path = "game/a.rpy" };
        var second = new GraphFileRegion { Path = "game/b.rpy", X = 420 };
        canvas.Regions.AddRange([first, second]);
        var node = new Node { Title = "chapter", X = 150, Y = 110, TargetDocumentId = first.DocumentId };
        canvas.Nodes.AddRange([node, new Node { Title = "ending", X = 580, Y = 110, TargetDocumentId = second.DocumentId }]);
        var window = new Window { Content = canvas, Width = 800, Height = 400 };
        window.Show();
        try
        {
            canvas.ApplyViewport(0, 0, 1);
            window.CaptureRenderedFrame()?.Dispose();
            var drop = new Point(580, 48);
            window.MouseDown(node.Position, MouseButton.Left);
            window.MouseMove(drop);
            window.MouseUp(drop, MouseButton.Left);
            Assert.Equal(second.DocumentId, node.TargetDocumentId);
            Assert.True(canvas.UndoRegionEdit(false));
            Assert.Equal(first.DocumentId, node.TargetDocumentId);
        }
        finally { window.Close(); }
    }

    [AvaloniaTheory]
    [InlineData(true)]
    [InlineData(false)]
    public void CardCanBeDraggedAndRenamedWithTheKeyboard(bool storyLayout)
    {
        var canvas = new GraphCanvas { StoryFlowLayout = storyLayout };
        var region = new GraphFileRegion { Path = "game/story.rpy", Width = 750, Height = 500 };
        var node = new Node { Title = "chapter", X = 230, Y = 200, TargetDocumentId = region.DocumentId };
        canvas.Regions.Add(region);
        canvas.Nodes.Add(node);
        var window = new Window { Content = canvas, Width = 800, Height = 550 };
        window.Show();
        try
        {
            canvas.ApplyViewport(0, 0, 1);
            window.CaptureRenderedFrame()?.Dispose();
            var original = node.Position;
            var header = new Point(node.X, node.UpPoint.Y + 12);
            var delta = new Vector(65, 40);
            window.MouseDown(header, MouseButton.Left);
            window.MouseMove(header + delta);
            window.MouseUp(header + delta, MouseButton.Left);
            Assert.Equal(original + delta, node.Position);
            Assert.Equal(region.DocumentId, node.TargetDocumentId);
            Assert.Same(node, canvas.SelectedNode);
            window.KeyPressQwerty(PhysicalKey.F2, RawInputModifiers.None);
            Avalonia.Threading.Dispatcher.UIThread.RunJobs();
            var name = Assert.Single(canvas.Children.OfType<TextBox>());
            Assert.True(name.IsFocused);
            window.KeyTextInput("chapter_two");
            window.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
            Assert.Equal("chapter_two", node.Title);
            Assert.True(canvas.UndoRegionEdit(false));
            Assert.Equal("chapter", node.Title);
            Assert.True(canvas.UndoRegionEdit(false));
            Assert.Equal(original, node.Position);
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public void AutoLayoutOrdersBranchesAndFilesAndCanRestoreTheManualPositions()
    {
        var root = Directory.CreateTempSubdirectory("renpy-layout-test-").FullName;
        var game = Directory.CreateDirectory(Path.Combine(root, "game")).FullName;
        File.WriteAllText(Path.Combine(game, "story.rpy"), """
            label start:
                menu choose:
                    "Left":
                        jump path_a
                    "Right":
                        jump path_b

            label path_a:
                jump merge

            label path_b:
                jump merge

            label merge:
                if loop:
                    jump start
                jump ending

            label credits:
                return
            """);
        File.WriteAllText(Path.Combine(game, "ending.rpy"), "label ending:\n    jump credits\n");

        try
        {
            var vm = new GraphEditorWindowViewModel();
            vm.LoadSnapshot(new RenPyStructureReader().Read(root), "Branches", root);
            var window = new GraphEditorWindow { DataContext = vm, Width = 1450, Height = 800 };
            window.Show();
            try
            {
                var view = window.FindControl<GraphEditorView>("GraphEditorHost")!;
                var canvas = view.FindControl<GraphCanvas>("GraphCanvas")!;
                var start = canvas.Nodes.Single(node => node.Title == "start");
                var a = canvas.Nodes.Single(node => node.Title == "path_a");
                var b = canvas.Nodes.Single(node => node.Title == "path_b");
                var merge = canvas.Nodes.Single(node => node.Title == "merge");
                var ending = canvas.Nodes.Single(node => node.Title == "ending");
                var menu = Assert.Single(canvas.Nodes, node => node.IsMenuConnector);
                Assert.True(start.X < menu.X && menu.X < a.X && a.X < merge.X && merge.X < ending.X);
                Assert.Equal(a.X, b.X);
                Assert.True(Math.Abs(a.Y - b.Y) > a.Size.Height);
                Assert.All(canvas.Nodes.Skip(1), node =>
                    Assert.DoesNotContain(canvas.Nodes.Where(other => other != node), other => Bounds(node).Intersects(Bounds(other))));
                var story = Assert.Single(canvas.Regions, region => region.Path == "game/story.rpy");
                var lastFile = Assert.Single(canvas.Regions, region => region.Path == "game/ending.rpy");
                Assert.True(canvas.ShowAllConnections);
                Assert.Equal(start.Y, a.Y);
                Assert.Equal(a.Y, merge.Y);
                Assert.Equal(merge.Y, ending.Y);
                var credits = canvas.Nodes.Single(node => node.Title == "credits");
                canvas.ApplyViewport(0, 0, 1);
                canvas.FocusWorldPoint(ending.Position);
                Assert.Contains(canvas.Children.OfType<TextBlock>(), text => text.Text?.StartsWith("ending.rpy") == true);
                Assert.Contains(canvas.Children.OfType<TextBlock>(), text => text.Text?.StartsWith("story.rpy") == true);
                Assert.True(credits.X > ending.X);
                Assert.Equal(ending.Y, credits.Y);
                Assert.Equal(story.DocumentId, a.TargetDocumentId);
                Assert.Equal(lastFile.DocumentId, ending.TargetDocumentId);
                Assert.Contains(canvas.Edges, edge => edge.Start == merge && edge.End == start);

                var layout = a.Position;
                a.X -= 275;
                a.Y += 92;
                var manual = a.Position;
                var edges = canvas.Edges.ToArray();
                view.FindControl<Button>("AutoLayoutButton")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Assert.Equal(layout, a.Position);
                Assert.Equal(edges, canvas.Edges);
                Assert.True(canvas.UndoRegionEdit(redo: false));
                Assert.Equal(manual, a.Position);
                Assert.True(canvas.UndoRegionEdit(redo: true));
                Assert.Equal(layout, a.Position);
            }
            finally { window.Close(); }

            var reopened = new GraphEditorWindow { DataContext = vm };
            reopened.Show();
            try
            {
                var view = reopened.FindControl<GraphEditorView>("GraphEditorHost")!;
                var canvas = view.FindControl<GraphCanvas>("GraphCanvas")!;
                var menu = Assert.Single(canvas.Nodes, node => node.IsMenuConnector);
                var start = Assert.Single(canvas.Nodes, node => node.Title == "start");
                var a = Assert.Single(canvas.Nodes, node => node.Title == "path_a");
                Assert.InRange(menu.X, start.X + 1, a.X - 1);
            }
            finally { reopened.Close(); }
        }
        finally { Directory.Delete(root, recursive: true); }

        static Rect Bounds(Node node) => new(node.LeftPoint.X, node.UpPoint.Y, node.Size.Width, node.Size.Height);
    }

    [AvaloniaFact]
    public void EdgesAvoidCardsAndKeepParallelAndReverseConnectionsDistinct()
    {
        var canvas = new GraphCanvas();
        var start = new Node { Title = "start", X = 180, Y = 220 };
        var blocker = new Node { Title = "blocker", X = 470, Y = 220 };
        var end = new Node { Title = "end", X = 800, Y = 220 };
        canvas.Nodes.AddRange([start, blocker, end]);
        var first = new Edge(start, end);
        var second = new Edge(start, end);
        var back = new Edge(end, start);
        canvas.Edges.AddRange([first, second, back]);

        var window = new Window { Width = 1000, Height = 640, Content = canvas };
        window.Show();
        try
        {
            canvas.ApplyViewport(0, 0, 1);
            var paths = canvas.Children.OfType<Avalonia.Controls.Shapes.Path>()
                .Where(path => !path.IsHitTestVisible && path.DataContext is Edge)
                .ToDictionary(path => (Edge)path.DataContext!);
            Assert.Equal(3, paths.Count);
            var ports = canvas.Children.OfType<Avalonia.Controls.Shapes.Ellipse>().Where(dot => dot.DataContext is Edge).ToArray();
            Assert.Equal(6, ports.Length);
            var centers = ports.Select(dot => new Point(Canvas.GetLeft(dot) + dot.Width / 2, Canvas.GetTop(dot) + dot.Height / 2)).ToArray();
            Assert.Equal(6, centers.Distinct().Count());
            foreach (var arrow in canvas.Children.OfType<Avalonia.Controls.Shapes.Polyline>().Where(line => line.DataContext is Edge))
                Assert.All(centers, center => Assert.True(((Vector)(arrow.Points[0] - center)).Length > 3.5));
            Assert.NotEqual(paths[first].Data!.Bounds, paths[second].Data!.Bounds);
            Assert.NotEmpty(paths[back].StrokeDashArray!);
            var pen = new Pen(Brushes.Black, 6);
            foreach (var path in paths.Values)
                for (var y = -39; y <= 39; y += 6)
                    for (var x = -91; x <= 91; x += 10)
                        Assert.False(path.Data!.StrokeContains(pen, new Point(blocker.X + x, blocker.Y + y)));
        }
        finally { window.Close(); }
    }

    [AvaloniaFact]
    public void CompactViewDrawsTheLocalChainAndNavigatesCrossFileLinksFromBadges()
    {
        var canvas = new GraphCanvas { ShowAllConnections = false };
        var story = Guid.NewGuid();
        var chapter = Guid.NewGuid();
        var start = new Node { Title = "start", X = 180, Y = 160, TargetDocumentId = story };
        var next = new Node { Title = "next", X = 180, Y = 320, TargetDocumentId = story };
        var end = new Node { Title = "ending", X = 760, Y = 320, TargetDocumentId = chapter };
        var local = new Edge(start, next);
        var crossFile = new Edge(next, end);
        var back = new Edge(end, start);
        canvas.Nodes.AddRange([start, next, end]);
        canvas.Edges.AddRange([local, crossFile, back]);

        var window = new Window { Width = 1000, Height = 650, Content = canvas };
        window.Show();
        try
        {
            canvas.ApplyViewport(0, 0, 1);
            Assert.Equal(local, Assert.Single(DrawnEdges()));
            var outgoing = Assert.Single(canvas.Children.OfType<Button>(), button =>
                button.DataContext == next && button.Classes.Contains("graphConnectionBadge"));
            window.CaptureRenderedFrame()?.Dispose();
            var click = outgoing.TranslatePoint(new Point(outgoing.Bounds.Width / 2, outgoing.Bounds.Height / 2), window)!.Value;
            window.MouseDown(click, MouseButton.Left);
            window.MouseUp(click, MouseButton.Left);
            var flyout = Assert.IsType<MenuFlyout>(outgoing.Flyout);
            Assert.True(flyout.IsOpen);
            var item = Assert.Single(flyout.Items.OfType<MenuItem>());
            Assert.Equal("ending", item.Header);
            item.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            Assert.Same(end, canvas.SelectedNode);

            canvas.SelectedEdge = crossFile;
            canvas.ApplyViewport(0, 0, 1);
            Assert.Equal(2, DrawnEdges().Count());
            Assert.Contains(crossFile, DrawnEdges());

            canvas.SelectedEdge = null;
            canvas.ShowAllConnections = true;
            canvas.RebuildChildren();
            Assert.Equal(3, DrawnEdges().Count());
            Assert.DoesNotContain(canvas.Children.OfType<Button>(), button => button.Classes.Contains("graphConnectionBadge"));
            Assert.Equal(3, canvas.Edges.Count);
        }
        finally { window.Close(); }

        IEnumerable<Edge> DrawnEdges() => canvas.Children.OfType<Avalonia.Controls.Shapes.Path>()
            .Where(path => !path.IsHitTestVisible).Select(path => path.DataContext).OfType<Edge>();
    }

    [AvaloniaFact]
    public void TechnicalFilesAndLabelsAreHiddenInTheStoryViewAndCanBeRevealed()
    {
        var root = Directory.CreateTempSubdirectory("renpy-technical-graph-").FullName;
        var game = Directory.CreateDirectory(Path.Combine(root, "game")).FullName;
        var helperPath = Path.Combine(game, "helper.rpy");
        const string helperContents = "label before_load:\n    return\n";
        File.WriteAllText(helperPath, helperContents);
        File.WriteAllText(Path.Combine(game, "utility.rpy"), "define numbers = [1, 2, 3]\n");
        File.WriteAllText(Path.Combine(game, "script.rpy"), "label start:\n    return\n\nlabel test_scene:\n    return\n");

        try
        {
            var vm = new GraphEditorWindowViewModel();
            vm.LoadSnapshot(new RenPyStructureReader().Read(root), "Filters", root);
            var window = new GraphEditorWindow { DataContext = vm, Width = 1480, Height = 800 };
            window.Show();
            try
            {
                var view = window.FindControl<GraphEditorView>("GraphEditorHost")!;
                var canvas = view.FindControl<GraphCanvas>("GraphCanvas")!;
                var technical = view.FindControl<Avalonia.Controls.Primitives.ToggleButton>("TechnicalItemsToggle")!;
                var callback = Assert.Single(canvas.Nodes, node => node.Title == "before_load");
                var start = Assert.Single(canvas.Nodes, node => node.Title == "start");
                var test = Assert.Single(canvas.Nodes, node => node.Title == "test_scene");
                var utility = Assert.Single(canvas.Regions, region => region.Path.EndsWith("utility.rpy", StringComparison.Ordinal));
                utility.X = 60;
                utility.Y = 60;
                canvas.ApplyViewport(0, 0, 1);
                Assert.True(canvas.IsStoryNodeShown(start));
                Assert.False(canvas.IsStoryNodeShown(callback));
                Assert.DoesNotContain(canvas.Children.OfType<TextBlock>(), text => text.Text?.StartsWith("utility.rpy") == true);

                technical.IsChecked = true;
                Assert.True(canvas.IsStoryNodeShown(callback));
                Assert.Contains(canvas.Children.OfType<TextBlock>(), text => text.Text?.StartsWith("utility.rpy") == true);
                canvas.BeginRegionEdit();
                test.HiddenFromStoryGraph = true;
                technical.IsChecked = false;
                Assert.False(canvas.IsStoryNodeShown(test));
                Assert.True(canvas.UndoRegionEdit(redo: false));
                Assert.True(canvas.IsStoryNodeShown(test));
                Assert.True(canvas.UndoRegionEdit(redo: true));
                Assert.False(canvas.IsStoryNodeShown(test));
                Assert.Empty(canvas.DeletedScriptNodes);
                Assert.Equal(helperContents, File.ReadAllText(helperPath));
            }
            finally { window.Close(); }

            var reopened = new GraphEditorWindow { DataContext = vm };
            reopened.Show();
            try
            {
                var canvas = reopened.FindControl<GraphEditorView>("GraphEditorHost")!.FindControl<GraphCanvas>("GraphCanvas")!;
                Assert.False(canvas.IsStoryNodeShown(Assert.Single(canvas.Nodes, node => node.Title == "test_scene")));
            }
            finally { reopened.Close(); }
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [AvaloniaFact]
    public void WindowLaysOutNestedAndEmptyFilesAndMovesRegionWithItsNodes()
    {
        var root = Path.Combine(Path.GetTempPath(), "renpy-graph-tests", Guid.NewGuid().ToString("N"));
        foreach (var name in new[] { "a", "b", "c" })
        {
            var directory = Path.Combine(root, "game", name);
            Directory.CreateDirectory(directory);
            File.WriteAllText(Path.Combine(directory, "scene.rpy"), name == "c" ? "" : $"label scene_{name}:\n    return\n");
        }
        try
        {
            var vm = new GraphEditorWindowViewModel();
            vm.LoadSnapshot(new RenPyStructureReader().Read(root), "Graph test", root);
            var window = new GraphEditorWindow { DataContext = vm, Width = 1250, Height = 750 };
            window.Show();
            try
            {
                var canvas = Assert.IsType<GraphCanvas>(window.FindControl<GraphEditorView>("GraphEditorHost")!.FindControl<GraphCanvas>("GraphCanvas"));
                window.FindControl<GraphEditorView>("GraphEditorHost")!.FindControl<Button>("FileLayoutButton")!
                    .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                var region = Assert.Single(canvas.Regions, item => item.Path == "game/a/scene.rpy");
                var node = Assert.Single(canvas.Nodes, item => item.Title == "scene_a");
                Assert.Equal(3, canvas.Regions.Count);
                Assert.Equal(region.DocumentId, node.TargetDocumentId);
                Assert.DoesNotContain(canvas.Nodes, item => item.TargetDocumentId ==
                    Assert.Single(canvas.Regions, candidate => candidate.Path == "game/c/scene.rpy").DocumentId);

                canvas.ApplyViewport(0, 0, 1);
                var header = canvas.TranslatePoint(new Point(region.X + 30, region.Y + 12), window)!.Value;
                var x = node.X;
                window.MouseDown(header, MouseButton.Left);
                window.MouseMove(header + new Vector(20, 30));
                window.MouseUp(header + new Vector(20, 30), MouseButton.Left);
                Assert.Equal(x + 20, node.X);
                Assert.Equal(region.DocumentId, node.TargetDocumentId);
                Assert.True(canvas.UndoRegionEdit(redo: false));
                Assert.Equal(x, node.X);

                var width = region.Width;
                var height = region.Height;
                var corner = canvas.TranslatePoint(new Point(region.X + width - 6, region.Y + height - 6), window)!.Value;
                window.MouseMove(corner);
                Assert.Equal(StandardCursorType.BottomRightCorner.ToString(), canvas.Cursor?.ToString());
                window.MouseDown(corner, MouseButton.Left);
                window.MouseMove(corner + new Vector(35, 30));
                window.MouseUp(corner + new Vector(35, 30), MouseButton.Left);
                Assert.Equal(width + 35, region.Width);
                Assert.Equal(height + 30, region.Height);
                Assert.Equal(x, node.X);
                window.MouseMove(header);
                Assert.NotEqual(StandardCursorType.BottomRightCorner.ToString(), canvas.Cursor?.ToString());
                canvas.SetCenteredZoom(1.5);
                Assert.Equal(1.5, canvas.ViewportZoom);
                canvas.FitNodes();
                Assert.InRange(canvas.ViewportZoom, 0.25, 1);
                Assert.Equal(x, node.X);
            }
            finally
            {
                window.Close();
            }

            var metadata = Path.Combine(root, ".projectSettings", "graph-view-state.json");
            Assert.True(File.Exists(metadata));
            Assert.DoesNotContain(root.Replace("\\", "\\\\"), File.ReadAllText(metadata));
            Assert.Equal("label scene_a:\n    return\n", File.ReadAllText(Path.Combine(root, "game", "a", "scene.rpy")));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [AvaloniaFact]
    public async Task FileWatcherRefreshesCleanGraphAndKeepsMissingNodeUntilWindowCloses()
    {
        var root = Path.Combine(Path.GetTempPath(), "renpy-graph-tests", Guid.NewGuid().ToString("N"));
        var game = Directory.CreateDirectory(Path.Combine(root, "game")).FullName;
        var original = Path.Combine(game, "first.rpy");
        var renamed = Path.Combine(game, "renamed.rpy");
        File.WriteAllText(original, "label start:\n    return\n");
        try
        {
            var vm = new GraphEditorWindowViewModel();
            vm.LoadSnapshot(new RenPyStructureReader().Read(root), "Watcher test", root);
            var window = new GraphEditorWindow { DataContext = vm };
            window.Show();
            try
            {
                var canvas = Assert.IsType<GraphCanvas>(window.FindControl<GraphEditorView>("GraphEditorHost")!.FindControl<GraphCanvas>("GraphCanvas"));
                var documentId = Assert.Single(canvas.Regions).DocumentId;
                var nodeId = Assert.Single(canvas.Nodes).NodeId;
                File.Move(original, renamed);
                await WaitUntil(() => canvas.Regions.Any(region => region.Path == "game/renamed.rpy"));
                Assert.Equal(documentId, Assert.Single(canvas.Regions).DocumentId);
                Assert.Equal(nodeId, Assert.Single(canvas.Nodes).NodeId);

                File.Delete(renamed);
                await WaitUntil(() => canvas.Regions.Any(region => region.Missing));
                Assert.Equal(nodeId, Assert.Single(canvas.Nodes).NodeId);
                Assert.False(File.Exists(renamed));

                File.WriteAllText(Path.Combine(game, "empty.rpy"), "");
                await WaitUntil(() => canvas.Regions.Count == 2);
            }
            finally
            {
                window.Close();
            }
            Assert.Null(vm.CloseRequested);
            Assert.Null(vm.HasPendingGraphChanges);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [AvaloniaFact]
    public void LegacyGraphMetadataMigratesAndReopensFromBackupAfterCorruption()
    {
        var root = Path.Combine(Path.GetTempPath(), "renpy-graph-tests", Guid.NewGuid().ToString("N"));
        var game = Directory.CreateDirectory(Path.Combine(root, "game")).FullName;
        var settings = Directory.CreateDirectory(Path.Combine(root, ".projectSettings")).FullName;
        var metadata = Path.Combine(settings, "graph-view-state.json");
        File.WriteAllText(Path.Combine(game, "test.rpy"), "label start:\n    return\n");
        File.WriteAllText(metadata, """
            {"Routes":[{"Name":"original","NodeTitles":["start"]}],
             "NodePositions":[{"NodeTitle":"start","X":25,"Y":50,"LabelStatus":"Готов"}],
             "Notes":[{"X":5,"Y":10,"Width":200,"Height":70,"Text":"keep"}],
             "HasViewport":true,"ViewportScale":1}
            """);
        try
        {
            Guid nodeId = Guid.Empty;
            for (var attempt = 0; attempt < 3; attempt++)
            {
                if (attempt == 2)
                    File.WriteAllText(metadata, "{invalid json");
                var vm = new GraphEditorWindowViewModel();
                vm.LoadSnapshot(new RenPyStructureReader().Read(root), "Migration test", root);
                var window = new GraphEditorWindow { DataContext = vm };
                window.Show();
                try
                {
                    var canvas = Assert.IsType<GraphCanvas>(window.FindControl<GraphEditorView>("GraphEditorHost")!.FindControl<GraphCanvas>("GraphCanvas"));
                    var node = Assert.Single(canvas.Nodes);
                    Assert.Equal("Готов", node.LabelStatus);
                    Assert.Equal("original", Assert.Single(canvas.Routes).Name);
                    Assert.Equal("keep", Assert.Single(canvas.Notes).Text);
                    if (attempt == 0)
                        nodeId = node.NodeId;
                    else
                        Assert.Equal(nodeId, node.NodeId);
                }
                finally
                {
                    window.Close();
                }
            }
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private static async Task WaitUntil(Func<bool> condition)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (!condition())
            await Task.Delay(30, timeout.Token);
    }
}
