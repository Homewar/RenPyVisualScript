using Avalonia;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using RenPyVisualScriptMVVM.Modules.Editors.Services;
using RenPyVisualScriptMVVM.Modules.Editors.Models;
using RenPyVisualScriptMVVM.Modules.GraphEditor.Models;
using RenPyVisualScriptMVVM.Modules.Shell.ViewModels;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;

namespace RenPyVisualScriptMVVM.Modules.GraphEditor.ViewModels;

public sealed class GraphEditorWindowViewModel : BaseViewModel
{
    private static readonly Regex ImageDefinitionRegex = new(
        @"^\s*image\s+(?<name>[A-Za-z_][A-Za-z0-9_]*(?:\s+[A-Za-z_][A-Za-z0-9_]*)*)\s*=\s*(?:""(?<path_dq>[^""]+)""|'(?<path_sq>[^']+)')",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex ShowSceneImageRegex = new(
        @"^\s*(?:scene|show)\s+(?<name>[A-Za-z_][A-Za-z0-9_]*(?:\s+[A-Za-z_][A-Za-z0-9_]*)*)",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex ShowSceneQuotedPathRegex = new(
        @"^\s*(?:scene|show)\s+(?:""(?<path_dq>[^""]+)""|'(?<path_sq>[^']+)')",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly HashSet<string> ImageCommandStopWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "as",
        "at",
        "behind",
        "onlayer",
        "with",
        "zorder"
    };

    private ProjectStructureSnapshot? _snapshot;
    private string? _projectName;
    private readonly Dictionary<string, ImageBrush?> _imageBrushCache = new(StringComparer.OrdinalIgnoreCase);

    public string Title { get; private set; } = "Graph Editor";
    public string? ProjectPath { get; private set; }
    public ProjectStructureSnapshot? Snapshot => _snapshot;
    public event Action<IReadOnlyCollection<string>>? GraphSaved;
    public event Action? SnapshotRefreshed;

    public void LoadSnapshot(ProjectStructureSnapshot snapshot, string? projectName = null, string? projectPath = null)
    {
        _snapshot = snapshot;
        _projectName = projectName;
        ProjectPath = projectPath;
        _imageBrushCache.Clear();
        Title = string.IsNullOrWhiteSpace(projectName)
            ? "Graph Editor"
            : $"Graph Editor — {projectName}";

        OnPropertyChanged(nameof(Title));
    }

    public Task RefreshSnapshotFromProjectAsync()
    {
        if (string.IsNullOrWhiteSpace(ProjectPath))
            return Task.CompletedTask;

        var structureReader = new RenPyStructureReader();
        var snapshot = structureReader.Read(ProjectPath);
        LoadSnapshot(snapshot, _projectName, ProjectPath);
        SnapshotRefreshed?.Invoke();
        return Task.CompletedTask;
    }

    public void NotifyGraphSaved(IReadOnlyCollection<string> updatedFiles)
    {
        GraphSaved?.Invoke(updatedFiles);
    }

    public (List<Node> nodes, List<Edge> edges) BuildGraph()
    {
        var nodes = new List<Node>();
        var edges = new List<Edge>();

        if (_snapshot is null || _snapshot.Labels.Count == 0)
            return (nodes, edges);

        var orderedLabels = _snapshot.Labels
            .OrderBy(l => l.FilePath, StringComparer.OrdinalIgnoreCase)
            .ThenBy(l => l.Line)
            .ToList();

        var nodeWidth = Node.DefaultSize.Width;
        var nodeHeight = Node.DefaultSize.Height;
        const double columnGap  = 160;  // horizontal gap between aligned node columns
        const double startX     = 180;
        const double startY     = 120;

        var nodeByLabel = new Dictionary<string, Node>(StringComparer.OrdinalIgnoreCase);
        var imageIndex = BuildProjectImageIndex(ProjectPath);

        // ── 1. Create all nodes (position TBD) ──────────────────────────────
        foreach (var label in orderedLabels)
        {
            var sourceFilePath = string.IsNullOrWhiteSpace(ProjectPath) || Path.IsPathRooted(label.FilePath)
                ? label.FilePath
                : Path.GetFullPath(Path.Combine(ProjectPath, label.FilePath));

            var node = new Node
            {
                Title             = label.Name,
                Background        = GetNodeBrush(label.FilePath),
                ImageBackground   = CreateImageBrush(FindFirstLabelImagePath(label, imageIndex)),
                Size              = new Size(nodeWidth, nodeHeight),
                IsGeneratedManually = false,
                SourceFilePath    = sourceFilePath,
                SourceStartLine   = label.Line,
                SourceEndLine     = label.EndLine,
                BodyLines         = label.BodyLines.ToList()
            };
            nodes.Add(node);
            nodeByLabel[label.Name] = node;
        }

        // ── 2. Build edge list ───────────────────────────────────────────────
        var screenLinks = _snapshot.Links
            .Where(link => !string.IsNullOrWhiteSpace(link.ScreenName))
            .ToList();
        var menuLinks = _snapshot.Links
            .Where(link => !string.IsNullOrWhiteSpace(link.MenuName))
            .ToList();
        var connectorByMenuName = new Dictionary<string, Node>(StringComparer.OrdinalIgnoreCase);

        foreach (var link in _snapshot.Links)
        {
            if (!string.IsNullOrWhiteSpace(link.ScreenName) || !string.IsNullOrWhiteSpace(link.MenuName))
                continue;

            if (!nodeByLabel.TryGetValue(link.Source, out var sourceNode))
                continue;
            if (string.IsNullOrWhiteSpace(link.Target) || link.Target == "(inline branch)")
                continue;
            if (!nodeByLabel.TryGetValue(link.Target, out var targetNode)
                && !connectorByMenuName.TryGetValue(link.Target, out targetNode))
                continue;
            if (edges.Any(e => e.Start == sourceNode && e.End == targetNode))
                continue;
            edges.Add(new Edge(sourceNode, targetNode));
        }

        var connectorByScreenName = new Dictionary<string, Node>(StringComparer.OrdinalIgnoreCase);

        foreach (var group in screenLinks
                     .Where(link => !string.IsNullOrWhiteSpace(link.Target) && link.Target != "(inline branch)")
                     .GroupBy(link => link.ScreenName!, StringComparer.OrdinalIgnoreCase))
        {
            var targetNodes = group
                .Select(link => nodeByLabel.TryGetValue(link.Target, out var targetNode) ? targetNode : null)
                .Where(static node => node is not null)
                .Cast<Node>()
                .Distinct()
                .ToList();

            if (targetNodes.Count == 0)
                continue;

            var connectorNode = new Node
            {
                Title = group.Key,
                ScreenName = group.Key,
                IsScreenConnector = true,
                Background = Brush.Parse("#2C3E50"),
                ImageBackground = null,
                Size = Node.ScreenConnectorSize,
                IsGeneratedManually = false
            };

            nodes.Add(connectorNode);
            connectorByScreenName[group.Key] = connectorNode;

            foreach (var sourceNode in group
                         .Select(link => nodeByLabel.TryGetValue(link.Source, out var sourceNode) ? sourceNode : null)
                         .Where(static node => node is not null)
                         .Cast<Node>()
                         .Distinct())
            {
                if (!edges.Any(edge => edge.Start == sourceNode && edge.End == connectorNode))
                    edges.Add(new Edge(sourceNode, connectorNode));
            }

            foreach (var targetNode in targetNodes)
            {
                if (!edges.Any(edge => edge.Start == connectorNode && edge.End == targetNode))
                    edges.Add(new Edge(connectorNode, targetNode));
            }
        }

        foreach (var group in menuLinks
                     .Where(link => !string.IsNullOrWhiteSpace(link.MenuName))
                     .GroupBy(link => new { link.Source, MenuName = link.MenuName! }))
        {
            if (!nodeByLabel.TryGetValue(group.Key.Source, out var sourceNode))
                continue;

            var targetNodes = group
                .Where(link => !string.IsNullOrWhiteSpace(link.Target) && link.Target != "(inline branch)")
                .Select(link => nodeByLabel.TryGetValue(link.Target, out var targetNode) ? targetNode : null)
                .Where(static node => node is not null)
                .Cast<Node>()
                .Distinct()
                .ToList();

            var connectorNode = new Node
            {
                Title = group.Key.MenuName,
                MenuName = group.Key.MenuName,
                IsMenuConnector = true,
                Background = Brush.Parse("#5B3A29"),
                ImageBackground = null,
                Size = Node.ScreenConnectorSize,
                IsGeneratedManually = false
            };

            nodes.Add(connectorNode);
            connectorByMenuName[group.Key.MenuName] = connectorNode;

            if (!edges.Any(edge => edge.Start == sourceNode && edge.End == connectorNode))
                edges.Add(new Edge(sourceNode, connectorNode));

            foreach (var targetNode in targetNodes)
            {
                if (!edges.Any(edge => edge.Start == connectorNode && edge.End == targetNode))
                    edges.Add(new Edge(connectorNode, targetNode));
            }
        }

        foreach (var link in _snapshot.Links)
        {
            if (!string.IsNullOrWhiteSpace(link.ScreenName) || !string.IsNullOrWhiteSpace(link.MenuName))
                continue;

            if (!nodeByLabel.TryGetValue(link.Source, out var sourceNode))
                continue;

            if (string.IsNullOrWhiteSpace(link.Target) || nodeByLabel.ContainsKey(link.Target))
                continue;

            if (!connectorByMenuName.TryGetValue(link.Target, out var menuConnectorNode))
                continue;

            if (!edges.Any(edge => edge.Start == sourceNode && edge.End == menuConnectorNode))
                edges.Add(new Edge(sourceNode, menuConnectorNode));
        }

        // ── 3. Tree layout ───────────────────────────────────────────────────
        // Build adjacency: children[node] = ordered list of direct successors
        var children = nodes.ToDictionary(n => n, _ => new List<Node>());
        var inDegree  = nodes.ToDictionary(n => n, _ => 0);

        foreach (var edge in edges)
        {
            if (edge.Start == edge.End) continue;          // self-loops don't count
            children[edge.Start].Add(edge.End);
            inDegree[edge.End]++;
        }

        // Roots = nodes with in-degree 0 (or all nodes if graph has no roots)
        var roots = nodes.Where(n => inDegree[n] == 0).ToList();
        if (roots.Count == 0) roots = nodes.Take(1).ToList();

        // Assign tree columns (depth) via BFS to avoid revisiting
        var depth    = new Dictionary<Node, int>();
        var queue    = new Queue<Node>();
        foreach (var root in roots) { depth[root] = 0; queue.Enqueue(root); }

        while (queue.Count > 0)
        {
            var current = queue.Dequeue();
            foreach (var child in children[current])
            {
                if (!depth.ContainsKey(child))
                {
                    depth[child] = depth[current] + 1;
                    queue.Enqueue(child);
                }
            }
        }

        // Any node not reachable from roots gets its own column
        foreach (var node in nodes)
            if (!depth.ContainsKey(node))
                depth[node] = 0;

        // Group nodes by column
        var byColumn = nodes.GroupBy(n => depth[n])
                            .OrderBy(g => g.Key)
                            .ToList();

        // Assign X centre for each column
        var columnCenterX = new Dictionary<int, double>();
        double x = startX;
        foreach (var col in byColumn)
        {
            columnCenterX[col.Key] = x;
            x += nodeWidth + columnGap;
        }

        // Assign Y centres: children of a node are stacked with 1.1 × nodeHeight spacing,
        // then the parent is centred on its children group.
        // We do a post-order DFS to assign Y bottom-up.
        var assignedY = new Dictionary<Node, double>();
        // Track the next available Y per column (used for nodes with no children yet placed)
        var nextY = new Dictionary<int, double>();
        foreach (var col in byColumn) nextY[col.Key] = startY;

        void AssignY(Node node, HashSet<Node> visiting)
        {
            if (assignedY.ContainsKey(node)) return;
            if (!visiting.Add(node)) return;   // cycle guard

            var childList = children[node]
                .Where(c => c != node)         // skip self-loops
                .ToList();

            // Recurse into children first
            foreach (var child in childList)
                AssignY(child, visiting);

            if (childList.Count > 0 && childList.All(c => assignedY.ContainsKey(c)))
            {
                // Centre parent on its children
                double minChildY = childList.Min(c => assignedY[c]);
                double maxChildY = childList.Max(c => assignedY[c]);
                double parentY   = (minChildY + maxChildY) / 2.0;

                // Make sure this Y doesn't collide with already-placed nodes in same column
                int col = depth[node];
                double minY = nextY.ContainsKey(col) ? nextY[col] : startY;
                parentY = Math.Max(parentY, minY);

                assignedY[node] = parentY;
                nextY[col] = parentY + nodeHeight * 1.1;
            }
            else
            {
                // Leaf (or children not yet known): use nextY for this column
                int col = depth[node];
                double y2 = nextY.ContainsKey(col) ? nextY[col] : startY;
                assignedY[node] = y2;
                nextY[col] = y2 + nodeHeight * 1.1;
            }

            visiting.Remove(node);
        }

        // Process roots first, then any remaining nodes
        var visiting = new HashSet<Node>();
        foreach (var root in roots) AssignY(root, visiting);
        foreach (var node in nodes)  AssignY(node, visiting);

        // Apply positions
        foreach (var node in nodes)
        {
            node.X = columnCenterX[depth[node]];
            node.Y = assignedY.ContainsKey(node) ? assignedY[node] : startY;
        }

        return (nodes, edges);
    }

    private ImageBrush? CreateImageBrush(string? imagePath)
    {
        if (string.IsNullOrWhiteSpace(imagePath))
            return null;

        if (_imageBrushCache.TryGetValue(imagePath, out var cachedBrush))
            return cachedBrush;

        try
        {
            var brush = new ImageBrush
            {
                Source = new Bitmap(imagePath),
                Stretch = Stretch.UniformToFill,
                AlignmentX = AlignmentX.Center,
                AlignmentY = AlignmentY.Center
            };
            _imageBrushCache[imagePath] = brush;
            return brush;
        }
        catch
        {
            _imageBrushCache[imagePath] = null;
            return null;
        }
    }

    private static string? FindFirstLabelImagePath(
        LabelOutlineItem label,
        IReadOnlyDictionary<string, string> imageIndex)
    {
        foreach (var line in label.BodyLines)
        {
            var directPathMatch = ShowSceneQuotedPathRegex.Match(line);
            if (directPathMatch.Success)
            {
                var directPath = ExtractPath(directPathMatch);
                if (imageIndex.TryGetValue(NormalizeImageName(directPath), out var resolvedDirectPath))
                    return resolvedDirectPath;
            }

            var match = ShowSceneImageRegex.Match(line);
            if (!match.Success)
                continue;

            var imageName = TrimImageCommandName(match.Groups["name"].Value);
            while (!string.IsNullOrWhiteSpace(imageName))
            {
                if (imageIndex.TryGetValue(NormalizeImageName(imageName), out var imagePath))
                    return imagePath;

                var lastSpace = imageName.LastIndexOf(' ');
                imageName = lastSpace < 0 ? string.Empty : imageName[..lastSpace];
            }
        }

        return null;
    }

    private static Dictionary<string, string> BuildProjectImageIndex(string? projectPath)
    {
        var index = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(projectPath) || !Directory.Exists(projectPath))
            return index;

        foreach (var file in Directory.EnumerateFiles(projectPath, "*", SearchOption.AllDirectories)
                     .OrderBy(path => path, StringComparer.OrdinalIgnoreCase))
        {
            if (IsImageFile(file))
                AddImageFileAliases(index, projectPath, file);
        }

        foreach (var scriptFile in Directory.EnumerateFiles(projectPath, "*.rpy", SearchOption.AllDirectories)
                     .OrderBy(path => path, StringComparer.OrdinalIgnoreCase))
        {
            foreach (var line in File.ReadLines(scriptFile))
            {
                var match = ImageDefinitionRegex.Match(line);
                if (!match.Success)
                    continue;

                var imagePath = ResolveImagePath(projectPath, ExtractPath(match));
                if (imagePath is null)
                    continue;

                AddImageAlias(index, match.Groups["name"].Value, imagePath);
            }
        }

        return index;
    }

    private static void AddImageFileAliases(Dictionary<string, string> index, string projectPath, string file)
    {
        var fileName = Path.GetFileNameWithoutExtension(file);
        AddImageAlias(index, fileName, file);
        AddImageAlias(index, fileName.Replace('_', ' ').Replace('-', ' '), file);

        var relativePath = Path.GetRelativePath(projectPath, file).Replace('\\', '/');
        var relativeWithoutExtension = Path.ChangeExtension(relativePath, null)?.Replace('\\', '/');
        AddImageAlias(index, relativeWithoutExtension, file);

        foreach (var prefix in new[] { "game/images/", "images/", "game/" })
        {
            if (relativeWithoutExtension?.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) == true)
                AddImageAlias(index, relativeWithoutExtension[prefix.Length..], file);
        }
    }

