using System.Diagnostics;
using System.Runtime.InteropServices;
using FoxholeMultiboxer.Models;

namespace FoxholeMultiboxer.Services;

public sealed record ProcessMetricsSnapshot(IReadOnlyList<ProcessMetric> Processes, double? GpuDedicatedMemoryBytes, double? GpuSharedMemoryBytes, double? PhysicalDiskReadBytesPerSecond, double? PhysicalDiskWriteBytesPerSecond);
public sealed class ProcessMetricsService : IDisposable
{
    private readonly Dictionary<int, (TimeSpan Cpu, ulong? ReadBytes, ulong? WriteBytes, DateTime SampledAt)> _previous = [];
    private readonly string[] _processNames = ["War-Win64-Shipping", "Foxhole", "steam", "FoxholeMultiboxer"];
    private readonly GpuPerformanceCounterService _gpu = new();
    private readonly PhysicalDiskMetricsService _disk = new();

    public ProcessMetricsSnapshot Sample()
    {
        var now = DateTime.UtcNow;
        var gpu = _gpu.Sample();
        var disk = _disk.Sample();
        var active = new HashSet<int>();
        var metrics = new List<ProcessMetric>();
        foreach (var processName in _processNames)
        {
            Process[] processes;
            try { processes = Process.GetProcessesByName(processName); }
            catch { continue; }
            foreach (var process in processes)
            {
                using (process)
                {
                    try
                    {
                        process.Refresh();
                        var pid = process.Id;
                        var cpu = process.TotalProcessorTime;
                        var io = TryGetIoCounters(pid);
                        double? cpuPercent = null;
                        double? readRate = null;
                        double? writeRate = null;
                        if (_previous.TryGetValue(pid, out var previous))
                        {
                            var elapsed = now - previous.SampledAt;
                            if (elapsed.TotalMilliseconds > 0)
                            {
                                cpuPercent = Math.Clamp(100d * (cpu - previous.Cpu).TotalMilliseconds / (elapsed.TotalMilliseconds * Environment.ProcessorCount), 0d, 100d);
                                if (io is not null && previous.ReadBytes is ulong priorRead && previous.WriteBytes is ulong priorWrite)
                                {
                                    readRate = BytesPerSecond(io.Value.ReadBytes, priorRead, elapsed);
                                    writeRate = BytesPerSecond(io.Value.WriteBytes, priorWrite, elapsed);
                                }
                            }
                        }
                        _previous[pid] = (cpu, io?.ReadBytes, io?.WriteBytes, now);
                        active.Add(pid);
                        double? gpuBusy = gpu.ProcessBusyPercent.TryGetValue(pid, out var busy) ? busy : null;
                        metrics.Add(new ProcessMetric(process.ProcessName, pid, cpuPercent, process.WorkingSet64, process.PrivateMemorySize64, process.Threads.Count, gpuBusy, readRate, writeRate, now));
                    }
                    catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException) { }
                }
            }
        }
        foreach (var pid in _previous.Keys.Where(pid => !active.Contains(pid)).ToArray()) _previous.Remove(pid);
        return new ProcessMetricsSnapshot(
            metrics.OrderByDescending(metric => metric.ProcessName.Contains("War-Win64-Shipping", StringComparison.OrdinalIgnoreCase)).ThenBy(metric => metric.ProcessId).ToArray(),
            gpu.DedicatedMemoryBytes,
            gpu.SharedMemoryBytes,
            disk.ReadBytesPerSecond,
            disk.WriteBytesPerSecond);
    }

    internal static double? BytesPerSecond(ulong current, ulong previous, TimeSpan elapsed)
    {
        if (current < previous || elapsed <= TimeSpan.Zero) return null;
        return (current - previous) / elapsed.TotalSeconds;
    }

    private static (ulong ReadBytes, ulong WriteBytes)? TryGetIoCounters(int processId)
    {
        var handle = OpenProcess(0x0400, false, (uint)processId);
        if (handle == 0) return null;
        try
        {
            if (!GetProcessIoCounters(handle, out var counters)) return null;
            return (counters.ReadTransferCount, counters.WriteTransferCount);
        }
        finally { _ = CloseHandle(handle); }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IoCounters
    {
        public ulong ReadOperationCount;
        public ulong WriteOperationCount;
        public ulong OtherOperationCount;
        public ulong ReadTransferCount;
        public ulong WriteTransferCount;
        public ulong OtherTransferCount;
    }

    public void Dispose()
    {
        _gpu.Dispose();
        _disk.Dispose();
    }

    [DllImport("kernel32.dll", SetLastError = true)] private static extern nint OpenProcess(uint desiredAccess, bool inheritHandle, uint processId);
    [DllImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool GetProcessIoCounters(nint process, out IoCounters counters);
    [DllImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool CloseHandle(nint handle);
}
