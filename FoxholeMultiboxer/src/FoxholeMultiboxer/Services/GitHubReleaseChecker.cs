using System.Net.Http;
using System.Reflection;
using System.Text.RegularExpressions;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace FoxholeMultiboxer.Services;

public sealed record GitHubReleaseInfo(string TagName, string Name, Uri ReleaseUrl, bool IsNewerVersion);

public sealed class GitHubReleaseChecker
{
    public static readonly Uri ReleasesPage = new("https://github.com/Tommythebold/Foxhole-MultiBoxer/releases");
    private static readonly Uri LatestReleaseApi = new("https://api.github.com/repos/Tommythebold/Foxhole-MultiBoxer/releases/latest");
    private static readonly HttpClient Client = CreateClient();

    public async Task<GitHubReleaseInfo?> CheckLatestAsync(CancellationToken cancellationToken = default)
    {
        using var response = await Client.GetAsync(LatestReleaseApi, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        if (response.StatusCode == System.Net.HttpStatusCode.NotFound) return null;
        response.EnsureSuccessStatusCode();
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        var release = await JsonSerializer.DeserializeAsync<GitHubReleaseResponse>(stream, cancellationToken: cancellationToken);
        if (release is null || string.IsNullOrWhiteSpace(release.TagName) ||
            !Uri.TryCreate(release.HtmlUrl, UriKind.Absolute, out var releaseUrl) ||
            releaseUrl.Scheme != Uri.UriSchemeHttps || !releaseUrl.Host.Equals("github.com", StringComparison.OrdinalIgnoreCase))
            return null;

        var assembly = Assembly.GetEntryAssembly();
        var informationalVersion = assembly?.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        var currentVersion = ParseVersion(informationalVersion ?? "") ?? NormalizeVersion(assembly?.GetName().Version ?? new Version(0, 0));
        var latestVersion = ParseVersion(release.TagName);
        return new GitHubReleaseInfo(release.TagName, string.IsNullOrWhiteSpace(release.Name) ? release.TagName : release.Name,
            releaseUrl, latestVersion is null || latestVersion > currentVersion);
    }

    private static Version? ParseVersion(string tag)
    {
        var match = Regex.Match(tag.Trim(), @"(?:^|[^0-9])v?(?<version>\d+(?:\.\d+){0,3})(?:-[0-9A-Za-z.-]+)?(?:\+[0-9A-Za-z.-]+)?$", RegexOptions.CultureInvariant);
        if (!match.Success || !Version.TryParse(match.Groups["version"].Value, out var version)) return null;
        return NormalizeVersion(version);
    }

    private static Version NormalizeVersion(Version version) =>
        new(version.Major, Math.Max(0, version.Minor), Math.Max(0, version.Build));

    private static HttpClient CreateClient()
    {
        var client = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("FoxholeMultiboxer-UpdateChecker/2.0");
        client.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
        return client;
    }

    private sealed class GitHubReleaseResponse
    {
        [JsonPropertyName("tag_name")] public string TagName { get; init; } = "";
        [JsonPropertyName("name")] public string Name { get; init; } = "";
        [JsonPropertyName("html_url")] public string HtmlUrl { get; init; } = "";
    }
}
