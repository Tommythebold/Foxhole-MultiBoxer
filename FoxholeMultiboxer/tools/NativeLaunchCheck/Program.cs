using FoxholeMultiboxer.Models;
using FoxholeMultiboxer.Services;

var config = await new ConfigurationStore().LoadAsync();
var accounts = config.Accounts.Where(a => a.Backend == LaunchBackend.NativeWindowsUser).ToArray();
if (accounts.Length == 0) { Console.WriteLine("No native accounts configured."); return 1; }
var launcher = new AccountLauncher();
if (args.Length == 2 && args[0] is "--steam" or "--steam-gpu" or "--steam-nojoy")
{
    var account = accounts.Single(a => a.Name.Equals(args[1], StringComparison.OrdinalIgnoreCase));
    if (args[0] == "--steam-gpu") account.SteamArguments += " -cef-disable-gpu";
    if (args[0] == "--steam-nojoy") { config.NativeSteamDisableGpu = false; account.SteamArguments += " -nojoy"; }
    using var process = await launcher.LaunchAsync(config, account, launchGame: false);
    Console.WriteLine($"{account.Name}: Steam launch accepted, PID {process?.Id}");
    return 0;
}
if (args.Length == 2 && args[0] == "--game")
{
    Console.WriteLine($"Launcher executable: {Environment.ProcessPath}");
    var account = accounts.Single(a => a.Name.Equals(args[1], StringComparison.OrdinalIgnoreCase));
    using var process = await launcher.LaunchAsync(config, account, launchGame: true);
    Console.WriteLine($"{account.Name}: Foxhole request sent to Steam, PID {process?.Id}");
    await Task.Delay(TimeSpan.FromSeconds(20));
    foreach (var game in System.Diagnostics.Process.GetProcessesByName("War-Win64-Shipping"))
        using (game) Console.WriteLine($"Foxhole PID {game.Id}");
    return 0;
}
foreach (var account in accounts)
{
    try
    {
        using var process = await launcher.LaunchAsync(config, account, launchGame: false);
        Console.WriteLine($"{account.Name}: Steam launch accepted, PID {process?.Id}");
    }
    catch (Exception ex) { Console.WriteLine($"{account.Name}: {ex.GetType().Name}: {ex.Message}"); }
    await Task.Delay(TimeSpan.FromSeconds(12));
}
await Task.Delay(TimeSpan.FromSeconds(20));
foreach (var process in System.Diagnostics.Process.GetProcessesByName("steam"))
{
    using (process)
    {
        try { Console.WriteLine($"Steam PID {process.Id}: {process.MainModule?.FileName}"); }
        catch (Exception) { Console.WriteLine($"Steam PID {process.Id}: path unavailable"); }
    }
}
return 0;
