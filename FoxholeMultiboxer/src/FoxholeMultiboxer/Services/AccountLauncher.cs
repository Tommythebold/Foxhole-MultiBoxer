using System.Diagnostics;
using System.Text.RegularExpressions;
using FoxholeMultiboxer.Models;

namespace FoxholeMultiboxer.Services;

public sealed class AccountLauncher
{
    private readonly NativeWindowsUserLauncher _nativeLauncher;
    private readonly DesktopWindowsUserLauncher _desktopLauncher;

    public AccountLauncher(NativeWindowsUserLauncher? nativeLauncher = null, Action<string, string>? nativeLog = null,
        DesktopWindowsUserLauncher? desktopLauncher = null, ManagedWindowsAccountService? managedWindowsAccounts = null)
    {
        _nativeLauncher = nativeLauncher ?? new NativeWindowsUserLauncher(log: nativeLog, managedWindowsAccounts: managedWindowsAccounts);
        _desktopLauncher = desktopLauncher ?? new DesktopWindowsUserLauncher();
    }

    public Task<Process?> LaunchAsync(AppConfiguration config, GameAccount account, bool launchGame, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (HasCredentialArguments(account.SteamArguments))
            throw new InvalidOperationException("Steam -login username/password arguments are not supported. Authenticate through Steam to keep secrets out of Foxhole Multiboxer configuration and process command lines.");
        if (HasUnsafeArguments(account.SteamArguments))
            throw new InvalidOperationException("Steam shutdown, restart and IPC override arguments are blocked to protect other accounts.");

return Task.Factory.StartNew<Process?>(() => account.Backend switch
        {
            LaunchBackend.DesktopWindowsUser => _desktopLauncher.Launch(config, account, launchGame, cancellationToken),
            LaunchBackend.NativeWindowsUser => _nativeLauncher.Launch(config, account, launchGame, cancellationToken),
            _ => throw new InvalidOperationException($"Unsupported account launch backend: {account.Backend}.")
        }, cancellationToken, TaskCreationOptions.LongRunning, TaskScheduler.Default);
    }

    internal static bool HasUnsafeArguments(string arguments) =>
        Regex.IsMatch(arguments, @"(?i)(?:^|[\s""])-(?:shutdown|exit|restart|master_ipc_name_override)(?=$|[\s""=])");

    private static bool HasCredentialArguments(string arguments) => Regex.IsMatch(arguments, @"(?i)(?:^|\s)-login\s+(?:""[^""]*""|\S+)\s+(?:""[^""]*""|\S+)");

}
