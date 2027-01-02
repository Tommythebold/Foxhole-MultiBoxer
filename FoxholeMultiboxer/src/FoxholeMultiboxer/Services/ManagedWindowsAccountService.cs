using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Win32;
using FoxholeMultiboxer.Models;

namespace FoxholeMultiboxer.Services;

public sealed record ManagedAccountRemovalPlan(string UserName, string Sid, string? ProfilePath, long ProfileBytes, IReadOnlyList<string> RunningProcesses, bool IsOwned, bool AccountExists, string? BlockReason);
public sealed record FoxholeSettingsSource(string Label, string UserName, string Sid, Guid? ManagedAccountId, string ProfilePath);
public sealed record FoxholeSettingsTarget(GameAccount Account, string? ProfilePath, bool IsEligible, string? BlockReason);
public sealed record ManagedAccountSettingsShutdownPlan(GameAccount Account, string Sid, IReadOnlyList<string> RunningProcesses, bool ProfileLoaded, bool IsEligible, string? BlockReason);
internal sealed record ManagedUserCopyTarget(Guid AccountId, string UserName, string Sid);
internal sealed record ManagedUserRequest(string Operation, Guid AccountId, string UserName, string? Password, string? Sid,
    string? SourceSid = null, Guid? SourceAccountId = null, List<ManagedUserCopyTarget>? CopyTargets = null, string? SourceUserName = null);
internal sealed record ManagedUserResponse(bool Success, string? Sid, string? Error, string? Details = null);
public sealed class ManagedWindowsAccountService
{
    private static readonly SemaphoreSlim RtssConfigurationGate = new(1, 1);

