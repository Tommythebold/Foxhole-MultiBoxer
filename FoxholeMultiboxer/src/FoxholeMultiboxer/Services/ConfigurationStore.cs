using System.IO;
using System.Text.Json;
using FoxholeMultiboxer.Models;

namespace FoxholeMultiboxer.Services;

public sealed class ConfigurationStore
{
    private readonly string _directory;
    private readonly SemaphoreSlim _writeGate = new(1, 1);
    private readonly JsonSerializerOptions _options = new() { WriteIndented = true };
    public string DirectoryPath => _directory;
    public string FilePath => Path.Combine(_directory, "config.json");

    public ConfigurationStore(string? directory = null) =>
        _directory = directory ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "FoxholeMultiboxerV2");

    public AppConfiguration Load()
    {
        Directory.CreateDirectory(_directory);
        if (!File.Exists(FilePath)) return new AppConfiguration();
        using var stream = File.OpenRead(FilePath);
        return Validate(JsonSerializer.Deserialize<AppConfiguration>(stream, _options));
    }

    public async Task<AppConfiguration> LoadAsync(CancellationToken cancellationToken = default)
    {
        Directory.CreateDirectory(_directory);
        if (!File.Exists(FilePath)) return new AppConfiguration();
        await using var stream = File.OpenRead(FilePath);
        return Validate(await JsonSerializer.DeserializeAsync<AppConfiguration>(stream, _options, cancellationToken));
    }

    private static AppConfiguration Validate(AppConfiguration? config)
    {
        if (config is null || config.Accounts.Any(account => !Enum.IsDefined(account.Backend)))
            throw new InvalidDataException("The configuration contains an unsupported account type.");
        return config;
    }

    public async Task SaveAsync(AppConfiguration config, CancellationToken cancellationToken = default)
    {
        await _writeGate.WaitAsync(cancellationToken);
        try
        {
            Directory.CreateDirectory(_directory);
            var temp = FilePath + ".tmp";
            var bytes = JsonSerializer.SerializeToUtf8Bytes(Validate(config), _options);
            await File.WriteAllBytesAsync(temp, bytes, cancellationToken);
            if (File.Exists(FilePath))
                File.Replace(temp, FilePath, FilePath + ".bak");
            else
                File.Move(temp, FilePath);
        }
        finally
        {
            _writeGate.Release();
        }
    }
}
