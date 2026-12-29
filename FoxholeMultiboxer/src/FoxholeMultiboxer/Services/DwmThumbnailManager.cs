using System.Runtime.InteropServices;

namespace FoxholeMultiboxer.Services;
public sealed class DwmThumbnailManager(nint destinationWindow) : IDisposable
{
    private readonly Dictionary<nint, nint> _thumbnails = [];
    private readonly Dictionary<nint, double> _ratios = [];
    public IReadOnlyCollection<nint> Sources => _thumbnails.Keys;

    public bool Register(nint sourceWindow)
    {
        if (sourceWindow == 0 || _thumbnails.ContainsKey(sourceWindow)) return _thumbnails.ContainsKey(sourceWindow);
        var hr = DwmRegisterThumbnail(destinationWindow, sourceWindow, out var thumbnail);
        if (hr < 0 || thumbnail == 0) return false;
        _thumbnails[sourceWindow] = thumbnail;
        if (DwmQueryThumbnailSourceSize(thumbnail, out var size) >= 0 && size.Width > 0 && size.Height > 0)
            _ratios[sourceWindow] = size.Width / (double)size.Height;
        return true;
    }

    public double GetSourceAspectRatio(nint sourceWindow) =>
        _ratios.TryGetValue(sourceWindow, out var ratio) && double.IsFinite(ratio) && ratio > 0
            ? ratio : 16d / 9d;

    public bool Update(nint sourceWindow, NativeRect destination, byte opacity, bool visible = true)
    {
        if (!_thumbnails.TryGetValue(sourceWindow, out var thumbnail)) return false;
        var properties = new ThumbnailProperties
        {
            Flags = 0x01 | 0x04 | 0x08,
            Destination = destination,
            Opacity = opacity,
            Visible = visible,
            SourceClientAreaOnly = false
        };
        return DwmUpdateThumbnailProperties(thumbnail, ref properties) >= 0;
    }

    public void Unregister(nint sourceWindow)
    {
        _ratios.Remove(sourceWindow);
        if (_thumbnails.Remove(sourceWindow, out var thumbnail)) DwmUnregisterThumbnail(thumbnail);
    }

    public void Dispose()
    {
        foreach (var thumbnail in _thumbnails.Values) DwmUnregisterThumbnail(thumbnail);
        _thumbnails.Clear();
        _ratios.Clear();
    }

    [StructLayout(LayoutKind.Sequential)] public struct NativeRect { public int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential)] private struct ThumbnailProperties
    {
        public uint Flags;
        public NativeRect Destination;
        public NativeRect Source;
        public byte Opacity;
        [MarshalAs(UnmanagedType.Bool)] public bool Visible;
        [MarshalAs(UnmanagedType.Bool)] public bool SourceClientAreaOnly;
    }
    [StructLayout(LayoutKind.Sequential)] private struct NativeSize { public int Width, Height; }
    [DllImport("dwmapi.dll")] private static extern int DwmQueryThumbnailSourceSize(nint thumbnail, out NativeSize size);
    [DllImport("dwmapi.dll")] private static extern int DwmRegisterThumbnail(nint destination, nint source, out nint thumbnail);
    [DllImport("dwmapi.dll")] private static extern int DwmUpdateThumbnailProperties(nint thumbnail, ref ThumbnailProperties properties);
    [DllImport("dwmapi.dll")] private static extern int DwmUnregisterThumbnail(nint thumbnail);
}
