using System;
using System.IO;
using System.Text.Json;
using RenPyVisualScriptMVVM.Modules.GraphEditor.Models;

namespace RenPyVisualScriptMVVM.Modules.GraphEditor.Services;

internal static class GraphViewStateStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };

    public static GraphViewState Load(string? projectPath)
    {
        var filePath = GetFilePath(projectPath);
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
            return new GraphViewState();

        try
        {
            var json = File.ReadAllText(filePath);
            return Deserialize(json);
        }
        catch (JsonException)
        {
            try
            {
                return Deserialize(File.ReadAllText(filePath + ".bak"));
            }
            catch (Exception error) when (error is IOException or JsonException)
            {
                return new GraphViewState();
            }
        }
    }

    private static GraphViewState Deserialize(string json)
    {
        var state = JsonSerializer.Deserialize<GraphViewState>(json, JsonOptions);
        if (state is null || state.Regions is null || state.NodePositions is null || state.Notes is null || state.Routes is null)
            throw new JsonException("Incomplete graph metadata.");
        return state;
    }

    public static void Save(string? projectPath, GraphViewState state)
    {
        var filePath = GetFilePath(projectPath);
        if (string.IsNullOrWhiteSpace(filePath))
            return;

        Directory.CreateDirectory(Path.GetDirectoryName(filePath)!);
        var json = JsonSerializer.Serialize(state, JsonOptions);
        var temporary = filePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temporary, json);
            if (File.Exists(filePath))
                File.Replace(temporary, filePath, filePath + ".bak");
            else
                File.Move(temporary, filePath);
        }
        finally
        {
            File.Delete(temporary);
        }
    }

    private static string? GetFilePath(string? projectPath)
    {
        if (string.IsNullOrWhiteSpace(projectPath))
            return null;

        return Path.Combine(projectPath, ".projectSettings", "graph-view-state.json");
    }
}
