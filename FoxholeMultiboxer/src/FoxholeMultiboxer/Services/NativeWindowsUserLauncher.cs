using System.Collections.Concurrent;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Security;
using System.Security.Principal;
using System.Text;
using System.Management;
using Microsoft.Win32;
using FoxholeMultiboxer.Models;

namespace FoxholeMultiboxer.Services;
public sealed class NativeWindowsUserLauncher
{
    private const uint LogonWithProfile = 0x00000001;
    private const uint CreateUnicodeEnvironment = 0x00000400;
    private const uint WmCommand = 0x0111;
    private const int IdOk = 1;
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> AccountLocks = new(StringComparer.OrdinalIgnoreCase);

    private readonly WindowsCredentialVault _credentials;
    private readonly Action<string, string>? _log;
    private readonly ManagedWindowsAccountService _managedWindowsAccounts;

    public NativeWindowsUserLauncher(WindowsCredentialVault? credentials = null, Action<string, string>? log = null,
        ManagedWindowsAccountService? managedWindowsAccounts = null)
    {
        _credentials = credentials ?? new WindowsCredentialVault();
        _log = log;
        _managedWindowsAccounts = managedWindowsAccounts ?? new ManagedWindowsAccountService();
    }

    public Process Launch(AppConfiguration configuration, GameAccount account, bool launchGame,
        CancellationToken cancellationToken = default)
    {
        var operationId = Guid.NewGuid().ToString("N")[..12];
        Log("Information", $"native_launch event=request_started operation={operationId} game={launchGame}");
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("Native Windows-user launching requires Windows.");

        try
        {
            var userSid = ResolveAndValidateAccount(account);
            Log("Information", $"native_launch event=account_validated operation={operationId}");
            if (configuration.Accounts.Count(candidate => candidate.Backend == LaunchBackend.NativeWindowsUser &&
                    candidate.Id != account.Id && SameAccount(candidate, userSid)) > 0)
                throw new InvalidOperationException("More than one MultiBoxer entry uses this Windows account. Assign a separate Windows user to each native Steam instance.");

            var gate = AccountLocks.GetOrAdd(userSid.Value, static _ => new SemaphoreSlim(1, 1));
            gate.Wait(cancellationToken);
            try
            {
                var result = LaunchLocked(configuration, account, userSid, launchGame, cancellationToken, operationId);
                Log("Information", $"native_launch event=request_completed operation={operationId} pid={result.Id}");
                return result;
            }
            finally { gate.Release(); }
        }
        catch (Exception ex)
        {
            var win32 = ex as Win32Exception ?? ex.InnerException as Win32Exception;
            var code = win32 is null ? string.Empty : $" nativeError={win32.NativeErrorCode}";
            Log("Error", $"native_launch event=request_failed operation={operationId} exception={ex.GetType().Name}{code}");
            throw;
        }
    }

