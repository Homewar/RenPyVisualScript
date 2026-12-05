using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using RenPyVisualScriptMVVM.Modules.Editors.Models;
using RenPyVisualScriptMVVM.Modules.Editors.Services;

namespace RenPyVisualScriptMVVM.Modules.GraphEditor.Services;

public sealed record GraphExportNode(string Name, string? OriginalName, string? SourcePath, int SourceLine, string? TargetPath, string? JumpTarget = null);
public sealed record LabelDeletion(string Path, int Line, string Name);
public sealed record ScriptRename(string SourcePath, string TargetPath);
public sealed record JumpRetarget(string Path, int Line, string OldTarget, string NewTarget);

public static class GraphRpyExporter
{
    private static readonly Regex NewLabel = new(@"^[\p{L}_][\p{L}\p{Nd}_]*$");
    private static readonly Regex ScopeSensitive = new(@"\blabel\s|\b(?:call|jump)\s+\.|\b(?:jump|call)\s+expression\b");

    private static readonly Regex LabelHeader = new(@"^\s*label\s+(?<name>[\p{L}_][\p{L}\p{Nd}_]*)\b");
    private static readonly Regex StaticTransfer = new(@"^\s*(?:jump|call)\s+(?<name>[\p{L}_][\p{L}\p{Nd}_]*)(?![\w.])");
    private static readonly Regex DynamicTransfer = new(@"\b(?:jump|call)\s+expression\b|\b(?:renpy\s*\.|Function\s*\(|(?:Jump|Call|Start)\s*\(\s*[^'])");
    private static readonly HashSet<string> ReservedEntryPoints = new(StringComparer.Ordinal)
        { "start", "quit", "after_load", "before_load", "splashscreen", "before_main_menu", "main_menu" };