    public string GetFoxholeSaveGamesDirectory(GameAccount account)
    {
        var profile = account.Backend == LaunchBackend.DesktopWindowsUser
            ? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)
            : GetOwnedManagedProfilePath(account)
                ?? throw new DirectoryNotFoundException($"The Windows profile for '{account.Label}' has not been created yet. Launch Steam once for this account first.");
        return Path.Combine(profile, "AppData", "Local", "Foxhole", "Saved", "SaveGames");
    }

    public async Task EnsureFoxholeSaveGamesAccessAsync(GameAccount account, CancellationToken cancellationToken = default)
    {
        if (account.Backend == LaunchBackend.DesktopWindowsUser) return;
        if (!account.ManagedWindowsAccount) throw new InvalidOperationException("Only this app's verified native accounts are supported.");
        var plan = Inspect(account, includeProfileSize: false);
        if (!plan.IsOwned || !plan.AccountExists || plan.ProfilePath is null)
            throw new InvalidOperationException(plan.BlockReason ?? "The native account profile could not be verified.");
        var saveGames = Path.Combine(plan.ProfilePath, "AppData", "Local", "Foxhole", "Saved", "SaveGames");
        try
        {
            using var entries = Directory.EnumerateFileSystemEntries(saveGames).GetEnumerator();
            _ = entries.MoveNext();
            return;
        }
        catch (UnauthorizedAccessException) { }
        catch (DirectoryNotFoundException) { }

        var response = await InvokeElevatedAsync(new ManagedUserRequest("grantFoxholeSaveGamesAccess", account.Id,
            account.WindowsUserName, null, plan.Sid), cancellationToken);
        if (!response.Success) throw new UnauthorizedAccessException(response.Error ?? "Windows did not grant access to the Foxhole SaveGames folder.");
    }

    private const string OwnershipPrefix = "FoxholeMultiboxerV2:";
    private const string ManagedAccountRegistryPath = @"SOFTWARE\FoxholeMultiboxerV2\ManagedAccounts";
    private const string ProfileOwnershipValue = "AccountId";
    private static readonly JsonSerializerOptions PipeJson = new(JsonSerializerDefaults.Web);
    private static readonly string[] FoxholeConfigFileNames = ["GameUserSettings.ini", "Input.ini", "Engine.ini", "Game.ini", "Scalability.ini", "DeviceProfiles.ini"];
    private const long MaximumSettingsFileBytes = 4 * 1024 * 1024;

    public static string CreateUserName() => "FMB_" + Convert.ToHexString(RandomNumberGenerator.GetBytes(6));

    public static SecureString CreateRandomPassword()
    {
        const string alphabet = "ABCDEFGHJKLMNPQRSTUVWXYZabcdefghijkmnopqrstuvwxyz23456789!@$%*-_";
        var bytes = RandomNumberGenerator.GetBytes(32);
        var chars = bytes.Select(value => alphabet[value % alphabet.Length]).ToArray();
        CryptographicOperations.ZeroMemory(bytes);
        var password = new SecureString();
        foreach (var c in chars) password.AppendChar(c);
        password.MakeReadOnly();
        Array.Clear(chars);
        return password;
    }

    public async Task<string> CreateLocalUserAsync(Guid accountId, string userName, SecureString password, CancellationToken cancellationToken = default)
    {
        var pointer = Marshal.SecureStringToGlobalAllocUnicode(password);
        ManagedUserResponse response;
        try
        {
            var clearPassword = Marshal.PtrToStringUni(pointer) ?? throw new InvalidOperationException("Could not prepare the generated Windows password.");

            response = await InvokeElevatedAsync(new ManagedUserRequest("create", accountId, userName, clearPassword, null), cancellationToken);
        }
        finally { Marshal.ZeroFreeGlobalAllocUnicode(pointer); }
        if (!response.Success || string.IsNullOrWhiteSpace(response.Sid)) throw new InvalidOperationException(response.Error ?? "Windows did not return the new account SID.");
        return response.Sid;
    }

    public ManagedAccountRemovalPlan Inspect(GameAccount account, bool includeProfileSize = true)
    {
        if (!account.ManagedWindowsAccount) return new(account.WindowsUserName, account.WindowsUserSid, null, 0, [], false, false, "This account was not created and registered by Foxhole Multiboxer.");
        if (!IsGeneratedUserName(account.WindowsUserName)) return new(account.WindowsUserName, account.WindowsUserSid, null, 0, [], false, false, "The managed username does not match Foxhole Multiboxer's generated account format.");
        if (!TryGetAccount(account.WindowsUserName, out var currentSid, out var comment))
        {
            if (string.IsNullOrWhiteSpace(account.WindowsUserSid))
                return new(account.WindowsUserName, "Unknown", null, 0, [], true, false, null);
            var orphanProfile = GetProfilePath(account.WindowsUserSid);

if (!HasProfileOwnershipMarker(account.WindowsUserSid, account.Id))
            {
                if (orphanProfile is null)
                    return new(account.WindowsUserName, account.WindowsUserSid, null, 0, [], true, false, null);
                return new(account.WindowsUserName, account.WindowsUserSid, null, 0, [], false, false, "The Windows user no longer exists and its Foxhole Multiboxer profile ownership marker is missing. Foxhole Multiboxer cannot verify or remove any leftover profile data.");
            }
            var orphanProcesses = GetProcessesForSid(account.WindowsUserSid);
            var orphanReason = orphanProcesses.Count > 0 ? "Close these processes before removal." : IsProfileLoaded(account.WindowsUserSid) ? "This user's profile is currently loaded. Sign out before removal." : orphanProfile is not null && !IsSafeManagedProfilePath(orphanProfile, account.WindowsUserName) ? "The registered profile path is outside the standard local Users folder or is not named for this managed user. Foxhole Multiboxer will not delete it." : null;
            return new(account.WindowsUserName, account.WindowsUserSid, orphanProfile, orphanProfile is null || !includeProfileSize ? 0 : GetProfileBytes(orphanProfile), orphanProcesses, true, false, orphanReason);
        }
        var marker = GetProfileOwnershipMarker(currentSid);
        var ownershipMatches = string.IsNullOrWhiteSpace(account.WindowsUserSid)
            ? HasMatchingManagedOwnership(account.Id, currentSid, comment, marker)
            : HasMatchingManagedOwnership(account.Id, account.WindowsUserSid, currentSid, comment, marker);
        if (!ownershipMatches)
            return new(account.WindowsUserName, currentSid, null, 0, [], false, true, "Ownership verification failed. The SID or Foxhole Multiboxer ownership marker no longer matches; Foxhole Multiboxer will not remove this account.");

        var profile = GetProfilePath(currentSid);
        var processNames = GetProcessesForSid(currentSid);
        var reason = processNames.Count > 0 ? "Close these processes before removal." : IsProfileLoaded(currentSid) ? "This user's profile is currently loaded. Sign out of that Windows user before removal." : profile is not null && !IsSafeManagedProfilePath(profile, account.WindowsUserName) ? "The registered profile path is outside the standard local Users folder or is not named for this managed user. Foxhole Multiboxer will not delete it." : null;
        return new(account.WindowsUserName, currentSid, profile, profile is null || !includeProfileSize ? 0 : GetProfileBytes(profile), processNames, true, true, reason);
    }

    public IReadOnlyList<FoxholeSettingsSource> GetFoxholeSettingsSources(IEnumerable<GameAccount> accounts)
    {
        var sources = new List<FoxholeSettingsSource>();
        var currentSid = WindowsIdentity.GetCurrent().User?.Value;
        var currentProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!string.IsNullOrWhiteSpace(currentSid) && Directory.Exists(currentProfile))
            sources.Add(new($"This Windows account ({Environment.UserName})", Environment.UserName, currentSid, null, currentProfile));

        foreach (var account in accounts.Where(account => account.ManagedWindowsAccount && account.Backend == LaunchBackend.NativeWindowsUser))
        {
            try
            {
                var profile = GetOwnedManagedProfilePath(account);
                if (profile is not null && Directory.Exists(profile))
                    sources.Add(new($"{account.Label} ({account.WindowsUserName})", account.WindowsUserName, account.WindowsUserSid, account.Id, profile));
            }
            catch (InvalidOperationException) { }
        }
        return sources;
    }

    public IReadOnlyList<FoxholeSettingsTarget> GetFoxholeSettingsTargets(IEnumerable<GameAccount> accounts, FoxholeSettingsSource source)
    {
        var targets = new List<FoxholeSettingsTarget>();
        foreach (var account in accounts.Where(account => account.ManagedWindowsAccount && account.Backend == LaunchBackend.NativeWindowsUser))
        {
            if (account.Id == source.ManagedAccountId || account.WindowsUserSid.Equals(source.Sid, StringComparison.OrdinalIgnoreCase)) continue;
            try
            {
                var plan = Inspect(account, includeProfileSize: false);
                if (!plan.IsOwned || !plan.AccountExists)
                    targets.Add(new(account, plan.ProfilePath, false, plan.BlockReason ?? "Foxhole Multiboxer could not verify this managed Windows account."));
                else if (plan.BlockReason is not null && !plan.BlockReason.StartsWith("Close these processes", StringComparison.Ordinal)
                    && !plan.BlockReason.StartsWith("This user's profile is currently loaded", StringComparison.Ordinal))
                    targets.Add(new(account, plan.ProfilePath, false, GetSettingsCopyBlockReason(plan.BlockReason)));
                else if (plan.ProfilePath is null || !Directory.Exists(plan.ProfilePath))
                    targets.Add(new(account, null, false, "Launch Steam once with this account to create its Windows profile, then copy settings."));
                else
                    targets.Add(new(account, plan.ProfilePath, true,
                        GetFoxholeProcessesForSid(plan.Sid).Count > 0 ? "Foxhole is open; close it before copying." : null));
            }
            catch (Exception ex) { targets.Add(new(account, null, false, ex.Message)); }
        }
        return targets;
    }

    public IReadOnlyList<ManagedAccountSettingsShutdownPlan> GetFoxholeSettingsShutdownPlans(IEnumerable<GameAccount> accounts)
    {
        var currentSid = WindowsIdentity.GetCurrent().User?.Value;
        var plans = new List<ManagedAccountSettingsShutdownPlan>();
        foreach (var account in accounts.Where(account => account.ManagedWindowsAccount && account.Backend == LaunchBackend.NativeWindowsUser))
        {
            var sid = account.WindowsUserSid;
            if (!IsGeneratedUserName(account.WindowsUserName)
                || !TryGetAccount(account.WindowsUserName, out var actualSid, out var comment))
            {
                plans.Add(new(account, sid, [], false, false, "Foxhole Multiboxer cannot verify this exact managed account; no processes will be closed."));
                continue;
            }
            var marker = GetProfileOwnershipMarker(actualSid);
            var ownershipMatches = string.IsNullOrWhiteSpace(sid)
                ? HasMatchingManagedOwnership(account.Id, actualSid, comment, marker)
                : HasMatchingManagedOwnership(account.Id, sid, actualSid, comment, marker);
            if (!ownershipMatches)
            {
                plans.Add(new(account, actualSid, [], false, false, "Foxhole Multiboxer cannot verify this exact managed account; no processes will be closed."));
                continue;
            }
            if (currentSid is not null && currentSid.Equals(actualSid, StringComparison.OrdinalIgnoreCase))
            {
                plans.Add(new(account, actualSid, GetProcessesForSid(actualSid), IsProfileLoaded(actualSid), false, "This is the Windows account currently running Foxhole Multiboxer and is protected."));
                continue;
            }

            plans.Add(new(account, actualSid, GetFoxholeProcessesForSid(actualSid).Select(process => $"{process.ProcessName} (PID {process.ProcessId})").ToArray(), IsProfileLoaded(actualSid), true, null));
        }
        return plans;
    }

    public async Task<string> PrepareFoxholeSettingsProfilesAsync(IReadOnlyCollection<GameAccount> accounts, CancellationToken cancellationToken = default)
    {
        if (accounts.Count is 0 or > 20) throw new ArgumentException("Choose between one and twenty managed by Foxhole Multiboxer native accounts.", nameof(accounts));
        var plans = GetFoxholeSettingsShutdownPlans(accounts);
        if (plans.Count != accounts.Count || plans.Any(plan => !plan.IsEligible))
            throw new InvalidOperationException(string.Join(Environment.NewLine, plans.Where(plan => !plan.IsEligible).Select(plan => $"{plan.Account.Label}: {plan.BlockReason}")));
        var targets = plans.Select(plan => new ManagedUserCopyTarget(plan.Account.Id, plan.Account.WindowsUserName, plan.Sid)).ToList();
        var response = await InvokeElevatedAsync(new ManagedUserRequest("prepareFoxholeSettingsCopy", Guid.Empty, "", null, null,
            CopyTargets: targets), cancellationToken);
        if (!response.Success) throw new InvalidOperationException(response.Error ?? "Windows did not close the managed-account processes.");
        return response.Details ?? "Managed account processes were closed.";
    }

    private static string GetSettingsCopyBlockReason(string reason) => reason switch
    {
        "Close these processes before removal." => "Close Foxhole for this Windows account before copying settings.",
        "This user's profile is currently loaded. Sign out before removal." => "",
        "This user's profile is currently loaded. Sign out of that Windows user before removal." => "",
        "The registered profile path is outside the standard local Users folder or is not named for this managed user. Foxhole Multiboxer will not delete it." => "The registered profile path is outside the standard local Users folder or is not named for this managed user. Foxhole Multiboxer will not write to it.",
        _ => reason
    };

    public IReadOnlyList<string> GetFoxholeSettingsFiles(FoxholeSettingsSource source)
    {
        return FilesFor(source.ProfilePath, false).Select(Path.GetFileName).Concat(FilesFor(source.ProfilePath, true).Select(path => "SaveGames/" + Path.GetFileName(path))).Cast<string>().ToArray();
    }

    private static string SettingsDirectory(string profile, bool players) => players
        ? Path.Combine(profile, "AppData", "Local", "Foxhole", "Saved", "SaveGames")
        : FoxholeConfigDirectory(profile);

    private static string[] FilesFor(string profile, bool players)
    {
        var directory = SettingsDirectory(profile, players);
        EnsureNoReparsePoints(profile, directory, requireFinalDirectory: false);
        if (!Directory.Exists(directory)) return [];
        return Directory.EnumerateFiles(directory, players ? "*.sav" : "*.ini", SearchOption.TopDirectoryOnly)
            .Where(path => players ? System.Text.RegularExpressions.Regex.IsMatch(Path.GetFileName(path), @"\A[0-9]{17}\.sav\z") : FoxholeConfigFileNames.Contains(Path.GetFileName(path), StringComparer.OrdinalIgnoreCase))
            .Where(path => (File.GetAttributes(path) & FileAttributes.ReparsePoint) == 0 && new FileInfo(path).Length <= MaximumSettingsFileBytes)

            .Order(StringComparer.OrdinalIgnoreCase)
            .Cast<string>()
            .ToArray();
    }

    public async Task<string> CopyFoxholeSettingsAsync(FoxholeSettingsSource source, IReadOnlyCollection<GameAccount> targets, CancellationToken cancellationToken = default)
    {
        if (targets.Count == 0) throw new ArgumentException("Choose at least one managed by Foxhole Multiboxer native account.", nameof(targets));
        var files = GetFoxholeSettingsFiles(source);
        if (files.Count == 0) throw new InvalidOperationException("No supported Foxhole settings files were found in the selected source profile.");
        var validatedTargets = targets.Select(account =>
        {
            if (!account.ManagedWindowsAccount || account.Backend != LaunchBackend.NativeWindowsUser)
                throw new InvalidOperationException($"'{account.Label}' is not a managed by Foxhole Multiboxer native Windows account.");
            var plan = Inspect(account, includeProfileSize: false);
            if (!plan.IsOwned || !plan.AccountExists || plan.ProfilePath is null
                || (plan.BlockReason is not null
                    && !plan.BlockReason.StartsWith("Close these processes", StringComparison.Ordinal)
                    && !plan.BlockReason.StartsWith("This user's profile is currently loaded", StringComparison.Ordinal)))
                throw new InvalidOperationException($"{account.Label}: {plan.BlockReason ?? "Its Windows profile is not available."}");
            if (GetFoxholeProcessesForSid(plan.Sid).Count > 0)
                throw new InvalidOperationException($"{account.Label}: close Foxhole for this Windows account before copying settings.");
            return new ManagedUserCopyTarget(account.Id, account.WindowsUserName, plan.Sid);
        }).ToList();
        if (validatedTargets.Any(target => target.Sid.Equals(source.Sid, StringComparison.OrdinalIgnoreCase)))
            throw new InvalidOperationException("The source Windows account cannot also be a destination.");

        var response = await InvokeElevatedAsync(new ManagedUserRequest("copyFoxholeSettings", Guid.Empty, "", null, null,
            source.Sid, source.ManagedAccountId, validatedTargets, source.UserName), cancellationToken);
        if (!response.Success) throw new InvalidOperationException(response.Error ?? "Windows did not copy Foxhole settings.");
        return response.Details ?? $"Copied {files.Count} settings file(s) to {validatedTargets.Count} managed account(s).";
    }

    public async Task<string> ConfigureRtssSteamExclusionsAsync(CancellationToken cancellationToken = default)
    {
        var result = await EnsureRtssSteamExclusionsAsync(cancellationToken);
        return result is null
            ? "RTSS is not installed; no RTSS settings were changed."
            : "RTSS per-app exclusions are configured for Steam and Steam WebHelper.";
    }

    public bool IsRtssInstalled() => TryFindRtssInstallDirectory() is not null;

    public async Task<string?> EnsureRtssSteamExclusionsAsync(CancellationToken cancellationToken = default)
    {
        await RtssConfigurationGate.WaitAsync(cancellationToken);
        try
        {
            var installDirectory = TryFindRtssInstallDirectory();
            if (installDirectory is null) return null;

            var profilesDirectory = Path.Combine(installDirectory, "Profiles");
            if (!RtssExclusionsAreConfigured(profilesDirectory))
            {
                ManagedUserResponse response;
                try
                {
                    response = await InvokeElevatedAsync(new ManagedUserRequest("configureRtssSteamExclusions", Guid.Empty, "", null, null), cancellationToken);
                }
                catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
                {
                    throw new InvalidOperationException("RTSS exclusions are required before native Steam can launch. Approve the Windows administrator request and try again.", ex);
                }
                if (!response.Success) throw new InvalidOperationException(response.Error ?? "Required RTSS exclusions could not be configured.");
                if (!RtssExclusionsAreConfigured(profilesDirectory))
                    throw new InvalidOperationException("Windows approved the RTSS update, but the required Steam and Steam WebHelper exclusions could not be verified.");
            }

            return GetRtssProfileStamp(profilesDirectory);
        }
        finally { RtssConfigurationGate.Release(); }
    }

    private static bool RtssExclusionsAreConfigured(string profilesDirectory) =>
        new[] { "steam.exe.cfg", "steamwebhelper.exe.cfg" }
            .All(name => File.Exists(Path.Combine(profilesDirectory, name)) &&
                IsRtssHookingDisabled(File.ReadAllText(Path.Combine(profilesDirectory, name))));

    private static bool IsRtssHookingDisabled(string content)
    {
        var lines = content.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n').Split('\n');
        var sectionStart = Array.FindIndex(lines, line => line.Trim().Equals("[Hooking]", StringComparison.OrdinalIgnoreCase));
        if (sectionStart < 0) return false;
        var sectionEnd = Array.FindIndex(lines, sectionStart + 1, line =>
            line.TrimStart().StartsWith("[", StringComparison.Ordinal) && line.TrimEnd().EndsWith("]", StringComparison.Ordinal));
        if (sectionEnd < 0) sectionEnd = lines.Length;
        for (var i = sectionStart + 1; i < sectionEnd; i++)
        {
            var line = lines[i].Trim();
            var equals = line.IndexOf('=');
            if (equals > 0 && line[..equals].Trim().Equals("EnableHooking", StringComparison.OrdinalIgnoreCase))
                return line[(equals + 1)..].Trim() == "0";
        }
        return false;
    }

    private static string GetRtssProfileStamp(string profilesDirectory)
    {
        using var hash = SHA256.Create();
        foreach (var name in new[] { "steam.exe.cfg", "steamwebhelper.exe.cfg" })
        {
            var bytes = File.ReadAllBytes(Path.Combine(profilesDirectory, name));
            hash.TransformBlock(bytes, 0, bytes.Length, bytes, 0);
        }
        hash.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
        return Convert.ToHexString(hash.Hash!);
    }

    public async Task RemoveAsync(GameAccount account, CancellationToken cancellationToken = default)
    {
        if (!account.ManagedWindowsAccount) throw new InvalidOperationException("Only managed by Foxhole Multiboxer Windows accounts can be removed here.");
        var plan = Inspect(account);
        if (!plan.IsOwned || plan.BlockReason is not null) throw new InvalidOperationException(plan.BlockReason ?? "Ownership verification failed.");
        var response = await InvokeElevatedAsync(new ManagedUserRequest("delete", account.Id, account.WindowsUserName, null, plan.Sid), cancellationToken);
        if (!response.Success) throw new InvalidOperationException(response.Error ?? "Windows did not remove the managed account.");
    }

    internal static async Task RunElevatedHelperAsync(string pipeName, CancellationToken cancellationToken = default)
    {
        using var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous, TokenImpersonationLevel.Identification);
        await pipe.ConnectAsync(60_000, cancellationToken);
        var request = await ReadPipeMessageAsync<ManagedUserRequest>(pipe, cancellationToken);
        ManagedUserResponse response;
        try
        {
            if (!new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(WindowsBuiltInRole.Administrator))
                throw new UnauthorizedAccessException("Windows administrator approval was not granted.");
            response = request.Operation switch
            {
                "create" => CreateAccount(request),
                "delete" => DeleteAccount(request),
                "copyFoxholeSettings" => CopyFoxholeSettings(request),
                "prepareFoxholeSettingsCopy" => PrepareFoxholeSettingsCopy(request),
                "grantFoxholeSaveGamesAccess" => GrantFoxholeSaveGamesAccess(request),
                "configureRtssSteamExclusions" => ConfigureRtssSteamExclusions(),
                _ => throw new InvalidDataException("Unsupported managed-user operation.")
            };
        }
        catch (Exception ex) { response = new(false, null, ex.Message); }
        await WritePipeMessageAsync(pipe, response, cancellationToken);
    }

    private async Task<ManagedUserResponse> InvokeElevatedAsync(ManagedUserRequest request, CancellationToken cancellationToken)
    {
        var pipeName = "FoxholeMB_" + Convert.ToHexString(RandomNumberGenerator.GetBytes(24));
        var pipeSecurity = new PipeSecurity();
        pipeSecurity.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        var currentSid = WindowsIdentity.GetCurrent().User ?? throw new InvalidOperationException("The current Windows user SID could not be determined.");
        var adminSid = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);
        var pipeRights = PipeAccessRights.ReadWrite | PipeAccessRights.CreateNewInstance;
        pipeSecurity.AddAccessRule(new PipeAccessRule(currentSid, pipeRights, AccessControlType.Allow));
        pipeSecurity.AddAccessRule(new PipeAccessRule(adminSid, pipeRights, AccessControlType.Allow));
        await using var pipe = NamedPipeServerStreamAcl.Create(pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous, 4096, 4096, pipeSecurity);
        var exe = Environment.ProcessPath ?? throw new InvalidOperationException("The application executable path could not be determined.");
        var start = new ProcessStartInfo(exe)
        {
            UseShellExecute = true,
            Verb = "runas",
            Arguments = "--managed-user-helper " + pipeName
        };
        Process helperProcess;
        try { helperProcess = await Task.Run(() => Process.Start(start), cancellationToken) ?? throw new InvalidOperationException("Windows did not start the managed-account helper."); }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 1223)
        { throw new OperationCanceledException("Windows administrator approval was canceled. No account changes were made.", ex, cancellationToken); }
        using var helper = helperProcess;
        try
        {
            await pipe.WaitForConnectionAsync(cancellationToken).WaitAsync(TimeSpan.FromMinutes(2), cancellationToken);
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 1223)
        {
            throw new OperationCanceledException("Windows administrator approval was canceled. No account changes were made.", ex, cancellationToken);
        }
        await WritePipeMessageAsync(pipe, request, cancellationToken);
        return await ReadPipeMessageAsync<ManagedUserResponse>(pipe, cancellationToken);
    }

