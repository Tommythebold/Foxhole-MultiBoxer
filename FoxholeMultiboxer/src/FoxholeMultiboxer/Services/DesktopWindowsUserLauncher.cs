using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Security;
using System.Security.Principal;
using Microsoft.Win32;
using FoxholeMultiboxer.Models;

namespace FoxholeMultiboxer.Services;
public sealed class DesktopWindowsUserLauncher
{
    public Process? Launch(AppConfiguration configuration, GameAccount account, bool launchGame,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("Desktop account launching requires Windows.");
        var currentSid = WindowsIdentity.GetCurrent().User?.Value
            ?? throw new InvalidOperationException("The current Windows user SID could not be determined.");
        if (string.IsNullOrWhiteSpace(account.WindowsUserSid) ||
            !string.Equals(account.WindowsUserSid, currentSid, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("The desktop account no longer matches the Windows user running Foxhole Multiboxer.");
        if (launchGame && FindOwnedProcess("War-Win64-Shipping", currentSid) is { } existingGame)
            return existingGame;

        var existingSteam = FindOwnedSteam(currentSid);
        var steamPath = existingSteam is null
            ? ResolveDefaultSteamPath(configuration.SteamPath)
            : NativeWindowsUserLauncher.GetProcessImagePath(existingSteam.Id) ?? ResolveDefaultSteamPath(configuration.SteamPath);
        if (!launchGame && existingSteam is not null) return existingSteam;
        existingSteam?.Dispose();
        if (!File.Exists(steamPath))
            throw new FileNotFoundException("The default Steam executable was not found. Open Steam normally or update the Steam path in Settings.", steamPath);

        var start = new ProcessStartInfo(steamPath)
        {
            UseShellExecute = false,
            WorkingDirectory = Path.GetDirectoryName(Path.GetFullPath(steamPath))!
        };
        foreach (var argument in SplitArguments(account.SteamArguments)) start.ArgumentList.Add(argument);
        if (configuration.StartSteamMinimized && !start.ArgumentList.Contains("-silent", StringComparer.OrdinalIgnoreCase))
            start.ArgumentList.Add("-silent");
        if (launchGame)
        {
            start.ArgumentList.Add("-applaunch");
            start.ArgumentList.Add("505460");
        }
        cancellationToken.ThrowIfCancellationRequested();
        return Process.Start(start) ?? throw new InvalidOperationException("Windows did not start the desktop Steam client.");
    }

    private static Process? FindOwnedSteam(string sid)
    {
        foreach (var process in Process.GetProcessesByName("steam"))
        {
            try
            {
                if (string.Equals(WindowDiscovery.GetProcessOwnerSid((uint)process.Id), sid, StringComparison.OrdinalIgnoreCase) &&
                    NativeWindowsUserLauncher.GetProcessImagePath(process.Id) is { } path &&
                    Path.GetFileName(path).Equals("steam.exe", StringComparison.OrdinalIgnoreCase)) return process;
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or Win32Exception or IOException) { }
            process.Dispose();
        }
        return null;
    }

    private static string ResolveDefaultSteamPath(string configuredPath)
    {
        var candidates = new List<string>();
        try
        {
            using var steamKey = Registry.CurrentUser.OpenSubKey(@"Software\Valve\Steam");
            if (steamKey?.GetValue("SteamPath") is string steamRoot && !string.IsNullOrWhiteSpace(steamRoot))
                candidates.Add(Path.Combine(steamRoot, "steam.exe"));
        }
        catch (SecurityException) { }

        foreach (var appPathsKey in new[]
        {
            @"Software\Microsoft\Windows\CurrentVersion\App Paths\steam.exe",
            @"Software\WOW6432Node\Microsoft\Windows\CurrentVersion\App Paths\steam.exe"
        })
        {
            try
            {
                using var key = Registry.LocalMachine.OpenSubKey(appPathsKey);
                if (key?.GetValue(null) is string appPath && !string.IsNullOrWhiteSpace(appPath)) candidates.Add(appPath);
            }
            catch (SecurityException) { }
        }
        if (!string.IsNullOrWhiteSpace(configuredPath)) candidates.Add(configuredPath);

        return candidates.Select(candidate =>
        {
            try { return Path.GetFullPath(candidate); }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { return ""; }
        }).FirstOrDefault(candidate => candidate.Length > 0 && File.Exists(candidate)) ??
            Path.GetFullPath(string.IsNullOrWhiteSpace(configuredPath) ? "steam.exe" : configuredPath);
    }

    private static Process? FindOwnedProcess(string name, string sid)
    {
        foreach (var process in Process.GetProcessesByName(name))
        {
            try
            {
                if (string.Equals(WindowDiscovery.GetProcessOwnerSid((uint)process.Id), sid, StringComparison.OrdinalIgnoreCase)) return process;
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or Win32Exception) { }
            process.Dispose();
        }
        return null;
    }

    private static IEnumerable<string> SplitArguments(string value)
    {
        var result = new List<string>();
        var current = new System.Text.StringBuilder();
        var quoted = false;
        foreach (var character in value)
        {
            if (character == '"') { quoted = !quoted; continue; }
            if (char.IsWhiteSpace(character) && !quoted)
            {
                if (current.Length > 0) { result.Add(current.ToString()); current.Clear(); }
                continue;
            }
            current.Append(character);
        }
        if (quoted) throw new InvalidOperationException("Steam arguments contain an unclosed quote.");
        if (current.Length > 0) result.Add(current.ToString());
        return result;
    }
}
