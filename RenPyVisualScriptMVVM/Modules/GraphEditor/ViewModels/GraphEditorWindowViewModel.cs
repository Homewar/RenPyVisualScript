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

    public bool AutoLayoutNewGraphs { get; set; } = true;
    public string Title { get; private set; } = "Graph Editor";
    public string? ProjectPath { get; private set; }
    public ProjectStructureSnapshot? Snapshot => _snapshot;
    public event Action<IReadOnlyCollection<string>>? GraphSaved;
    public event Action<IReadOnlyCollection<string>>? ExternalDocumentsChanged;
    public event Action? SnapshotRefreshed;
    public Func<string, bool>? IsDocumentDirty { get; set; }
    public Func<bool>? HasPendingGraphChanges { get; set; }
    public Action? Closed { get; set; }
    public Action? CloseRequested { get; set; }
    public Action<string, string>? DocumentRenamed { get; set; }
    public ProjectStructureSnapshot? PreviousSnapshot { get; private set; }
    private readonly System.Threading.SemaphoreSlim _refreshGate = new(1);
    private long _refreshVersion;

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

    public async Task RefreshSnapshotFromProjectAsync()
    {
        if (string.IsNullOrWhiteSpace(ProjectPath))
            return;

        var revision = ++_refreshVersion;
        var path = ProjectPath;
        await _refreshGate.WaitAsync();
        try
        {
            if (path != ProjectPath || revision != _refreshVersion)
                return;
            var snapshot = await Task.Run(() => new RenPyStructureReader().Read(path));
            if (path != ProjectPath || revision != _refreshVersion || HasPendingGraphChanges?.Invoke() == true)
                return;
            if (_snapshot is not null &&
                _snapshot.Documents.Select(document => (document.Path, document.Hash))
                    .SequenceEqual(snapshot.Documents.Select(document => (document.Path, document.Hash))))
                return;
            PreviousSnapshot = _snapshot;
            LoadSnapshot(snapshot, _projectName, path);
            SnapshotRefreshed?.Invoke();
        }
        finally
        {
            _refreshGate.Release();
        }
    }

    public void Detach()
    {
        _refreshVersion++;
        CloseRequested = null;
        HasPendingGraphChanges = null;
    }

    public void ReloadSnapshot(ProjectStructureSnapshot snapshot) => LoadSnapshot(snapshot, _projectName, ProjectPath);

    public void NotifyExternalDocumentsChanged(IReadOnlyCollection<string> paths) => ExternalDocumentsChanged?.Invoke(paths);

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

        var nodeByLabel = new Dictionary<string, Node>(StringComparer.Ordinal);
        var ambiguous = orderedLabels.GroupBy(label => label.Name, StringComparer.Ordinal)
            .Where(group => group.Count() > 1).Select(group => group.Key).ToHashSet(StringComparer.Ordinal);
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
                OriginalName      = label.Name,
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
            if (!ambiguous.Contains(label.Name))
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
            edges.Add(new Edge(sourceNode, targetNode) { SourceLink = link });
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
                ConnectorKey = $"screen:{group.Key}",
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
                ConnectorKey = $"menu:{group.Key.Source}:{group.Key.MenuName}",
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
                    edges.Add(new Edge(connectorNode, targetNode)
                    {
                        SourceLink = group.First(link => link.Target == targetNode.OriginalName)
                    });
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
