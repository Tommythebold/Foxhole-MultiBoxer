using System.Runtime.InteropServices;

namespace FoxholeMultiboxer.Services;

public sealed record PhysicalDiskMetrics(double? ReadBytesPerSecond, double? WriteBytesPerSecond);
public sealed class PhysicalDiskMetricsService : IDisposable
{
    private const uint PdhSuccess = 0;
    private const uint PdhFormatDouble = 0x00000200;
    private const uint PdhValidData = 0;
    private const uint PdhNewData = 1;
    private const string ReadPath = @"\PhysicalDisk(_Total)\Disk Read Bytes/sec";
    private const string WritePath = @"\PhysicalDisk(_Total)\Disk Write Bytes/sec";

    private nint _query;
    private nint _read;
    private nint _write;
    private bool _attempted;

    public PhysicalDiskMetrics Sample()
    {
        if (!OperatingSystem.IsWindows()) return new(null, null);
        if (_query == 0 && !_attempted && !Initialize()) return new(null, null);
        if (_query == 0 || PdhCollectQueryData(_query) != PdhSuccess) return new(null, null);
        return new(ReadValue(_read), ReadValue(_write));
    }

    private bool Initialize()
    {
        _attempted = true;
        if (PdhOpenQuery(null, 0, out _query) != PdhSuccess) { _query = 0; return false; }
        _read = AddCounter(ReadPath);
        _write = AddCounter(WritePath);
        if (_read != 0 || _write != 0) return true;
        _ = PdhCloseQuery(_query);
        _query = 0;
        return false;
    }

    private nint AddCounter(string path) => PdhAddEnglishCounter(_query, path, 0, out var counter) == PdhSuccess ? counter : 0;

    private static double? ReadValue(nint counter)
    {
        if (counter == 0 || PdhGetFormattedCounterValue(counter, PdhFormatDouble, 0, out var value) != PdhSuccess)
            return null;
        if (value.Status is not (PdhValidData or PdhNewData) || !double.IsFinite(value.DoubleValue) || value.DoubleValue < 0)
            return null;
        return value.DoubleValue;
    }

    public void Dispose()
    {
        if (_query != 0) _ = PdhCloseQuery(_query);
        _query = 0;
        _read = 0;
        _write = 0;
    }

    [StructLayout(LayoutKind.Explicit, Size = 16)]
    private struct FormattedCounterValue
    {
        [FieldOffset(0)] public uint Status;
        [FieldOffset(8)] public double DoubleValue;
    }

    [DllImport("pdh.dll", EntryPoint = "PdhOpenQueryW", CharSet = CharSet.Unicode)] private static extern uint PdhOpenQuery(string? dataSource, nuint userData, out nint query);
    [DllImport("pdh.dll", EntryPoint = "PdhAddEnglishCounterW", CharSet = CharSet.Unicode)] private static extern uint PdhAddEnglishCounter(nint query, string counterPath, nuint userData, out nint counter);
    [DllImport("pdh.dll", EntryPoint = "PdhCollectQueryData")] private static extern uint PdhCollectQueryData(nint query);
    [DllImport("pdh.dll", EntryPoint = "PdhGetFormattedCounterValue")] private static extern uint PdhGetFormattedCounterValue(nint counter, uint format, nint counterType, out FormattedCounterValue value);
    [DllImport("pdh.dll", EntryPoint = "PdhCloseQuery")] private static extern uint PdhCloseQuery(nint query);
}
