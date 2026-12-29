using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace FoxholeMultiboxer.Services;

public sealed record StorageAnalysis(string RootPath, long AllocatedBytes, int FilesMeasured, int ReparsePointsSkipped, int DuplicateHardLinksSkipped, int Errors);
public sealed record StorageScanProgress(string Label, string CurrentPath, long FilesMeasured, long AllocatedBytes);
public static class StorageAnalyzer
{
    public static StorageAnalysis Analyze(string rootPath) => Analyze(rootPath, []);

    internal static StorageAnalysis Analyze(
        string rootPath,
        HashSet<(uint Volume, uint High, uint Low)> identities,
        IProgress<StorageScanProgress>? progress = null,
        string label = "Folder",
        CancellationToken cancellationToken = default)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("Allocated storage measurement requires Windows.");
        var root = Path.GetFullPath(rootPath);
        if (!Directory.Exists(root)) throw new DirectoryNotFoundException($"Storage path does not exist: {root}");
        if ((File.GetAttributes(root) & FileAttributes.ReparsePoint) != 0)
            return new StorageAnalysis(root, 0, 0, 1, 0, 0);
        long bytes = 0;
        var files = 0; var reparse = 0; var hardlinks = 0; var errors = 0;
        var pending = new Stack<string>(); pending.Push(root);
        var lastReport = Stopwatch.StartNew();
        while (pending.TryPop(out var directory))
        {
            cancellationToken.ThrowIfCancellationRequested();
            progress?.Report(new(label, directory, files, bytes));
            IEnumerable<string> entries;
            try { entries = Directory.EnumerateFileSystemEntries(directory).ToArray(); }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException) { errors++; continue; }
            foreach (var entry in entries)
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    var attributes = File.GetAttributes(entry);
                    if ((attributes & FileAttributes.ReparsePoint) != 0) { reparse++; continue; }
                    if ((attributes & FileAttributes.Directory) != 0) { pending.Push(entry); continue; }
                    using var handle = File.OpenHandle(entry, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                    if (!GetFileInformationByHandle(handle, out var identity)) throw new Win32Exception(Marshal.GetLastWin32Error());
                    if (!identities.Add((identity.VolumeSerialNumber, identity.FileIndexHigh, identity.FileIndexLow))) { hardlinks++; continue; }
                    Marshal.SetLastPInvokeError(0);
                    var low = GetCompressedFileSize(entry, out var high);
                    var error = Marshal.GetLastWin32Error();
                    if (low == uint.MaxValue && error != 0) throw new Win32Exception(error);
                    bytes = checked(bytes + (((long)high << 32) | low));
                    files++;
                    if (lastReport.ElapsedMilliseconds >= 350)
                    {
                        progress?.Report(new(label, entry, files, bytes));
                        lastReport.Restart();
                    }
                }
                catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or Win32Exception or OverflowException or ArgumentException) { errors++; }
            }
        }
        return new StorageAnalysis(root, bytes, files, reparse, hardlinks, errors);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ByHandleInformation
    {
        public uint FileAttributes;
        public uint CreationTimeLow, CreationTimeHigh, LastAccessTimeLow, LastAccessTimeHigh, LastWriteTimeLow, LastWriteTimeHigh;
        public uint VolumeSerialNumber, FileSizeHigh, FileSizeLow, NumberOfLinks, FileIndexHigh, FileIndexLow;
    }

    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool GetFileInformationByHandle(SafeFileHandle file, out ByHandleInformation information);
    [DllImport("kernel32.dll", EntryPoint = "GetCompressedFileSizeW", CharSet = CharSet.Unicode, SetLastError = true)] private static extern uint GetCompressedFileSize(string fileName, out uint fileSizeHigh);
}
