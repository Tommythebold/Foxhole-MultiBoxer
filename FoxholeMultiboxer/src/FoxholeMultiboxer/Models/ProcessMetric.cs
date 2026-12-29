namespace FoxholeMultiboxer.Models;

public sealed record ProcessMetric(string ProcessName, int ProcessId, double? CpuPercent, long WorkingSetBytes, long PrivateBytes, int ThreadCount, double? GpuBusyPercent, double? ReadIoBytesPerSecond, double? WriteIoBytesPerSecond, DateTime SampledAt)
{
    public string CpuDisplay => CpuPercent is double value ? $"{value:F1}%" : "Measuring…";
    public string WorkingSetDisplay => $"{WorkingSetBytes / 1024d / 1024d:N0} MB";
    public string PrivateDisplay => $"{PrivateBytes / 1024d / 1024d:N0} MB";
    public string GpuDisplay => GpuBusyPercent is double value ? $"{value:F1}%" : "Unavailable";
    public string ReadIoDisplay => ReadIoBytesPerSecond is double value ? $"{value / 1024d / 1024d:F2} MiB/s" : "Unavailable";
    public string WriteIoDisplay => WriteIoBytesPerSecond is double value ? $"{value / 1024d / 1024d:F2} MiB/s" : "Unavailable";
}