    private static void AddImageAlias(Dictionary<string, string> index, string? imageName, string imagePath)
    {
        var normalized = NormalizeImageName(imageName);
        if (!string.IsNullOrWhiteSpace(normalized) && !index.ContainsKey(normalized))
            index[normalized] = imagePath;
    }

    private static string? ResolveImagePath(string projectPath, string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !IsImageFile(path))
            return null;

        var candidates = Path.IsPathRooted(path)
            ? new[] { path }
            : new[]
            {
                Path.Combine(projectPath, path),
                Path.Combine(projectPath, "game", path)
            };

        foreach (var candidate in candidates)
        {
            try
            {
                var fullPath = Path.GetFullPath(candidate);
                if (File.Exists(fullPath))
                    return fullPath;
            }
            catch
            {
            }
        }

        return null;
    }

    private static string ExtractPath(Match match)
    {
        if (match.Groups["path_dq"].Success)
            return match.Groups["path_dq"].Value;

        if (match.Groups["path_sq"].Success)
            return match.Groups["path_sq"].Value;

        return string.Empty;
    }

    private static string TrimImageCommandName(string value)
    {
        var tokens = value
            .Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .TakeWhile(token => !ImageCommandStopWords.Contains(token))
            .ToArray();

        return string.Join(' ', tokens);
    }

    private static string NormalizeImageName(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return string.Empty;

        var withoutExtension = IsImageFile(value) ? Path.ChangeExtension(value, null) ?? value : value;
        return withoutExtension
            .Replace('\\', '/')
            .Replace('/', ' ')
            .Replace('_', ' ')
            .Replace('-', ' ')
            .Trim()
            .ToLowerInvariant();
    }

    private static bool IsImageFile(string path)
    {
        var extension = Path.GetExtension(path);
        return extension.Equals(".png", StringComparison.OrdinalIgnoreCase)
            || extension.Equals(".jpg", StringComparison.OrdinalIgnoreCase)
            || extension.Equals(".jpeg", StringComparison.OrdinalIgnoreCase)
            || extension.Equals(".webp", StringComparison.OrdinalIgnoreCase)
            || extension.Equals(".bmp", StringComparison.OrdinalIgnoreCase)
            || extension.Equals(".gif", StringComparison.OrdinalIgnoreCase);
    }


    private static IBrush GetNodeBrush(string seed)
    {
        var palette = new[]
        {
            "#4C78A8",
            "#F58518",
            "#54A24B",
            "#E45756",
            "#72B7B2",
            "#B279A2",
            "#FF9DA6",
            "#9D755D"
        };

        var index = Math.Abs(seed.GetHashCode()) % palette.Length;
        return Brush.Parse(palette[index]);
    }
}
