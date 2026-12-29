using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;

namespace FoxholeMultiboxer.Services;

internal sealed record PreviousManagerCleanupResult(int CloseRequests, int ForceStopped, int Remaining);
internal static class PreviousManagerInstanceCloser
{
    private const uint WmClose = 0x0010;
    private const uint ProcessQueryLimitedInformation = 0x1000;
    private const int ProcessCommandLineInformation = 60;

    public static async Task<PreviousManagerCleanupResult> CloseOlderInstancesAsync()
    {
        var current = Process.GetCurrentProcess();
        var currentPath = Path.GetFullPath(Environment.ProcessPath ?? current.MainModule?.FileName
            ?? throw new InvalidOperationException("Foxhole Multiboxer could not determine its executable path."));
        if (!Path.GetFileName(currentPath).Equals("FoxholeMultiboxer.exe", StringComparison.OrdinalIgnoreCase))
            return new(0, 0, 0);
        var currentSid = WindowsIdentity.GetCurrent().User?.Value
            ?? throw new InvalidOperationException("Foxhole Multiboxer could not determine the current Windows user SID.");
        var currentSession = current.SessionId;
        var candidates = GetOlderManagerProcesses(current.Id, currentSid, currentSession, currentPath);

        var closeRequests = 0;
        foreach (var candidate in candidates)
        {
            try
            {
                using var process = Process.GetProcessById(candidate);
                if (process.CloseMainWindow()) closeRequests++;
            }
            catch (InvalidOperationException) { }
            catch (ArgumentException) { }
            closeRequests += PostCloseToTopLevelWindows(candidate);
        }

        var deadline = DateTime.UtcNow.AddSeconds(8);
        while (DateTime.UtcNow < deadline && candidates.Any(IsRunning))
            await Task.Delay(200).ConfigureAwait(false);

        var forceStopped = 0;
        foreach (var candidateId in candidates.Where(IsRunning))
        {
            if (!IsVerifiedOlderInstance(candidateId, currentSid, currentSession, currentPath)) continue;
            try
            {
                using var process = Process.GetProcessById(candidateId);
                process.Kill();
                forceStopped++;
            }
            catch (ArgumentException) { }
            catch (InvalidOperationException) { }
            catch (System.ComponentModel.Win32Exception) { }
        }

        var forceDeadline = DateTime.UtcNow.AddSeconds(3);
        while (DateTime.UtcNow < forceDeadline && candidates.Any(IsRunning))
            await Task.Delay(150).ConfigureAwait(false);

        return new(closeRequests, forceStopped, candidates.Count(IsRunning));

        bool IsRunning(int processId)
        {
            try { using var process = Process.GetProcessById(processId); return !process.HasExited; }
            catch (ArgumentException) { return false; }
            catch (InvalidOperationException) { return false; }
            catch (System.ComponentModel.Win32Exception) { return true; }
        }
    }

    private static List<int> GetOlderManagerProcesses(int currentPid, string currentSid, int currentSession, string currentPath)
    {
        var candidates = new List<int>();
        foreach (var process in Process.GetProcessesByName(Path.GetFileNameWithoutExtension(currentPath)))
        {
            using (process)
            {
                if (process.Id == currentPid) continue;
                if (!IsVerifiedOlderInstance(process.Id, currentSid, currentSession, currentPath)) continue;
                candidates.Add(process.Id);
            }
        }
        return candidates;
    }

    private static bool IsVerifiedOlderInstance(int processId, string currentSid, int currentSession, string currentPath)
    {
        try
        {
            using var process = Process.GetProcessById(processId);
            if (process.HasExited || process.SessionId != currentSession) return false;
            if (!string.Equals(WindowDiscovery.GetProcessOwnerSid((uint)processId), currentSid, StringComparison.OrdinalIgnoreCase)) return false;
            var executablePath = GetProcessPath(process);
            if (executablePath is null || !string.Equals(executablePath, currentPath, StringComparison.OrdinalIgnoreCase)) return false;
            var commandLine = GetCommandLine(processId);
                if (commandLine is null || commandLine.Contains("--managed-user-helper", StringComparison.OrdinalIgnoreCase)) return false;
            return true;
        }
        catch (ArgumentException) { return false; }
        catch (InvalidOperationException) { return false; }
        catch (System.ComponentModel.Win32Exception) { return false; }
        catch (UnauthorizedAccessException) { return false; }
    }

    private static string? GetProcessPath(Process process)
    {
        try
        {
            var path = process.MainModule?.FileName;
            if (!string.IsNullOrWhiteSpace(path)) return Path.GetFullPath(path);
        }
        catch (System.ComponentModel.Win32Exception) { }
        catch (InvalidOperationException) { }

        var handle = OpenProcess(ProcessQueryLimitedInformation, false, (uint)process.Id);
        if (handle == 0) return null;
        try
        {
            var buffer = new StringBuilder(32768);
            uint length = (uint)buffer.Capacity;
            return QueryFullProcessImageName(handle, 0, buffer, ref length) ? Path.GetFullPath(buffer.ToString()) : null;
        }
        finally { _ = CloseHandle(handle); }
    }

    private static string? GetCommandLine(int processId)
    {
        var handle = OpenProcess(ProcessQueryLimitedInformation, false, (uint)processId);
        if (handle == 0) return null;
        var buffer = Marshal.AllocHGlobal(65536);
        try
        {
            var status = NtQueryInformationProcess(handle, ProcessCommandLineInformation, buffer, 65536, out _);
            if (status < 0) return null;
            var value = Marshal.PtrToStructure<UnicodeString>(buffer);
            if (value.Length == 0 || value.Buffer == 0 || value.Length > 65500 || !IsInside(value.Buffer, buffer, 65536)) return null;
            return Marshal.PtrToStringUni(value.Buffer, value.Length / sizeof(char));
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
            _ = CloseHandle(handle);
        }
    }

    private static bool IsInside(nint pointer, nint start, int length)
    {
        var address = pointer.ToInt64();
        var first = start.ToInt64();
        return address >= first && address + 2 <= first + length;
    }

    private static int PostCloseToTopLevelWindows(int processId)
    {
        var sent = 0;
        _ = EnumWindows(CloseWindowForProcess, 0);
        return sent;

        bool CloseWindowForProcess(nint window, nint data)
        {
            GetWindowThreadProcessId(window, out var ownerPid);
            if (ownerPid == (uint)processId && PostMessage(window, WmClose, 0, 0)) sent++;
            return true;
        }
    }

    private delegate bool EnumWindowsCallback(nint window, nint data);

    [StructLayout(LayoutKind.Sequential)]
    private struct UnicodeString
    {
        public ushort Length;
        public ushort MaximumLength;
        public nint Buffer;
    }

    [DllImport("kernel32.dll", SetLastError = true)] private static extern nint OpenProcess(uint desiredAccess, bool inheritHandle, uint processId);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool QueryFullProcessImageName(nint process, uint flags, StringBuilder imageName, ref uint size);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool CloseHandle(nint handle);
    [DllImport("ntdll.dll")] private static extern int NtQueryInformationProcess(nint process, int informationClass, nint information, int informationLength, out int returnLength);
    [DllImport("user32.dll")] private static extern bool EnumWindows(EnumWindowsCallback callback, nint data);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(nint window, out uint processId);
    [DllImport("user32.dll", SetLastError = true)] private static extern bool PostMessage(nint window, uint message, nint wParam, nint lParam);
}