    public static IReadOnlyList<ScriptPatch> Plan(string root, ProjectStructureSnapshot snapshot,
        IReadOnlyList<GraphExportNode> nodes, IEnumerable<string> pendingFiles, IReadOnlyList<LabelDeletion>? deletions = null,
        IReadOnlyList<ScriptRename>? renames = null, IReadOnlyList<JumpRetarget>? retargets = null)
    {
        var documents = snapshot.Documents.ToDictionary(d => d.Path, StringComparer.Ordinal);
        var changes = new Dictionary<string, List<(int Start, int End, string Text)>>(StringComparer.Ordinal);
        var names = documents.Values.SelectMany(d => d.Statements.Select(d.GetLabel))
            .OfType<string>().ToHashSet(StringComparer.Ordinal);

        ScriptDocument GetTarget(string path)
        {
            ScriptDocument.ResolvePath(root, path);
            if (documents.TryGetValue(path, out var document))
            {
                if (documents.Keys.Any(other => other != path && other.Equals(path, StringComparison.OrdinalIgnoreCase)))
                    throw new InvalidOperationException($"Non-portable path collision: {path}");
                return document;
            }
            throw new InvalidOperationException($"Unknown target document: {path}");
        }

        void Add(string path, int start, int end, string text)
        {
            if (!changes.TryGetValue(path, out var edits))
                changes.Add(path, edits = new());
            edits.Add((start, end, text));
        }

        foreach (var pending in pendingFiles)
        {
            ScriptDocument.ResolvePath(root, pending);
            if (documents.Keys.Any(path => path.Equals(pending, StringComparison.OrdinalIgnoreCase)))
                throw new InvalidOperationException($"Script path already exists: {pending}");
            documents.Add(pending, new ScriptDocument(pending, Array.Empty<byte>()));
            changes.Add(pending, new());
        }

        foreach (var deletion in deletions ?? Array.Empty<LabelDeletion>())
        {
            var document = GetTarget(deletion.Path);
            var removed = new GraphExportNode(deletion.Name, deletion.Name, deletion.Path, deletion.Line, null);
            if (IsProtectedLabel(deletion.Name))
                throw UnsafeMove(removed, "the label is an entry point");
            var (start, end) = GetMovableBlock(documents.Values, document, removed);
            var reference = new Regex($@"(?<![\w.]){Regex.Escape(deletion.Name)}(?![\w.])");
            foreach (var candidate in documents.Values)
            {
                var remaining = candidate == document ? candidate.Text.Remove(start, end - start) : candidate.Text;
                if (!candidate.HasCompleteLexing || reference.IsMatch(remaining) || candidate.Statements.Any(statement =>
                    Regex.IsMatch(statement.Code, @"\b(?:python|expression|Function)\b|\$|\b(?:Jump|Call|Start)\s*\(\s*[^']")))
                    throw UnsafeMove(removed, $"possible incoming reference in {candidate.Path}");
            }
            Add(document.Path, start, end, "");
        }

        foreach (var node in nodes)
        {
            if (node.SourcePath is null)
            {
                var destination = GetTarget(node.TargetPath ?? throw new InvalidOperationException($"Unassigned: {node.Name}"));
                if (!NewLabel.IsMatch(node.Name) || node.Name.StartsWith('_') || !names.Add(node.Name))
                    throw new InvalidOperationException($"Invalid or duplicate label: {node.Name}");
                var transfer = node.JumpTarget is null ? "return" : $"jump {node.JumpTarget}";
                if (node.JumpTarget is { } jump &&
                    (!NewLabel.IsMatch(jump) || nodes.Count(candidate => candidate.Name == jump) != 1))
                    throw new InvalidOperationException($"Ambiguous jump target: {node.Name} → {jump}");
                Append(destination, $"label {node.Name}:{destination.Newline}    {transfer}{destination.Newline}");
                continue;
            }

            if (node.Name != node.OriginalName)
            {
                var original = node.OriginalName ?? throw UnsafeMove(node, "original label is unknown");
                if (node.SourcePath != node.TargetPath || IsProtectedLabel(original) || IsProtectedLabel(node.Name) ||
                    !NewLabel.IsMatch(original) || !NewLabel.IsMatch(node.Name) || !names.Add(node.Name))
                    throw UnsafeMove(node, "protected label, conflicting name, or simultaneous move");
                PlanLabelRename(documents.Values, GetTarget(node.SourcePath), node, Add);
            }
            if (node.SourcePath == node.TargetPath)
                continue;

            var source = GetTarget(node.SourcePath);
            var target = GetTarget(node.TargetPath ?? throw new InvalidOperationException($"Unassigned: {node.Name}"));
            EnsureAppendSafe(target);
            var (start, finish) = GetMovableBlock(documents.Values, source, node);
            Add(source.Path, start, finish, "");
            Append(target, source.Text[start..finish]);
        }

        foreach (var retarget in retargets ?? Array.Empty<JumpRetarget>())
        {
            var document = GetTarget(retarget.Path);
            var statement = document.Statements.SingleOrDefault(item => item.Line == retarget.Line);
            if (statement is null || !document.HasCompleteLexing || !NewLabel.IsMatch(retarget.NewTarget) ||
                nodes.Count(node => node.Name == retarget.NewTarget) != 1 ||
                !statement.Code.StartsWith("jump ", StringComparison.Ordinal))
                throw new InvalidOperationException($"{retarget.Path}:{retarget.Line}: jump target cannot be verified.");
            var match = StaticTransfer.Match(document.Text[statement.Start..statement.End]);
            var target = match.Groups["name"];
            if (target.Value != retarget.OldTarget || target.Value == "expression")
                throw new InvalidOperationException($"{retarget.Path}:{retarget.Line}: expected a direct jump.");
            Add(document.Path, statement.Start + target.Index, statement.Start + target.Index + target.Length, retarget.NewTarget);
        }

        var patches = changes.Select(pair =>
        {
            var document = documents[pair.Key];
            var text = document.Text;
            var edits = pair.Value.Select((edit, order) => (edit, order)).OrderByDescending(item => item.edit.Start)
                .ThenByDescending(item => item.edit.End).ThenByDescending(item => item.order);
            var boundary = text.Length;
            foreach (var (edit, _) in edits)
            {
                if (edit.End > boundary)
                    throw new InvalidOperationException($"{document.Path}: overlapping operations. Save the changes separately.");
                text = text[..edit.Start] + edit.Text + text[edit.End..];
                boundary = edit.Start;
            }
            var content = document.Encode(text);
            if (!new ScriptDocument(document.Path, content).HasCompleteLexing)
                throw new InvalidOperationException($"Cannot verify script syntax: {document.Path}");
            return new ScriptPatch(document.Path, snapshot.Documents.Contains(document) ? document.Hash : null, content, document.Text, text);
        }).ToArray();

        var plan = patches.ToList();
        var destinationNames = documents.Keys.ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var rename in renames ?? Array.Empty<ScriptRename>())
        {
            var source = GetTarget(rename.SourcePath);
            var targetPath = ScriptDocument.ResolvePath(root, rename.TargetPath);
            if (!snapshot.Documents.Contains(source) || !destinationNames.Add(rename.TargetPath) ||
                File.Exists(targetPath) || Directory.Exists(targetPath))
                throw new InvalidOperationException($"Rename path collision: {rename.TargetPath}");
            if (File.Exists(Path.ChangeExtension(targetPath, ".rpyc")))
                throw new InvalidOperationException($"Compiled script already occupies the target: {rename.TargetPath}c");
            var updated = plan.Find(patch => patch.Path == source.Path);
            var bytes = updated?.Content ?? source.Encode(source.Text);
            var parsed = new ScriptDocument(rename.TargetPath, bytes);
            if (!parsed.HasCompleteLexing || !parsed.IsStoryFile || parsed.Statements.Any(statement =>
                (statement.Indent == 0 && parsed.GetLabel(statement) is null) ||
                Regex.IsMatch(statement.Code, @"^(?:init|define|default|translate|image|screen|style|transform)\b")))
                throw new InvalidOperationException($"{source.Path}: renaming a file with declarations or executable top-level code needs order analysis.");
            if (updated is not null)
                plan.Remove(updated);
            plan.Add(new ScriptPatch(rename.TargetPath, null, bytes, "", parsed.Text));
            plan.Add(new ScriptPatch(source.Path, source.Hash, Array.Empty<byte>(), source.Text, "", Delete: true));
        }
        return plan;

