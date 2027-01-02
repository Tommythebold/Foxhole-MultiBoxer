using System.ComponentModel;
using System.Runtime.CompilerServices;

namespace FoxholeMultiboxer.Models;

public enum LaunchBackend { DesktopWindowsUser = 1, NativeWindowsUser = 2 }
public enum BackgroundInputAction { AutoClick, AutoWalk, AutoReverse, RightHold, VSpam, TrainSlow }

public sealed class GameAccount : INotifyPropertyChanged
{
    private string _name = "";
    private string _displayName = "";
    private string _steamUserName = "";
    private string _windowsUserName = "";
    private string _windowsDomain = "";
    private string _steamArguments = "";
    private LaunchBackend _backend = LaunchBackend.NativeWindowsUser;
    private bool _selected = true;
    private bool _isMain;
    private bool _useDisplayName;

    public Guid Id { get; set; } = Guid.NewGuid();
    public string Name { get => _name; set => Set(ref _name, value); }
    public string DisplayName { get => _displayName; set => Set(ref _displayName, value); }
    public string SteamUserName { get => _steamUserName; set => Set(ref _steamUserName, value); }
    public string WindowsUserName { get => _windowsUserName; set => Set(ref _windowsUserName, value); }
    public string WindowsDomain { get => _windowsDomain; set => Set(ref _windowsDomain, value); }
    public string WindowsUserSid { get; set; } = "";
    public bool ManagedWindowsAccount { get; set; }
    public string SteamArguments { get => _steamArguments; set => Set(ref _steamArguments, value); }
    public LaunchBackend Backend { get => _backend; set => Set(ref _backend, value); }
    public string BackendLabel => Backend switch
    {
        LaunchBackend.DesktopWindowsUser => "Desktop · unmanaged",
        LaunchBackend.NativeWindowsUser => "Native Windows User",
        _ => Backend.ToString()
    };
    public bool Selected { get => _selected; set => Set(ref _selected, value); }
    public bool IsMain { get => _isMain; set => Set(ref _isMain, value); }
    public bool UseDisplayName { get => _useDisplayName; set => Set(ref _useDisplayName, value); }
    public int AutoClickIntervalMs { get; set; } = 50;
    public string Label => UseDisplayName && !string.IsNullOrWhiteSpace(DisplayName) ? DisplayName : Name;

    public event PropertyChangedEventHandler? PropertyChanged;
    private void Set<T>(ref T field, T value, [CallerMemberName] string? property = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return;
        field = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(property));
        if (property is nameof(Backend)) PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(BackendLabel)));
        if (property is nameof(DisplayName) or nameof(Name) or nameof(UseDisplayName))
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Label)));
    }
}

public sealed class AppConfiguration
{
    public int SchemaVersion { get; set; } = 1;
    public string SteamPath { get; set; } = @"C:\Program Files (x86)\Steam\steam.exe";
    public bool NativeSteamDisableGpu { get; set; }
    public bool NativeSteamDisableControllers { get; set; } = true;
    public string NativeRtssSteamExclusionStamp { get; set; } = "";
    public bool NativeRtssFixCompleted { get; set; }
    public string LastNotifiedReleaseTag { get; set; } = "";
    public bool SequentialClosePassedSteam { get; set; }
    public bool StartSteamMinimized { get; set; }
    public string UiBackgroundImage { get; set; } = "FoxholeWallpaper.png";
    public bool UiBackgroundCycleEnabled { get; set; }
    public int UiBackgroundCycleMinutes { get; set; } = 10;
    public string FoxholePath { get; set; } = @"C:\Program Files (x86)\Steam\steamapps\common\Foxhole\War\Binaries\Win64\War-Win64-Shipping.exe";
    public int AutoClickIntervalMs { get; set; } = 50;
    public int AutoClickX { get; set; }
    public int AutoClickY { get; set; }
    public int TrainSlowIntervalMs { get; set; } = 3400;
    public int TrainSlowHoldMs { get; set; } = 2000;
    public Dictionary<string, string> InputOutputKeys { get; set; } = new(StringComparer.OrdinalIgnoreCase)
    {
        ["AutoWalk"] = "W", ["AutoReverse"] = "S", ["VSpam"] = "V", ["TrainSlow"] = "W"
    };
    public Dictionary<string, string> GlobalHotkeys { get; set; } = new(StringComparer.OrdinalIgnoreCase)
    {
        ["AutoClick"] = "", ["AutoWalk"] = "", ["AutoReverse"] = "", ["RightHold"] = "",
        ["VSpam"] = "", ["TrainSlow"] = "", ["LastGame"] = "", ["NextGame"] = "",
        ["SwitchSlot"] = "", ["Swap"] = "", ["SwapFirst"] = "", ["ShowFoxhole"] = "",
        ["ShowSteam"] = "", ["TogglePreviews"] = ""
    };
    public Dictionary<Guid, string> AccountSwapHotkeys { get; set; } = [];
    public bool GameHotkeysEnabled { get; set; } = true;
    public List<WindowLayoutPreset> WindowLayouts { get; set; } = [];
    public List<Guid?> WindowLayoutFavorites { get; set; } = Enumerable.Repeat<Guid?>(null, 4).ToList();
    public bool AutoEnforceLayout { get; set; }
    public bool ForceBorderlessWindows { get; set; }
    public Guid? LastFoxholeAccountId { get; set; }
    public Guid? AutoEnforcedLayoutId { get; set; }
    public PreviewLayoutPreset PreviewSettings { get; set; } = new();
    public List<PreviewLayoutPreset> PreviewLayouts { get; set; } = [];
    public Dictionary<string, int> PreviewTimerMinutes { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    public bool ShowPreviewTimers { get; set; } = true;
    public OverlayOptions Overlays { get; set; } = new();
    public List<WorkflowPreset> WorkflowPresets { get; set; } = [];
    public List<Guid?> WorkflowFavorites { get; set; } = Enumerable.Repeat<Guid?>(null, 8).ToList();
    public KeepOnlineRecovery? KeepOnlineRecovery { get; set; }
    public List<GameAccount> Accounts { get; set; } = [];
}
public sealed class KeepOnlineRecovery
{
    public Guid WorkflowId { get; set; }
    public List<Guid> AccountIds { get; set; } = [];
    public int MaxOnline { get; set; } = 1;
    public DateTimeOffset SavedAtUtc { get; set; } = DateTimeOffset.UtcNow;
}

public sealed class OverlayOptions
{
    public bool ShowGameIdentity { get; set; }
    public bool ShowStatus { get; set; } = true;
    public bool FlashOnFocus { get; set; }
    public bool ShowSlot { get; set; } = true;
    public bool ShowAccount { get; set; } = true;
    public string VerticalPosition { get; set; } = "Top";
    public string HorizontalPosition { get; set; } = "Center";
    public int FontSize { get; set; } = 18;
}