    public void ExitAccountSteamClient(GameAccount account)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("Native Windows-user Steam shutdown requires Windows.");
        var userSid = ResolveAndValidateAccount(account);
        var steamRoot = NativeSteamInstanceService.InstanceDirectory(account.Id);
        var processes = FindAccountProcesses(userSid.Value, steamRoot);
        var clients = processes.Where(IsSteamClientProcess).ToArray();
        if (!clients.Any(process => process.ProcessName.Equals("steam", StringComparison.OrdinalIgnoreCase)))
        {
            foreach (var process in processes) process.Dispose();
            throw new InvalidOperationException("The selected account's private Steam process could not be verified.");
        }
        try
        {
            foreach (var process in clients)
            {
                try { if (!process.HasExited) process.Kill(); }
                catch (InvalidOperationException) { }
            }
        }
        finally { foreach (var process in processes) process.Dispose(); }

        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (DateTime.UtcNow < deadline)
        {
            var remaining = FindAccountProcesses(userSid.Value, steamRoot);
            var remainingClients = remaining.Where(IsSteamClientProcess).ToArray();
            foreach (var process in remaining) process.Dispose();
            if (remainingClients.Length == 0) return;
            Thread.Sleep(200);
        }
        throw new TimeoutException("The selected account's Steam client processes did not exit within 10 seconds.");
    }

    private static bool IsSteamClientProcess(Process process) =>
        process.ProcessName.Equals("steam", StringComparison.OrdinalIgnoreCase) ||
        process.ProcessName.Equals("steamwebhelper", StringComparison.OrdinalIgnoreCase) ||
        process.ProcessName.Equals("vulkandriverquery64", StringComparison.OrdinalIgnoreCase);

    private Process LaunchLocked(AppConfiguration configuration, GameAccount account, SecurityIdentifier userSid, bool launchGame,
        CancellationToken cancellationToken, string operationId, bool allowGameRetry = true)
    {
        if (string.IsNullOrWhiteSpace(account.WindowsUserName) || string.IsNullOrWhiteSpace(account.WindowsDomain))
            throw new InvalidOperationException("Set the Windows user name and domain or computer name for this account first.");
        if (!File.Exists(configuration.SteamPath))
            throw new FileNotFoundException("The configured Steam executable was not found.", configuration.SteamPath);

        var gamePath = Path.GetFullPath(configuration.FoxholePath);
        if (launchGame && !Path.GetFileName(gamePath).Equals("War-Win64-Shipping.exe", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Foxhole must be launched from its Win64 shipping executable, War-Win64-Shipping.exe. Update the Foxhole path in Settings.");
        if (launchGame && !File.Exists(gamePath))
            throw new FileNotFoundException("The configured Foxhole Win64 shipping executable was not found.", gamePath);

        if (_managedWindowsAccounts.IsRtssInstalled() && !configuration.NativeRtssFixCompleted)
            throw new InvalidOperationException("RTSS is installed and the required fix has not been run. Open Settings and click 'Run RTSS fix now' before launching native Steam.");

        var steamExe = NativeSteamInstanceService.EnsureInstance(configuration, account, userSid);
        Log("Information", $"native_launch event=steam_instance_ready operation={operationId}");
        var rtssProfileStamp = _managedWindowsAccounts.EnsureRtssSteamExclusionsAsync(cancellationToken)
            .GetAwaiter().GetResult();
        if (rtssProfileStamp is not null)
            Log("Information", $"native_launch event=rtss_exclusions_verified operation={operationId}");
        if (launchGame && FindAccountGameProcess(userSid.Value) is { } existingGame)
        {
            var existingGameId = existingGame.Id;
            var existingGameResponding = existingGame.Responding;
            existingGame.Dispose();
            Log("Information", $"native_launch event=existing_game_returned operation={operationId} pid={existingGameId} responding={existingGameResponding}");
            return Process.GetProcessById(existingGameId);
        }

        var currentSteam = FindSteamProcess(userSid.Value);

        var staleGameRequest = !launchGame && currentSteam is not null &&
            HasUnfulfilledGameLaunch(currentSteam.Id, userSid.Value);
        if (staleGameRequest)
            Log("Warning", $"native_launch event=stale_game_request_detected operation={operationId} steamPid={currentSteam!.Id}");

var unresponsiveSteamUi = currentSteam is not null &&
            (IsSteamUiUnresponsive(currentSteam) || SteamWindowManager.HasAccountUnresponsiveSteamUi(account));
        if (unresponsiveSteamUi)
            Log("Warning", $"native_launch event=unresponsive_steam_ui_detected operation={operationId} pid={currentSteam!.Id} recovery=clean_restart");

        var rtssRestartRequired = rtssProfileStamp is not null &&
            !NativeSteamInstanceService.HasCurrentRtssProfileStamp(account.Id, rtssProfileStamp);
        if (rtssRestartRequired && currentSteam is not null)
            Log("Information", $"native_launch event=rtss_profile_restart_required operation={operationId} pid={currentSteam.Id}");

TryDismissVulkanRuntimeDialog(steamExe, operationId);
        var needsCleanRestart = currentSteam is null ||
            !SamePath(GetProcessImagePath(currentSteam.Id), steamExe) || staleGameRequest || unresponsiveSteamUi || rtssRestartRequired;
        currentSteam?.Dispose();
        Log("Information", $"native_launch event=restart_decision operation={operationId} cleanRestart={needsCleanRestart} runningSteam={currentSteam is not null}");

        using var password = _credentials.Read(account);
        if (needsCleanRestart)
        {
            StopAccountSteamAndGame(userSid.Value, steamExe, cancellationToken, operationId);
            WaitForProfileUnload(userSid.Value, TimeSpan.FromSeconds(15), cancellationToken, operationId);
        }
        else if (!launchGame && FindSteamProcess(userSid.Value) is { } existing)
        {
            if (rtssProfileStamp is not null) NativeSteamInstanceService.SaveRtssProfileStamp(account.Id, rtssProfileStamp);
            Log("Information", $"native_launch event=existing_steam_returned operation={operationId} pid={existing.Id}");
            return existing;
        }

var connectionLog = Path.Combine(Path.GetDirectoryName(steamExe)!, "logs", "connection_log.txt");
        var connectionLogLength = launchGame && File.Exists(connectionLog) ? new FileInfo(connectionLog).Length : 0;
        var commandLine = new StringBuilder(BuildCommandLine(steamExe, account,
            launchGame: false, configuration.NativeSteamDisableGpu, configuration.NativeSteamDisableControllers,
            configuration.StartSteamMinimized));
        var startupInfo = new StartupInfo { Size = Marshal.SizeOf<StartupInfo>() };
        ProcessInformation processInfo = default;
        var passwordPointer = Marshal.SecureStringToGlobalAllocUnicode(password);
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            Log("Information", $"native_launch event=steam_process_create_started operation={operationId} game={launchGame}");
            if (needsCleanRestart && !CreateProcessWithLogonW(account.WindowsUserName, account.WindowsDomain, passwordPointer,
                    LogonWithProfile, steamExe, commandLine,
                    CreateUnicodeEnvironment, 0,
                    Path.GetDirectoryName(steamExe), ref startupInfo, out processInfo))
            {
                var error = Marshal.GetLastWin32Error();
                var message = new Win32Exception(error).Message;
                var hint = error switch
                {
                    5 => "Windows denied access while loading the account profile or starting its Steam instance. Verify that the account can access the shared Steam library.",
                    1314 => "The caller lacks a Windows privilege required for alternate-user process creation. Run MultiBoxer in a normal interactive Windows session.",
                    1326 => "Windows rejected the account name or password. Update the Windows account credentials in MultiBoxer.",
                    1327 => "Windows account restrictions prevented logon. Repair the managed account password and local account policy.",
                    1385 => "Windows policy does not grant this account local logon rights.",
                    _ => "No account or desktop permissions were changed."
                };
                throw new Win32Exception(error,
                    $"Windows could not start Steam as {account.WindowsDomain}\\{account.WindowsUserName} (error {error}: {message}). {hint}");
            }

            if (needsCleanRestart)
                WaitForSteamVulkanDialog(steamExe, launchGame ? TimeSpan.FromSeconds(12) : TimeSpan.FromSeconds(3), cancellationToken, operationId);

            if (needsCleanRestart)
                Log("Information", $"native_launch event=steam_process_created operation={operationId} pid={processInfo.ProcessId}");
            if (launchGame)
            {
                if (needsCleanRestart && !WaitForSteamLogin(connectionLog, connectionLogLength, steamExe, TimeSpan.FromSeconds(120), cancellationToken, operationId))
                {
                    if (allowGameRetry)
                    {
                        Log("Warning", $"native_launch event=steam_login_retry operation={operationId} attempt=2");
                        StopAccountSteamAndGame(userSid.Value, steamExe, cancellationToken, operationId);
                        WaitForProfileUnload(userSid.Value, TimeSpan.FromSeconds(15), cancellationToken, operationId);
                        return LaunchLocked(configuration, account, userSid, launchGame: true,
                            cancellationToken, operationId, allowGameRetry: false);
                    }
                    throw new TimeoutException("Steam did not finish signing in after two startup attempts. MultiBoxer recovered this account's Steam once; check for a sign-in or Steam update prompt, then retry Foxhole.");
                }

                if (needsCleanRestart)
                {
                    Log("Information", $"native_launch event=steam_login_ready operation={operationId}");
                }
                LaunchFoxholeExecutableAsAccount(gamePath, account, userSid.Value, passwordPointer, operationId);
            }
            if (launchGame && !WaitForAccountGameProcess(userSid.Value, TimeSpan.FromSeconds(180),
                    TimeSpan.FromSeconds(20), cancellationToken, operationId))
            {
                Log("Error", $"native_launch event=game_start_unverified operation={operationId} retry={allowGameRetry} recovery=clean_steam_restart");
                StopAccountSteamAndGame(userSid.Value, steamExe, cancellationToken, operationId);
                WaitForProfileUnload(userSid.Value, TimeSpan.FromSeconds(15), cancellationToken, operationId);
                if (allowGameRetry)
                {
                    Log("Warning", $"native_launch event=game_start_retry operation={operationId} attempt=2");
                    return LaunchLocked(configuration, account, userSid, launchGame: true,
                        cancellationToken, operationId, allowGameRetry: false);
                }
                using (var recoveredSteam = LaunchLocked(configuration, account, userSid, launchGame: false,
                           cancellationToken, operationId))
                    Log("Information", $"native_launch event=steam_recovery_completed operation={operationId} pid={recoveredSteam.Id}");
                throw new InvalidOperationException("Foxhole did not stay responsive after two launch attempts. MultiBoxer restarted this account's Steam and left it open; check the game account or try Foxhole again.");
            }

            var launchedSteam = FindSteamProcess(userSid.Value) ?? (processInfo.ProcessId != 0
                ? Process.GetProcessById(checked((int)processInfo.ProcessId))
                : throw new InvalidOperationException("The selected account's Steam client stopped while Foxhole was launching."));
            if (rtssProfileStamp is not null) NativeSteamInstanceService.SaveRtssProfileStamp(account.Id, rtssProfileStamp);
            return launchedSteam;
        }
        finally
        {
            Marshal.ZeroFreeGlobalAllocUnicode(passwordPointer);
            if (processInfo.ThreadHandle != 0) CloseHandle(processInfo.ThreadHandle);
            if (processInfo.ProcessHandle != 0) CloseHandle(processInfo.ProcessHandle);
        }
    }

    private static SecurityIdentifier ResolveAndValidateAccount(GameAccount account)
    {
        var sid = (SecurityIdentifier)new NTAccount(account.WindowsDomain, account.WindowsUserName)
            .Translate(typeof(SecurityIdentifier));
        var currentSid = WindowsIdentity.GetCurrent().User;
        if (account.IsMain || currentSid is not null && sid.Equals(currentSid) ||
            !string.IsNullOrWhiteSpace(account.WindowsUserSid) &&
            !sid.Value.Equals(account.WindowsUserSid, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("This native account resolves to the main Windows user or its saved SID has changed. Select the intended separate Windows account.");
        return sid;
    }

    private static bool SameAccount(GameAccount account, SecurityIdentifier sid)
    {
        try
        {
            var candidate = (SecurityIdentifier)new NTAccount(account.WindowsDomain, account.WindowsUserName)
                .Translate(typeof(SecurityIdentifier));
            return candidate.Equals(sid);
        }
        catch (IdentityNotMappedException) { return false; }
        catch (ArgumentException) { return false; }
    }

    private void StopAccountSteamAndGame(string userSid, string steamExe, CancellationToken cancellationToken, string operationId)
    {

var stopwatch = Stopwatch.StartNew();
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
        var steamRoot = Path.GetFullPath(Path.GetDirectoryName(steamExe)!);
        var found = FindAccountProcesses(userSid, steamRoot);
        Log("Information", $"native_launch event=process_stop_scan operation={operationId} matched={found.Count}");
        foreach (var process in found)
        {
            using (process)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var processId = process.Id;
                var processName = process.ProcessName;
                try
                {
                    if (!process.HasExited)
                    {
                        Log("Information", $"native_launch event=process_terminate_requested operation={operationId} process={processName} pid={processId}");
                        process.Kill();
                    }
                }
                catch (InvalidOperationException) { }
                catch (Win32Exception ex)
                {
                    throw new InvalidOperationException($"Windows could not stop {processName} (PID {processId}) for native account SID {userSid}: {ex.Message}", ex);
                }
                catch (UnauthorizedAccessException ex)
                {
                    throw new InvalidOperationException($"Windows denied access while stopping {processName} (PID {processId}) for native account SID {userSid}. Run MultiBoxer with permission to manage that account's processes. {ex.Message}", ex);
                }
            }
        }

        while (DateTime.UtcNow < deadline)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var remaining = FindAccountProcesses(userSid, steamRoot);
            if (remaining.Count == 0)
            {
                Log("Information", $"native_launch event=process_stop_completed operation={operationId} elapsedMs={stopwatch.ElapsedMilliseconds}");
                return;
            }
            foreach (var process in remaining) process.Dispose();
            Thread.Sleep(200);
        }

        var stillRunning = FindAccountProcesses(userSid, steamRoot);
        try
        {
            var names = string.Join(", ", stillRunning.Select(process => $"{process.ProcessName} (PID {process.Id})"));
            Log("Error", $"native_launch event=process_stop_timed_out operation={operationId} elapsedMs={stopwatch.ElapsedMilliseconds} remainingCount={stillRunning.Count} processes={string.Join("|", stillRunning.Select(process => $"{process.ProcessName}:{process.Id}"))}");
            throw new TimeoutException($"Windows did not stop these native-account processes within 10 seconds: {names}. Close them and retry.");
        }
        finally { foreach (var process in stillRunning) process.Dispose(); }
    }

    private static List<Process> FindAccountProcesses(string userSid, string steamRoot)
    {
        var matches = new List<Process>();
        var rootPrefix = Path.GetFullPath(steamRoot).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;

foreach (var name in new[] { "steam", "steamwebhelper", "vulkandriverquery64", "War-Win64-Shipping" })
        {
            foreach (var process in Process.GetProcessesByName(name))
            {
                try
                {
                    if (process.HasExited) { process.Dispose(); continue; }
                    var processId = process.Id;
                    var processName = process.ProcessName;
                    string? imagePath = null;
                    if (processName.Equals("steam", StringComparison.OrdinalIgnoreCase) ||
                        processName.Equals("steamwebhelper", StringComparison.OrdinalIgnoreCase) ||
                        processName.Equals("vulkandriverquery64", StringComparison.OrdinalIgnoreCase))
                    {
                        imagePath = GetProcessImagePath(processId);
                        if (imagePath is null || !Path.GetFullPath(imagePath).StartsWith(rootPrefix, StringComparison.OrdinalIgnoreCase))
                        {
                            process.Dispose();
                            continue;
                        }
                    }
                    var ownerSid = WindowDiscovery.GetProcessOwnerSid(checked((uint)processId));
                    if (processName.Equals("vulkandriverquery64", StringComparison.OrdinalIgnoreCase) && imagePath is not null)
                    {

matches.Add(process);
                        continue;
                    }
                    if (ownerSid is null && imagePath is not null)
                    {

matches.Add(process);
                        continue;
                    }
                    if (ownerSid is null)
                    {
                        process.Dispose();
                        throw new InvalidOperationException($"MultiBoxer could not verify the Windows owner of {processName}.exe (PID {processId}); launch was stopped to protect other accounts.");
                    }
                    if (ownerSid.Equals(userSid, StringComparison.OrdinalIgnoreCase)) matches.Add(process);
                    else process.Dispose();
                }
                catch (ArgumentException) { process.Dispose(); }
                catch (Win32Exception) when (!name.Equals("steam", StringComparison.OrdinalIgnoreCase)) { process.Dispose(); }
            }
        }
        return matches;
    }

    private void WaitForProfileUnload(string sid, TimeSpan timeout, CancellationToken cancellationToken, string operationId)
    {
        var stopwatch = Stopwatch.StartNew();
        Log("Information", $"native_launch event=profile_unload_wait_started operation={operationId} timeoutMs={timeout.TotalMilliseconds:0}");
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                using var profileHive = Registry.Users.OpenSubKey(sid, writable: false);
                if (profileHive is null)
                {
                    Log("Information", $"native_launch event=profile_unloaded operation={operationId} elapsedMs={stopwatch.ElapsedMilliseconds}");
                    return;
                }
            }
            catch (IOException) { return; }
            catch (UnauthorizedAccessException)
            {
                Log("Information", $"native_launch event=profile_hive_not_readable operation={operationId} continuing=true elapsedMs={stopwatch.ElapsedMilliseconds}");
                return;
            }
            catch (System.Security.SecurityException)
            {

Log("Information", $"native_launch event=profile_hive_not_readable operation={operationId} continuing=true elapsedMs={stopwatch.ElapsedMilliseconds}");
                return;
            }
            Thread.Sleep(250);
        }
        Log("Error", $"native_launch event=profile_unload_timed_out operation={operationId} elapsedMs={stopwatch.ElapsedMilliseconds}");
        throw new TimeoutException($"Windows did not unload the profile for {sid} after Steam stopped. Close any remaining processes for this account and retry; MultiBoxer stopped to avoid creating a duplicate Windows profile folder.");
    }

    private void Log(string level, string message)
    {
        try { _log?.Invoke(level, message); }
        catch {  }
    }

    private bool HasUnfulfilledGameLaunch(int steamProcessId, string userSid)
    {
        if (FindAccountGameProcess(userSid) is { } game)
        {
            game.Dispose();
            return false;
        }

        var commandLine = GetProcessCommandLine(steamProcessId);
        return commandLine is not null && (commandLine.Contains("-applaunch", StringComparison.OrdinalIgnoreCase) ||
            commandLine.Contains("-gameid", StringComparison.OrdinalIgnoreCase));
    }

    private bool WaitForAccountGameProcess(string userSid, TimeSpan startupTimeout, TimeSpan stableFor,
        CancellationToken cancellationToken, string operationId)
    {
        var deadline = DateTime.UtcNow + startupTimeout;
        int? observedProcessId = null;
        DateTime? observedAt = null;
        DateTime? processExitObservedAt = null;
        var lastResponseWarning = DateTime.MinValue;
        while (DateTime.UtcNow < deadline)
        {
            cancellationToken.ThrowIfCancellationRequested();
            using var game = FindAccountGameProcess(userSid);
            if (game is null)
            {
                if (observedProcessId is not null)
                {
                    Log("Warning", $"native_launch event=game_process_exited_during_startup operation={operationId} pid={observedProcessId}");
                    processExitObservedAt = DateTime.UtcNow;
                }
                else if (processExitObservedAt is DateTime exitAt && DateTime.UtcNow - exitAt >= TimeSpan.FromSeconds(5))
                {
                    Log("Error", $"native_launch event=game_exit_confirmed operation={operationId} graceMs=5000");
                    return false;
                }
                observedProcessId = null;
                observedAt = null;
            }
            else
            {
                processExitObservedAt = null;
                if (observedProcessId != game.Id)
                {
                    observedProcessId = game.Id;
                    observedAt = DateTime.UtcNow;
                    Log("Information", $"native_launch event=game_process_detected operation={operationId} pid={game.Id}");
                }
                var hasWindow = game.MainWindowHandle != 0;
                var responding = hasWindow && game.Responding;
                if (!responding)
                {
                    observedAt = null;
                    if (DateTime.UtcNow - lastResponseWarning >= TimeSpan.FromSeconds(10))
                    {
                        Log("Warning", $"native_launch event=game_not_ready operation={operationId} pid={game.Id} hasWindow={hasWindow}");
                        lastResponseWarning = DateTime.UtcNow;
                    }
                }
                else if (observedAt is null)
                {
                    observedAt = DateTime.UtcNow;
                    Log("Information", $"native_launch event=game_responsive operation={operationId} pid={game.Id}");
                }
                else if (DateTime.UtcNow - observedAt.Value >= stableFor)
                {
                    Log("Information", $"native_launch event=game_process_stable operation={operationId} pid={game.Id} responsive=true stableMs={(DateTime.UtcNow - observedAt.Value).TotalMilliseconds:0}");
                    return true;
                }
            }
            Thread.Sleep(500);
        }
        return false;
    }

    private void WaitForSteamVulkanDialog(string steamExe, TimeSpan timeout,
        CancellationToken cancellationToken, string operationId)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (TryDismissVulkanRuntimeDialog(steamExe, operationId)) return;
            Thread.Sleep(250);
        }
    }

    private bool TryDismissVulkanRuntimeDialog(string steamExe, string operationId)
    {
        var steamRoot = Path.GetFullPath(Path.GetDirectoryName(steamExe)!);
        nint matchingWindow = 0;
        uint matchingPid = 0;
        EnumWindows((hwnd, _) =>
        {
            if (!IsWindowVisible(hwnd)) return true;
            var title = new StringBuilder(256);
            GetWindowText(hwnd, title, title.Capacity);
            if (!title.ToString().Equals("Microsoft Visual C++ Runtime Library", StringComparison.OrdinalIgnoreCase)) return true;
            GetWindowThreadProcessId(hwnd, out var pid);
            var imagePath = GetProcessImagePath(checked((int)pid));
            if (imagePath is null || !Path.GetFileName(imagePath).Equals("vulkandriverquery64.exe", StringComparison.OrdinalIgnoreCase) ||
                !Path.GetFullPath(imagePath).StartsWith(steamRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) return true;

            var hasR6016 = false;
            EnumChildWindows(hwnd, (child, _) =>
            {
                var length = GetWindowTextLength(child);
                if (length <= 0) return true;
                var text = new StringBuilder(length + 1);
                GetWindowText(child, text, text.Capacity);
                var value = text.ToString();
                if (value.Contains("R6016", StringComparison.OrdinalIgnoreCase) ||
                    value.Contains("not enough space for thread data", StringComparison.OrdinalIgnoreCase))
                {
                    hasR6016 = true;
                    return false;
                }
                return true;
            }, 0);
            if (!hasR6016) return true;
            matchingWindow = hwnd;
            matchingPid = pid;
            return false;
        }, 0);

        if (matchingWindow == 0) return false;
        PostMessage(matchingWindow, WmCommand, (nint)IdOk, 0);
        try
        {
            using var runtimeHelper = Process.GetProcessById(checked((int)matchingPid));
            if (!runtimeHelper.WaitForExit(500))
            {

runtimeHelper.Kill();
                runtimeHelper.WaitForExit(3000);
            }
        }
        catch (ArgumentException) { }
        catch (InvalidOperationException) { }
        Log("Warning", $"native_launch event=steam_vulkan_runtime_error_recovered operation={operationId} pid={matchingPid} code=R6016");
        return true;
    }

    private void LaunchFoxholeExecutableAsAccount(string gamePath, GameAccount account, string userSid,
        nint passwordPointer, string operationId)
    {
        using var steam = FindSteamProcess(userSid);
        if (steam is null)
            throw new InvalidOperationException("The selected account's managed Steam client stopped before Foxhole could be launched.");

var gameCommandLine = new StringBuilder(QuoteArgument(gamePath));
        var startupInfo = new StartupInfo { Size = Marshal.SizeOf<StartupInfo>() };
        ProcessInformation gameProcess = default;
        var environment = BuildForwardingEnvironment(userSid, account);
        try
        {
            if (!CreateProcessWithLogonW(account.WindowsUserName, account.WindowsDomain, passwordPointer,
                    LogonWithProfile, gamePath, gameCommandLine,
                    CreateUnicodeEnvironment, environment, Path.GetDirectoryName(gamePath),
                    ref startupInfo, out gameProcess))
            {
                var error = Marshal.GetLastWin32Error();
                throw new Win32Exception(error, $"Windows could not start Foxhole as {account.WindowsDomain}\\{account.WindowsUserName} (error {error}: {new Win32Exception(error).Message}).");
            }

            Log("Information", $"native_launch event=game_executable_started operation={operationId} pid={gameProcess.ProcessId} steamPid={steam.Id} accountSid={userSid}");
        }
        finally
        {
            Marshal.FreeHGlobal(environment);
            if (gameProcess.ThreadHandle != 0) CloseHandle(gameProcess.ThreadHandle);
            if (gameProcess.ProcessHandle != 0) CloseHandle(gameProcess.ProcessHandle);
        }
    }

    private static nint BuildForwardingEnvironment(string userSid, GameAccount account)
    {
        var values = Environment.GetEnvironmentVariables()
            .Cast<System.Collections.DictionaryEntry>()
            .Where(entry => entry.Key is string key && !key.StartsWith("=", StringComparison.Ordinal))
            .ToDictionary(entry => (string)entry.Key, entry => (string?)entry.Value ?? string.Empty,
                StringComparer.OrdinalIgnoreCase);

        var profilePath = Registry.LocalMachine
            .OpenSubKey($@"SOFTWARE\Microsoft\Windows NT\CurrentVersion\ProfileList\{userSid}")?
            .GetValue("ProfileImagePath") as string;
        if (string.IsNullOrWhiteSpace(profilePath))
            throw new InvalidOperationException("Windows could not find the selected account's user profile for the Steam launch request.");
        profilePath = Environment.ExpandEnvironmentVariables(profilePath);
        values["USERPROFILE"] = profilePath;
        values["APPDATA"] = Path.Combine(profilePath, "AppData", "Roaming");
        values["LOCALAPPDATA"] = Path.Combine(profilePath, "AppData", "Local");
        values["HOMEDRIVE"] = Path.GetPathRoot(profilePath)!.TrimEnd(Path.DirectorySeparatorChar);
        values["HOMEPATH"] = profilePath[values["HOMEDRIVE"].Length..];
        values["USERNAME"] = account.WindowsUserName;
        values["steam_master_ipc_name_override"] = GetIpcName(account);

values["SteamAppId"] = "505460";
        values["SteamGameId"] = "505460";

        var block = string.Join('\0', values.OrderBy(pair => pair.Key, StringComparer.OrdinalIgnoreCase)
            .Select(pair => $"{pair.Key}={pair.Value}")) + "\0\0";
        return Marshal.StringToHGlobalUni(block);
    }

    private bool WaitForSteamLogin(string connectionLogPath, long previousLength, string steamExe, TimeSpan timeout,
        CancellationToken cancellationToken, string operationId)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            cancellationToken.ThrowIfCancellationRequested();
            TryDismissVulkanRuntimeDialog(steamExe, operationId);
            try
            {
                if (File.Exists(connectionLogPath))
                {
                    using var stream = new FileStream(connectionLogPath, FileMode.Open, FileAccess.Read,
                        FileShare.ReadWrite | FileShare.Delete);
                    var offset = Math.Min(previousLength, stream.Length);
                    if (stream.Length > offset)
                    {
                        stream.Position = offset;
                        using var reader = new StreamReader(stream, Encoding.UTF8, true, leaveOpen: false);
                        var newLog = reader.ReadToEnd();
                        if (newLog.Contains("[Logged On,", StringComparison.OrdinalIgnoreCase) &&
                            newLog.Contains("'OK'", StringComparison.OrdinalIgnoreCase))
                            return true;
                    }
                }
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            Thread.Sleep(500);
        }
        Log("Warning", $"native_launch event=steam_login_timeout operation={operationId}");
        return false;
    }

    private static Process? FindAccountGameProcess(string userSid)
    {
        foreach (var process in Process.GetProcessesByName("War-Win64-Shipping"))
        {
            try
            {
                if (process.HasExited) { process.Dispose(); continue; }
                var ownerSid = WindowDiscovery.GetProcessOwnerSid(checked((uint)process.Id));
                if (ownerSid is not null && ownerSid.Equals(userSid, StringComparison.OrdinalIgnoreCase))
                    return process;
            }
            catch (ArgumentException) { }
            process.Dispose();
        }
        return null;
    }

    private static string? GetProcessCommandLine(int processId)
    {
        try
        {
            using var searcher = new ManagementObjectSearcher($"SELECT CommandLine FROM Win32_Process WHERE ProcessId = {processId}");
            using var results = searcher.Get();
            foreach (ManagementObject process in results)
            {
                using (process)
                    return process["CommandLine"] as string;
            }
        }
        catch (ManagementException) { }
        catch (UnauthorizedAccessException) { }
        catch (System.Security.SecurityException) { }
        return null;
    }

    private static Process? FindSteamProcess(string userSid)
    {
        foreach (var process in Process.GetProcessesByName("steam"))
        {
            try
            {
                if (process.HasExited) { process.Dispose(); continue; }
                var ownerSid = WindowDiscovery.GetProcessOwnerSid(checked((uint)process.Id));
                if (ownerSid is null)
                    throw new InvalidOperationException($"MultiBoxer could not verify the Windows owner of Steam (PID {process.Id}); launch was stopped to protect the other Steam clients.");
                if (ownerSid.Equals(userSid, StringComparison.OrdinalIgnoreCase)) return process;
                process.Dispose();
            }
            catch (ArgumentException) { process.Dispose(); }
            catch (InvalidOperationException) { process.Dispose(); throw; }
            catch (Win32Exception) { process.Dispose(); throw; }
            catch (UnauthorizedAccessException) { process.Dispose(); throw; }
        }
        return null;
    }

    private static bool IsSteamUiUnresponsive(Process process)
    {
        try
        {
            return !process.Responding || process.MainWindowTitle.Contains("not responding", StringComparison.OrdinalIgnoreCase);
        }
        catch (InvalidOperationException) { return true; }
        catch (Win32Exception) { return true; }
    }

    private static bool SamePath(string? path, string expected) => path is not null &&
        string.Equals(Path.GetFullPath(path), Path.GetFullPath(expected), StringComparison.OrdinalIgnoreCase);

    internal static string BuildCommandLine(string steamExe, GameAccount account, bool launchGame,
        bool disableGpu = false, bool disableControllers = true, bool startMinimized = false, bool includeIpcOverride = true)
    {
        var args = new List<string>();
        if (includeIpcOverride)
            args.AddRange(new[] { "-master_ipc_name_override", GetIpcName(account) });
        args.AddRange(SplitArguments(account.SteamArguments));
        if (startMinimized && !args.Contains("-silent", StringComparer.OrdinalIgnoreCase)) args.Add("-silent");

if (disableControllers && !args.Contains("-nojoy", StringComparer.OrdinalIgnoreCase))
            args.Add("-nojoy");
        if (disableGpu && !args.Contains("-cef-disable-gpu", StringComparer.OrdinalIgnoreCase))
            args.Add("-cef-disable-gpu");
        if (launchGame)
        {
            args.Add("-silent");
            args.Add("-applaunch");
            args.Add("505460");
        }
        return string.Join(" ", new[] { steamExe }.Concat(args).Select(QuoteArgument));
    }

    internal static string GetIpcName(GameAccount account) => "steam" + account.Id.ToString("N");

    private static IEnumerable<string> SplitArguments(string value)
    {
        var result = new List<string>();
        var current = new StringBuilder();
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

    private static string QuoteArgument(string value)
    {
        if (value.Length > 0 && !value.Any(char.IsWhiteSpace) && !value.Contains('"')) return value;
        var quoted = new StringBuilder("\"");
        var backslashes = 0;
        foreach (var character in value)
        {
            if (character == '\\') { backslashes++; continue; }
            if (character == '"') quoted.Append('\\', backslashes * 2 + 1);
            else quoted.Append('\\', backslashes);
            quoted.Append(character);
            backslashes = 0;
        }
        quoted.Append('\\', backslashes * 2).Append('"');
        return quoted.ToString();
    }

    internal static string? GetProcessImagePath(int processId)
    {
        var process = OpenProcess(0x1000, false, (uint)processId);
        if (process == 0) return null;
        try
        {
            var buffer = new StringBuilder(32768);
            uint length = (uint)buffer.Capacity;
            return QueryFullProcessImageName(process, 0, buffer, ref length) ? buffer.ToString() : null;
        }
        finally { CloseHandle(process); }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct StartupInfo
    {
        public int Size;
        public string? Reserved;
        public string? Desktop;
        public string? Title;
        public int X, Y, XSize, YSize, XCountChars, YCountChars, FillAttribute;
        public uint Flags;
        public ushort ShowWindow, Reserved2Length;
        public nint Reserved2;
        public nint StandardInput, StandardOutput, StandardError;
    }

    private struct ProcessInformation
    {
        public nint ProcessHandle;
        public nint ThreadHandle;
        public uint ProcessId;
        public uint ThreadId;
    }

    [DllImport("advapi32.dll", EntryPoint = "CreateProcessWithLogonW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateProcessWithLogonW(string username, string domain, nint password, uint logonFlags,
        string applicationName, StringBuilder commandLine, uint creationFlags, nint environment,
        string? currentDirectory, ref StartupInfo startupInfo, out ProcessInformation processInformation);

    [DllImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool CloseHandle(nint handle);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern nint OpenProcess(uint access, bool inherit, uint processId);
    [DllImport("kernel32.dll", EntryPoint = "QueryFullProcessImageNameW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)] private static extern bool QueryFullProcessImageName(nint process, uint flags, StringBuilder name, ref uint size);
    private delegate bool EnumWindowsCallback(nint hwnd, nint lParam);
    [DllImport("user32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool EnumWindows(EnumWindowsCallback callback, nint lParam);
    [DllImport("user32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool EnumChildWindows(nint parent, EnumWindowsCallback callback, nint lParam);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern int GetWindowText(nint hwnd, StringBuilder text, int maxCount);
    [DllImport("user32.dll", SetLastError = true)] private static extern int GetWindowTextLength(nint hwnd);
    [DllImport("user32.dll", SetLastError = true)] private static extern uint GetWindowThreadProcessId(nint hwnd, out uint processId);
    [DllImport("user32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool IsWindowVisible(nint hwnd);
    [DllImport("user32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool PostMessage(nint hwnd, uint message, nint wParam, nint lParam);
}
