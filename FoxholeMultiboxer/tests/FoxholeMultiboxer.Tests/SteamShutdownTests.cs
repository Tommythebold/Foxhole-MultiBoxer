using FoxholeMultiboxer.Models;
using FoxholeMultiboxer.Services;
using Xunit;

namespace FoxholeMultiboxer.Tests;

public sealed class SteamShutdownTests
{
    [Theory]
    [InlineData(LaunchBackend.NativeWindowsUser, true, false)]
    [InlineData(LaunchBackend.NativeWindowsUser, false, true)]
    public void Main_steam_is_always_protected(LaunchBackend backend, bool isMain, bool expected)
    {
        var account = new GameAccount { Backend = backend, IsMain = isMain };
        Assert.Equal(expected, SteamShutdownService.CanCloseAccount(account));
    }

    [Fact]
    public async Task Selecting_only_main_steam_never_requests_shutdown()
    {
        var account = new GameAccount { Name = "Main", IsMain = true, Selected = true };
        var result = await new SteamShutdownService().CloseSelectedAsync([account], new HashSet<Guid> { account.Id });
        Assert.Equal(0, result.Closed);
        Assert.Contains(result.Issues, issue => issue.Contains("protected"));
    }

    [Theory]
    [InlineData("alt", "main", "alt", "instance", true)]
    [InlineData("main", "main", "main", "instance", false)]
    [InlineData("alt", "main", "main", "instance", false)]
    [InlineData("alt", "main", "alt", "shared", false)]
    [InlineData(null, "main", "alt", "instance", false)]
    [InlineData("alt", null, "alt", "instance", false)]
    [InlineData("alt", "main", null, "instance", false)]
    public void Native_close_requires_distinct_owner_and_exact_instance(string? sid, string? current, string? owner, string? path, bool expected)
    {
        var account = new GameAccount { Backend = LaunchBackend.NativeWindowsUser };
        Assert.Equal(expected, SteamShutdownService.MatchesIsolatedNativeIdentity(account, sid, current, owner, path, "instance"));
        account.IsMain = true;
        Assert.False(SteamShutdownService.MatchesIsolatedNativeIdentity(account, sid, current, owner, path, "instance"));
    }

    [Theory]
    [InlineData("-shutdown", true)]
    [InlineData("-silent \"-ShUtDoWn\"", true)]
    [InlineData("-restart", true)]
    [InlineData("-master_ipc_name_override=Steam", true)]
    [InlineData("-silent -cef-disable-gpu", false)]
    public void Dangerous_launch_arguments_are_blocked(string arguments, bool expected) =>
        Assert.Equal(expected, AccountLauncher.HasUnsafeArguments(arguments));
}
