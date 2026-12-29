namespace FoxholeMultiboxer.Models;

public sealed class WindowLayoutPreset
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Name { get; set; } = "";
    public string MonitorDevice { get; set; } = "";
    public bool PreventOverlap { get; set; }
    public bool FillDisplay { get; set; }
    public List<NormalizedWindowBounds> Slots { get; set; } = [];
}

public sealed class NormalizedWindowBounds
{
    public double X { get; set; }
    public double Y { get; set; }
    public double Width { get; set; }
    public double Height { get; set; }
    public string MonitorDevice { get; set; } = "";
    public bool KeepAspect { get; set; }
    public double AspectRatio { get; set; }
}

public sealed record DisplayMonitor(int Index, string DeviceName, int Left, int Top, int Width, int Height)
{
    public string ShortLabel => $"{Index + 1} · {Width} × {Height}";
    public string Label => $"{Index + 1}: {DeviceName} ({Width} × {Height})";
    public override string ToString() => Label;
}
