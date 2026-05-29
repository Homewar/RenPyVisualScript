namespace RenPyVisualScriptMVVM.Modules.GraphEditor.Models
{
    public sealed class GraphNodePosition
    {
        public string NodeTitle { get; set; } = string.Empty;
        public double X { get; set; }
        public double Y { get; set; }
        public string LabelStatus { get; set; } = string.Empty;
    }
}
