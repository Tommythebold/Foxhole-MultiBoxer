using System.IO;
using System.Text.Json;
using System.Windows;
using FoxholeMultiboxer.Models;
using FoxholeMultiboxer.Services;

namespace FoxholeMultiboxer;

public partial class App : Application
{
    private static readonly SemaphoreSlim LogWriteGate = new(1, 1);
    private static readonly SemaphoreSlim DiagnosticWriteGate = new(1, 1);
    private Mutex? _singleInstance;
    private bool _ownsSingleInstance;
    private readonly ConfigurationStore _store = new();
    private AppConfiguration _configuration = new();

    protected override async void OnStartup(StartupEventArgs e)
    {
        WriteStartupTrace("OnStartup entered", begin: true);
        AppDomain.CurrentDomain.UnhandledException += (_, args) => WriteStartupTrace("Unhandled exception: " + args.ExceptionObject);
        base.OnStartup(e);
        WriteStartupTrace("WPF startup initialized");
        DispatcherUnhandledException += OnDispatcherUnhandledException;
        if (e.Args.Length == 2 && e.Args[0] == "--managed-user-helper")
        {
            try { await ManagedWindowsAccountService.RunElevatedHelperAsync(e.Args[1]); }
            catch (Exception ex) { MessageBox.Show($"Managed Windows account helper failed: {ex.Message}", "Foxhole Multiboxer 2.0", MessageBoxButton.OK, MessageBoxImage.Error); }
            Shutdown();
            return;
        }
        _singleInstance = new Mutex(initiallyOwned: false, "Local\\FoxholeMultiboxer_NativeHotkeys");
        _ownsSingleInstance = TryAcquireSingleInstanceMutex();
        WriteStartupTrace($"Single-instance lock acquired: {_ownsSingleInstance}");
        PreviousManagerCleanupResult? cleanup = null;
        if (!_ownsSingleInstance)
        {
            try
            {
                cleanup = await PreviousManagerInstanceCloser.CloseOlderInstancesAsync();
                _ownsSingleInstance = TryAcquireSingleInstanceMutex();
            }
            catch (Exception ex)
            {
                MessageBox.Show($"Foxhole Multiboxer could not close an older manager instance safely. No new hotkeys were started.\n\n{ex.Message}",
                    "Could not replace previous Foxhole Multiboxer instance", MessageBoxButton.OK, MessageBoxImage.Error);
                Shutdown(-1);
                return;
            }
        }
        if (!_ownsSingleInstance)
        {
            var detail = cleanup is null
                ? "An existing Foxhole Multiboxer instance owns the single-instance lock."
                : $"Foxhole Multiboxer requested normal closure and stopped {cleanup.ForceStopped} leftover instance(s), but {cleanup.Remaining} instance(s) are still running.";
            MessageBox.Show($"Foxhole Multiboxer could not open because an older manager instance is still active. No duplicate hotkeys were started.\n\n{detail}",
                "Could not replace previous Foxhole Multiboxer instance", MessageBoxButton.OK, MessageBoxImage.Warning);
            Shutdown();
            return;
        }
        try
        {
            WriteStartupTrace("Loading configuration");
            _configuration = _store.Load();
            WriteStartupTrace("Configuration loaded; constructing main window");
            var window = new MainWindow(_configuration, _store);
            WriteStartupTrace("Main window constructed");
            MainWindow = window;
            window.Show();
            WriteStartupTrace("Main window shown");
            await WriteLogAsync("Information", "Application started");
            await WriteLaunchDiagnosticAsync("application_started", "Local launch diagnostics enabled by AppData marker.");
        }
        catch (Exception ex)
        {
            WriteStartupTrace("Startup failed: " + ex);
            MessageBox.Show($"Foxhole Multiboxer could not load its configuration.\n\n{ex.Message}", "Startup error", MessageBoxButton.OK, MessageBoxImage.Error);
            Shutdown(-1);
        }
    }

    private static void WriteStartupTrace(string message, bool begin = false)
    {
        try
        {
            var directory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "FoxholeMultiboxerV2");
            Directory.CreateDirectory(directory);
            var path = Path.Combine(directory, "startup.log");
            var entry = $"{DateTimeOffset.Now:O} PID {Environment.ProcessId}: {message}{Environment.NewLine}";
            if (begin) File.WriteAllText(path, entry);
            else File.AppendAllText(path, entry);
        }
        catch {  }
    }

    private bool TryAcquireSingleInstanceMutex()
    {
        try { return _singleInstance!.WaitOne(0); }
        catch (AbandonedMutexException) { return true; }
    }

    private async void OnDispatcherUnhandledException(object sender, System.Windows.Threading.DispatcherUnhandledExceptionEventArgs e)
    {
        e.Handled = true;
        await WriteLogAsync("Error", $"Unhandled UI exception: {e.Exception}");
        MessageBox.Show($"The requested operation could not finish.\n\n{e.Exception.Message}\n\nDetails were written to the Foxhole Multiboxer log.", "Foxhole Multiboxer 2.0", MessageBoxButton.OK, MessageBoxImage.Error);
    }

    internal async Task WriteLogAsync(string level, string message)
    {
        await LogWriteGate.WaitAsync();
        try
        {
            Directory.CreateDirectory(_store.DirectoryPath);
            var entry = JsonSerializer.Serialize(new { timeUtc = DateTimeOffset.UtcNow, level, message });
            await File.AppendAllTextAsync(Path.Combine(_store.DirectoryPath, "app.log.jsonl"), entry + Environment.NewLine);
        }
        catch {  }
        finally { LogWriteGate.Release(); }
    }

    internal bool LocalLaunchDiagnosticsEnabled => File.Exists(Path.Combine(_store.DirectoryPath, "local-launch-diagnostics.enabled"));

    internal async Task WriteLaunchDiagnosticAsync(string eventName, string details)
    {
        if (!LocalLaunchDiagnosticsEnabled) return;
        await DiagnosticWriteGate.WaitAsync();
        try
        {
            Directory.CreateDirectory(_store.DirectoryPath);
            var entry = JsonSerializer.Serialize(new { timeUtc = DateTimeOffset.UtcNow, eventName, details });
            await File.AppendAllTextAsync(Path.Combine(_store.DirectoryPath, "launch-diagnostics.jsonl"), entry + Environment.NewLine);
        }
        catch {  }
        finally { DiagnosticWriteGate.Release(); }
    }

    internal void WriteLogSync(string level, string message)
    {
        LogWriteGate.Wait();
        try
        {
            Directory.CreateDirectory(_store.DirectoryPath);
            var entry = JsonSerializer.Serialize(new { timeUtc = DateTimeOffset.UtcNow, level, message });
            File.AppendAllText(Path.Combine(_store.DirectoryPath, "app.log.jsonl"), entry + Environment.NewLine);
        }
        catch {  }
        finally { LogWriteGate.Release(); }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        if (_ownsSingleInstance) _singleInstance?.ReleaseMutex();
        _singleInstance?.Dispose();
        base.OnExit(e);
    }
}
