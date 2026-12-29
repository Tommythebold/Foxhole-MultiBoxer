namespace FoxholeMultiboxer.Models;

public sealed class PreviewLayoutPreset
{
    public string Name { get; set; } = "";
    public int Opacity { get; set; } = 230;
    public int TextOpacity { get; set; } = 255;
    public string MonitorDevice { get; set; } = "";
    public int Width { get; set; } = 360;
    public bool Horizontal { get; set; } = true;
    public bool Snap { get; set; } = true;
    public bool MoveTogether { get; set; } = true;
    public bool ResizeTogether { get; set; } = true;
    public List<NormalizedPreviewBounds> Slots { get; set; } = [];
}

public sealed class NormalizedPreviewBounds
{
    public double X { get; set; }
    public double Y { get; set; }
    public double Width { get; set; } = 1d / 3d;
    public double Height { get; set; } = 0.32;
    public int? Opacity { get; set; }
    public bool Enabled { get; set; } = true;
}
