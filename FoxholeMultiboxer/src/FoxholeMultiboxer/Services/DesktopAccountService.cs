using System.IO;
using System.Security.Principal;
using System.Text.RegularExpressions;
using FoxholeMultiboxer.Models;

namespace FoxholeMultiboxer.Services;

public static class DesktopAccountService
{
    public static GameAccount EnsureConfigured(AppConfiguration configuration)
    {
        var currentSid = WindowsIdentity.GetCurrent().User?.Value
            ?? throw new InvalidOperationException("The current Windows user SID could not be determined.");
        configuration.Accounts ??= [];
        var account = configuration.Accounts.FirstOrDefault(item => item.Backend == LaunchBackend.DesktopWindowsUser)
            ?? configuration.Accounts.FirstOrDefault(item => !item.ManagedWindowsAccount && IsCurrentUser(item, currentSid));
        if (account is null)
        {
            account = new GameAccount { Name = "Desktop", Selected = true };
            configuration.Accounts.Add(account);
        }

        account.Backend = LaunchBackend.DesktopWindowsUser;
        account.ManagedWindowsAccount = false;
        account.WindowsUserName = Environment.UserName;
        account.WindowsDomain = Environment.UserDomainName;
        account.WindowsUserSid = currentSid;
        var steamUserName = FindCurrentSteamUserName(configuration.SteamPath);
        if (!string.IsNullOrWhiteSpace(steamUserName))
        {
            account.SteamUserName = steamUserName;
            account.Name = steamUserName;
        }
        account.IsMain = true;
        account.Selected = true;
        foreach (var other in configuration.Accounts.Where(item => item.Id != account.Id)) other.IsMain = false;

        configuration.Accounts.Remove(account);
        configuration.Accounts.Insert(0, account);
        return account;
    }

    private static string? FindCurrentSteamUserName(string steamPath)
    {
        try
        {
            var steamRoot = Path.GetDirectoryName(Path.GetFullPath(steamPath));
            if (string.IsNullOrWhiteSpace(steamRoot)) return null;
            var loginUsersPath = Path.Combine(steamRoot, "config", "loginusers.vdf");
            if (!File.Exists(loginUsersPath)) return null;

            var text = File.ReadAllText(loginUsersPath);
            var users = Regex.Matches(text, "\\\"(?<id>\\d{17})\\\"\\s*\\{(?<body>[^{}]*)\\}", RegexOptions.Singleline);
            var recent = users.Cast<Match>().FirstOrDefault(match =>
                Regex.IsMatch(match.Groups["body"].Value, "\\\"MostRecent\\\"\\s*\\\"1\\\"", RegexOptions.IgnoreCase))
                ?? users.Cast<Match>().FirstOrDefault(match =>
                    Regex.IsMatch(match.Groups["body"].Value, "\\\"AutoLogin\\\"\\s*\\\"1\\\"", RegexOptions.IgnoreCase));
            if (recent is null) return null;

            var accountName = Regex.Match(recent.Groups["body"].Value,
                "\\\"AccountName\\\"\\s*\\\"(?<name>[^\\\"]+)\\\"", RegexOptions.IgnoreCase);
            return accountName.Success ? accountName.Groups["name"].Value : null;
        }
        catch (IOException) { return null; }
        catch (UnauthorizedAccessException) { return null; }
        catch (ArgumentException) { return null; }
    }

    private static bool IsCurrentUser(GameAccount account, string currentSid)
    {
        if (!string.IsNullOrWhiteSpace(account.WindowsUserSid))
            return string.Equals(account.WindowsUserSid, currentSid, StringComparison.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(account.WindowsUserName) || string.IsNullOrWhiteSpace(account.WindowsDomain)) return false;
        try
        {
            var sid = new NTAccount(account.WindowsDomain, account.WindowsUserName).Translate(typeof(SecurityIdentifier));
            return string.Equals(sid.Value, currentSid, StringComparison.OrdinalIgnoreCase);
        }
        catch (IdentityNotMappedException) { return false; }
        catch (ArgumentException) { return false; }
    }
}
