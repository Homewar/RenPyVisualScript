using System;

namespace RenPyVisualScriptMVVM.Modules.GraphEditor.Models;

public sealed class GraphFileRegion
{
    public Guid DocumentId { get; set; } = Guid.NewGuid();
    public string Path { get; set; } = "";
    public double X { get; set; }
    public double Y { get; set; }
    public double Width { get; set; } = 360;
    public double Height { get; set; } = 200;
    public string Color { get; set; } = "#78ADEC";
    public bool Hidden { get; set; }
    [System.Text.Json.Serialization.JsonIgnore]
    public string? PendingRenameTo { get; set; }
    public bool PendingCreate { get; set; }
    public bool Missing { get; set; }
    [System.Text.Json.Serialization.JsonIgnore]
    public string? Diagnostic { get; set; }
}