        void Append(ScriptDocument target, string block)
        {
            EnsureAppendSafe(target);
            Add(target.Path, target.Text.Length, target.Text.Length, target.Newline + target.Newline + block);
        }
    }

    private static bool IsProtectedLabel(string name) =>
        ReservedEntryPoints.Contains(name) || name.StartsWith('_') || name.EndsWith("_screen", StringComparison.Ordinal);

    private static void PlanLabelRename(IEnumerable<ScriptDocument> documents, ScriptDocument source,
        GraphExportNode node, Action<string, int, int, string> add)
    {
        var original = node.OriginalName!;
        var token = new Regex($@"(?<!\w){Regex.Escape(original)}(?!\w)");
        var declarationCount = documents.Sum(document => document.Statements.Count(statement => document.GetLabel(statement) == original));
        if (declarationCount != 1 || !source.Statements.Any(statement => statement.Line == node.SourceLine && statement.Indent == 0 && source.GetLabel(statement) == original))
            throw UnsafeMove(node, "ambiguous declaration");

        foreach (var document in documents)
        {
            if (!document.HasCompleteLexing)
                throw UnsafeMove(node, $"cannot verify references in {document.Path}");
            foreach (var statement in document.Statements)
            {
                if (DynamicTransfer.IsMatch(statement.Code))
                    throw UnsafeMove(node, $"{document.Path}:{statement.Line}: possible dynamic reference");
                var text = document.Text[statement.Start..statement.End];
                if (!token.IsMatch(text))
                    continue;
                var match = document == source && statement.Line == node.SourceLine
                    ? LabelHeader.Match(text)
                    : StaticTransfer.Match(text);
                var group = match.Groups["name"];
                if (group.Value != original || token.Matches(text).Count != 1 ||
                    (document == source && statement.Line == node.SourceLine &&
                        document.Statements.SkipWhile(item => item.Start <= statement.Start)
                            .Where(item => item.Indent == 0)
                            .TakeWhile(item => document.GetLabel(item) is not { } name || name.StartsWith('.'))
                            .Any(item => document.GetLabel(item)?.StartsWith('.') == true)))
                    throw UnsafeMove(node, $"{document.Path}:{statement.Line}: reference needs manual review");
                add(document.Path, statement.Start + group.Index, statement.Start + group.Index + group.Length, node.Name);
            }
        }
    }

    private static (int Start, int End) GetMovableBlock(IEnumerable<ScriptDocument> documents,
        ScriptDocument source, GraphExportNode node)
    {
        var top = source.Statements.Select((s, i) => (s, i)).Where(item => item.s.Indent == 0).ToList();
        var position = top.FindIndex(item => item.s.Line == node.SourceLine);
        if (position < 0 || !source.HasCompleteLexing || !source.IsStoryFile ||
            source.GetLabel(top[position].s) is not { } name || name != node.OriginalName || name.Contains('.') ||
            source.Statements.Count(s => source.GetLabel(s) == name) != 1 ||
            documents.Sum(d => d.Statements.Count(s => d.GetLabel(s) == name)) != 1)
            throw UnsafeMove(node, "ambiguous label or source range");

        var (header, first) = top[position];
        var end = position + 1 < top.Count ? top[position + 1].i : source.Statements.Count;
        var predecessor = top.Take(position).LastOrDefault(item => !IsNonRuntime(item.s));
        if (!source.EndsWithTransfer(first, end) ||
            (predecessor.s is not null && !source.EndsWithTransfer(predecessor.i,
                top.First(item => item.i > predecessor.i).i)))
            throw UnsafeMove(node, "moving this block may change implicit control flow");
        if (documents.Any(document => document.Statements.Any(statement =>
                document.GetLabel(statement)?.StartsWith(name + ".", StringComparison.Ordinal) == true))
            || (position + 1 < top.Count && source.GetLabel(top[position + 1].s)?.StartsWith('.') == true)
            || source.Statements.Skip(first + 1).Take(end - first - 1).Any(s => ScopeSensitive.IsMatch(s.Code)))
            throw UnsafeMove(node, "local labels or dynamic transfers require scope analysis");

        var finish = source.Statements[end - 1].End;
        var limit = position + 1 < top.Count ? top[position + 1].s.Start : source.Text.Length;
        foreach (Match trailing in Regex.Matches(source.Text[finish..limit], @"\G(?:[ \t]*\r?\n)*[ \t]+#[^\r\n]*(?:\r\n|\r|\n|$)"))
            finish += trailing.Length;
        return (header.Start, finish);
    }

    private static bool IsNonRuntime(ScriptStatement statement) =>
        Regex.IsMatch(statement.Code, @"^(?:define|default|image|screen|init|transform|style|translate)\b");

    private static void EnsureAppendSafe(ScriptDocument document)
    {
        var top = document.Statements.Select((s, i) => (s, i)).Where(item => item.s.Indent == 0).ToArray();
        var lastRuntime = top.LastOrDefault(item => !IsNonRuntime(item.s));
        if (!document.IsStoryFile || !document.HasCompleteLexing ||
            (lastRuntime.s is not null && !document.EndsWithTransfer(lastRuntime.i,
                top.FirstOrDefault(item => item.i > lastRuntime.i, (s: lastRuntime.s, i: document.Statements.Count)).i)))
            throw new InvalidOperationException($"{document.Path}: appending a label may change implicit control flow.");
    }

    private static InvalidOperationException UnsafeMove(GraphExportNode node, string reason) =>
        new($"{node.SourcePath}:{node.SourceLine}: cannot move {node.Name}: {reason}.");

    public static void Apply(string root, IReadOnlyList<ScriptPatch> patches, ProjectStructureSnapshot? baseline = null)
    {
        if (baseline is not null && patches.Count > 0)
        {
            var catalog = ScriptDocument.Enumerate(root).ToHashSet(StringComparer.Ordinal);
            if (!catalog.SetEquals(baseline.Documents.Select(document => document.Path)) ||
                baseline.Documents.Any(document => ScriptDocument.ComputeHash(
                    File.ReadAllBytes(ScriptDocument.ResolvePath(root, document.Path))) != document.Hash))
                throw new IOException("The project scripts changed during review. Reload the source before saving the graph.");
        }
        ScriptFileWriter.Apply(root, patches);
    }
}
