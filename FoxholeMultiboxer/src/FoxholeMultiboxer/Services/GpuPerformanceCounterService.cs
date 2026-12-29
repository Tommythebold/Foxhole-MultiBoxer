using System.Globalization;
using System.Runtime.InteropServices;

namespace FoxholeMultiboxer.Services;

public sealed record GpuPerformanceSnapshot(IReadOnlyDictionary<int, double> ProcessBusyPercent, double? DedicatedMemoryBytes, double? SharedMemoryBytes);
public sealed class GpuPerformanceCounterService : IDisposable
{
    private const uint PdhSuccess = 0;
    private const uint PdhMoreData = 0x800007D2;
    private const uint PdhFormatDouble = 0x00000200;
    private const string EngineCounter = @"\GPU Engine(*)\Utilization Percentage";
    private const string DedicatedCounter = @"\GPU Adapter Memory(*)\Dedicated Usage";
    private const string SharedCounter = @"\GPU Adapter Memory(*)\Shared Usage";
    private nint _query;
    private nint _engine;
    private nint _dedicated;
    private nint _shared;
    private bool _attempted;

    public GpuPerformanceSnapshot Sample()
    {
        if (!OperatingSystem.IsWindows()) return Empty();
        if (_query == 0 && !_attempted && !Initialize()) return Empty();
        if (_query == 0 || PdhCollectQueryData(_query) != PdhSuccess) return Empty();

        var processes = new Dictionary<int, double>();
        foreach (var item in ReadArray(_engine))
        {
            if (!TryParseProcessId(item.Name, out var processId) || !double.IsFinite(item.Value) || item.Value < 0) continue;
            if (!processes.TryGetValue(processId, out var previous) || item.Value > previous)
                processes[processId] = Math.Clamp(item.Value, 0, 100);
        }
        var dedicated = SumCounter(_dedicated);
        var shared = SumCounter(_shared);
        return new GpuPerformanceSnapshot(processes, dedicated, shared);
    }

    internal static bool TryParseProcessId(string instanceName, out int processId)
    {
        processId = 0;
        var marker = instanceName.IndexOf("pid_", StringComparison.OrdinalIgnoreCase);
        if (marker < 0) return false;
        var start = marker + 4;
        var end = instanceName.IndexOf('_', start);
        if (end < 0) end = instanceName.Length;
        return int.TryParse(instanceName.AsSpan(start, end - start), NumberStyles.None, CultureInfo.InvariantCulture, out processId) && processId > 0;
    }

    private bool Initialize()
    {
        _attempted = true;
        if (PdhOpenQuery(null, 0, out _query) != PdhSuccess) { _query = 0; return false; }
        _engine = AddCounter(EngineCounter);
        _dedicated = AddCounter(DedicatedCounter);
        _shared = AddCounter(SharedCounter);
        if (_engine != 0 || _dedicated != 0 || _shared != 0) return true;
        _ = PdhCloseQuery(_query);
        _query = 0;
        return false;
    }

    private nint AddCounter(string path) => PdhAddEnglishCounter(_query, path, 0, out var counter) == PdhSuccess ? counter : 0;

    private static IReadOnlyList<(string Name, double Value)> ReadArray(nint counter)
    {
        if (counter == 0) return [];
        uint bytes = 0, count = 0;
        var status = PdhGetFormattedCounterArray(counter, PdhFormatDouble, ref bytes, ref count, 0);
        if (status != PdhMoreData || bytes == 0) return [];
        var buffer = Marshal.AllocHGlobal(checked((int)bytes));
        try
        {
            status = PdhGetFormattedCounterArray(counter, PdhFormatDouble, ref bytes, ref count, buffer);
            if (status != PdhSuccess) return [];
            var itemSize = Marshal.SizeOf<FormattedCounterItem>();
            var results = new List<(string Name, double Value)>((int)count);
            for (var index = 0; index < count; index++)
            {
                var item = Marshal.PtrToStructure<FormattedCounterItem>(IntPtr.Add(buffer, checked((int)index * itemSize)));
                if (item.Name == 0 || item.Value.Status > 1) continue;
                var name = Marshal.PtrToStringUni(item.Name);
                if (!string.IsNullOrWhiteSpace(name)) results.Add((name, item.Value.DoubleValue));
            }
            return results;
        }
        finally { Marshal.FreeHGlobal(buffer); }
    }

    private static double? SumCounter(nint counter)
    {
        if (counter == 0) return null;
        var items = ReadArray(counter);
        if (items.Count == 0) return null;
        var total = items.Where(item => double.IsFinite(item.Value) && item.Value > 0).Sum(item => item.Value);
        return Math.Clamp(total, 0, long.MaxValue);
    }

    private static GpuPerformanceSnapshot Empty() => new(new Dictionary<int, double>(), null, null);

    public void Dispose()
    {
        if (_query != 0) _ = PdhCloseQuery(_query);
        _query = 0; _engine = 0; _dedicated = 0; _shared = 0;
    }

    [StructLayout(LayoutKind.Explicit, Size = 16)]
    private struct FormattedCounterValue
    {
        [FieldOffset(0)] public uint Status;
        [FieldOffset(8)] public double DoubleValue;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FormattedCounterItem
    {
        public nint Name;
        public FormattedCounterValue Value;
    }

    [DllImport("pdh.dll", EntryPoint = "PdhOpenQueryW", CharSet = CharSet.Unicode)] private static extern uint PdhOpenQuery(string? dataSource, nuint userData, out nint query);
    [DllImport("pdh.dll", EntryPoint = "PdhAddEnglishCounterW", CharSet = CharSet.Unicode)] private static extern uint PdhAddEnglishCounter(nint query, string counterPath, nuint userData, out nint counter);
    [DllImport("pdh.dll", EntryPoint = "PdhCollectQueryData")] private static extern uint PdhCollectQueryData(nint query);
    [DllImport("pdh.dll", EntryPoint = "PdhGetFormattedCounterArrayW", CharSet = CharSet.Unicode)] private static extern uint PdhGetFormattedCounterArray(nint counter, uint format, ref uint bufferSize, ref uint itemCount, nint items);
    [DllImport("pdh.dll", EntryPoint = "PdhCloseQuery")] private static extern uint PdhCloseQuery(nint query);
}