private static async Task<T> ReadPipeMessageAsync<T>(Stream pipe, CancellationToken cancellationToken) where T : class
    {
        using var reader = new StreamReader(pipe, leaveOpen: true);
        var line = await reader.ReadLineAsync(cancellationToken);
        return (line is null ? null : JsonSerializer.Deserialize<T>(line, PipeJson))
            ?? throw new InvalidDataException("The managed-account pipe returned an empty message.");
    }

    private static async Task WritePipeMessageAsync<T>(Stream pipe, T message, CancellationToken cancellationToken)
    {
        await using var writer = new StreamWriter(pipe, leaveOpen: true);
        await writer.WriteLineAsync(JsonSerializer.Serialize(message, PipeJson).AsMemory(), cancellationToken);
        await writer.FlushAsync(cancellationToken);
    }

    private static ManagedUserResponse CreateAccount(ManagedUserRequest request)
    {
        if (!IsGeneratedUserName(request.UserName) || request.Password is null || request.Password.Length < 24)
            throw new InvalidDataException("The generated username or password did not pass validation.");
        if (TryGetAccount(request.UserName, out _, out _)) throw new InvalidOperationException("The generated Windows username already exists. Try creating the account again.");
        var user = new UserInfo1
        {
            Name = request.UserName,
            Password = request.Password,
            Privilege = 1,
            Comment = OwnershipPrefix + request.AccountId.ToString("N"),
            Flags = 0x0001 | 0x10000
        };
        var status = NetUserAdd(null, 1, ref user, out _);
        if (status != 0) throw new Win32Exception((int)status, $"Windows could not create local user '{request.UserName}'.");
        try
        {
            if (!TryGetAccount(request.UserName, out var sid, out var comment) || comment != user.Comment)
                throw new InvalidOperationException("Windows created the account but Foxhole Multiboxer could not verify its ownership marker.");
            WriteProfileOwnershipMarker(sid, request.AccountId);
            return new(true, sid, null);
        }
        catch
        {
            _ = NetUserDel(null, request.UserName);
            throw;
        }
    }

    private static ManagedUserResponse ConfigureRtssSteamExclusions()
    {
        var installDirectory = FindRtssInstallDirectory();
        var profilesDirectory = Path.Combine(installDirectory, "Profiles");
        Directory.CreateDirectory(profilesDirectory);

        var changed = new List<string>();
        var backups = new List<string>();
        foreach (var executableName in new[] { "steam.exe", "steamwebhelper.exe" })
        {
            var path = Path.Combine(profilesDirectory, executableName + ".cfg");
            var existed = File.Exists(path);
            var original = existed ? File.ReadAllText(path) : string.Empty;
            var updated = DisableRtssHooking(original);
            if (string.Equals(original, updated, StringComparison.Ordinal)) continue;

            if (existed)
            {
                var backupPath = path + ".fmb-backup-" + DateTime.Now.ToString("yyyyMMdd-HHmmss-fff") + "-" + Guid.NewGuid().ToString("N")[..8];
                File.Copy(path, backupPath, overwrite: false);
                backups.Add(backupPath);
            }

            var temporaryPath = path + ".fmb-tmp-" + Guid.NewGuid().ToString("N");
            try
            {
                File.WriteAllText(temporaryPath, updated, new System.Text.UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
                File.Move(temporaryPath, path, overwrite: true);
                changed.Add(path);
            }
            finally
            {
                if (File.Exists(temporaryPath)) File.Delete(temporaryPath);
            }
        }

        var result = changed.Count == 0
            ? "RTSS was already configured to skip Steam and Steam WebHelper."
            : $"Updated {string.Join(" and ", changed.Select(Path.GetFileName))} to disable RTSS hooking for Steam and Steam WebHelper.";
        if (backups.Count > 0) result += Environment.NewLine + "Backups: " + string.Join("; ", backups);
        result += Environment.NewLine + "Foxhole's RTSS profile was not changed. Restart each managed Steam client to apply the exclusions.";
        return new(true, null, null, result);
    }

    private static string FindRtssInstallDirectory()
    {
        return TryFindRtssInstallDirectory()
            ?? throw new DirectoryNotFoundException("Foxhole Multiboxer could not find RTSS.exe. Start RTSS once or install RTSS in its standard Program Files folder, then retry.");
    }

    private static string? TryFindRtssInstallDirectory()
    {
        foreach (var process in Process.GetProcessesByName("RTSS"))
        {
            using (process)
            {
                try
                {
                    var executablePath = NativeWindowsUserLauncher.GetProcessImagePath(process.Id);
                    if (string.IsNullOrWhiteSpace(executablePath))
                        executablePath = process.MainModule?.FileName;
                    if (!string.IsNullOrWhiteSpace(executablePath)
                        && Path.GetFileName(executablePath).Equals("RTSS.exe", StringComparison.OrdinalIgnoreCase)
                        && File.Exists(executablePath))
                        return Path.GetDirectoryName(executablePath)!;
                }
                catch (Win32Exception) { }
                catch (InvalidOperationException) { }
            }
        }

        var candidates = new[]
        {
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "RivaTuner Statistics Server"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "RivaTuner Statistics Server")
        }.Where(path => !string.IsNullOrWhiteSpace(path)).Distinct(StringComparer.OrdinalIgnoreCase);

        foreach (var directory in candidates)
        {
            if (File.Exists(Path.Combine(directory, "RTSS.exe"))) return directory;
        }

        foreach (var view in new[] { RegistryView.Registry64, RegistryView.Registry32 })
        {
            try
            {
                using var baseKey = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, view);
                using var uninstall = baseKey.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall");
                if (uninstall is null) continue;
                foreach (var subKeyName in uninstall.GetSubKeyNames())
                {
                    using var app = uninstall.OpenSubKey(subKeyName);
                    var displayName = app?.GetValue("DisplayName") as string;
                    if (displayName?.Contains("RivaTuner Statistics Server", StringComparison.OrdinalIgnoreCase) != true) continue;
                    var location = app?.GetValue("InstallLocation") as string;
                    if (!string.IsNullOrWhiteSpace(location) && File.Exists(Path.Combine(location, "RTSS.exe"))) return location;
                }
            }
            catch (SecurityException) { }
            catch (UnauthorizedAccessException) { }
        }
        return null;
    }

    private static string DisableRtssHooking(string content)
    {
        var lines = content.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n').Split('\n').ToList();
        var hookingStart = lines.FindIndex(line => line.Trim().Equals("[Hooking]", StringComparison.OrdinalIgnoreCase));
        if (hookingStart < 0)
        {
            while (lines.Count > 0 && string.IsNullOrWhiteSpace(lines[^1])) lines.RemoveAt(lines.Count - 1);
            if (lines.Count > 0) lines.Add(string.Empty);
            lines.Add("[Hooking]");
            lines.Add("EnableHooking=0");
        }
        else
        {
            var sectionEnd = lines.FindIndex(hookingStart + 1, line =>
                line.TrimStart().StartsWith("[", StringComparison.Ordinal) && line.TrimEnd().EndsWith("]", StringComparison.Ordinal));
            if (sectionEnd < 0) sectionEnd = lines.Count;
            var keyLine = -1;
            for (var i = hookingStart + 1; i < sectionEnd; i++)
            {
                var trimmed = lines[i].TrimStart();
                var equalsIndex = trimmed.IndexOf('=');
                if (equalsIndex >= 0 && trimmed[..equalsIndex].Trim().Equals("EnableHooking", StringComparison.OrdinalIgnoreCase))
                {
                    keyLine = i;
                    break;
                }
            }
            if (keyLine >= 0) lines[keyLine] = "EnableHooking=0";
            else lines.Insert(sectionEnd, "EnableHooking=0");
        }
        return string.Join(Environment.NewLine, lines).TrimEnd() + Environment.NewLine;
    }

    private static ManagedUserResponse DeleteAccount(ManagedUserRequest request)
    {
        if (!IsGeneratedUserName(request.UserName) || string.IsNullOrWhiteSpace(request.Sid)) throw new InvalidDataException("The managed account identity is incomplete.");
        var accountExists = TryGetAccount(request.UserName, out var sid, out var comment);
        if (accountExists && !HasMatchingManagedOwnership(request.AccountId, request.Sid, sid, comment, GetProfileOwnershipMarker(sid)))
            throw new InvalidOperationException("Ownership verification failed during removal. The SID or Foxhole Multiboxer ownership marker changed; nothing was removed.");
        if (!accountExists)
        {
            sid = request.Sid;
            if (!HasProfileOwnershipMarker(sid, request.AccountId))
                throw new InvalidOperationException("The Windows user no longer exists and its Foxhole Multiboxer profile ownership marker is missing. Nothing was removed.");
        }
        var processes = GetProcessesForSid(sid);
        if (processes.Count > 0) throw new InvalidOperationException("The managed account still has running processes: " + string.Join(", ", processes));
        if (IsProfileLoaded(sid)) throw new InvalidOperationException("The managed account profile is still loaded. Sign out of that Windows user before removal.");

        var profile = GetProfilePath(sid);
        if (profile is not null)
        {
            if (!IsSafeManagedProfilePath(profile, request.UserName))
                throw new InvalidOperationException("The registered profile path is outside the standard local Users folder or is not named for this managed user. Nothing was removed.");
        }
        if (accountExists)
        {
            var status = NetUserDel(null, request.UserName);
            if (status != 0) throw new Win32Exception((int)status, $"Windows could not remove user '{request.UserName}'. Its profile was left intact.");
        }
        if (profile is not null && !DeleteProfileW(sid, profile, null))
            throw new Win32Exception(Marshal.GetLastWin32Error(), $"The Windows user was removed, but Windows could not clean the managed profile at '{profile}'. Its Foxhole Multiboxer ownership marker was retained so cleanup can be retried safely.");
        RemoveProfileOwnershipMarker(sid);
        return new(true, sid, null);
    }

    private static ManagedUserResponse GrantFoxholeSaveGamesAccess(ManagedUserRequest request)
    {
        if (!IsGeneratedUserName(request.UserName) || string.IsNullOrWhiteSpace(request.Sid)
            || !TryGetAccount(request.UserName, out var actualSid, out var comment)
            || !HasMatchingManagedOwnership(request.AccountId, request.Sid, actualSid, comment, GetProfileOwnershipMarker(actualSid)))
            throw new UnauthorizedAccessException("Ownership verification failed. No folder permissions were changed.");
        var profile = GetProfilePath(actualSid)
            ?? throw new DirectoryNotFoundException("The managed Windows profile has not been created yet. Launch Steam once for this account first.");
        if (!IsSafeManagedProfilePath(profile, request.UserName))
            throw new UnauthorizedAccessException("The registered profile path is outside this managed account's verified Windows profile.");
        var saveGames = Path.Combine(profile, "AppData", "Local", "Foxhole", "Saved", "SaveGames");
        EnsureNoReparsePoints(profile, saveGames, requireFinalDirectory: false);
        Directory.CreateDirectory(saveGames);
        var caller = WindowsIdentity.GetCurrent().User
            ?? throw new UnauthorizedAccessException("The current Windows user SID could not be determined.");
        var directory = new DirectoryInfo(saveGames);
        var security = directory.GetAccessControl();
        security.AddAccessRule(new FileSystemAccessRule(caller, FileSystemRights.Modify,
            InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
        directory.SetAccessControl(security);
        return new(true, actualSid, null, saveGames);
    }

    private static ManagedUserResponse PrepareFoxholeSettingsCopy(ManagedUserRequest request)
    {
        if (request.CopyTargets is not { Count: > 0 and <= 20 })
            throw new InvalidDataException("The managed-account shutdown list is invalid.");

        var currentSid = WindowsIdentity.GetCurrent().User?.Value;
        var verified = new List<(ManagedUserCopyTarget Target, string Sid)>();
        foreach (var target in request.CopyTargets)
        {
            if (!IsGeneratedUserName(target.UserName) || string.IsNullOrWhiteSpace(target.Sid)
                || !TryGetAccount(target.UserName, out var actualSid, out var comment)
                || !HasMatchingManagedOwnership(target.AccountId, target.Sid, actualSid, comment, GetProfileOwnershipMarker(actualSid)))
                throw new UnauthorizedAccessException($"Ownership verification failed for '{target.UserName}'. No processes were closed.");
            if (currentSid is not null && currentSid.Equals(actualSid, StringComparison.OrdinalIgnoreCase))
                throw new UnauthorizedAccessException("The Windows account running Foxhole Multiboxer is protected. No processes were closed.");
            verified.Add((target, actualSid));
        }

        var sidSet = verified.Select(value => value.Sid).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var initialProcesses = GetFoxholeProcessesForSids(sidSet);
        var normalCloseRequests = 0;
        foreach (var processInfo in initialProcesses)
        {
            try
            {
                if (!GetProcessSid(processInfo.ProcessId).Equals(processInfo.Sid, StringComparison.OrdinalIgnoreCase)) continue;
                normalCloseRequests += SendCloseToWindows(processInfo.ProcessId);
            }
            catch (ArgumentException) { }
            catch (InvalidOperationException) { }
            catch (Win32Exception) { }
        }

var gracefulDeadline = DateTime.UtcNow.AddSeconds(10);
        while (DateTime.UtcNow < gracefulDeadline && GetFoxholeProcessesForSids(sidSet).Count > 0)
            Thread.Sleep(400);
        var remaining = GetFoxholeProcessesForSids(sidSet);
        var summary = $"Sent {normalCloseRequests} normal Foxhole window-close request(s). Steam and other account processes were left running.";
        if (remaining.Count > 0) summary += $" Foxhole is still running: {string.Join(", ", remaining.Select(process => $"{process.ProcessName} (PID {process.ProcessId})"))}. Save/exit it normally, then refresh the dialog.";
        return new(true, null, null, summary);
    }

    private static int SendCloseToWindows(int processId)
    {
        var sent = 0;
        _ = EnumWindows((window, _) =>
        {
            GetWindowThreadProcessId(window, out var pid);
            if (pid == (uint)processId && PostMessage(window, 0x0010, 0, 0)) sent++;
            return true;
        }, 0);
        return sent;
    }

    private static IReadOnlyList<ManagedProcessSnapshot> GetProcessesForSids(IReadOnlySet<string> sids)
    {
        var results = new List<ManagedProcessSnapshot>();
        foreach (var process in Process.GetProcesses())
        {
            try
            {
                var sid = GetProcessSid(process.Id);
                if (sids.Contains(sid)) results.Add(new(process.Id, process.ProcessName, sid));
            }
            catch (ArgumentException) { }
            catch (InvalidOperationException) { }
            catch (Win32Exception) { }
            finally { process.Dispose(); }
        }
        return results;
    }

    private static IReadOnlyList<ManagedProcessSnapshot> GetFoxholeProcessesForSid(string sid) =>
        GetFoxholeProcessesForSids(new HashSet<string>([sid], StringComparer.OrdinalIgnoreCase));

    private static IReadOnlyList<ManagedProcessSnapshot> GetFoxholeProcessesForSids(IReadOnlySet<string> sids) =>
        GetProcessesForSids(sids).Where(process => process.ProcessName.Equals("War-Win64-Shipping", StringComparison.OrdinalIgnoreCase)).ToArray();

    private sealed record ManagedProcessSnapshot(int ProcessId, string ProcessName, string Sid);

    private static ManagedUserResponse CopyFoxholeSettings(ManagedUserRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.SourceSid) || request.CopyTargets is not { Count: > 0 and <= 20 })
            throw new InvalidDataException("The settings copy source or destination list is invalid.");

        string sourceProfile;
        if (request.SourceAccountId is null)
        {
            var currentSid = WindowsIdentity.GetCurrent().User?.Value;
            if (currentSid is null || !currentSid.Equals(request.SourceSid, StringComparison.OrdinalIgnoreCase))
                throw new UnauthorizedAccessException("The source profile must be the current Windows user or a verified managed by Foxhole Multiboxer account.");
            sourceProfile = GetProfilePath(currentSid) ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            var actualProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            if (!Path.GetFullPath(sourceProfile).Equals(Path.GetFullPath(actualProfile), StringComparison.OrdinalIgnoreCase))
                throw new UnauthorizedAccessException("The current Windows profile path could not be verified.");
        }
        else
        {
            if (request.SourceUserName is not { } sourceUserName || !IsGeneratedUserName(sourceUserName)
                || !TryGetAccount(sourceUserName, out var actualSid, out var comment)
                || !HasMatchingManagedOwnership(request.SourceAccountId.Value, request.SourceSid, actualSid, comment, GetProfileOwnershipMarker(actualSid)))
                throw new UnauthorizedAccessException("The source Windows account is not verified as managed by Foxhole Multiboxer.");
            sourceProfile = GetProfilePath(actualSid) ?? throw new InvalidOperationException("The source managed Windows profile has not been created.");
            if (!IsSafeManagedProfilePath(sourceProfile, sourceUserName))
                throw new UnauthorizedAccessException("The source profile path is outside the verified managed by Foxhole Multiboxer profile folder.");
        }

        var allFiles = FilesFor(sourceProfile, false).Concat(FilesFor(sourceProfile, true)).ToArray();
        var files = allFiles.Select(path => (Path: path, Name: Path.GetFileName(path))).ToArray();
        if (files.Length == 0) throw new InvalidOperationException("The selected source profile has no supported Foxhole settings files.");
        foreach (var file in files)
        {
            if ((File.GetAttributes(file.Path) & FileAttributes.ReparsePoint) != 0)
                throw new IOException($"The source settings file '{file.Name}' is a reparse point; no settings were copied.");
            if (new FileInfo(file.Path).Length > MaximumSettingsFileBytes)
                throw new IOException($"The source settings file '{file.Name}' is larger than the safe copy limit.");
        }

        var prepared = new List<(ManagedUserCopyTarget Target, string Profile, string ConfigDirectory, bool Players)>();
        foreach (var target in request.CopyTargets)
        {
            if (!IsGeneratedUserName(target.UserName) || !TryGetAccount(target.UserName, out var actualSid, out var comment)
                || !HasMatchingManagedOwnership(target.AccountId, target.Sid, actualSid, comment, GetProfileOwnershipMarker(actualSid)))
                throw new UnauthorizedAccessException($"Ownership verification failed for destination '{target.UserName}'. No changes were made to that account.");
            if (actualSid.Equals(request.SourceSid, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("The source profile cannot also be a destination.");
            var running = GetFoxholeProcessesForSid(actualSid);
            if (running.Count > 0) throw new InvalidOperationException($"Close Foxhole running as '{target.UserName}' before copying settings.");
            var profile = GetProfilePath(actualSid) ?? throw new InvalidOperationException($"The Windows profile for '{target.UserName}' has not been created. Launch Steam once with that account, then copy settings.");
            if (!Directory.Exists(profile))
                throw new InvalidOperationException($"The Windows profile for '{target.UserName}' has not been initialized. Launch Steam once with that account, then copy settings.");
            if (!IsSafeManagedProfilePath(profile, target.UserName))
                throw new UnauthorizedAccessException($"The profile path for '{target.UserName}' is outside its verified managed by Foxhole Multiboxer profile folder.");
            foreach (bool players in files.Select(f => f.Name.EndsWith(".sav", StringComparison.OrdinalIgnoreCase)).Distinct())
            {
                var configDirectory = SettingsDirectory(profile, players);
                EnsureNoReparsePoints(profile, configDirectory, requireFinalDirectory: false);
                prepared.Add((target, profile, configDirectory, players));
            }
        }

        var backupRoot = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "FoxholeMultiboxerV2", "SettingsBackups", "Foxhole", DateTimeOffset.UtcNow.ToString("yyyyMMdd-HHmmss-fff") + "-" + Guid.NewGuid().ToString("N"));
        var stages = new List<(ManagedUserCopyTarget Target, string ConfigDirectory, string BackupDirectory, string StageDirectory, HashSet<string> Existing, List<string> Committed, string[] Names)>();
        try
        {
            foreach (var item in prepared)
            {
                Directory.CreateDirectory(item.ConfigDirectory);
                EnsureNoReparsePoints(item.Profile, item.ConfigDirectory, requireFinalDirectory: true);
                var groupFiles = files.Where(f => f.Name.EndsWith(".sav", StringComparison.OrdinalIgnoreCase) == item.Players).ToArray();
                var targetBackup = Path.Combine(backupRoot, item.Target.UserName, item.Players ? "SaveGames" : "Config");
                var existedBefore = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var file in groupFiles)
                {
                    var destination = Path.Combine(item.ConfigDirectory, file.Name);
                    if (!File.Exists(destination)) continue;
                    if ((File.GetAttributes(destination) & FileAttributes.ReparsePoint) != 0)
                        throw new IOException($"Destination settings file '{destination}' is a reparse point; it was left untouched.");
                    Directory.CreateDirectory(targetBackup);
                    File.Copy(destination, Path.Combine(targetBackup, file.Name), overwrite: true);
                    existedBefore.Add(file.Name);
                }

                var staging = Path.Combine(item.ConfigDirectory, ".fmb-settings-" + Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(staging);
                stages.Add((item.Target, item.ConfigDirectory, targetBackup, staging, existedBefore, [], groupFiles.Select(f => f.Name).ToArray()));
                foreach (var file in groupFiles) File.Copy(file.Path, Path.Combine(staging, file.Name), overwrite: false);
            }
        }
        catch
        {
            foreach (var stage in stages)
                RemoveSettingsStagingDirectory(stage.StageDirectory);
            throw;
        }

        try
        {
            foreach (var stage in stages)
            foreach (var name in stage.Names)
            {
                var destination = Path.Combine(stage.ConfigDirectory, name);
                var originalAttributes = RemoveReadOnlyAttribute(destination);
                try { File.Move(Path.Combine(stage.StageDirectory, name), destination, overwrite: true); }
                catch
                {
                    if (originalAttributes is { } attributes) File.SetAttributes(destination, attributes);
                    throw;
                }
                stage.Committed.Add(name);
            }
        }
        catch (Exception copyError)
        {
            var rollbackErrors = new List<string>();
            foreach (var stage in stages.AsEnumerable().Reverse())
            foreach (var name in stage.Committed.AsEnumerable().Reverse())
            {
                var destination = Path.Combine(stage.ConfigDirectory, name);
                try
                {
                    RemoveReadOnlyAttribute(destination);
                    if (stage.Existing.Contains(name)) File.Copy(Path.Combine(stage.BackupDirectory, name), destination, overwrite: true);
                    else if (File.Exists(destination)) File.Delete(destination);
                }
                catch (Exception rollbackError) { rollbackErrors.Add($"{destination}: {rollbackError.Message}"); }
            }
            var message = rollbackErrors.Count == 0
                ? $"The settings copy failed and Foxhole Multiboxer restored files it had already replaced. Backups remain at '{backupRoot}'."
                : $"The settings copy failed and Foxhole Multiboxer could not restore every changed file. Backups are retained at '{backupRoot}'. {string.Join("; ", rollbackErrors)}";
            throw new IOException($"{message}\n\n{copyError.Message}", copyError);
        }
        finally
        {
            foreach (var stage in stages)
                RemoveSettingsStagingDirectory(stage.StageDirectory);
        }

        var summary = stages.Select(stage =>
            $"{stage.Target.UserName}: {stage.Committed.Count} file(s)" + (Directory.Exists(stage.BackupDirectory) ? $", backup at {stage.BackupDirectory}" : ""));
        return new(true, null, null, "Copied Foxhole settings.\n" + string.Join("\n", summary));
    }

    private static FileAttributes? RemoveReadOnlyAttribute(string path)
    {
        if (!File.Exists(path)) return null;
        var attributes = File.GetAttributes(path);
        if ((attributes & FileAttributes.ReparsePoint) != 0)
            throw new IOException($"The settings file '{path}' is a reparse point.");
        if ((attributes & FileAttributes.ReadOnly) == 0) return null;
        File.SetAttributes(path, attributes & ~FileAttributes.ReadOnly);
        return attributes;
    }

    private static void RemoveSettingsStagingDirectory(string path)
    {
        try
        {
            if (!Directory.Exists(path) || (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0) return;
            foreach (var file in Directory.EnumerateFiles(path))
            {
                RemoveReadOnlyAttribute(file);
                File.Delete(file);
            }
            Directory.Delete(path);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    internal static bool IsOwnershipMarker(Guid accountId, string? value) => Guid.TryParseExact(value, "N", out var parsed) && parsed == accountId;
    internal static bool HasMatchingManagedOwnership(Guid accountId, string? recordedSid, string actualSid, string? comment, string? registryMarker) =>
        !string.IsNullOrWhiteSpace(recordedSid)
        && actualSid.Equals(recordedSid, StringComparison.OrdinalIgnoreCase)
        && HasMatchingManagedOwnership(accountId, actualSid, comment, registryMarker);
    internal static bool HasMatchingManagedOwnership(Guid accountId, string actualSid, string? comment, string? registryMarker) =>
        !string.IsNullOrWhiteSpace(actualSid)
        && comment == OwnershipPrefix + accountId.ToString("N")
        && IsOwnershipMarker(accountId, registryMarker);

    private static string ProfileOwnershipMarker(Guid accountId) => accountId.ToString("N");
    private static bool HasProfileOwnershipMarker(string sid, Guid accountId)
        => IsOwnershipMarker(accountId, GetProfileOwnershipMarker(sid));
    private static string? GetProfileOwnershipMarker(string sid)
    {
        var normalizedSid = new SecurityIdentifier(sid).Value;
        using var key = Registry.LocalMachine.OpenSubKey($@"{ManagedAccountRegistryPath}\{normalizedSid}");
        return key?.GetValue(ProfileOwnershipValue) as string;
    }
    private static void WriteProfileOwnershipMarker(string sid, Guid accountId)
    {
        var normalizedSid = new SecurityIdentifier(sid).Value;
        using var key = Registry.LocalMachine.CreateSubKey($@"{ManagedAccountRegistryPath}\{normalizedSid}", writable: true)
            ?? throw new InvalidOperationException("Foxhole Multiboxer could not add its profile ownership marker.");
        key.SetValue(ProfileOwnershipValue, ProfileOwnershipMarker(accountId), RegistryValueKind.String);
    }
    private static void RemoveProfileOwnershipMarker(string sid)
    {
        var normalizedSid = new SecurityIdentifier(sid).Value;
        using var parent = Registry.LocalMachine.OpenSubKey(ManagedAccountRegistryPath, writable: true);
        parent?.DeleteSubKeyTree(normalizedSid, throwOnMissingSubKey: false);
    }

    private static bool IsGeneratedUserName(string? name) => name is { Length: 16 } && name.StartsWith("FMB_", StringComparison.Ordinal) && name.Skip(4).All(Uri.IsHexDigit);

    private static bool TryGetAccount(string name, out string sid, out string comment)
    {
        sid = ""; comment = "";
        var status = NetUserGetInfo(null, name, 1, out var buffer);
        if (status == 2221) return false;
        if (status != 0) throw new Win32Exception((int)status, $"Windows could not inspect local user '{name}'.");
        try { comment = Marshal.PtrToStructure<UserInfo1>(buffer).Comment ?? ""; }
        finally { _ = NetApiBufferFree(buffer); }
        sid = LookupSid(name);
        return true;
    }

    private static string LookupSid(string name)
    {
        uint sidLength = 0, domainLength = 0;
        _ = LookupAccountName(null, name, IntPtr.Zero, ref sidLength, IntPtr.Zero, out domainLength, out _);
        var sid = Marshal.AllocHGlobal(checked((int)sidLength));
        var domain = Marshal.AllocHGlobal(checked((int)Math.Max(1, domainLength) * sizeof(char)));
        try
        {
            domainLength = Math.Max(1, domainLength);
            if (!LookupAccountName(null, name, sid, ref sidLength, domain, out domainLength, out _)) throw new Win32Exception(Marshal.GetLastWin32Error());
            return new SecurityIdentifier(sid).Value;
        }
        finally { Marshal.FreeHGlobal(sid); Marshal.FreeHGlobal(domain); }
    }

    private static bool IsSafeManagedProfilePath(string profile, string userName)
    {
        using var list = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion\ProfileList");
        var root = list?.GetValue("ProfilesDirectory") as string;
        root = Path.GetFullPath(Environment.ExpandEnvironmentVariables(string.IsNullOrWhiteSpace(root) ? Path.Combine(Path.GetPathRoot(Environment.GetFolderPath(Environment.SpecialFolder.Windows))!, "Users") : root));
        var normalized = Path.GetFullPath(profile).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var prefix = root.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
        var leaf = Path.GetFileName(normalized);
        var current = Path.GetFullPath(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (!normalized.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
            || normalized.Equals(current, StringComparison.OrdinalIgnoreCase)
            || !(leaf.Equals(userName, StringComparison.OrdinalIgnoreCase) || leaf.StartsWith(userName + ".", StringComparison.OrdinalIgnoreCase))) return false;
        try
        {
            if (Directory.Exists(root) && (File.GetAttributes(root) & FileAttributes.ReparsePoint) != 0) return false;
            if (Directory.Exists(normalized) && (File.GetAttributes(normalized) & FileAttributes.ReparsePoint) != 0) return false;
        }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
        return true;
    }

    private static string? GetOwnedManagedProfilePath(GameAccount account)
    {
        if (!account.ManagedWindowsAccount || !IsGeneratedUserName(account.WindowsUserName)
            || !TryGetAccount(account.WindowsUserName, out var actualSid, out var comment)
            || !HasMatchingManagedOwnership(account.Id, account.WindowsUserSid, actualSid, comment, GetProfileOwnershipMarker(actualSid)))
            throw new InvalidOperationException("Foxhole Multiboxer could not verify the source account's ownership.");
        var profile = GetProfilePath(actualSid);
        if (profile is null) return null;
        if (!IsSafeManagedProfilePath(profile, account.WindowsUserName))
            throw new InvalidOperationException("The source account profile path is outside its verified managed profile folder.");
        return profile;
    }

    private static string FoxholeConfigDirectory(string profilePath) =>
        Path.GetFullPath(Path.Combine(profilePath, "AppData", "Local", "Foxhole", "Saved", "Config", "WindowsNoEditor"));

    private static void EnsureNoReparsePoints(string profilePath, string targetDirectory, bool requireFinalDirectory)
    {
        var profile = Path.GetFullPath(profilePath).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var target = Path.GetFullPath(targetDirectory);
        var relative = Path.GetRelativePath(profile, target);
        if (Path.IsPathRooted(relative) || relative == ".." || relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            throw new UnauthorizedAccessException("The Foxhole settings path is not inside the verified Windows profile.");

        var current = profile;
        if (Directory.Exists(current) && (File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
            throw new IOException("The Windows profile folder is a reparse point; Foxhole Multiboxer will not follow it.");
        foreach (var segment in relative.Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries))
        {
            current = Path.Combine(current, segment);
            if (File.Exists(current) && !Directory.Exists(current))
                throw new IOException($"A file blocks the Foxhole settings folder path: {current}");
            if (Directory.Exists(current) && (File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                throw new IOException($"The Foxhole settings path contains a reparse point: {current}");
        }
        if (requireFinalDirectory && !Directory.Exists(target))
            throw new DirectoryNotFoundException($"Foxhole settings folder was not found: {target}");
    }

    private static string? GetProfilePath(string sid)
    {
        using var key = Registry.LocalMachine.OpenSubKey($@"SOFTWARE\Microsoft\Windows NT\CurrentVersion\ProfileList\{sid}");
        var path = key?.GetValue("ProfileImagePath") as string;
        if (string.IsNullOrWhiteSpace(path)) return null;
        return Path.GetFullPath(Environment.ExpandEnvironmentVariables(path));
    }

    private static long GetProfileBytes(string path)
    {
        long bytes = 0;
        var pending = new Stack<string>(); pending.Push(path);
        while (pending.Count > 0)
        {
            var directory = pending.Pop();
            try
            {
                foreach (var entry in Directory.EnumerateFileSystemEntries(directory))
                {
                    try
                    {
                        var attributes = File.GetAttributes(entry);
                        if ((attributes & FileAttributes.ReparsePoint) != 0) continue;
                        if ((attributes & FileAttributes.Directory) != 0) pending.Push(entry);
                        else bytes += new FileInfo(entry).Length;
                    }
                    catch (UnauthorizedAccessException) { }
                    catch (IOException) { }
                }
            }
            catch (UnauthorizedAccessException) { }
            catch (IOException) { }
        }
        return bytes;
    }

    private static bool IsProfileLoaded(string sid)
    {
        try
        {
            using var key = Registry.Users.OpenSubKey(sid, writable: false);
            return key is not null;
        }
        catch (UnauthorizedAccessException) { return true; }
        catch (SecurityException) { return true; }
    }

    private delegate bool EnumWindowsCallback(nint window, nint data);

    private static IReadOnlyList<string> GetProcessesForSid(string sid)
    {
        var results = new List<string>();
        foreach (var process in Process.GetProcesses())
        {
            try
            {
                if (GetProcessSid(process.Id).Equals(sid, StringComparison.OrdinalIgnoreCase))
                    results.Add($"{process.ProcessName} (PID {process.Id})");
            }
            catch { }
            finally { process.Dispose(); }
        }
        return results;
    }

    private static string GetProcessSid(int pid)
    {
        var process = OpenProcess(0x1000, false, (uint)pid);
        if (process == 0) return "";
        try
        {
            if (!OpenProcessToken(process, 0x0008, out var token)) return "";
            try
            {
                _ = GetTokenInformation(token, 1, 0, 0, out var size);
                var buffer = Marshal.AllocHGlobal(size);
                try
                {
                    if (!GetTokenInformation(token, 1, buffer, size, out _)) return "";
                    var sidPointer = Marshal.ReadIntPtr(buffer);
                    return new SecurityIdentifier(sidPointer).Value;
                }
                finally { Marshal.FreeHGlobal(buffer); }
            }
            finally { CloseHandle(token); }
        }
        finally { CloseHandle(process); }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct UserInfo1
    {
        [MarshalAs(UnmanagedType.LPWStr)] public string? Name;
        [MarshalAs(UnmanagedType.LPWStr)] public string? Password;
        public uint PasswordAge;
        public uint Privilege;
        [MarshalAs(UnmanagedType.LPWStr)] public string? HomeDirectory;
        [MarshalAs(UnmanagedType.LPWStr)] public string? Comment;
        public uint Flags;
        [MarshalAs(UnmanagedType.LPWStr)] public string? ScriptPath;
    }

    [DllImport("Netapi32.dll", CharSet = CharSet.Unicode)] private static extern uint NetUserAdd(string? servername, uint level, ref UserInfo1 buffer, out uint parameterError);
    [DllImport("Netapi32.dll", CharSet = CharSet.Unicode)] private static extern uint NetUserGetInfo(string? servername, string username, uint level, out IntPtr buffer);
    [DllImport("Netapi32.dll", CharSet = CharSet.Unicode)] private static extern uint NetUserDel(string? servername, string username);
    [DllImport("Netapi32.dll")] private static extern uint NetApiBufferFree(IntPtr buffer);
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern bool LookupAccountName(string? systemName, string accountName, IntPtr sid, ref uint sidSize, IntPtr referencedDomainName, out uint domainSize, out int use);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern IntPtr OpenProcess(uint desiredAccess, bool inheritHandle, uint processId);
    [DllImport("advapi32.dll", SetLastError = true)] private static extern bool OpenProcessToken(IntPtr process, uint desiredAccess, out IntPtr token);
    [DllImport("advapi32.dll", SetLastError = true)] private static extern bool GetTokenInformation(IntPtr token, int tokenInformationClass, IntPtr tokenInformation, int tokenInformationLength, out int returnLength);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool CloseHandle(IntPtr handle);
    [DllImport("userenv.dll", CharSet = CharSet.Unicode, EntryPoint = "DeleteProfileW", SetLastError = true)] private static extern bool DeleteProfileW(string sid, string profilePath, string? backupPath);
    [DllImport("user32.dll")] private static extern bool EnumWindows(EnumWindowsCallback callback, nint data);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(nint window, out uint processId);
    [DllImport("user32.dll", SetLastError = true)] private static extern bool PostMessage(nint window, uint message, nint wParam, nint lParam);
}
