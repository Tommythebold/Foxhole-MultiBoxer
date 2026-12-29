using System.IO;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace FoxholeMultiboxer.Services;

public sealed record DiagnosticExportResult(string FilePath, int EventsIncluded, int EventsRedacted);
public static partial class DiagnosticExporter
{
    public static async Task<DiagnosticExportResult> ExportAsync(string logPath, string zipPath, CancellationToken cancellationToken = default)
    {
        var lines = File.Exists(logPath) ? await File.ReadAllLinesAsync(logPath, cancellationToken) : [];
        var safeLines = new List<string>();
        var redacted = 0;
        foreach (var line in lines)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                using var json = JsonDocument.Parse(line);
                var root = json.RootElement;
                var level = root.TryGetProperty("level", out var lvl) ? lvl.GetString() ?? "Information" : "Information";
                var message = root.TryGetProperty("message", out var msg) ? msg.GetString() ?? "" : "";
                if (ContainsSecretMaterial(message)) { redacted++; continue; }
                var time = root.TryGetProperty("timeUtc", out var timestamp) ? timestamp.GetString() : null;
                var sanitized = SanitizePaths(message);
                safeLines.Add(JsonSerializer.Serialize(new { timeUtc = time, level, message = sanitized }));
            }
            catch (JsonException) { redacted++; }
        }

        var fullPath = Path.GetFullPath(zipPath);
        Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
        await using var file = new FileStream(fullPath, FileMode.Create, FileAccess.ReadWrite, FileShare.None, 16 * 1024, useAsync: true);
        using (var archive = new ZipArchive(file, ZipArchiveMode.Create, leaveOpen: true))
        {
            var env = $"App: Foxhole Multiboxer 2.0\nVersion: {typeof(DiagnosticExporter).Assembly.GetName().Version}\nOS: {Environment.OSVersion}\nArchitecture: {RuntimeInformation.ProcessArchitecture}\n.NET: {Environment.Version}\nProcessor count: {Environment.ProcessorCount}\nLog events included: {safeLines.Count}\nLog events omitted or redacted: {redacted}\n\nConfiguration, account names, usernames, Steam arguments and credentials are not included.\n";
            await WriteEntryAsync(archive, "environment.txt", env, cancellationToken);
            await WriteEntryAsync(archive, "sanitized-log.jsonl", string.Join(Environment.NewLine, safeLines), cancellationToken);
        }
        return new DiagnosticExportResult(fullPath, safeLines.Count, redacted);
    }

    public static string SanitizePaths(string message)
    {
        var sanitized = AbsolutePathRegex().Replace(message, "[path]");
        sanitized = WindowsSidRegex().Replace(sanitized, "[sid]");
        sanitized = GuidRegex().Replace(sanitized, "[id]");
        return WindowsAccountRegex().Replace(sanitized, "[account]");
    }

    private static bool ContainsSecretMaterial(string message)
    {
        var lowered = message.ToLowerInvariant();
        return lowered.Contains("-login", StringComparison.Ordinal) || lowered.Contains("password", StringComparison.Ordinal) ||
            lowered.Contains("passwd", StringComparison.Ordinal) || lowered.Contains("credential", StringComparison.Ordinal) ||
            lowered.Contains("steam guard", StringComparison.Ordinal) || lowered.Contains("access token", StringComparison.Ordinal);
    }

    private static async Task WriteEntryAsync(ZipArchive archive, string name, string contents, CancellationToken token)
    {
        var entry = archive.CreateEntry(name, CompressionLevel.Optimal);
        await using var stream = entry.Open();
        await using var writer = new StreamWriter(stream, new UTF8Encoding(false));
        await writer.WriteAsync(contents.AsMemory(), token);
    }

    [GeneratedRegex("""(?i)(?:[a-z]:\\|\\\\)[^\r\n"'<>|]+""")]
    private static partial Regex AbsolutePathRegex();

    [GeneratedRegex(@"(?i)\bS-\d-\d+(?:-\d+)+\b")]
    private static partial Regex WindowsSidRegex();

    [GeneratedRegex(@"(?i)\b[0-9a-f]{8}-(?:[0-9a-f]{4}-){3}[0-9a-f]{12}\b")]
    private static partial Regex GuidRegex();

    [GeneratedRegex(@"(?i)\b[a-z0-9_.-]+\\[a-z0-9_.-]+\b")]
    private static partial Regex WindowsAccountRegex();
}
