using System.IO;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Collections.Concurrent;
using System.Windows.Media.Imaging;
using System.Xml.Linq;
using FoxholeMultiboxer.Models;

namespace FoxholeMultiboxer.Services;
public sealed class SteamAvatarService
{
    private static readonly HttpClient Client = new() { Timeout = TimeSpan.FromSeconds(12) };
    private readonly ConcurrentDictionary<Guid, Task<BitmapImage?>> _pending = new();
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _downloadGates = new(StringComparer.Ordinal);
    private readonly string _cacheDirectory = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "FoxholeMultiboxerV2", "avatars");

    public BitmapImage? TryLoadCached(GameAccount account, AppConfiguration? configuration = null)
    {
        var id = FindSteamId(account, configuration);
        if (id is null) return null;
        var path = CachePath(id);
        return File.Exists(path) ? Load(path) : null;
    }

    public async Task<BitmapImage?> LoadAsync(GameAccount account, AppConfiguration? configuration = null,
        CancellationToken cancellationToken = default, bool forceRefresh = false)
    {
        var id = FindSteamId(account, configuration);
        if (id is null) return null;
        if (forceRefresh) return await DownloadAsync(id, cancellationToken, forceRefresh: true);
        var task = _pending.GetOrAdd(account.Id, _ => DownloadAsync(id, cancellationToken, forceRefresh: false));
        var avatar = await task;
        _pending.TryRemove(account.Id, out _);
        return avatar;
    }

    private async Task<BitmapImage?> DownloadAsync(string id, CancellationToken cancellationToken, bool forceRefresh)
    {
        var gate = _downloadGates.GetOrAdd(id, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken);
        var path = CachePath(id);

        try
        {
            Directory.CreateDirectory(_cacheDirectory);
            if (!forceRefresh && File.Exists(path)) return Load(path);
            var profile = await Client.GetStringAsync($"https://steamcommunity.com/profiles/{id}/?xml=1", cancellationToken);
            var avatarUrl = XDocument.Parse(profile).Descendants("avatarFull").FirstOrDefault()?.Value;
            if (string.IsNullOrWhiteSpace(avatarUrl)) return null;
            var image = await Client.GetByteArrayAsync(avatarUrl, cancellationToken);
            var temporaryPath = path + ".tmp-" + Guid.NewGuid().ToString("N");
            try
            {
                await File.WriteAllBytesAsync(temporaryPath, image, cancellationToken);
                File.Move(temporaryPath, path, overwrite: true);
            }
            finally
            {
                if (File.Exists(temporaryPath)) File.Delete(temporaryPath);
            }
            return Load(path);
        }
        catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException or IOException or System.Xml.XmlException)
        {
            return File.Exists(path) ? Load(path) : null;
        }
        finally { gate.Release(); }
    }

    private static string? FindSteamId(GameAccount account, AppConfiguration? configuration)
    {
        var steamRoot = account.Backend == LaunchBackend.DesktopWindowsUser && configuration is not null
            ? Path.GetDirectoryName(Path.GetFullPath(configuration.SteamPath))!
            : NativeSteamInstanceService.InstanceDirectory(account.Id);
        var path = Path.Combine(steamRoot, "config", "loginusers.vdf");
        if (!File.Exists(path)) return null;

        try
        {
            var text = File.ReadAllText(path);
            var users = Regex.Matches(text, "\\\"(?<id>\\d{17})\\\"\\s*\\{(?<body>[^{}]*)\\}", RegexOptions.Singleline);
            var entries = users.Cast<Match>().ToArray();
            var matched = entries.FirstOrDefault(match =>
                Regex.IsMatch(match.Groups["body"].Value, "\\\"MostRecent\\\"\\s*\\\"1\\\"", RegexOptions.IgnoreCase))
                ?? entries.FirstOrDefault(match =>
                    Regex.IsMatch(match.Groups["body"].Value, "\\\"AutoLogin\\\"\\s*\\\"1\\\"", RegexOptions.IgnoreCase));
            if (matched is null && !string.IsNullOrWhiteSpace(account.SteamUserName))
                matched = users.Cast<Match>().FirstOrDefault(match =>
                    Regex.IsMatch(match.Groups["body"].Value, "\\\"(AccountName|PersonaName)\\\"\\s*\\\"" + Regex.Escape(account.SteamUserName) + "\\\"", RegexOptions.IgnoreCase));
            return (matched ?? (entries.Length == 1 ? entries[0] : null))?.Groups["id"].Value;
        }
        catch (IOException) { return null; }
        catch (UnauthorizedAccessException) { return null; }
    }

    private string CachePath(string steamId) => Path.Combine(_cacheDirectory, steamId + ".jpg");

    private static BitmapImage Load(string path)
    {
        using var stream = File.OpenRead(path);
        var bitmap = new BitmapImage();
        bitmap.BeginInit();
        bitmap.CacheOption = BitmapCacheOption.OnLoad;
        bitmap.DecodePixelWidth = 96;
        bitmap.StreamSource = stream;
        bitmap.EndInit();
        bitmap.Freeze();
        return bitmap;
    }
}
