using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Interop;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;
using FoxholeMultiboxer.Models;
using FoxholeMultiboxer.Services;
using FluentWindow = Wpf.Ui.Controls.FluentWindow;

namespace FoxholeMultiboxer;

public partial class MainWindow : FluentWindow
{
    private readonly AppConfiguration _configuration;
    private readonly ConfigurationStore _store;
    private readonly AccountLauncher _launcher;
    private readonly SteamAvatarService _steamAvatars = new();
    private readonly GitHubReleaseChecker _releaseChecker = new();
    private readonly WindowsCredentialVault _credentialVault = new();
    private readonly ManagedWindowsAccountService _managedWindowsAccounts = new();
    private readonly WindowDiscovery _discovery = new();
    private readonly WindowEventMonitor _windowEvents = new();
    private readonly ProcessMetricsService _metrics = new();
    private readonly SequentialLaunchWorkflow _workflow = new();
    private readonly KeepOnlineWorkflow _keepOnlineWorkflow = new();
    private readonly SteamProcessWaiter _steamProcessWaiter = new();
    private readonly BackgroundInputController _inputs;
    private readonly GlobalHotkeyManager _hotkeys = new();
    private readonly ObservableCollection<GameAccount> _accounts;
    private readonly ObservableCollection<AccountRowPresentation> _accountRows = [];
    private readonly ObservableCollection<GameWindow> _windows = [];
    private readonly ObservableCollection<WindowLayoutPreset> _layouts;
    private readonly List<PreviewLayoutPreset> _previewLayouts;
    private readonly ObservableCollection<ProcessMetric> _processMetrics = [];
    private GameAccount? _accountDragCandidate;
    private Point _accountDragStart;
    private readonly DispatcherTimer _accountDragAutoScrollTimer = new() { Interval = TimeSpan.FromMilliseconds(25) };
    private int _accountDragScrollDirection;
    private double _accountDragScrollSpeed;
    private IReadOnlyList<DisplayMonitor> _monitors;
    private readonly DispatcherTimer _scanTimer = new() { Interval = TimeSpan.FromSeconds(5) };
    private readonly DispatcherTimer _windowEventDebounce = new() { Interval = TimeSpan.FromMilliseconds(100) };
    private readonly DispatcherTimer _overlayTimer = new() { Interval = TimeSpan.FromMilliseconds(200) };
    private readonly DispatcherTimer _releaseCheckTimer = new() { Interval = TimeSpan.FromHours(6) };
    private readonly OverlayManager _overlays = new();
    private readonly SemaphoreSlim _saveGate = new(1, 1);
    private readonly SemaphoreSlim _windowRefreshGate = new(1, 1);
    private int _windowRefreshQueued;
    private int _foregroundUiUpdatePending;
    private string _page = "Accounts";
    private bool _shutdownCleanupDone;
    private bool _overlayUiReady;
    private bool _overlayWasActive;
    private Task<ProcessMetricsSnapshot>? _metricsTask;
    private bool _closingSteam;
    private int _steamRecoveryScanInProgress;
    private bool _minimizingAllSteam;
    private bool _launchingAllSteam;
    private GitHubReleaseInfo? _availableRelease;
    private bool _updateNotificationTestMode;
    private bool _releaseCheckInProgress;
    private bool _launchInProgress;
    private readonly Dictionary<Guid, string> _activeLaunchStatuses = [];
    private readonly Dictionary<string, string> _diagnosticProcesses = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<nint, string> _diagnosticWindows = [];
    private bool _syncSequentialStartAccount;
    private bool _syncSequentialConcurrency;
    private CancellationTokenSource? _selectedLaunchCancellation;
    private nint _lastFocusedGameWindow;
    private GameWindow[] _hotkeyWindows = [];
    private GameAccount[] _hotkeyAccounts = [];
    private CancellationTokenSource? _workflowCancellation;
    private Task? _workflowTask;

    public MainWindow(AppConfiguration configuration, ConfigurationStore store)
    {
        InitializeComponent();
        GlassWindowTheme.ApplyIcon(this);
        _accountDragAutoScrollTimer.Tick += AccountDragAutoScrollTimer_Tick;
        _syncSequentialConcurrency = true;
        ModernSequentialConcurrencyCombo.SelectedIndex = 0;
        SequentialConcurrencyCombo.SelectedIndex = 0;
        _syncSequentialConcurrency = false;
        Loaded += MainWindow_Loaded;
        _releaseCheckTimer.Tick += ReleaseCheckTimer_Tick;
        StateChanged += (_, _) => UpdateWindowChromeState();
        DashboardNav.IsChecked = true;
        _configuration = configuration;
        UiBackgrounds.Initialize(_configuration);
        MainWallpaperImage.Source = UiBackgrounds.LoadImage();
        UiBackgrounds.Changed += UiBackgrounds_Changed;
        DesktopAccountService.EnsureConfigured(_configuration);
        StartSteamMinimizedToggle.IsChecked = _configuration.StartSteamMinimized;
        UpdateStartSteamMinimizedToggleVisual();
        _configuration.Overlays ??= new OverlayOptions();
        _configuration.Overlays.ShowStatus = true;
        _configuration.Overlays.HorizontalPosition = "Center";
        _configuration.WindowLayoutFavorites ??= Enumerable.Repeat<Guid?>(null, 4).ToList();
        while (_configuration.WindowLayoutFavorites.Count < 4) _configuration.WindowLayoutFavorites.Add(null);
        _store = store;
        _launcher = new AccountLauncher(nativeLog: (level, message) => ((App)Application.Current).WriteLogSync(level, message),
            managedWindowsAccounts: _managedWindowsAccounts);
        _inputs = new BackgroundInputController(configuration);
        _inputs.StateChanged += InputStateChanged;
        _hotkeys.ActionTriggered += action =>
        {
            if (Enum.TryParse<BackgroundInputAction>(action, true, out var inputAction))
                _ = ToggleInputFromHotkeyAsync(inputAction);
            else
                _ = Dispatcher.BeginInvoke(() => HandleHotkeyAction(action));
        };
        _hotkeys.MouseWheelTriggered += (delta, shift, control, alt) =>
            _ = Dispatcher.BeginInvoke(() => HandleHotkeyMouseWheel(delta, shift, control, alt));
        SourceInitialized += MainWindow_SourceInitialized;
        _windowEvents.WindowsChanged += WindowEvents_WindowsChanged;
        _windowEvents.ForegroundChanged += (_, _) =>
        {
            if (Interlocked.Exchange(ref _foregroundUiUpdatePending, 1) != 0) return;
            _ = Dispatcher.BeginInvoke(() =>
            {
                Volatile.Write(ref _foregroundUiUpdatePending, 0);
                if (!_overlayUiReady || _shutdownCleanupDone) return;
                var options = _configuration.Overlays;
                var active = options.ShowGameIdentity || options.ShowStatus || options.FlashOnFocus;
                if (active || _overlayWasActive)
                    _overlays.Update(OrderGameWindows(), options, BuildActivityStatus());
                _overlayWasActive = active;
                var previousFocusedGameWindow = _lastFocusedGameWindow;
                TrackFocusedGameWindow();
                HighlightPreviews();
                if (_lastFocusedGameWindow != previousFocusedGameWindow) UpdateFloatingPreviewHotkeys();
            });
        };
        _windowEventDebounce.Tick += (_, _) => { _windowEventDebounce.Stop(); RefreshWindows(); };
        _accounts = new ObservableCollection<GameAccount>(_configuration.Accounts);
        AccountRows.ItemsSource = _accountRows;
        _accounts.CollectionChanged += (_, _) => RefreshAccountRows();
        _layouts = new ObservableCollection<WindowLayoutPreset>(_configuration.WindowLayouts);
        foreach (var layout in _layouts.Where(layout => layout.FillDisplay && layout.Name.Equals("Fullscreen stack", StringComparison.OrdinalIgnoreCase)))
            layout.Name = "Windowed fullscreen stack";
        _configuration.PreviewLayouts ??= [];
        _previewLayouts = _configuration.PreviewLayouts;
        _monitors = WindowLayoutService.GetMonitors();
        AccountsGrid.ItemsSource = _accounts;
        WindowsGrid.ItemsSource = _windows;
        LayoutPresetCombo.ItemsSource = _layouts;
        for (var i = 0; i < 4; i++)
        {
            var favorite = new Button { Tag = i, MinWidth = 112, Content = $"Favorite {i + 1}: —" };
            favorite.Click += LayoutFavorite_Click;
            LayoutFavoritesGrid.Children.Add(favorite);
        }
        RefreshLayoutFavorites();
        PerformanceGrid.ItemsSource = _processMetrics;
        _configuration.WorkflowPresets ??= [];
        _configuration.WorkflowFavorites ??= Enumerable.Repeat<Guid?>(null, 8).ToList();
        while (_configuration.WorkflowFavorites.Count < 8) _configuration.WorkflowFavorites.Add(null);
        WorkflowPresetCombo.ItemsSource = _configuration.WorkflowPresets;
        RefreshWorkflowSummary();
        for (var i = 0; i < 8; i++)
        {
            var slot = i;
            var favorite = new Button { Tag = slot, MinWidth = 112, Content = $"Favorite {i + 1}: —" };
            favorite.Click += WorkflowFavorite_Click;
            WorkflowFavoritesGrid.Children.Add(favorite);
        }
        RefreshWorkflowFavorites();
        StartWorkflowButton.IsEnabled = false;
        MonitorCombo.ItemsSource = _monitors;
        PreviewLayoutCombo.ItemsSource = _previewLayouts;
        PreviewLayoutCombo.SelectedIndex = _previewLayouts.Count > 0 ? 0 : -1;
        ShowGameIdentityCheck.IsChecked = _configuration.Overlays.ShowGameIdentity;
        ShowStatusOverlayCheck.IsChecked = _configuration.Overlays.ShowStatus;
        FlashFocusIdentityCheck.IsChecked = _configuration.Overlays.FlashOnFocus;
        OverlayShowSlotCheck.IsChecked = _configuration.Overlays.ShowSlot;
        OverlayShowAccountCheck.IsChecked = _configuration.Overlays.ShowAccount;
        OverlayVerticalCombo.SelectedIndex = _configuration.Overlays.VerticalPosition switch { "Middle" => 1, "Bottom" => 2, _ => 0 };
        OverlayHorizontalCombo.SelectedIndex = _configuration.Overlays.HorizontalPosition switch { "Center" => 1, "Right" => 2, _ => 0 };
        OverlayFontSizeSlider.Value = Math.Clamp(_configuration.Overlays.FontSize, 10, 48);
        OverlayFontSizeText.Text = $"{(int)OverlayFontSizeSlider.Value} pt";
        _overlayUiReady = true;
        _overlayTimer.Tick += (_, _) =>
        {
            var options = _configuration.Overlays;
            var active = options.ShowGameIdentity || options.ShowStatus || options.FlashOnFocus;
            if (active || _overlayWasActive)
                _overlays.Update(OrderGameWindows(), options, BuildActivityStatus());
            _overlayWasActive = active;
            TrackFocusedGameWindow();
            HighlightPreviews();
        };
        _overlayTimer.Start();
        InitializePreviews();
        MonitorCombo.SelectedIndex = _monitors.Count > 0 ? 0 : -1;
        LayoutPresetCombo.SelectedItem = _layouts.FirstOrDefault(item => item.Id == _configuration.AutoEnforcedLayoutId) ?? _layouts.FirstOrDefault();
        AutoEnforceLayoutCheck.IsChecked = _configuration.AutoEnforceLayout;
        ForceBorderlessCheck.IsChecked = _configuration.ForceBorderlessWindows;
        AccountsGrid.SelectedIndex = _accounts.Count > 0 ? 0 : -1;
        UpdateStats();
        UpdateSettings();
        RefreshWindows();
        _scanTimer.Tick += (_, _) => { RefreshWindows(); if (_page == "Performance") RefreshPerformance(); _ = CheckForUnresponsiveSteamAsync(); };
        _scanTimer.Start();
        _ = CheckForUnresponsiveSteamAsync();
        UpdateSelectionState();
        Closing += MainWindow_Closing;
    }

    private async Task SaveAsync()
    {
        await _saveGate.WaitAsync();
        try
        {
            _configuration.Accounts = _accounts.ToList();
            _configuration.WindowLayouts = _layouts.ToList();
            _configuration.AccountSwapHotkeys ??= [];
            var previousAccountBindingCount = _configuration.AccountSwapHotkeys.Count;
            var accountIds = _accounts.Select(account => account.Id).ToHashSet();
            foreach (var staleId in _configuration.AccountSwapHotkeys.Keys.Where(id => !accountIds.Contains(id)).ToArray())
                _configuration.AccountSwapHotkeys.Remove(staleId);
            await _store.SaveAsync(_configuration);
            if (previousAccountBindingCount != _configuration.AccountSwapHotkeys.Count && IsLoaded)
                RegisterHotkeys(new WindowInteropHelper(this).Handle);
            ConfigStatusText.Text = "Saved";
        }
        catch (Exception ex)
        {
            ConfigStatusText.Text = "Save failed";
            StatusText.Text = $"Configuration save failed: {ex.Message}";
            await ((App)Application.Current).WriteLogAsync("Error", $"Configuration save failed: {ex.Message}");
        }
        finally { _saveGate.Release(); }
    }

    private async void MainWindow_Loaded(object sender, RoutedEventArgs e)
    {
        await SaveAsync();
        await PromptForNativeSteamRtssFixAsync();
        _ = CheckForReleaseUpdateAsync();
        _releaseCheckTimer.Start();
        var recovery = _configuration.KeepOnlineRecovery;
        if (recovery is null) return;
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        var selectedAccounts = _accounts.Where(account => recovery.AccountIds.Contains(account.Id)).ToList();
        if (selectedAccounts.Count == 0)
        {
            StatusText.Text = "An interrupted keep-online workflow referenced accounts that no longer exist; its resume record was cleared.";
            await ClearKeepOnlineRecoveryAsync();
            return;
        }

        var availablePreset = _configuration.WorkflowPresets.FirstOrDefault(preset => preset.Id == recovery.WorkflowId);
        var name = availablePreset?.Name ?? "Keep-online recovery";
        var accountList = string.Join(Environment.NewLine, selectedAccounts.Select(account => $"• {account.Label}"));
        var answer = MessageBox.Show(this,
            $"A keep-online workflow was interrupted while Foxhole Multiboxer was closed. Resume '{name}' with a target of {Math.Clamp(recovery.MaxOnline, 1, Math.Min(10, selectedAccounts.Count))} online client(s)?\n\nSelected accounts:\n{accountList}\n\nFoxhole Multiboxer will count existing Foxhole windows only when it can associate them with one of these accounts. It will leave all current windows open and request launches only for missing slots.",
            "Resume keep-online workflow", MessageBoxButton.YesNo, MessageBoxImage.Question);
        if (answer != MessageBoxResult.Yes)
        {
            await ClearKeepOnlineRecoveryAsync();
            StatusText.Text = "Keep-online resume declined. Existing clients were left open.";
            return;
        }

        var resumed = new WorkflowPreset
        {
            Id = recovery.WorkflowId,
            Name = name,
            AccountIds = selectedAccounts.Select(account => account.Id).ToList(),
            KeepOnline = true,
            MaxOnline = recovery.MaxOnline
        };
        await RunWorkflowPresetAsync(resumed);
    }

    private async Task PromptForNativeSteamRtssFixAsync()
    {
        if (!_accounts.Any(account => account.Backend == LaunchBackend.NativeWindowsUser) ||
            _configuration.NativeRtssFixCompleted || !_managedWindowsAccounts.IsRtssInstalled()) return;

        var answer = MessageBox.Show(this,
            "RTSS is installed, but the required Steam fix has not been run for this MultiBoxer setup. Without it, RTSS can hook Steam and Steam WebHelper and make native Steam clients hang or stop working. Native Steam launches will be blocked until the fix succeeds.\n\nRun the RTSS fix now?",
            "RTSS fix required for native Steam", MessageBoxButton.YesNo, MessageBoxImage.Warning);
        if (answer == MessageBoxResult.Yes)
        {
            await RunRtssFixAsync();
            return;
        }

        StatusText.Text = "RTSS fix not run. Native Steam launches are blocked until you run the fix from Settings.";
        await ((App)Application.Current).WriteLogAsync("Warning", "RTSS was detected, but the required native Steam fix was deferred. Native Steam launches are blocked until the fix completes.");
    }

    private async Task RunRtssFixAsync()
    {
        try
        {
            var profileStamp = await _managedWindowsAccounts.EnsureRtssSteamExclusionsAsync();
            if (profileStamp is null)
            {
                StatusText.Text = "RTSS was not found. No RTSS settings were changed.";
                await ((App)Application.Current).WriteLogAsync("Information", "RTSS fix requested, but RTSS was not installed or detected.");
                return;
            }

            _configuration.NativeRtssSteamExclusionStamp = profileStamp;
            _configuration.NativeRtssFixCompleted = true;
            await SaveAsync();
            StatusText.Text = "RTSS fix completed. Restart open Steam clients to apply the exclusions.";
            await ((App)Application.Current).WriteLogAsync("Information", "RTSS fix completed; verified Steam and Steam WebHelper profile exclusions.");
        }
        catch (Exception ex)
        {
            StatusText.Text = $"RTSS fix failed. Native Steam launches remain blocked: {ex.Message}";
            await ((App)Application.Current).WriteLogAsync("Error", $"RTSS fix failed: {ex.Message}");
        }
    }

    private async void RunRtssFix_Click(object sender, RoutedEventArgs e)
    {
        RunRtssFixButton.IsEnabled = false;
        try
        {
            await RunRtssFixAsync();
        }
        finally { RunRtssFixButton.IsEnabled = true; }
    }

    private async Task SaveKeepOnlineRecoveryAsync(WorkflowPreset definition, IReadOnlyList<GameAccount> accounts)
    {
        _configuration.KeepOnlineRecovery = new KeepOnlineRecovery
        {
            WorkflowId = definition.Id,
            AccountIds = accounts.Select(account => account.Id).ToList(),
            MaxOnline = Math.Clamp(definition.MaxOnline, 1, Math.Min(10, accounts.Count))
        };
        _configuration.Accounts = _accounts.ToList();
        _configuration.AccountSwapHotkeys ??= [];
        await _store.SaveAsync(_configuration);
        ConfigStatusText.Text = "Saved";
    }

    private async Task ClearKeepOnlineRecoveryAsync()
    {
        if (_configuration.KeepOnlineRecovery is null) return;
        _configuration.KeepOnlineRecovery = null;
        try
        {
            _configuration.Accounts = _accounts.ToList();
            await _store.SaveAsync(_configuration);
        }
        catch (Exception ex)
        {
            await ((App)Application.Current).WriteLogAsync("Error", $"Could not clear keep-online recovery record: {ex.Message}");
        }
    }

    private void ShowPage(string page)
    {
        if (_page == "Previews" && page != "Previews") ClearPreviewThumbnails();
        if (_page == "Hotkeys" && page != "Hotkeys") RegisterHotkeys(new WindowInteropHelper(this).Handle);
        AccountsPage.Visibility = page is "Accounts" or "Dashboard" ? Visibility.Visible : Visibility.Collapsed;
        ModernSettingsPage.Visibility = page == "Settings" ? Visibility.Visible : Visibility.Collapsed;
        HotkeysPage.Visibility = page == "Hotkeys" ? Visibility.Visible : Visibility.Collapsed;
        foreach (var button in new[] { ModernAccountsNav, ModernLayoutsNav, ModernPreviewsNav, ModernHotkeysNav, ModernSettingsNav })
            button.Style = button.Name == $"Modern{page}Nav"
                ? (Style)FindResource("PrimaryButtonStyle") : (Style)FindResource(typeof(Button));
        _page = page;
        PageTitle.Text = page;
        DashboardNav.IsChecked = page == "Dashboard";
        AccountsNav.IsChecked = page == "Accounts";
        WindowsNav.IsChecked = page == "Windows";
        LayoutsNav.IsChecked = page == "Layouts";
        WorkflowsNav.IsChecked = page == "Workflows";
        PerformanceNav.IsChecked = page == "Performance";
        PreviewsNav.IsChecked = page == "Previews";
        OverlaysNav.IsChecked = page == "Overlays";
        SettingsNav.IsChecked = page == "Settings";
        AccountsGrid.Visibility = page is "Dashboard" or "Accounts" ? Visibility.Visible : Visibility.Collapsed;
        WindowsGrid.Visibility = page == "Windows" ? Visibility.Visible : Visibility.Collapsed;

        OverlaysPanel.Visibility = page == "Overlays" ? Visibility.Visible : Visibility.Collapsed;
        LayoutsPanel.Visibility = page == "Layouts" ? Visibility.Visible : Visibility.Collapsed;
        PerformancePanel.Visibility = page == "Performance" ? Visibility.Visible : Visibility.Collapsed;
        WorkflowsPanel.Visibility = page == "Workflows" ? Visibility.Visible : Visibility.Collapsed;
        PreviewsPanel.Visibility = page == "Previews" ? Visibility.Visible : Visibility.Collapsed;
        EmptyTableText.Visibility = Visibility.Collapsed;
        DashboardStats.Visibility = page == "Settings" ? Visibility.Collapsed : Visibility.Visible;
        TableHeading.Text = page == "Dashboard" ? "Accounts" : page;
        TableHint.Text = page switch
        {
            "Windows" => "Hotkeys target the foreground Foxhole window. Select a row for manual actions.",
            "Layouts" => "Arrange detected windows across displays and save reusable position presets.",
            "Performance" => "Live CPU, GPU, memory, and I/O measurements for the app and detected Steam/game processes.",
            "Workflows" => "Create reusable, account-scoped workflows and assign one-click favorites.",
            "Previews" => "Live Foxhole previews float above other windows; arrange them here and click one to focus its client.",
            "Overlays" => "Configure optional click-through client identity, focus, and workflow status indicators.",
            "Settings" => "Application paths, global action hotkeys and local configuration storage.",
            "Dashboard" => "Choose an account, then launch Steam or Foxhole for that account.",
            _ => "Manage account names and launch backends."
        };
        var showAccounts = page is "Dashboard" or "Accounts";
        CreateManagedAccountButton.Visibility = showAccounts ? Visibility.Visible : Visibility.Collapsed;
        CopyFoxholeSettingsButton.Visibility = showAccounts ? Visibility.Visible : Visibility.Collapsed;
        EditButton.Visibility = showAccounts ? Visibility.Visible : Visibility.Collapsed;
        RemoveButton.Visibility = showAccounts ? Visibility.Visible : Visibility.Collapsed;
        LaunchSteamButton.Visibility = showAccounts ? Visibility.Visible : Visibility.Collapsed;
        CloseSteamButton.Visibility = showAccounts ? Visibility.Visible : Visibility.Collapsed;
        LaunchGameButton.Visibility = showAccounts ? Visibility.Visible : Visibility.Collapsed;
        FocusWindowButton.Visibility = page == "Windows" ? Visibility.Visible : Visibility.Collapsed;
        CloseWindowButton.Visibility = page == "Windows" ? Visibility.Visible : Visibility.Collapsed;
        InputActionsButton.Visibility = page == "Windows" ? Visibility.Visible : Visibility.Collapsed;
        PageSubtitle.Text = page switch
        {
            "Windows" => "Inspect, focus, and safely close detected Foxhole windows.",
            "Settings" => "Local paths and configuration storage.",
            "Layouts" => "Tile, capture, and restore display-specific window positions.",
            "Performance" => "GPU engine and adapter memory values depend on Windows driver counters. Read/write values are process I/O; disk throughput is measured machine-wide.",
            "Workflows" => "Run saved launch sequences, or keep a chosen number of clients online with account rotation.",
            "Previews" => "Thumbnail visibility and opacity are controlled by Windows DWM.",
            "Overlays" => "Overlays are off until enabled and never take focus or input.",
            "Accounts" => "Configure separate backends for each account.",
            _ => "Manage accounts and detected game windows."
        };
        UpdateSelectionState();
        UpdateEmptyState();
        if (page is "Layouts" or "Previews") RefreshDisplays();
        if (page == "Previews") RefreshPreviewThumbnails();
        if (page == "Layouts") RenderLayout();
        if (page == "Performance") RefreshPerformance();
    }

    private void DashboardNav_Click(object sender, RoutedEventArgs e) => ShowPage("Dashboard");
    private void AccountsNav_Click(object sender, RoutedEventArgs e) => ShowPage("Accounts");

    private void ModernAccountsNav_Click(object sender, RoutedEventArgs e)
        => SetShellMode(AccountsPage.IsVisible ? ShellMode.Bars : ShellMode.Full);

    private void ModernSettingsNav_Click(object sender, RoutedEventArgs e) => OpenWorkspace("Settings");

    private void HotkeysNav_Click(object sender, RoutedEventArgs e) => OpenHotkeysPage();

    private void OpenHotkeysPage()
    {
        if (HotkeysEditorHost.Content is not HotkeysEditorPage editor)
        {
            editor = new HotkeysEditorPage(_hotkeys, _configuration.GlobalHotkeys, _configuration.InputOutputKeys,
                _configuration.AccountSwapHotkeys, _accounts.ToList(), _configuration.GameHotkeysEnabled,
                _configuration.AutoClickX, _configuration.AutoClickY, _configuration.AutoClickIntervalMs,
                _configuration.TrainSlowIntervalMs, _configuration.TrainSlowHoldMs);
            editor.Saved += HotkeysEditorPage_Saved;
            HotkeysEditorHost.Content = editor;
        }
        OpenWorkspace("Hotkeys");
    }

    private void OpenWorkspace(string page)
    {
        if (!AccountsPage.IsVisible && !LayoutsPanel.IsVisible && !PreviewsPanel.IsVisible &&
            !WorkflowsPanel.IsVisible && !HotkeysPage.IsVisible && !ModernSettingsPage.IsVisible)
            SetShellMode(ShellMode.Full);
        ShowPage(page);
    }

    private void BarsOnly_Click(object sender, RoutedEventArgs e) => SetShellMode(ShellMode.Bars);
    private void OpenLauncher_Click(object sender, RoutedEventArgs e) => SetShellMode(ShellMode.Full);
    private void LauncherPuck_MouseLeftButtonDown(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (e.OriginalSource is Button) return;
        try { DragMove(); } catch (InvalidOperationException) { }
    }
    private void TitleBarDrag_MouseLeftButtonDown(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (e.ChangedButton != System.Windows.Input.MouseButton.Left) return;
        if (FindVisualAncestor<ButtonBase>(e.OriginalSource as DependencyObject) is not null) return;
        if (e.ClickCount == 2)
        {
            ToggleWindowMaximize();
            e.Handled = true;
            return;
        }
        try { DragMove(); e.Handled = true; } catch (InvalidOperationException) { }
    }

    private static T? FindVisualAncestor<T>(DependencyObject? element) where T : DependencyObject
    {
        while (element is not null)
        {
            if (element is T match) return match;
            DependencyObject? parent;
            try { parent = System.Windows.Media.VisualTreeHelper.GetParent(element); }
            catch (InvalidOperationException) { parent = null; }
            element = parent ?? LogicalTreeHelper.GetParent(element);
        }
        return null;
    }

    private void WindowMinimize_Click(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;
    private void WindowMaximize_Click(object sender, RoutedEventArgs e) => ToggleWindowMaximize();
    private void WindowClose_Click(object sender, RoutedEventArgs e) => Close();
    private void ToggleWindowMaximize() => WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
    private void UpdateWindowChromeState()
    {
        if (WindowMaximizeButton is null) return;
        WindowMaximizeButton.Content = new Wpf.Ui.Controls.SymbolIcon
        {
            Symbol = WindowState == WindowState.Maximized
                ? Wpf.Ui.Controls.SymbolRegular.ArrowMinimizeTopLeftBottomRight20
                : Wpf.Ui.Controls.SymbolRegular.Maximize20,
            Width = 15,
            Height = 15,
            Foreground = WindowMaximizeButton.Foreground
        };
        WindowMaximizeButton.ToolTip = WindowState == WindowState.Maximized ? "Restore" : "Maximize";
    }

    private void SetShellMode(ShellMode mode)
    {
        WindowState = WindowState.Normal;
        ModernShell.Visibility = mode == ShellMode.Button ? Visibility.Collapsed : Visibility.Visible;
        WallpaperSurface.Visibility = mode == ShellMode.Button ? Visibility.Collapsed : Visibility.Visible;
        LauncherPuck.Visibility = mode == ShellMode.Button ? Visibility.Visible : Visibility.Collapsed;
        if (mode != ShellMode.Full)
        {
            ClearPreviewThumbnails();
            foreach (var panel in new FrameworkElement[] { AccountsPage, LayoutsPanel, PreviewsPanel, WorkflowsPanel, HotkeysPage, ModernSettingsPage })
                panel.Visibility = Visibility.Collapsed;
            _page = "Compact";
        }
        if (mode == ShellMode.Full) ShowPage("Accounts");
        SizeToContent = SizeToContent.Manual;
        WindowStyle = WindowStyle.None;
        Topmost = mode == ShellMode.Button;
        MinWidth = mode == ShellMode.Button ? 74 : 1080;
        Width = mode == ShellMode.Button ? 74 : 1440;
        MinHeight = mode switch { ShellMode.Button => 68, ShellMode.Bars => 166, _ => 600 };
        Height = mode switch { ShellMode.Button => 68, ShellMode.Bars => 166, _ => 860 };
        ResizeMode = mode == ShellMode.Button ? ResizeMode.NoResize : ResizeMode.CanResize;
        UpdateWindowChromeState();
    }

    private enum ShellMode { Full, Bars, Button }

    private GameAccount? AccountFromSender(object sender) => (sender as FrameworkElement)?.Tag as GameAccount;

    private async void QuickLaunchAccount_Changed(object sender, RoutedEventArgs e)
    {
        await SaveAsync();
        RefreshAccountRows();
        UpdateSelectionState();
    }

    private async void AccountLaunchSteam_Click(object sender, RoutedEventArgs e)
    {
        if (AccountFromSender(sender) is not { } account) return;
        await LaunchAccountAsync(account, launchGame: false);
    }

    private async void LaunchAllSteam_Click(object sender, RoutedEventArgs e)
    {
        if (_launchingAllSteam || _launchInProgress || _workflowCancellation is not null || _closingSteam || _minimizingAllSteam || _activeLaunchStatuses.Count > 0) return;
        var accounts = _accounts.ToArray();
        if (accounts.Length == 0) return;
        _launchingAllSteam = true;
        UpdateSelectionState();
        var launched = 0;
        var alreadyRunning = 0;
        var failures = new List<string>();
        try
        {
            for (var i = 0; i < accounts.Length; i++)
            {
                var account = accounts[i];
                StatusText.Text = $"Launching Steam {i + 1}/{accounts.Length}: {account.Label}…";
                try
                {
                    if (SteamWindowManager.FindSteamProcesses(accounts).Any(target => target.AccountId == account.Id))
                    {
                        alreadyRunning++;
                        continue;
                    }
                    using var process = await _launcher.LaunchAsync(_configuration, account, launchGame: false);
                    for (var attempt = 0; attempt < 40; attempt++)
                    {
                        var changed = _configuration.StartSteamMinimized
                            ? SteamWindowManager.MinimizeAccountSteamWindows(account, accounts)
                            : SteamWindowManager.RestoreAccountSteamWindows(account, accounts);
                        if (changed > 0) break;
                        await Task.Delay(250);
                    }
                    launched++;
                    await ((App)Application.Current).WriteLogAsync("Information", $"Bulk Steam launch request: account={account.Id}; backend={account.Backend}");
                }
                catch (Exception ex)
                {
                    failures.Add($"{account.Label}: {ex.Message}");
                    await ((App)Application.Current).WriteLogAsync("Error", $"Bulk Steam launch failed: account={account.Id}; errorType={ex.GetType().Name}");
                }
            }
            StatusText.Text = $"Steam launched for {launched} account(s); {alreadyRunning} already running." +
                (failures.Count > 0 ? " Failed: " + string.Join("; ", failures) : "");
            RefreshWindows();
        }
        finally
        {
            _launchingAllSteam = false;
            UpdateSelectionState();
        }
    }

    private async void AccountOpenSaveGames_Click(object sender, RoutedEventArgs e)
    {
        if (AccountFromSender(sender) is not { } account) return;
        try
        {
            var path = _managedWindowsAccounts.GetFoxholeSaveGamesDirectory(account);
            await _managedWindowsAccounts.EnsureFoxholeSaveGamesAccessAsync(account);
            Directory.CreateDirectory(path);
            var start = new ProcessStartInfo("explorer.exe") { UseShellExecute = true };
            start.ArgumentList.Add(path);
            Process.Start(start);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"Could not open the Foxhole SaveGames folder for '{account.Label}'.\n\n{ex.Message}",
                "Foxhole SaveGames folder", MessageBoxButton.OK, MessageBoxImage.Information);
        }
    }

    private async void StartSteamMinimized_Click(object sender, RoutedEventArgs e)
    {
        _configuration.StartSteamMinimized = StartSteamMinimizedToggle.IsChecked == true;
        UpdateStartSteamMinimizedToggleVisual();
        await SaveAsync();
        StatusText.Text = _configuration.StartSteamMinimized
            ? "Steam will start in the system tray for all accounts."
            : "Steam will use its normal startup visibility for all accounts.";
    }

    private void UpdateStartSteamMinimizedToggleVisual()
    {
        if (StartSteamMinimizedStateText is null || StartSteamMinimizedStateBadge is null) return;
        var enabled = StartSteamMinimizedToggle.IsChecked == true;
        StartSteamMinimizedStateText.Text = enabled ? "IN TRAY" : "NORMAL";
        StartSteamMinimizedStateText.Foreground = enabled
            ? new SolidColorBrush(Color.FromRgb(190, 255, 224))
            : new SolidColorBrush(Color.FromRgb(229, 234, 240));
        StartSteamMinimizedStateBadge.Background = enabled
            ? new SolidColorBrush(Color.FromArgb(210, 20, 112, 78))
            : new SolidColorBrush(Color.FromArgb(220, 57, 69, 83));
        StartSteamMinimizedToggle.ToolTip = enabled
            ? "ON: Steam launches for all accounts start minimized to the system tray. Click to use normal startup visibility."
            : "OFF: Steam launches for all accounts use normal startup visibility. Click to start them minimized to the system tray.";
    }

    private async void AccountLaunchFoxhole_Click(object sender, RoutedEventArgs e)
    {
        if (AccountFromSender(sender) is not { } account) return;
        await LaunchAccountAsync(account, launchGame: true);
    }

    private async void AccountStartSequential_Click(object sender, RoutedEventArgs e)
    {
        if (AccountFromSender(sender) is not { Selected: true } account)
        {
            StatusText.Text = "Check this account in the In Scope column to use it as the sequential starting account.";
            ModernStatusText.Text = StatusText.Text;
            return;
        }

        ModernSequentialStartAccountCombo.SelectedItem = ModernSequentialStartAccountCombo.Items
            .OfType<GameAccount>().FirstOrDefault(candidate => candidate.Id == account.Id);
        await StartSequentialAsync(startAt: account);
    }

    private void AccountMinimizeSteam_Click(object sender, RoutedEventArgs e)
    {
        if (AccountFromSender(sender) is not { } account) return;
        try
        {
            var minimized = SteamWindowManager.MinimizeAccountSteamWindows(account, _accounts.ToArray());
            StatusText.Text = minimized > 0
                ? $"Sent Steam for {account.Label} to the system tray."
                : $"No visible Steam window was found for {account.Label}.";
            RefreshWindows();
        }
        catch (Exception ex)
        {
            StatusText.Text = $"Send Steam to tray failed: {ex.Message}";
        }
    }

    private async void MinimizeAllSteam_Click(object sender, RoutedEventArgs e)
    {
        if (_minimizingAllSteam || _closingSteam || _launchingAllSteam || _accounts.Count == 0) return;
        var accounts = _accounts.ToArray();
        _minimizingAllSteam = true;
        UpdateSelectionState();
        StatusText.Text = "Sending visible Steam windows to the system tray…";
        try
        {
            var minimized = await Task.Run(() => accounts.Sum(account =>
                SteamWindowManager.MinimizeAccountSteamWindows(account, accounts)));
            StatusText.Text = minimized > 0
                ? $"Sent {minimized} Steam window(s) to the system tray."
                : "No visible Steam windows were found to send to the tray.";
            RefreshWindows();
        }
        catch (Exception ex)
        {
            StatusText.Text = $"Send Steam to tray failed: {ex.Message}";
            await ((App)Application.Current).WriteLogAsync("Error", $"Send Steam to tray failed: {ex.Message}");
        }
        finally
        {
            _minimizingAllSteam = false;
            UpdateSelectionState();
        }
    }

    private async void ExitAllSteam_Click(object sender, RoutedEventArgs e)
    {
        if (_closingSteam || _minimizingAllSteam || _launchingAllSteam || _workflowCancellation is not null || _accounts.Count == 0) return;
        var accounts = _accounts.ToArray();
        _closingSteam = true;
        UpdateSelectionState();
        StatusText.Text = "Exiting Steam clients for all accounts…";
        try
        {
            var results = await new SteamShutdownService().ExitAllAsync(accounts, _configuration.SteamPath);
            var exited = results.Sum(result => result.Exited);
            var issues = results.SelectMany(result => result.Issues).ToArray();
            StatusText.Text = $"Exited Steam for {exited} account(s)." +
                (issues.Length > 0 ? " " + string.Join(" ", issues) : exited == 0 ? " No Steam clients were found." : "");
            RefreshWindows();
        }
        catch (Exception ex)
        {
            StatusText.Text = $"Exit all Steam failed: {ex.Message}";
            await ((App)Application.Current).WriteLogAsync("Error", $"Exit all Steam failed: {ex.Message}");
        }
        finally
        {
            _closingSteam = false;
            UpdateSelectionState();
        }
    }

    private async void ExitStuckSteam_Click(object sender, RoutedEventArgs e)
    {
        if (_closingSteam || _minimizingAllSteam || _launchingAllSteam || _workflowCancellation is not null || _launchInProgress || _accounts.Count == 0) return;
        var accounts = _accounts.ToArray();
        _closingSteam = true;
        UpdateSelectionState();
        StatusText.Text = "Checking for Steam's unresponsive webhelper dialog…";
        try
        {
            var confirmed = await Task.Run(() => SteamWindowManager.FindAccountsWithConfirmedSteamWebHelperHangDialog(accounts, _configuration.SteamPath));
            if (confirmed.Count == 0)
            {
                StatusText.Text = "No Steam accounts show the confirmed 'Steamwebhelper is not responding' dialog.";
                return;
            }

            var exited = 0;
            var issues = new List<string>();
            var shutdown = new SteamShutdownService();
            foreach (var account in confirmed)
            {
                var hasGame = await Task.Run(() => SteamWindowManager.IsAccountFoxholeRunningOrUnverifiable(account, out var reason) ? reason : null);
                if (hasGame is not null)
                {
                    issues.Add($"{account.Label}: {hasGame}.");
                    continue;
                }

                var result = await Task.Run(() => shutdown.ExitConfirmedUnresponsiveAsync(accounts, account, _configuration.SteamPath));
                exited += result.Exited;
                issues.AddRange(result.Issues);
            }

            StatusText.Text = $"Exited stuck Steam for {exited} of {confirmed.Count} confirmed account(s)." +
                (issues.Count > 0 ? " " + string.Join(" ", issues) : " Foxhole was checked for each account before exit.");
            RefreshWindows();
            await ((App)Application.Current).WriteLogAsync("Information", $"Exited stuck Steam for {exited} of {confirmed.Count} confirmed account(s); skipped={issues.Count}.");
        }
        catch (Exception ex)
        {
            StatusText.Text = $"Exit stuck Steam failed: {ex.Message}";
            await ((App)Application.Current).WriteLogAsync("Error", $"Exit stuck Steam failed: {ex.Message}");
        }
        finally
        {
            _closingSteam = false;
            UpdateSelectionState();
        }
    }

    private async Task CheckForUnresponsiveSteamAsync()
    {
        if (_shutdownCleanupDone || _closingSteam || _minimizingAllSteam || _launchingAllSteam ||
            _workflowCancellation is not null || _launchInProgress || _accounts.Count == 0 ||
            Interlocked.Exchange(ref _steamRecoveryScanInProgress, 1) != 0) return;

        var accounts = _accounts.ToArray();
        _closingSteam = true;
        UpdateSelectionState();
        try
        {
            var confirmed = await Task.Run(() => SteamWindowManager.FindAccountsWithConfirmedSteamWebHelperHangDialog(accounts, _configuration.SteamPath));
            if (confirmed.Count == 0 || _shutdownCleanupDone) return;

            var outcomes = new List<string>();
            var shutdown = new SteamShutdownService();
            foreach (var account in confirmed)
            {
                var gameReason = await Task.Run(() => SteamWindowManager.IsAccountFoxholeRunningOrUnverifiable(account, out var reason) ? reason : null);
                if (gameReason is not null)
                {
                    outcomes.Add($"{account.Label}: Steam WebHelper reported not responding, but Steam was left open because {gameReason}.");
                    continue;
                }

                var result = await Task.Run(() => shutdown.ExitConfirmedUnresponsiveAsync(accounts, account, _configuration.SteamPath));
                if (result.Exited > 0)
                    outcomes.Add($"{account.Label}: Steam was automatically closed after its WebHelper showed ‘Steamwebhelper is not responding’.");
                else
                    outcomes.AddRange(result.Issues.DefaultIfEmpty($"{account.Label}: the error was detected, but Steam could not be safely closed.").Select(issue => issue.TrimEnd()));
            }

            if (outcomes.Count == 0) return;
            var stamp = DateTime.Now.ToString("g");
            SteamRecoveryAlertToolTip.Text = $"Detected at {stamp}.{Environment.NewLine}{Environment.NewLine}" + string.Join(Environment.NewLine, outcomes);
            SteamRecoveryAlertText.Text = $"Steam error detected · {confirmed.Count}";
            SteamRecoveryAlertCard.Visibility = Visibility.Visible;
            RefreshWindows();
            await ((App)Application.Current).WriteLogAsync("Warning", "Automatic Steam WebHelper recovery: " + string.Join(" | ", outcomes));
        }
        catch (Exception ex)
        {
            await ((App)Application.Current).WriteLogAsync("Error", $"Automatic Steam WebHelper recovery failed: {ex.Message}");
        }
        finally
        {
            if (_closingSteam)
            {
                _closingSteam = false;
                UpdateSelectionState();
            }
            Interlocked.Exchange(ref _steamRecoveryScanInProgress, 0);
        }
    }

    private async void AccountExitSteam_Click(object sender, RoutedEventArgs e)
    {
        if (AccountFromSender(sender) is not { } account) return;
        try
        {
            StatusText.Text = $"Asking Steam to exit for {account.Label}…";
            var result = await Task.Run(() => new SteamShutdownService().ExitSelectedAsync(_accounts.ToArray(), account, _configuration.SteamPath));
            StatusText.Text = result.Exited > 0
                ? $"Steam exited for {account.Label}."
                : result.Issues.Count > 0 ? string.Join(" ", result.Issues) : $"No Steam process was found for {account.Label}.";
            RefreshWindows();
        }
        catch (Exception ex)
        {
            StatusText.Text = $"Exit Steam failed: {ex.Message}";
        }
    }

    private void AccountCloseFoxhole_Click(object sender, RoutedEventArgs e)
    {
        if (AccountFromSender(sender) is not { } account) return;
        var window = _windows.FirstOrDefault(item => item.AccountId == account.Id);
        if (window is null)
        {
            StatusText.Text = $"No Foxhole window is currently attributed to {account.Label}.";
            return;
        }
        WindowsGrid.SelectedItem = window;
        CloseWindow_Click(sender, e);
    }

    private void AccountEdit_Click(object sender, RoutedEventArgs e)
    {
        if (AccountFromSender(sender) is not { } account) return;
        AccountsGrid.SelectedItem = account;
        EditAccount_Click(sender, e);
    }

    private async void AccountMainSteam_Click(object sender, RoutedEventArgs e)
    {
        if (AccountFromSender(sender) is not { } account) return;
        if (account.Backend == LaunchBackend.DesktopWindowsUser) return;
        if (account.IsMain) account.IsMain = false;
        else { ClearMainAccount(account); account.IsMain = true; }
        await SaveAsync();
        RefreshAccountRows();
    }
    private void WindowsNav_Click(object sender, RoutedEventArgs e) => ShowPage("Windows");
    private void SettingsNav_Click(object sender, RoutedEventArgs e) => ShowPage("Settings");
    private void LayoutsNav_Click(object sender, RoutedEventArgs e) => OpenWorkspace("Layouts");
    private void PerformanceNav_Click(object sender, RoutedEventArgs e) => ShowPage("Performance");
    private void WorkflowsNav_Click(object sender, RoutedEventArgs e) => OpenWorkspace("Workflows");
    private void PreviewsNav_Click(object sender, RoutedEventArgs e) => OpenWorkspace("Previews");
    private void OverlaysNav_Click(object sender, RoutedEventArgs e) => ShowPage("Overlays");

    private async void OverlayOptions_Changed(object sender, RoutedEventArgs e)
    {
        if (!_overlayUiReady) return;
        _configuration.Overlays.ShowGameIdentity = ShowGameIdentityCheck.IsChecked == true;
        _configuration.Overlays.ShowStatus = ShowStatusOverlayCheck.IsChecked == true;
        _configuration.Overlays.FlashOnFocus = FlashFocusIdentityCheck.IsChecked == true;
        _configuration.Overlays.ShowSlot = OverlayShowSlotCheck.IsChecked == true;
        _configuration.Overlays.ShowAccount = OverlayShowAccountCheck.IsChecked == true;
        _configuration.Overlays.VerticalPosition = (OverlayVerticalCombo.SelectedItem as ComboBoxItem)?.Content?.ToString() ?? "Top";
        _configuration.Overlays.HorizontalPosition = (OverlayHorizontalCombo.SelectedItem as ComboBoxItem)?.Content?.ToString() ?? "Left";
        _configuration.Overlays.FontSize = (int)Math.Round(OverlayFontSizeSlider.Value);
        OverlayFontSizeText.Text = $"{_configuration.Overlays.FontSize} pt";
        await SaveAsync();
    }

    private async void CreateManagedWindowsAccount_Click(object sender, RoutedEventArgs e)
    {
        var userName = ManagedWindowsAccountService.CreateUserName();
        var dialog = new ManagedWindowsAccountDialog(userName, _accounts.Select(account => account.Name)) { Owner = this };
        if (dialog.ShowDialog() != true) return;

        var account = new GameAccount
        {
            Name = dialog.AccountName,
            WindowsUserName = userName,
            WindowsDomain = Environment.MachineName,
            Backend = LaunchBackend.NativeWindowsUser,
            ManagedWindowsAccount = true,
            Selected = true
        };
        using var password = ManagedWindowsAccountService.CreateRandomPassword();
        var credentialStored = false;
        var recoveryRecordStarted = false;
        var recoveryRecordSaved = false;
        try
        {

_credentialVault.Store(account, password);
            credentialStored = true;
            recoveryRecordStarted = true;
            _accounts.Add(account);
            AccountsGrid.SelectedItem = account;
            _configuration.Accounts = _accounts.ToList();
            await _store.SaveAsync(_configuration);
            recoveryRecordSaved = true;
            ConfigStatusText.Text = "Saved";
            UpdateStats();
            StatusText.Text = $"Requesting Windows approval to create {Environment.MachineName}\\{userName}...";

            account.WindowsUserSid = await _managedWindowsAccounts.CreateLocalUserAsync(account.Id, userName, password);
            _configuration.Accounts = _accounts.ToList();
            await _store.SaveAsync(_configuration);
            ConfigStatusText.Text = "Saved";
            UpdateStats();
            StatusText.Text = $"Created standard Windows user {Environment.MachineName}\\{userName} and saved its managed credentials.";
        }
        catch (OperationCanceledException)
        {
            _accounts.Remove(account);
            if (credentialStored) try { _credentialVault.Delete(account); } catch { }
            _configuration.Accounts = _accounts.ToList();
            try { await _store.SaveAsync(_configuration); ConfigStatusText.Text = "Saved"; }
            catch (Exception cleanup) { ConfigStatusText.Text = "Save failed"; StatusText.Text = $"Windows made no account changes, but Foxhole Multiboxer could not remove the canceled setup record: {cleanup.Message}"; }
            UpdateStats();
            StatusText.Text = "Managed Windows account creation was canceled. No Windows user was created.";
            await ((App)Application.Current).WriteLogAsync("Information", $"Managed Windows account creation canceled: account={account.Id}");
        }
        catch (Exception ex)
        {
            if (!recoveryRecordSaved)
            {
                if (recoveryRecordStarted)
                {
                    _accounts.Remove(account);
                    if (credentialStored) try { _credentialVault.Delete(account); } catch { }
                    _configuration.Accounts = _accounts.ToList();
                    try { await _store.SaveAsync(_configuration); ConfigStatusText.Text = "Saved"; }
                    catch (Exception cleanup) { ex = new AggregateException(ex, new InvalidOperationException("Windows account creation had not started, but Foxhole Multiboxer could not clean up its setup record.", cleanup)); }
                }
                else if (credentialStored)
                {
                    try { _credentialVault.Delete(account); }
                    catch (Exception cleanup) { ex = new AggregateException(ex, new InvalidOperationException("Windows account creation had not started, but Foxhole Multiboxer could not remove its saved setup credential.", cleanup)); }
                }
                UpdateStats();
            }
            else
            {
                _configuration.Accounts = _accounts.ToList();
                try { await _store.SaveAsync(_configuration); ConfigStatusText.Text = "Saved"; }
                catch (Exception persistence) { ex = new AggregateException(ex, new InvalidOperationException("Foxhole Multiboxer retained the recovery account entry in memory, but could not refresh its saved copy. Do not remove the row until the saved configuration is writable.", persistence)); ConfigStatusText.Text = "Save failed"; }
                UpdateStats();
                StatusText.Text = $"Native account setup did not finish: {ex.Message}. The Foxhole Multiboxer recovery row and credential were kept so you can review or remove them safely.";
            }
            if (!recoveryRecordSaved) StatusText.Text = $"Managed Windows account setup failed before Windows changes began: {ex.Message}";
            await ((App)Application.Current).WriteLogAsync("Error", $"Managed Windows account creation failed: account={account.Id}; {ex.Message}");
            MessageBox.Show(this, ex.Message, "Managed Windows account creation failed", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private async void CopyFoxholeSettings_Click(object sender, RoutedEventArgs e)
    {
        FoxholeSettingsCopyDialog dialog;
        try { dialog = new FoxholeSettingsCopyDialog(_managedWindowsAccounts, _accounts) { Owner = this }; }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message, "Foxhole settings unavailable", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        if (dialog.ShowDialog() != true || dialog.Source is null || dialog.Destinations.Count == 0) return;

        try
        {
            StatusText.Text = "Requesting administrator approval to copy Foxhole settings...";
            var result = await _managedWindowsAccounts.CopyFoxholeSettingsAsync(dialog.Source, dialog.Destinations);
            StatusText.Text = "Foxhole settings copied to the selected native accounts.";
            await ((App)Application.Current).WriteLogAsync("Information", $"Foxhole settings copied from {dialog.Source.UserName} to {dialog.Destinations.Count} managed by Foxhole Multiboxer native accounts.");
            MessageBox.Show(this, result, "Foxhole settings copied", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (OperationCanceledException)
        {
            StatusText.Text = "Settings copy canceled. No destination files were changed.";
        }
        catch (Exception ex)
        {
            StatusText.Text = $"Foxhole settings copy failed: {ex.Message}";
            await ((App)Application.Current).WriteLogAsync("Error", $"Foxhole settings copy failed: {ex.Message}");
            MessageBox.Show(this, ex.Message, "Foxhole settings copy failed", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private async void EditAccount_Click(object sender, RoutedEventArgs e)
    {
        if (AccountsGrid.SelectedItem is not GameAccount account) return;
        var editor = new AccountEditorWindow(account, _accounts) { Owner = this };
        if (editor.ShowDialog() != true) return;
        var update = editor.Result;
        if (update.IsMain) ClearMainAccount(account);
        account.Name = update.Name;
        account.DisplayName = update.DisplayName;
        account.UseDisplayName = update.UseDisplayName;
        account.SteamUserName = update.SteamUserName;
        account.SteamArguments = update.SteamArguments;
        account.IsMain = update.IsMain;
        account.Selected = update.Selected;
        await SaveAsync();
        UpdateStats();
        StatusText.Text = $"Updated {account.Label}.";
    }

    private async void RemoveAccount_Click(object sender, RoutedEventArgs e)
    {
        if (AccountsGrid.SelectedItem is not GameAccount account) return;
        if (account.Backend == LaunchBackend.DesktopWindowsUser)
        {
            StatusText.Text = "The desktop Steam and Foxhole account stays in the account list.";
            return;
        }
        if (account.ManagedWindowsAccount)
        {
            ManagedAccountRemovalPlan plan;
            try { plan = await Task.Run(() => _managedWindowsAccounts.Inspect(account)); }
            catch (Exception ex)
            {
                MessageBox.Show(this, ex.Message, "Could not inspect managed Windows account", MessageBoxButton.OK, MessageBoxImage.Error);
                return;
            }
            if (!plan.IsOwned)
            {
                MessageBox.Show(this, $"Foxhole Multiboxer could not prove that this Windows account is still the exact local account it created. Nothing was removed.\n\n{plan.BlockReason}", "Ownership check failed", MessageBoxButton.OK, MessageBoxImage.Stop);
                return;
            }
            var review = new ManagedWindowsAccountRemovalDialog(account.Label, plan) { Owner = this };
            if (review.ShowDialog() != true) return;
            try
            {
                if (plan.AccountExists || plan.ProfilePath is not null) await _managedWindowsAccounts.RemoveAsync(account);
                _credentialVault.Delete(account);
                _accounts.Remove(account);
                _configuration.Accounts = _accounts.ToList();
                await _store.SaveAsync(_configuration);
                ConfigStatusText.Text = "Saved";
                UpdateStats();
                StatusText.Text = plan.AccountExists || plan.ProfilePath is not null
                    ? $"Removed managed by Foxhole Multiboxer Windows user {plan.UserName} and its profile."
                    : $"Removed the stale Foxhole Multiboxer account record for {plan.UserName}; no Windows user or profile was present.";
                await ((App)Application.Current).WriteLogAsync("Information", $"Managed Windows account removed: account={account.Id}; sid={plan.Sid}");
            }
            catch (Exception ex)
            {
                StatusText.Text = $"Managed account removal failed: {ex.Message}";
                await ((App)Application.Current).WriteLogAsync("Error", $"Managed Windows account removal failed: account={account.Id}; {ex.Message}");
                MessageBox.Show(this, ex.Message, "Managed Windows account removal failed", MessageBoxButton.OK, MessageBoxImage.Error);
            }
            return;
        }
        var result = MessageBox.Show(this, $"Remove '{account.Label}' and its saved Foxhole Multiboxer Windows credential? This does not change or delete the Windows user/profile, stop game processes,.", "Remove account", MessageBoxButton.YesNo, MessageBoxImage.Warning);
        if (result != MessageBoxResult.Yes) return;
        try { _credentialVault.Delete(account); }
        catch (Exception ex) { MessageBox.Show(this, ex.Message, "Credential removal failed", MessageBoxButton.OK, MessageBoxImage.Error); return; }
        _accounts.Remove(account);
        await SaveAsync();
        UpdateStats();
        StatusText.Text = "Account and its saved Foxhole Multiboxer credential were removed. Existing processes and box data were left untouched.";
    }

    private void ClearMainAccount(GameAccount? except = null)
    {
        foreach (var account in _accounts)
            if (!ReferenceEquals(account, except)) account.IsMain = false;
    }

    private async void LaunchSteam_Click(object sender, RoutedEventArgs e) => await LaunchSelectedAsync(launchGame: false);
    private async void LaunchGame_Click(object sender, RoutedEventArgs e) => await LaunchSelectedAsync(launchGame: true);
    private async void LaunchSelectedGames_Click(object sender, RoutedEventArgs e) => await LaunchSelectedGamesAsync();

    private async void StartSequential_Click(object sender, RoutedEventArgs e) => await StartSequentialAsync();
    private async void ResumeSequential_Click(object sender, RoutedEventArgs e) => await StartSequentialAsync(resumeFromNextAccount: true);

    private async Task CloseSequentialSteamAsync(GameAccount account)
    {
        try
        {
            var result = await new SteamShutdownService().ExitSelectedAsync(_accounts.ToArray(), account, _configuration.SteamPath);
            StatusText.Text = result.Issues.Count > 0 ? "Sequential cleanup: " + string.Join(" ", result.Issues)
                : result.Exited > 0 ? $"Sequential cleanup: closed Steam for {account.Label}."
                : $"Sequential cleanup: no Steam process was open for {account.Label}.";
            ModernStatusText.Text = StatusText.Text;
        }
        catch (Exception ex)
        {
            StatusText.Text = $"Sequential cleanup: {account.Label} Steam was left open: {ex.Message}";
            ModernStatusText.Text = StatusText.Text;
            await ((App)Application.Current).WriteLogAsync("Warning", StatusText.Text);
        }
    }

    private async Task StartSequentialAsync(bool resumeFromNextAccount = false, GameAccount? startAt = null)
    {
        if (_workflowCancellation is not null || _launchInProgress || _launchingAllSteam || _activeLaunchStatuses.Count > 0) { StatusText.Text = "Wait for current launches or workflows to finish first."; return; }
        AccountsGrid.CommitEdit(DataGridEditingUnit.Cell, exitEditingMode: true);
        AccountsGrid.CommitEdit(DataGridEditingUnit.Row, exitEditingMode: true);
        UpdateSequentialStartAccountChoices();
        var accounts = _accounts.Where(account => account.Selected).ToArray();
        if (resumeFromNextAccount)
        {
            var accountOrder = _accounts.ToArray();
            var lastLaunchedIndex = Array.FindIndex(accountOrder, account => account.Id == _configuration.LastFoxholeAccountId);
            if (lastLaunchedIndex < 0)
            {
                StatusText.Text = "Resume needs a Foxhole account launched from this app first.";
                ModernStatusText.Text = StatusText.Text;
                return;
            }
            accounts = accountOrder.Skip(lastLaunchedIndex + 1).Where(account => account.Selected).ToArray();
            if (accounts.Length == 0)
            {
                StatusText.Text = "No checked accounts remain after the last launched account.";
                ModernStatusText.Text = StatusText.Text;
                return;
            }
        }
        else if (accounts.Length == 0) { StatusText.Text = "Check at least one account in the In Scope column first."; return; }
        var startAccount = startAt ?? ModernSequentialStartAccountCombo.SelectedItem as GameAccount
            ?? SequentialStartAccountCombo.SelectedItem as GameAccount;
        var startIndex = resumeFromNextAccount || startAccount is null ? 0 : Array.FindIndex(accounts, account => account.Id == startAccount.Id);
        GameAccount[] accountsBeforeStart = startIndex > 0 ? accounts.Take(startIndex).ToArray() : [];
        if (startIndex > 0) accounts = accounts.Skip(startIndex).Concat(accounts.Take(startIndex)).ToArray();
        var maxOpenGames = Math.Clamp(ModernSequentialConcurrencyCombo.SelectedIndex + 1, 1, 3);

        using var cancellation = new CancellationTokenSource();
        _workflowCancellation = cancellation;
        _launchInProgress = true;
        StartSequentialButton.IsEnabled = false;
        CancelSequentialButton.IsEnabled = true;
        ModernStartSequentialButton.IsEnabled = false;
        ModernCancelSequentialButton.IsEnabled = true;
        UpdateSelectionState();
        var progress = new Progress<WorkflowProgress>(item =>
        {
            StatusText.Text = $"Sequential {item.CompletedAccounts}/{item.TotalAccounts}: {item.AccountName} — {item.Status}";
            ModernStatusText.Text = StatusText.Text;
            _ = ((App)Application.Current).WriteLaunchDiagnosticAsync("sequential_progress",
                $"completed={item.CompletedAccounts}; total={item.TotalAccounts}; account={item.AccountName}; status={item.Status}");
        });
        try
        {
            _ = ((App)Application.Current).WriteLaunchDiagnosticAsync("sequential_started",
                $"accounts={accounts.Length}; maxOpenFoxhole={maxOpenGames}; startAccount={accounts[0].Label}; closePassedSteam={_configuration.SequentialClosePassedSteam}");
            if (_configuration.SequentialClosePassedSteam && accountsBeforeStart.Length > 0)
            {
                foreach (var skippedAccount in accountsBeforeStart)
                {
                    cancellation.Token.ThrowIfCancellationRequested();
                    StatusText.Text = $"Sequential cleanup: closing Steam for skipped account {skippedAccount.Label}";
                    ModernStatusText.Text = StatusText.Text;
                    await CloseSequentialSteamAsync(skippedAccount);
                }
            }

            await _workflow.RunSequentialAsync(
                accounts,
                maxOpenGames,
                async (account, token) =>
                {
                    token.ThrowIfCancellationRequested();
                    if (SteamWindowManager.FindSteamProcesses(_accounts.ToArray()).Any(target => target.AccountId == account.Id)) return;
                    using var process = await _launcher.LaunchAsync(_configuration, account, launchGame: false, token);
                },
                async (account, token) =>
                {
                    SetLastFoxholeAccount(account);
                    using var process = await _launcher.LaunchAsync(_configuration, account, launchGame: true, token);
                    await ((App)Application.Current).WriteLogAsync("Information", $"Sequential launch: product=Foxhole; account={account.Id}; backend={account.Backend}");
                },
                () => _discovery.Scan(_accounts.ToArray()),
                async (passedAccounts, token) =>
                {
                    token.ThrowIfCancellationRequested();
                    foreach (var passedAccount in passedAccounts)
                    {
                        token.ThrowIfCancellationRequested();
                        await CloseSequentialSteamAsync(passedAccount);
                    }
                },
                _configuration.SequentialClosePassedSteam,
                TimeSpan.FromSeconds(120),
                progress,
                cancellation.Token);
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            StatusText.Text = "Sequential login stopped.";
            ModernStatusText.Text = StatusText.Text;
            _ = ((App)Application.Current).WriteLaunchDiagnosticAsync("sequential_cancelled", "reason=user_cancel");
        }
        catch (Exception ex)
        {
            StatusText.Text = $"Sequential login failed: {ex.Message}";
            ModernStatusText.Text = StatusText.Text;
            _ = ((App)Application.Current).WriteLaunchDiagnosticAsync("sequential_failed", $"exception={ex.GetType().Name}; message={ex.Message}");
            await ((App)Application.Current).WriteLogAsync("Error", $"Sequential login failed: {ex}");
        }
        finally
        {
            if (ReferenceEquals(_workflowCancellation, cancellation)) _workflowCancellation = null;
            _launchInProgress = false;
            StartSequentialButton.IsEnabled = true;
            CancelSequentialButton.IsEnabled = false;
            ModernStartSequentialButton.IsEnabled = true;
            ModernCancelSequentialButton.IsEnabled = false;
            _ = ((App)Application.Current).WriteLaunchDiagnosticAsync("sequential_finished", $"status={StatusText.Text}");
            UpdateSelectionState();
            RefreshWindows();
        }
    }

    private void CancelSequential_Click(object sender, RoutedEventArgs e) => _workflowCancellation?.Cancel();

    private async Task LaunchSelectedGamesAsync()
    {
        if (_launchInProgress || _activeLaunchStatuses.Count > 0) { StatusText.Text = "Wait for current launches to finish before starting a batch."; return; }
        if (_workflowCancellation is not null) { StatusText.Text = "Wait for the current workflow to finish or cancel it first."; return; }

        AccountsGrid.CommitEdit(DataGridEditingUnit.Cell, exitEditingMode: true);
        AccountsGrid.CommitEdit(DataGridEditingUnit.Row, exitEditingMode: true);
        var accounts = _accounts.Where(account => account.Selected).ToArray();
        if (accounts.Length == 0)
        {
            StatusText.Text = "Check at least one account in the In Scope column first.";
            return;
        }

        using var cancellation = new CancellationTokenSource();
        _selectedLaunchCancellation = cancellation;
        _launchInProgress = true;
        UpdateSelectionState();
        var launched = new List<string>();
        var failed = new List<string>();
        var cancelled = false;
        try
        {
            for (var index = 0; index < accounts.Length; index++)
            {
                if (cancellation.IsCancellationRequested) { cancelled = true; break; }
                if (index > 0)
                {
                    StatusText.Text = $"Waiting 2 seconds before launching {accounts[index].Label} ({index + 1} of {accounts.Length})…";
                    try { await Task.Delay(TimeSpan.FromSeconds(2), cancellation.Token); }
                    catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { cancelled = true; break; }
                }
                var account = accounts[index];
                SetLastFoxholeAccount(account);
                StatusText.Text = $"Launching Foxhole for {account.Label} ({index + 1} of {accounts.Length})…";
                try
                {
                    using var process = await _launcher.LaunchAsync(_configuration, account, launchGame: true, cancellation.Token);
                    launched.Add(account.Label);
                    await ((App)Application.Current).WriteLogAsync("Information",
                        $"Launch request: product=Foxhole; account={account.Id}; backend={account.Backend}; batch=true");
                }
                catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
                {
                    cancelled = true;
                    break;
                }
                catch (Exception ex)
                {
                    failed.Add($"{account.Label}: {ex.Message}");
                    var win32 = ex as System.ComponentModel.Win32Exception ?? ex.InnerException as System.ComponentModel.Win32Exception;
                    await ((App)Application.Current).WriteLogAsync("Error",
                        $"Batch Foxhole launch failed: account={account.Id}; backend={account.Backend}; errorType={ex.GetType().Name}; nativeError={win32?.NativeErrorCode}");
                }
            }

            StatusText.Text = (cancelled ? "Launch batch cancelled. " : string.Empty) +
                $"Foxhole launch requests started for {launched.Count} of {accounts.Length} selected account(s)." +
                (failed.Count > 0 ? " Failed: " + string.Join("; ", failed) : string.Empty);
            if (launched.Count > 0) await Task.Delay(650);
            RefreshWindows();
        }
        finally
        {
            if (ReferenceEquals(_selectedLaunchCancellation, cancellation)) _selectedLaunchCancellation = null;
            _launchInProgress = false;
            UpdateSelectionState();
        }
    }

    private void CancelSelectedTask_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedLaunchCancellation is null) return;
        _selectedLaunchCancellation.Cancel();
        StatusText.Text = "Cancelling the Foxhole launch batch after the current account finishes…";
    }

    private async void CloseSteam_Click(object sender, RoutedEventArgs e)
    {
        if (_closingSteam || _minimizingAllSteam || _launchingAllSteam || _workflowCancellation is not null) return;
        var accounts = _accounts.ToArray();
        var selectedIds = accounts.Where(account => account.Selected).Select(account => account.Id).ToHashSet();
        if (selectedIds.Count == 0) { StatusText.Text = "Check at least one account in the In Scope column."; return; }
        _closingSteam = true;
        UpdateSelectionState();
        StatusText.Text = "Closing Steam for checked accounts…";
        try
        {
            var result = await Task.Run(() => new SteamShutdownService().CloseSelectedAsync(accounts, selectedIds));
            StatusText.Text = $"Steam windows closed for {result.Closed} account(s)." +
                (result.Issues.Count > 0 ? " " + string.Join(" ", result.Issues) : result.Closed == 0 ? " No matching visible Steam windows were found." : " Steam may remain running in the system tray.");
        }
        catch (Exception ex)
        {
            StatusText.Text = $"Close Steam failed: {ex.Message}";
            await ((App)Application.Current).WriteLogAsync("Error", $"Close Steam failed: {ex.Message}");
        }
        finally { _closingSteam = false; UpdateSelectionState(); }
    }

    private async Task LaunchSelectedAsync(bool launchGame)
    {
        if (_launchInProgress || _workflowCancellation is not null) { StatusText.Text = "Wait for the current workflow to finish or cancel it first."; return; }
        if (AccountsGrid.SelectedItem is not GameAccount account)
        {
            StatusText.Text = "Select an account first.";
            return;
        }

        await LaunchAccountAsync(account, launchGame);
    }

    private async Task LaunchAccountAsync(GameAccount account, bool launchGame)
    {
        if (_launchInProgress || _launchingAllSteam || _workflowCancellation is not null)
        {
            SetLaunchStatus("A workflow is running. Wait for it to finish before starting an account launch.");
            return;
        }
        if (_activeLaunchStatuses.ContainsKey(account.Id))
        {
            SetLaunchStatus($"{account.Label} is already launching.");
            return;
        }

        var action = launchGame ? "Foxhole" : "Steam";
        var completionStatus = "";
        _activeLaunchStatuses[account.Id] = $"{account.Label}: starting {action}";
        UpdateSelectionState();
        RefreshAccountRows();
        var elapsed = Stopwatch.StartNew();
        var progress = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        progress.Tick += (_, _) => SetActiveLaunchStatus(account.Id, $"{account.Label}: starting {action} · {elapsed.Elapsed:mm\\:ss}");
        SetActiveLaunchStatus(account.Id, $"{account.Label}: starting {action}…");
        progress.Start();
        try
        {
            if (launchGame) SetLastFoxholeAccount(account);
            var process = await _launcher.LaunchAsync(_configuration, account, launchGame);
            if (!launchGame)
            {
                for (var attempt = 0; attempt < 40; attempt++)
                {
                    var changed = _configuration.StartSteamMinimized
                        ? SteamWindowManager.MinimizeAccountSteamWindows(account, _accounts.ToArray())
                        : SteamWindowManager.RestoreAccountSteamWindows(account, _accounts.ToArray());
                    if (changed > 0) break;
                    await Task.Delay(250);
                }
            }
            completionStatus = $"{action} launch request started for {account.Label}" + (process is null ? "." : $" (PID {process.Id}).");
            await ((App)Application.Current).WriteLogAsync("Information", $"Launch request: product={action}; account={account.Id}; backend={account.Backend}");
            if (launchGame) await Task.Delay(650);
            RefreshWindows();
        }
        catch (Exception ex)
        {
            completionStatus = $"Launch failed for {account.Label}: {ex.Message}";
            var logMessage = $"Launch failed: account={account.Id}; product={(launchGame ? "Foxhole" : "Steam")}; errorType={ex.GetType().Name}; nativeError={(ex as System.ComponentModel.Win32Exception)?.NativeErrorCode ?? (ex.InnerException as System.ComponentModel.Win32Exception)?.NativeErrorCode}";
            await ((App)Application.Current).WriteLogAsync("Error", logMessage);
            MessageBox.Show(this, ex.Message, "Launch failed", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            progress.Stop();
            _activeLaunchStatuses.Remove(account.Id);
            if (_activeLaunchStatuses.Count == 0) SetLaunchStatus(completionStatus);
            else RefreshActiveLaunchStatus();
            RefreshAccountRows();
            UpdateSelectionState();
        }
    }

    private void SetActiveLaunchStatus(Guid accountId, string status)
    {
        _activeLaunchStatuses[accountId] = status;
        RefreshActiveLaunchStatus();
    }

    private void RefreshActiveLaunchStatus()
    {
        var launches = _activeLaunchStatuses.Values.ToArray();
        if (launches.Length == 1) SetLaunchStatus(launches[0]);
        else if (launches.Length > 1) SetLaunchStatus($"{launches.Length} account launches in progress · {string.Join(" · ", launches)}");
    }

    private void SetLaunchStatus(string message)
    {
        StatusText.Text = message;
        if (ModernStatusText is not null) ModernStatusText.Text = message;
    }

    private void RefreshWindows_Click(object sender, RoutedEventArgs e) => RefreshWindows();

    private void WindowEvents_WindowsChanged(object? sender, EventArgs e)
    {
        if (Dispatcher.CheckAccess())
        {
            if (!_windowEventDebounce.IsEnabled) _windowEventDebounce.Start();
            return;
        }
        _ = Dispatcher.BeginInvoke(() =>
        {
            if (!_windowEventDebounce.IsEnabled) _windowEventDebounce.Start();
        });
    }

    private void RefreshWindows()
    {
        _ = RefreshWindowsAsync();
    }

    private async Task RefreshWindowsAsync()
    {
        if (!_windowRefreshGate.Wait(0))
        {
            Interlocked.Exchange(ref _windowRefreshQueued, 1);
            return;
        }

        try
        {
            do
            {
                Interlocked.Exchange(ref _windowRefreshQueued, 0);
                if (_shutdownCleanupDone) return;
                var accounts = _accounts.ToArray();
                var found = await Task.Run(() =>
                {
                    var windows = _discovery.Scan(accounts);
                    CaptureLaunchDiagnostics(windows, accounts);
                    return windows;
                });
                if (_shutdownCleanupDone) return;
                ApplyWindowScan(found);
            }
            while (Interlocked.Exchange(ref _windowRefreshQueued, 0) != 0 && !_shutdownCleanupDone);
        }
        catch (Exception ex)
        {
            if (!_shutdownCleanupDone)
            {
                StatusText.Text = $"Window scan failed: {ex.Message}";
                _ = ((App)Application.Current).WriteLogAsync("Error", $"Window discovery failed: {ex.Message}");
                _ = ((App)Application.Current).WriteLaunchDiagnosticAsync("window_scan_failed", $"exception={ex.GetType().Name}; message={ex.Message}");
            }
        }
        finally
        {
            _windowRefreshGate.Release();
            if (Interlocked.Exchange(ref _windowRefreshQueued, 0) != 0 && !_shutdownCleanupDone)
                RefreshWindows();
        }
    }

    private void ApplyWindowScan(IReadOnlyList<GameWindow> found)
    {
        var foundHandles = found.Select(window => window.Handle).ToHashSet();
        var previewSourcesChanged = !foundHandles.SetEquals(_windows.Select(window => window.Handle)) || found.Any(window => !_windows.Contains(window));
        var selectedHandle = (WindowsGrid.SelectedItem as GameWindow)?.Handle;
        var currentIndices = _windows.Select((window, index) => (window.Handle, index)).ToDictionary(item => item.Handle, item => item.index);
        foreach (var removed in currentIndices.Where(item => !foundHandles.Contains(item.Key)).OrderByDescending(item => item.Value).ToArray())
        {
            _ = _inputs.StopWindowAsync(removed.Key);
            _windows.RemoveAt(removed.Value);
        }
        currentIndices = _windows.Select((window, index) => (window.Handle, index)).ToDictionary(item => item.Handle, item => item.index);
        foreach (var window in found)
        {
            if (currentIndices.TryGetValue(window.Handle, out var index))
            {
                if (_windows[index] != window) _windows[index] = window;
            }
            else
            {
                currentIndices[window.Handle] = _windows.Count;
                _windows.Add(window);
            }
        }
        var ordered = OrderGameWindows(found);
        for (var targetIndex = 0; targetIndex < ordered.Length; targetIndex++)
        {
            var handle = ordered[targetIndex].Handle;
            var currentIndex = currentIndices[handle];
            if (currentIndex == targetIndex) continue;
            _windows.Move(currentIndex, targetIndex);
            for (var index = Math.Min(currentIndex, targetIndex); index <= Math.Max(currentIndex, targetIndex); index++)
            {
                currentIndices[_windows[index].Handle] = index;
            }
        }
        if (selectedHandle is nint selected && currentIndices.TryGetValue(selected, out var selectedIndex)) WindowsGrid.SelectedItem = _windows[selectedIndex];
        Volatile.Write(ref _hotkeyWindows, _windows.ToArray());
        Volatile.Write(ref _hotkeyAccounts, _accounts.ToArray());
        EnforceSelectedLayoutIfNeeded();
        UpdateStats();
        if (previewSourcesChanged)
        {
            if (_page == "Previews") RefreshPreviewThumbnails();
            if (_page == "Layouts") RenderLayout();
            SyncFloatingPreviews();
        }
        if (_page == "Windows") StatusText.Text = $"Found {_windows.Count} Foxhole window(s). Last scan {DateTime.Now:t}.";
    }

    private GameWindow[] OrderGameWindows(IEnumerable<GameWindow>? windows = null)
    {
        var accountOrder = _accounts.Select((account, index) => (account.Id, account.Label, index)).ToArray();
        var indexById = accountOrder.ToDictionary(account => account.Id, account => account.index);
        var indexByLabel = accountOrder.GroupBy(account => account.Label, StringComparer.OrdinalIgnoreCase)
            .Where(group => group.Count() == 1)
            .ToDictionary(group => group.Key, group => group.Single().index, StringComparer.OrdinalIgnoreCase);
        return (windows ?? _windows)
            .OrderBy(window => window.AccountId is Guid id && indexById.TryGetValue(id, out var index)
                ? index
                : !string.IsNullOrWhiteSpace(window.AccountLabel) && indexByLabel.TryGetValue(window.AccountLabel, out index) ? index : int.MaxValue)
            .ThenBy(window => window.ProcessId)
            .ThenBy(window => window.Handle.ToInt64())
            .ToArray();
    }

    private void CaptureLaunchDiagnostics(IReadOnlyList<GameWindow> foundWindows, IReadOnlyList<GameAccount> accounts)
    {
        var app = (App)Application.Current;
        if (!app.LocalLaunchDiagnosticsEnabled) return;

        var currentProcesses = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            foreach (var steam in SteamWindowManager.FindSteamProcesses(accounts))
                currentProcesses[$"steam:{steam.ProcessId}"] = $"kind=steam; account={steam.AccountLabel}; pid={steam.ProcessId}; title={steam.WindowTitle}";
        }
        catch (Exception ex)
        {
            _ = app.WriteLaunchDiagnosticAsync("steam_process_scan_failed", $"exception={ex.GetType().Name}; message={ex.Message}");
        }

        try
        {
            foreach (var process in Process.GetProcessesByName("War-Win64-Shipping"))
            {
                using (process)
                {
                    string? ownerSid = null;
                    try { ownerSid = WindowDiscovery.GetProcessOwnerSid(checked((uint)process.Id)); }
                    catch { }
                    var account = accounts.FirstOrDefault(candidate =>
                        !string.IsNullOrWhiteSpace(candidate.WindowsUserSid) &&
                        string.Equals(candidate.WindowsUserSid, ownerSid, StringComparison.OrdinalIgnoreCase));
                    var window = foundWindows.FirstOrDefault(candidate => candidate.ProcessId == process.Id);
                    var handle = window?.Handle ?? 0;
                    currentProcesses[$"foxhole:{process.Id}"] = $"kind=foxhole; account={account?.Label ?? window?.AccountLabel ?? "unknown"}; pid={process.Id}; hwnd=0x{handle.ToInt64():X}; hasWindow={handle != 0}; responding={SafeResponding(process)}";
                }
            }
        }
        catch (Exception ex)
        {
            _ = app.WriteLaunchDiagnosticAsync("foxhole_process_scan_failed", $"exception={ex.GetType().Name}; message={ex.Message}");
        }

        foreach (var process in currentProcesses)
            if (!_diagnosticProcesses.ContainsKey(process.Key))
                _ = app.WriteLaunchDiagnosticAsync("process_started", process.Value);
        foreach (var process in _diagnosticProcesses)
            if (!currentProcesses.ContainsKey(process.Key))
                _ = app.WriteLaunchDiagnosticAsync("process_exited", process.Value);
        _diagnosticProcesses.Clear();
        foreach (var process in currentProcesses) _diagnosticProcesses[process.Key] = process.Value;

        var currentWindows = foundWindows.ToDictionary(window => window.Handle,
            window => $"account={window.AccountLabel}; pid={window.ProcessId}; hwnd=0x{window.Handle.ToInt64():X}; title={window.Title}; minimized={window.IsMinimized}");
        foreach (var window in currentWindows)
            if (!_diagnosticWindows.ContainsKey(window.Key))
                _ = app.WriteLaunchDiagnosticAsync("foxhole_window_detected", window.Value);
        foreach (var window in _diagnosticWindows)
            if (!currentWindows.ContainsKey(window.Key))
                _ = app.WriteLaunchDiagnosticAsync("foxhole_window_disappeared", window.Value);
        _diagnosticWindows.Clear();
        foreach (var window in currentWindows) _diagnosticWindows[window.Key] = window.Value;
    }

    private static bool SafeResponding(Process process)
    {
        try { return process.Responding; }
        catch { return false; }
    }

    private async void RefreshPerformance()
    {
        if (_metricsTask is not null || _shutdownCleanupDone) return;
        try
        {

_metricsTask = Task.Run(_metrics.Sample);
            var sample = await _metricsTask;
            if (_shutdownCleanupDone || _page != "Performance") return;
            _processMetrics.Clear();
            foreach (var metric in sample.Processes) _processMetrics.Add(metric);
            PerformanceSystemMetricsText.Text = sample.GpuDedicatedMemoryBytes is not null || sample.GpuSharedMemoryBytes is not null
                ? $"GPU adapter memory — Dedicated: {(sample.GpuDedicatedMemoryBytes is double dedicatedBytes ? FormatStorageBytes((long)dedicatedBytes) : "Unavailable")}; Shared: {(sample.GpuSharedMemoryBytes is double sharedBytes ? FormatStorageBytes((long)sharedBytes) : "Unavailable")}."
                : "GPU adapter memory counters unavailable.";
            PerformanceSystemMetricsText.Text += $"  Physical disks (all drives) — Read: {FormatMetricRate(sample.PhysicalDiskReadBytesPerSecond)}; Write: {FormatMetricRate(sample.PhysicalDiskWriteBytesPerSecond)}.";
            UpdateEmptyState();
            if (_page == "Performance") StatusText.Text = $"Measured {_processMetrics.Count} process(es) at {DateTime.Now:t}.";
        }
        catch (Exception ex)
        {
            if (_page == "Performance") StatusText.Text = $"Process measurement failed: {ex.Message}";
            _ = ((App)Application.Current).WriteLogAsync("Error", $"Process metrics failed: {ex.Message}");
        }
        finally { _metricsTask = null; }
    }

    private static string FormatMetricRate(double? bytesPerSecond) => bytesPerSecond is double value && double.IsFinite(value) && value >= 0
        ? $"{value / 1024d / 1024d:F2} MiB/s"
        : "Unavailable";

    private void FocusWindow_Click(object sender, RoutedEventArgs e)
    {
        if (WindowsGrid.SelectedItem is not GameWindow window) return;
        StatusText.Text = WindowDiscovery.Focus(window) ? $"Focused {window.Title}." : "Windows declined the focus request.";
    }

    private void CloseWindow_Click(object sender, RoutedEventArgs e)
    {
        if (WindowsGrid.SelectedItem is not GameWindow window) return;
        if (MessageBox.Show(this, $"Send a normal close request to '{window.Title}' (PID {window.ProcessId})?", "Close game window", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
        StatusText.Text = WindowDiscovery.Close(window) ? "Close request sent." : "The close request could not be sent.";
        _ = _inputs.StopWindowAsync(window.Handle);
    }

    private void AccountsGrid_SelectionChanged(object sender, SelectionChangedEventArgs e) => UpdateSelectionState();
    private void AccountsGrid_CellEditEnding(object sender, DataGridCellEditEndingEventArgs e) =>
        Dispatcher.BeginInvoke(UpdateSelectionState);
    private void WindowsGrid_SelectionChanged(object sender, SelectionChangedEventArgs e) => UpdateSelectionState();

    private void AccountRowDragHandle_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (sender is not FrameworkElement handle || handle.DataContext is not AccountRowPresentation row) return;
        if (row.Account.Backend == LaunchBackend.DesktopWindowsUser) return;
        _accountDragCandidate = row.Account;
        _accountDragStart = e.GetPosition(this);
    }

    private void AccountRowDragHandle_MouseLeftButtonUp(object sender, MouseButtonEventArgs e) => _accountDragCandidate = null;

    private void AccountRow_PreviewMouseMove(object sender, MouseEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed || _accountDragCandidate is not { } account) return;
        var current = e.GetPosition(this);
        if (Math.Abs(current.X - _accountDragStart.X) < SystemParameters.MinimumHorizontalDragDistance &&
            Math.Abs(current.Y - _accountDragStart.Y) < SystemParameters.MinimumVerticalDragDistance) return;

        var row = _accountRows.FirstOrDefault(candidate => candidate.Account.Id == account.Id);
        if (row is null) return;
        _accountDragCandidate = null;
        row.IsDragging = true;
        AccountDragPopup.DataContext = row;
        AccountDragPopup.IsOpen = true;
        UpdateAccountDragPopup(e.GetPosition(ModernShell));
        var data = new DataObject(typeof(GameAccount), account);
        try { DragDrop.DoDragDrop((DependencyObject)sender, data, DragDropEffects.Move); }
        finally { ClearAccountDragVisuals(); }
    }

    private void AccountRow_DragOver(object sender, DragEventArgs e)
    {
        if (!e.Data.GetDataPresent(typeof(GameAccount)) || sender is not FrameworkElement { DataContext: AccountRowPresentation targetRow })
        {
            e.Effects = DragDropEffects.None;
            return;
        }
        e.Effects = DragDropEffects.Move;
        var after = e.GetPosition((IInputElement)sender).Y >= ((FrameworkElement)sender).ActualHeight / 2;
        foreach (var row in _accountRows) row.DropMarker = row.Account.Id == targetRow.Account.Id ? (after ? 2 : 1) : 0;
        UpdateAccountDragPopup(e.GetPosition(ModernShell));
    }

    private void AccountListScrollViewer_DragOver(object sender, DragEventArgs e)
    {
        if (!e.Data.GetDataPresent(typeof(GameAccount)) || sender is not ScrollViewer scrollViewer) return;
        e.Effects = DragDropEffects.Move;
        UpdateAccountDragPopup(e.GetPosition(ModernShell));

        var pointer = e.GetPosition(scrollViewer).Y;
        var edge = Math.Min(76, Math.Max(42, scrollViewer.ViewportHeight * 0.12));
        if (pointer < edge)
        {
            _accountDragScrollDirection = -1;
            _accountDragScrollSpeed = 4 + 12 * Math.Clamp((edge - pointer) / edge, 0, 1);
        }
        else if (pointer > scrollViewer.ViewportHeight - edge)
        {
            _accountDragScrollDirection = 1;
            _accountDragScrollSpeed = 4 + 12 * Math.Clamp((pointer - (scrollViewer.ViewportHeight - edge)) / edge, 0, 1);
        }
        else _accountDragScrollDirection = 0;

        if (_accountDragScrollDirection == 0) _accountDragAutoScrollTimer.Stop();
        else
        {
            scrollViewer.ScrollToVerticalOffset(Math.Clamp(
                scrollViewer.VerticalOffset + _accountDragScrollDirection * 5,
                0,
                scrollViewer.ScrollableHeight));
            if (!_accountDragAutoScrollTimer.IsEnabled) _accountDragAutoScrollTimer.Start();
        }
    }

    private void AccountDragAutoScrollTimer_Tick(object? sender, EventArgs e)
    {
        if (_accountDragScrollDirection == 0 || !AccountDragPopup.IsOpen)
        {
            _accountDragAutoScrollTimer.Stop();
            return;
        }
        var next = AccountListScrollViewer.VerticalOffset + _accountDragScrollDirection * _accountDragScrollSpeed;
        AccountListScrollViewer.ScrollToVerticalOffset(Math.Clamp(next, 0, AccountListScrollViewer.ScrollableHeight));
    }

    private void UpdateAccountDragPopup(Point pointer)
    {
        if (!AccountDragPopup.IsOpen) return;
        AccountDragPopup.HorizontalOffset = pointer.X + 16;
        AccountDragPopup.VerticalOffset = pointer.Y + 18;
    }

    private void ClearAccountDragVisuals()
    {
        _accountDragAutoScrollTimer.Stop();
        _accountDragScrollDirection = 0;
        foreach (var row in _accountRows)
        {
            row.IsDragging = false;
            row.DropMarker = 0;
        }
        AccountDragPopup.IsOpen = false;
        AccountDragPopup.DataContext = null;
        _accountDragCandidate = null;
    }

    private async void AccountRow_Drop(object sender, DragEventArgs e)
    {
        if (e.Data.GetData(typeof(GameAccount)) is not GameAccount dragged ||
            sender is not FrameworkElement { DataContext: AccountRowPresentation targetRow } ||
            dragged.Id == targetRow.Account.Id || dragged.Backend == LaunchBackend.DesktopWindowsUser) return;

        var sourceIndex = _accounts.IndexOf(dragged);
        var targetIndex = _accounts.IndexOf(targetRow.Account);
        if (sourceIndex < 0 || targetIndex < 0) return;
        if (e.GetPosition((IInputElement)sender).Y >= ((FrameworkElement)sender).ActualHeight / 2) targetIndex++;
        if (sourceIndex < targetIndex) targetIndex--;
        targetIndex = Math.Clamp(targetIndex, 1, _accounts.Count - 1);
        if (sourceIndex == targetIndex) return;

        _accounts.Move(sourceIndex, targetIndex);
        AccountsGrid.SelectedItem = dragged;
        UpdateSelectionState();
        await SaveAsync();
        e.Handled = true;
    }

    private void UpdateSelectionState()
    {
        var selectedAccount = AccountsGrid?.SelectedItem as GameAccount;
        var hasAccount = selectedAccount is not null;
        var selectedAccountLaunching = selectedAccount is not null && _activeLaunchStatuses.ContainsKey(selectedAccount.Id);
        var hasWindow = WindowsGrid?.SelectedItem is GameWindow;
        if (EditButton is not null) EditButton.IsEnabled = hasAccount;
        if (RemoveButton is not null) RemoveButton.IsEnabled = hasAccount && selectedAccount?.Backend != LaunchBackend.DesktopWindowsUser;
        if (LaunchSteamButton is not null) LaunchSteamButton.IsEnabled = hasAccount && !selectedAccountLaunching && !_launchInProgress && !_launchingAllSteam && _workflowCancellation is null;
        if (CloseSteamButton is not null) CloseSteamButton.IsEnabled = !_closingSteam && !_minimizingAllSteam && !_launchingAllSteam && _accounts?.Count > 0;
        if (LaunchAllSteamButton is not null) LaunchAllSteamButton.IsEnabled = !_launchingAllSteam && !_launchInProgress && _workflowCancellation is null && !_closingSteam && !_minimizingAllSteam && _accounts?.Count > 0;
        if (MinimizeAllSteamButton is not null) MinimizeAllSteamButton.IsEnabled = !_minimizingAllSteam && !_closingSteam && !_launchingAllSteam && _accounts?.Count > 0;
        if (ExitAllSteamButton is not null) ExitAllSteamButton.IsEnabled = !_closingSteam && !_minimizingAllSteam && !_launchingAllSteam && _workflowCancellation is null && _accounts?.Count > 0;
        if (ExitStuckSteamButton is not null) ExitStuckSteamButton.IsEnabled = !_closingSteam && !_minimizingAllSteam && !_launchingAllSteam && _workflowCancellation is null && !_launchInProgress && _accounts?.Count > 0;
        if (LaunchGameButton is not null) LaunchGameButton.IsEnabled = hasAccount && !selectedAccountLaunching && !_launchInProgress && _workflowCancellation is null;
        if (LaunchSelectedGamesButton is not null) LaunchSelectedGamesButton.IsEnabled = _accounts?.Any(account => account.Selected) == true && _activeLaunchStatuses.Count == 0 && !_launchInProgress && !_launchingAllSteam && _workflowCancellation is null;
        if (ModernLaunchSelectedGamesButton is not null) ModernLaunchSelectedGamesButton.IsEnabled = _accounts?.Any(account => account.Selected) == true && _activeLaunchStatuses.Count == 0 && !_launchInProgress && !_launchingAllSteam && _workflowCancellation is null;
        if (CancelSelectedTaskButton is not null) CancelSelectedTaskButton.IsEnabled = _selectedLaunchCancellation is not null;
        if (FocusWindowButton is not null) FocusWindowButton.IsEnabled = hasWindow;
        if (InputActionsButton is not null) InputActionsButton.IsEnabled = hasWindow;
        if (CloseWindowButton is not null) CloseWindowButton.IsEnabled = hasWindow;
        if (ResumeSequentialButton is not null)
            ResumeSequentialButton.IsEnabled = _configuration.LastFoxholeAccountId is Guid lastId &&
                _accounts?.Any(account => account.Id == lastId) == true && !_launchInProgress && _workflowCancellation is null;
        if (StopWorkflowTopButton is not null) StopWorkflowTopButton.IsEnabled = _workflowCancellation is not null;
        UpdateSequentialStartAccountChoices();
    }

    private void UpdateSequentialStartAccountChoices()
    {
        if (ModernSequentialStartAccountCombo is null || SequentialStartAccountCombo is null || _accounts is null) return;
        var preferred = ModernSequentialStartAccountCombo.SelectedItem as GameAccount
            ?? SequentialStartAccountCombo.SelectedItem as GameAccount;
        var checkedAccounts = _accounts.Where(account => account.Selected).ToList();
        var selected = preferred is null ? checkedAccounts.FirstOrDefault()
            : checkedAccounts.FirstOrDefault(account => account.Id == preferred.Id) ?? checkedAccounts.FirstOrDefault();
        _syncSequentialStartAccount = true;
        try
        {
            foreach (var combo in new[] { ModernSequentialStartAccountCombo, SequentialStartAccountCombo })
            {
                combo.ItemsSource = checkedAccounts;
                combo.SelectedItem = selected;
                combo.IsEnabled = checkedAccounts.Count > 0 && _workflowCancellation is null;
            }
            ModernSequentialConcurrencyCombo.IsEnabled = _workflowCancellation is null;
            SequentialConcurrencyCombo.IsEnabled = _workflowCancellation is null;
        }
        finally { _syncSequentialStartAccount = false; }
    }

    private void SequentialStartAccount_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncSequentialStartAccount || sender is not ComboBox source || source.SelectedItem is not GameAccount selected) return;
        _syncSequentialStartAccount = true;
        try
        {
            var other = ReferenceEquals(source, ModernSequentialStartAccountCombo)
                ? SequentialStartAccountCombo : ModernSequentialStartAccountCombo;
            other.SelectedItem = other.Items.OfType<GameAccount>().FirstOrDefault(account => account.Id == selected.Id);
        }
        finally { _syncSequentialStartAccount = false; }
    }

    private void SequentialConcurrency_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncSequentialConcurrency || sender is not ComboBox source || source.SelectedIndex < 0) return;
        _syncSequentialConcurrency = true;
        try
        {
            var other = ReferenceEquals(source, ModernSequentialConcurrencyCombo)
                ? SequentialConcurrencyCombo : ModernSequentialConcurrencyCombo;
            if (other is null) return;
            other.SelectedIndex = source.SelectedIndex;
        }
        finally { _syncSequentialConcurrency = false; }
    }

    private void UpdateStats()
    {
        AccountCountText.Text = _accounts.Count.ToString();
        WindowCountText.Text = _windows.Count.ToString();
        RefreshAccountRows();
        UpdateEmptyState();
    }

    private void RefreshAccountRows()
    {
        if (AccountRows is null) return;
        IReadOnlySet<Guid> steamIds;
        try
        {
            steamIds = SteamWindowManager.FindSteamProcesses(_accounts)
                .Select(process => process.AccountId).ToHashSet();
        }
        catch { steamIds = new HashSet<Guid>(); }

        var states = _accounts.Select(account => (
            Account: account,
            SteamRunning: steamIds.Contains(account.Id),
            GameRunning: _windows.Any(window => window.AccountId == account.Id),
            LastLaunched: _configuration.LastFoxholeAccountId == account.Id,
            LaunchAvailable: !_activeLaunchStatuses.ContainsKey(account.Id) && !_launchInProgress && _workflowCancellation is null))
            .ToArray();
        if (_accountRows.Count == states.Length && states.Select((state, index) => _accountRows[index].Matches(
                state.Account, state.SteamRunning, state.GameRunning, state.LastLaunched, state.LaunchAvailable)).All(matches => matches))
        {
            var unchangedSteamCount = states.Count(state => state.SteamRunning);
            var unchangedGameCount = states.Count(state => state.GameRunning);
            TopAccountCount.Text = $"{_accounts.Count} ACCOUNT{(_accounts.Count == 1 ? "" : "S")}";
            TopLiveSummary.Text = $"{unchangedSteamCount} Steam  ·  {unchangedGameCount} Foxhole";
            ModernStatusText.Text = StatusText?.Text ?? "Ready";
            return;
        }

        _accountRows.Clear();
        foreach (var state in states)
        {
            var account = state.Account;
            var row = new AccountRowPresentation(account, state.SteamRunning, state.GameRunning, state.LastLaunched, state.LaunchAvailable)
            {
                AvatarSource = _steamAvatars.TryLoadCached(account, _configuration)
            };
            _accountRows.Add(row);
            if (row.AvatarSource is null) _ = LoadAccountAvatarAsync(account, row);
        }

        var steamCount = _accountRows.Count(row => row.SteamRunning);
        var gameCount = _accountRows.Count(row => row.GameRunning);
        TopAccountCount.Text = $"{_accounts.Count} ACCOUNT{(_accounts.Count == 1 ? "" : "S")}";
        TopLiveSummary.Text = $"{steamCount} Steam  ·  {gameCount} Foxhole";
        AccountsEmptyState.Visibility = _accounts.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        ModernStatusText.Text = StatusText?.Text ?? "Ready";
    }

    private async Task LoadAccountAvatarAsync(GameAccount account, AccountRowPresentation row)
    {
        var avatar = await _steamAvatars.LoadAsync(account, _configuration);
        if (avatar is null || !IsLoaded) return;
        await Dispatcher.InvokeAsync(() =>
        {
            if (_accountRows.Contains(row)) row.AvatarSource = avatar;
        });
    }

    private async void RefreshSteamAvatars_Click(object sender, RoutedEventArgs e)
    {
        var refreshButton = sender as Button;
        if (refreshButton is not null) refreshButton.IsEnabled = false;
        try
        {
            var accounts = _accounts.ToArray();
            StatusText.Text = "Refreshing Steam profile pictures…";
            var refreshed = await Task.WhenAll(accounts.Select(async account =>
                (Account: account, Avatar: await _steamAvatars.LoadAsync(account, _configuration, forceRefresh: true))));
            foreach (var result in refreshed)
            {
                if (result.Avatar is null) continue;
                var row = _accountRows.FirstOrDefault(candidate => candidate.Account.Id == result.Account.Id);
                if (row is not null) row.AvatarSource = result.Avatar;
            }
            var available = refreshed.Count(result => result.Avatar is not null);
            StatusText.Text = $"Refreshed Steam profile pictures. {available} account(s) have a profile picture available.";
            await ((App)Application.Current).WriteLogAsync("Information", $"Refreshed Steam profile pictures; {available} account avatars are available.");
        }
        catch (Exception ex)
        {
            StatusText.Text = $"Steam profile picture refresh failed: {ex.Message}";
            await ((App)Application.Current).WriteLogAsync("Error", $"Steam profile picture refresh failed: {ex.Message}");
        }
        finally { if (refreshButton is not null) refreshButton.IsEnabled = true; }
    }

    private async Task<bool> CheckForReleaseUpdateAsync(bool manual = false)
    {
        if (_releaseCheckInProgress) return true;
        _releaseCheckInProgress = true;
        if (manual)
        {
            CheckForUpdatesButton.IsEnabled = false;
            UpdateCheckStatusText.Text = "Checking GitHub for the latest stable release…";
        }
        try
        {
            var latest = await _releaseChecker.CheckLatestAsync();
            if (!IsLoaded) return true;

            if (latest is not null && latest.IsNewerVersion &&
                !latest.TagName.Equals(_configuration.LastNotifiedReleaseTag, StringComparison.OrdinalIgnoreCase))
                ShowUpdateAvailable(latest, testMode: false);

            if (manual)
            {
                UpdateCheckStatusText.Text = latest is null
                    ? "GitHub has no published stable release yet."
                    : latest.IsNewerVersion
                        ? $"Update available: {latest.TagName}. The green badge is in the top bar."
                        : $"You’re up to date ({GetCurrentAppVersionText()}). Latest GitHub release: {latest.TagName}.";
            }
            return true;
        }
        catch (Exception ex)
        {
            await ((App)Application.Current).WriteLogAsync("Warning", $"GitHub release check failed: {ex.Message}");
            if (manual) UpdateCheckStatusText.Text = "Could not reach GitHub. The app will retry automatically.";
            return false;
        }
        finally
        {
            _releaseCheckInProgress = false;
            if (manual) CheckForUpdatesButton.IsEnabled = true;
        }
    }

    private async void ReleaseCheckTimer_Tick(object? sender, EventArgs e)
    {
        _releaseCheckTimer.Stop();
        var success = await CheckForReleaseUpdateAsync();
        _releaseCheckTimer.Interval = success ? TimeSpan.FromHours(6) : TimeSpan.FromMinutes(15);
        _releaseCheckTimer.Start();
    }

    private async void CheckForUpdates_Click(object sender, RoutedEventArgs e)
    {
        await CheckForReleaseUpdateAsync(manual: true);
    }

    private static string GetCurrentAppVersionText() =>
        System.Reflection.Assembly.GetEntryAssembly()?.GetCustomAttributes(typeof(System.Reflection.AssemblyInformationalVersionAttribute), false)
            .OfType<System.Reflection.AssemblyInformationalVersionAttribute>().FirstOrDefault()?.InformationalVersion
            ?.Split('+')[0] ?? System.Reflection.Assembly.GetEntryAssembly()?.GetName().Version?.ToString(3) ?? "current version";

    private void ShowUpdateAvailable(GitHubReleaseInfo? release, bool testMode)
    {
        if (!IsLoaded) return;
        _availableRelease = release;
        _updateNotificationTestMode = testMode;
        UpdateAvailableText.Text = testMode ? "TEST · UPDATE AVAILABLE" : $"UPDATE AVAILABLE · {release?.TagName}";
        UpdateAvailableButton.ToolTip = testMode
            ? "Test badge. Click to open the Foxhole Multiboxer GitHub releases page."
            : $"Foxhole Multiboxer {release?.TagName} is available. Click to view the release on GitHub.";
        UpdateAvailableButton.Visibility = Visibility.Visible;
    }

    private void TestUpdateNotification_Click(object sender, RoutedEventArgs e)
    {
        ShowUpdateAvailable(null, testMode: true);
        StatusText.Text = "Test update badge shown in the top bar. Click it to open the GitHub releases page.";
    }

    private async void UpdateAvailable_Click(object sender, RoutedEventArgs e)
    {
        var releaseUrl = _updateNotificationTestMode
            ? GitHubReleaseChecker.ReleasesPage
            : _availableRelease?.ReleaseUrl;
        if (releaseUrl is null || releaseUrl.Scheme != Uri.UriSchemeHttps ||
            !releaseUrl.Host.Equals("github.com", StringComparison.OrdinalIgnoreCase)) return;

        try
        {
            Process.Start(new ProcessStartInfo(releaseUrl.AbsoluteUri) { UseShellExecute = true });
            if (!_updateNotificationTestMode && _availableRelease is not null)
            {
                _configuration.LastNotifiedReleaseTag = _availableRelease.TagName;
                await SaveAsync();
            }
            UpdateAvailableButton.Visibility = Visibility.Collapsed;
            _availableRelease = null;
            _updateNotificationTestMode = false;
        }
        catch (Exception ex)
        {
            StatusText.Text = $"Could not open the GitHub release page: {ex.Message}";
        }
    }

    private void UpdateEmptyState()
    {
        if (EmptyTableText is null) return;
        var empty = _page switch
        {
            "Dashboard" or "Accounts" => _accounts.Count == 0,
            "Windows" => _windows.Count == 0,
            "Performance" => _processMetrics.Count == 0,
            "Previews" => _windows.Count == 0,
            _ => false
        };
        EmptyTableText.Text = _page switch
        {
            "Windows" => "No active Foxhole windows detected.",
            "Performance" => "No Steam, Foxhole, or Foxhole Multiboxer processes detected.",
            "Previews" => "No active Foxhole windows to preview.",
            _ => "No accounts yet. Add an account to get started."
        };
        EmptyTableText.Visibility = empty ? Visibility.Visible : Visibility.Collapsed;
    }

    private void UpdateSettings()
    {
        ConfigPathText.Text = _store.FilePath;
        SteamPathText.Text = _configuration.SteamPath;
        FoxholePathText.Text = _configuration.FoxholePath;
        NativeSteamDisableControllersCheck.IsChecked = _configuration.NativeSteamDisableControllers;
        ModernSequentialClosePassedSteamCheck.IsChecked = _configuration.SequentialClosePassedSteam;
        NativeSteamDisableGpuCheck.IsChecked = _configuration.NativeSteamDisableGpu;
        UiBackgroundSummaryText.Text = UiBackgrounds.IsCycling
            ? $"Cycling through {UiBackgrounds.Options.Count} backgrounds every {UiBackgrounds.CycleMinutes} minute(s). Current: {UiBackgrounds.CurrentOption.Name}."
            : $"{UiBackgrounds.CurrentOption.Name} is used across the app and its dialogs.";
    }

    private void UiBackgrounds_Changed(object? sender, EventArgs e)
    {
        if (!Dispatcher.CheckAccess())
        {
            _ = Dispatcher.BeginInvoke(() => UiBackgrounds_Changed(sender, e));
            return;
        }
        MainWallpaperImage.Source = UiBackgrounds.LoadImage();
        UpdateSettings();
        _ = SaveAsync();
    }

    private async void ChooseBackground_Click(object sender, RoutedEventArgs e)
    {
        var picker = new BackgroundPickerWindow { Owner = this };
        picker.ShowDialog();
        UpdateSettings();
        await SaveAsync();
    }

    private async void NativeSteamDisableGpu_Click(object sender, RoutedEventArgs e)
    {
        _configuration.NativeSteamDisableGpu = NativeSteamDisableGpuCheck.IsChecked == true;
        await SaveAsync();
        StatusText.Text = "Native Steam rendering setting saved. It applies when Steam is restarted.";
    }

    private async void NativeSteamDisableControllers_Click(object sender, RoutedEventArgs e)
    {
        _configuration.NativeSteamDisableControllers = NativeSteamDisableControllersCheck.IsChecked == true;
        await SaveAsync();
        StatusText.Text = "Native Steam controller isolation saved. It applies when Steam is restarted.";
    }

    private async void SequentialClosePassedSteam_Click(object sender, RoutedEventArgs e)
    {
        _configuration.SequentialClosePassedSteam = sender is CheckBox checkbox && checkbox.IsChecked == true;
        ModernSequentialClosePassedSteamCheck.IsChecked = _configuration.SequentialClosePassedSteam;
        await SaveAsync();
        StatusText.Text = _configuration.SequentialClosePassedSteam
            ? "Sequential mode will exit Steam for skipped accounts before starting, then for each account when its Foxhole closes."
            : "Sequential mode will leave Steam accounts open.";
    }

    private async void EditPaths_Click(object sender, RoutedEventArgs e)
    {
        var editor = new PathsEditorWindow(_configuration) { Owner = this };
        if (editor.ShowDialog() != true) return;
        _configuration.SteamPath = editor.SteamPath;
        _configuration.FoxholePath = editor.FoxholePath;
        UpdateSettings();
        await SaveAsync();
        StatusText.Text = "Launch paths saved.";
    }

private void OpenConfigFolder_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Process.Start(new ProcessStartInfo("explorer.exe", _store.DirectoryPath) { UseShellExecute = true });
        }
        catch (Exception ex) { StatusText.Text = $"Could not open the configuration folder: {ex.Message}"; }
    }

    private static string FormatStorageBytes(long bytes)
    {
        string[] units = ["B", "KiB", "MiB", "GiB", "TiB"];
        double size = Math.Max(0, bytes);
        var unit = 0;
        while (size >= 1024 && unit < units.Length - 1) { size /= 1024; unit++; }
        return unit == 0 ? $"{size:0} {units[unit]}" : $"{size:0.00} {units[unit]}";
    }

    private async void ExportDiagnostics_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new SaveFileDialog
        {
            Title = "Save sanitized Foxhole Multiboxer diagnostics",
            Filter = "Diagnostic ZIP (*.zip)|*.zip",
            FileName = $"FoxholeMultiboxer-diagnostics-{DateTime.Now:yyyyMMdd-HHmmss}.zip",
            DefaultExt = ".zip",
            AddExtension = true,
            OverwritePrompt = true
        };
        if (dialog.ShowDialog(this) != true) return;
        try
        {
            var logPath = Path.Combine(_store.DirectoryPath, "app.log.jsonl");
            var report = await DiagnosticExporter.ExportAsync(logPath, dialog.FileName);
            StatusText.Text = $"Exported {report.EventsIncluded} sanitized events; omitted/redacted {report.EventsRedacted}.";
            MessageBox.Show(this, $"Sanitized diagnostic ZIP saved to:\n{report.FilePath}\n\nIncluded events: {report.EventsIncluded}\nOmitted or redacted events: {report.EventsRedacted}\nConfiguration and account data were not packaged.", "Diagnostics exported", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            StatusText.Text = $"Diagnostic export failed: {ex.Message}";
            await ((App)Application.Current).WriteLogAsync("Error", $"Diagnostic export failed: {ex.Message}");
        }
    }

    private void InputActionsButton_Click(object sender, RoutedEventArgs e)
    {
        InputActionsMenu.PlacementTarget = InputActionsButton;
        InputActionsMenu.IsOpen = true;
    }

    private async void InputAutoClick_Click(object sender, RoutedEventArgs e) => await ToggleInputAsync(BackgroundInputAction.AutoClick);
    private async void InputAutoWalk_Click(object sender, RoutedEventArgs e) => await ToggleInputAsync(BackgroundInputAction.AutoWalk);
    private async void InputAutoReverse_Click(object sender, RoutedEventArgs e) => await ToggleInputAsync(BackgroundInputAction.AutoReverse);
    private async void InputRightHold_Click(object sender, RoutedEventArgs e) => await ToggleInputAsync(BackgroundInputAction.RightHold);
    private async void InputVSpam_Click(object sender, RoutedEventArgs e) => await ToggleInputAsync(BackgroundInputAction.VSpam);
    private async void InputTrainSlow_Click(object sender, RoutedEventArgs e) => await ToggleInputAsync(BackgroundInputAction.TrainSlow);

    private async Task ToggleInputAsync(BackgroundInputAction action)
    {
        if (WindowsGrid.SelectedItem is not GameWindow window) { StatusText.Text = "Select one Foxhole window first."; return; }
        await ToggleInputAsync(window, action);
    }

    private async Task ToggleInputAsync(GameWindow window, BackgroundInputAction action)
    {
        try
        {
            var account = window.AccountId is Guid id ? _accounts.FirstOrDefault(candidate => candidate.Id == id) : null;
            var enabled = await _inputs.ToggleAsync(window.Handle, action, action == BackgroundInputAction.AutoClick ? account?.AutoClickIntervalMs ?? _configuration.AutoClickIntervalMs : null);
            StatusText.Text = $"{(enabled ? "Started" : "Stopped")} {action} for PID {window.ProcessId}.";
        }
        catch (Exception ex) { StatusText.Text = $"Input action could not start: {ex.Message}"; }
    }

    private void MainWindow_SourceInitialized(object? sender, EventArgs e)
    {
        var hwnd = new WindowInteropHelper(this).Handle;

        RegisterHotkeys(hwnd);
    }

    private void RegisterHotkeys(nint hwnd)
    {
        _configuration.GlobalHotkeys ??= new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        var removedLegacyBindings = false;
        foreach (var action in new[] { "ClickHold", "ToggleMouseHolds" })
            removedLegacyBindings |= _configuration.GlobalHotkeys.Remove(action);
        if (removedLegacyBindings) _ = SaveAsync();
        _configuration.AccountSwapHotkeys ??= [];
        var bindings = new Dictionary<string, string>(_configuration.GlobalHotkeys, StringComparer.OrdinalIgnoreCase);
        if (!_configuration.GameHotkeysEnabled)
            foreach (var action in new[] { "AutoClick", "AutoWalk", "AutoReverse", "RightHold", "VSpam", "TrainSlow" }) bindings.Remove(action);
        var issues = _hotkeys.Register(bindings, _configuration.AccountSwapHotkeys);
        StatusText.Text = issues.Count == 0
            ? "Global keyboard and mouse hotkeys are active."
            : "Some hotkeys could not be registered: " + string.Join(" ", issues);
    }

    private void HandleHotkeyAction(string actionName)
    {
        if (actionName.StartsWith("AccountSwap:", StringComparison.OrdinalIgnoreCase))
        {
            if (Guid.TryParse(actionName[12..], out var accountId)) FocusAccountWindow(accountId);
            return;
        }
        if (Enum.TryParse<BackgroundInputAction>(actionName, true, out var action))
        {
            var inputWindow = _windows.FirstOrDefault(candidate => candidate.Handle == GetForegroundWindow());
            inputWindow ??= _windows.FirstOrDefault(candidate => candidate.Handle == _lastFocusedGameWindow);
            inputWindow ??= OrderGameWindows().FirstOrDefault();
            if (inputWindow is null) { StatusText.Text = "Focus a Foxhole window before using input hotkeys."; return; }
            _ = ToggleInputAsync(inputWindow, action);
            return;
        }
        switch (actionName.ToUpperInvariant())
        {
            case "NEXTGAME": FocusAdjacentGameWindow(1); break;
            case "LASTGAME": FocusAdjacentGameWindow(-1); break;
            case "SWITCHSLOT": AssignFocusedGameWindow(); break;
            case "SWAP": SwapFocusedGameWindow(firstOnly: false); break;
            case "SWAPFIRST": SwapFocusedGameWindow(firstOnly: true); break;
            case "SHOWFOXHOLE": ToggleAllFoxholeWindows(); break;
            case "SHOWSTEAM": ToggleSelectedSteamWindows(); break;
            case "TOGGLEPREVIEWS": TogglePreviewWorkspace(); break;
        }
    }

    private async Task ToggleInputFromHotkeyAsync(BackgroundInputAction action)
    {

var foreground = GetForegroundWindow();
        var windows = Volatile.Read(ref _hotkeyWindows);
        var window = windows.FirstOrDefault(candidate => candidate.Handle == foreground)
            ?? windows.FirstOrDefault(candidate => candidate.Handle == Volatile.Read(ref _lastFocusedGameWindow))
            ?? OrderGameWindows(windows).FirstOrDefault();
        if (window is null) return;
        var accountSnapshot = Volatile.Read(ref _hotkeyAccounts);
        var account = window.AccountId is Guid id ? accountSnapshot.FirstOrDefault(candidate => candidate.Id == id) : null;
        try
        {
            await _inputs.ToggleAsync(window.Handle, action,
                action == BackgroundInputAction.AutoClick ? account?.AutoClickIntervalMs ?? _configuration.AutoClickIntervalMs : null).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _ = Dispatcher.BeginInvoke(() => StatusText.Text = $"Input action could not start: {ex.Message}");
        }
    }

    private void FocusAccountWindow(Guid accountId)
    {
        var account = _accounts.FirstOrDefault(candidate => candidate.Id == accountId);
        if (account is null) return;
        var target = _windows.FirstOrDefault(window => window.AccountId == accountId);
        if (target is null)
        {
            RefreshWindows();
            target = _windows.FirstOrDefault(window => window.AccountId == accountId);
        }
        if (target is null) { StatusText.Text = $"No Foxhole window is currently associated with {account.Label}. Use Assign focused window to account first."; return; }
        if (FocusTrackedGameWindow(target)) StatusText.Text = $"Focused {account.Label}.";
        else StatusText.Text = $"Windows declined the focus request for {account.Label}.";
    }

    private void HandleHotkeyMouseWheel(int delta, bool shift, bool control, bool alt)
    {
        if (delta == 0) return;
        var window = _windows.FirstOrDefault(candidate => candidate.Handle == GetForegroundWindow());
        if (window is null) return;
        var amount = delta > 0 ? 1 : -1;
        if (shift && _inputs.IsRunning(window.Handle, BackgroundInputAction.AutoClick))
        {
            var account = window.AccountId is Guid id ? _accounts.FirstOrDefault(candidate => candidate.Id == id) : null;
            var interval = _inputs.AdjustAutoClickInterval(window.Handle, amount * 10, account?.AutoClickIntervalMs ?? _configuration.AutoClickIntervalMs);
            if (interval <= 500)
            {
                if (account is not null) account.AutoClickIntervalMs = interval;
                else _configuration.AutoClickIntervalMs = interval;
                _ = SaveAsync();
            }
            StatusText.Text = interval > 500 ? "Auto-click paused (increase passed 500 ms)." : $"Auto-click interval: {interval} ms for {window.AccountLabel}.";
            return;
        }
        if (!_inputs.IsRunning(window.Handle, BackgroundInputAction.TrainSlow)) return;
        if (shift)
        {
            _configuration.TrainSlowIntervalMs = Math.Clamp(_configuration.TrainSlowIntervalMs + amount * 50, 10, 5000);
            StatusText.Text = $"Train-slow interval: {_configuration.TrainSlowIntervalMs} ms for all clients.";
            _ = SaveAsync();
        }
        else if (alt || control)
        {
            _configuration.TrainSlowHoldMs = Math.Clamp(_configuration.TrainSlowHoldMs + amount * 50, 10, 5000);
            StatusText.Text = $"Train-slow hold: {_configuration.TrainSlowHoldMs} ms for all clients.";
            _ = SaveAsync();
        }
    }

    private void TrackFocusedGameWindow()
    {
        var foreground = GetForegroundWindow();
        if (!_windows.Any(window => window.Handle == foreground) || foreground == _lastFocusedGameWindow) return;
        _lastFocusedGameWindow = foreground;
    }

    private bool FocusTrackedGameWindow(GameWindow target)
    {
        if (!WindowDiscovery.Focus(target)) return false;
        _lastFocusedGameWindow = target.Handle;
        return true;
    }

    private void FocusAdjacentGameWindow(int direction)
    {
        var foreground = GetForegroundWindow();
        if (_windows.Count == 0)
        {
            StatusText.Text = "No Foxhole windows are currently detected.";
            return;
        }
        if (!_windows.Any(window => window.Handle == foreground) && _windows.Any(window => window.Handle == _lastFocusedGameWindow))
            foreground = _lastFocusedGameWindow;
        var ordered = OrderGameWindows();
        var index = WindowDiscovery.FindNextIndex(ordered, foreground, direction);
        var target = ordered[index];
        var label = string.IsNullOrWhiteSpace(target.AccountLabel) ? target.Title : target.AccountLabel;
        if (FocusTrackedGameWindow(target)) StatusText.Text = $"Focused {label}.";
        else StatusText.Text = "Windows declined the focus request.";
    }

    private void ToggleAllFoxholeWindows()
    {
        if (_windows.Count == 0) { StatusText.Text = "No Foxhole windows are currently detected."; return; }
        var minimize = _windows.Any(window => !window.IsMinimized);
        var changed = 0;
        foreach (var window in _windows) if (WindowDiscovery.SetMinimized(window, minimize)) changed++;
        StatusText.Text = minimize ? $"Minimized {changed} Foxhole window(s)." : $"Restored {changed} Foxhole window(s).";
        RefreshWindows();
    }

    private void ToggleSelectedSteamWindows()
    {
        var result = SteamWindowManager.Toggle(_accounts);
        if (result.MatchedWindows == 0)
            StatusText.Text = "No visible Steam windows matched an unambiguous selected account. Ambiguous Windows identities are skipped.";
        else
            StatusText.Text = result.Minimized
                ? $"Sent {result.ChangedWindows} selected Steam window(s) to the system tray."
                : $"Restored {result.ChangedWindows} selected Steam window(s).";
    }

    private void AssignFocusedGameWindow()
    {
        var window = _windows.FirstOrDefault(candidate => candidate.Handle == GetForegroundWindow());
        if (window is null) { StatusText.Text = "Focus a Foxhole window before assigning its account label."; return; }
        var picker = new SelectionPickerWindow<GameAccount>("Assign client identity", "Choose the account label associated with this detected client. This only changes Foxhole Multiboxer's label; it does not switch Windows users or game logins.", _accounts, account => account.Label) { Owner = this };
        if (picker.ShowDialog() != true || picker.Result is not GameAccount account) return;
        _discovery.AssignAccount(window, account.Id);
        RefreshWindows();
        StatusText.Text = $"Assigned {account.Label} to the selected client window.";
    }

    private void SwapFocusedGameWindow(bool firstOnly)
    {
        var first = _windows.FirstOrDefault(candidate => candidate.Handle == GetForegroundWindow());
        if (first is null) { StatusText.Text = "Focus a Foxhole window before swapping positions."; return; }
        var choices = OrderGameWindows(_windows.Where(window => window.Handle != first.Handle));
        if (choices.Length == 0) { StatusText.Text = "A second Foxhole window is required to swap positions."; return; }
        GameWindow? second;
        if (firstOnly) second = choices[0];
        else
        {
            var picker = new SelectionPickerWindow<GameWindow>("Swap client positions", "Choose the other Foxhole window. Its position and size will exchange with the focused client.", choices,
                window => $"{(string.IsNullOrWhiteSpace(window.AccountLabel) ? window.Title : window.AccountLabel)}  ·  PID {window.ProcessId}") { Owner = this };
            if (picker.ShowDialog() != true) return;
            second = picker.Result;
        }
        if (second is null) return;
        if (WindowDiscovery.SwapPositions(first, second)) StatusText.Text = $"Swapped positions for PIDs {first.ProcessId} and {second.ProcessId}.";
        else StatusText.Text = "The window positions could not be swapped.";
    }

    private void EditHotkeys_Click(object sender, RoutedEventArgs e) => OpenHotkeysPage();

    private async void HotkeysEditorPage_Saved(object? sender, EventArgs e)
    {
        if (sender is not HotkeysEditorPage editor) return;
        var previousOutputKeys = new Dictionary<string, string>(_configuration.InputOutputKeys, StringComparer.OrdinalIgnoreCase);
        _configuration.GlobalHotkeys = editor.Bindings;
        _configuration.InputOutputKeys = editor.OutputKeys;
        _configuration.AccountSwapHotkeys = editor.AccountSwapHotkeys;
        _configuration.GameHotkeysEnabled = editor.GameHotkeysEnabled;
        GameHotkeysTopToggle.IsChecked = _configuration.GameHotkeysEnabled;
        _configuration.AutoClickX = editor.ClickX;
        _configuration.AutoClickY = editor.ClickY;
        _configuration.AutoClickIntervalMs = editor.ClickIntervalMs;
        _configuration.TrainSlowIntervalMs = editor.TrainSlowIntervalMs;
        _configuration.TrainSlowHoldMs = editor.TrainSlowHoldMs;
        foreach (var action in new[] { BackgroundInputAction.AutoWalk, BackgroundInputAction.AutoReverse, BackgroundInputAction.VSpam, BackgroundInputAction.TrainSlow })
        {
            var keyName = action.ToString();
            if (previousOutputKeys.TryGetValue(keyName, out var oldKey) && editor.OutputKeys.TryGetValue(keyName, out var newKey) && !oldKey.Equals(newKey, StringComparison.OrdinalIgnoreCase))
                foreach (var window in _windows.ToArray()) await _inputs.StopAsync(window.Handle, action);
        }
        await SaveAsync();
        RegisterHotkeys(new WindowInteropHelper(this).Handle);
        StatusText.Text = "Hotkeys saved and registered.";
    }

    private DisplayMonitor? SelectedMonitor() => MonitorCombo.SelectedItem as DisplayMonitor;

    private void TileWindows_Click(object sender, RoutedEventArgs e)
    {
        if (_windows.Count == 0) { StatusText.Text = "No Foxhole windows are available to tile."; return; }
        var monitor = SelectedMonitor();
        if (monitor is null) { StatusText.Text = "No display monitor is available."; return; }
        var count = WindowLayoutService.Tile(_windows, monitor);
        RenderLayout();
        StatusText.Text = $"Tiled {count} of {_windows.Count} detected Foxhole window(s) on {monitor.DeviceName}.";
    }

    private async void AutoEnforceLayout_Click(object sender, RoutedEventArgs e)
    {
        if (LayoutPresetCombo.SelectedItem is null)
        {
            AutoEnforceLayoutCheck.IsChecked = false;
            StatusText.Text = "Save a layout before enabling automatic placement.";
            return;
        }
        _configuration.AutoEnforceLayout = AutoEnforceLayoutCheck.IsChecked == true;
        if (_configuration.AutoEnforceLayout && LayoutPresetCombo.SelectedItem is WindowLayoutPreset preset)
            _configuration.AutoEnforcedLayoutId = preset.Id;
        else if (!_configuration.AutoEnforceLayout) _configuration.AutoEnforcedLayoutId = null;
        EnforceSelectedLayoutIfNeeded(force: true);
        await SaveAsync();
        var selectedName = (LayoutPresetCombo.SelectedItem as WindowLayoutPreset)?.Name ?? "the saved layout";
        StatusText.Text = _configuration.AutoEnforceLayout
            ? $"Auto-enforcement enabled for '{selectedName}'."
            : "Layout auto-enforcement disabled.";
    }

    private async void LayoutPreset_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        var selected = LayoutPresetCombo.SelectedItem is not null;
        ApplyLayoutButton.IsEnabled = EditLayoutButton.IsEnabled = DeleteLayoutButton.IsEnabled = AutoEnforceLayoutCheck.IsEnabled = selected;
        RenderLayout();
        if (!_configuration.AutoEnforceLayout || LayoutPresetCombo.SelectedItem is not WindowLayoutPreset preset) return;
        _configuration.AutoEnforcedLayoutId = preset.Id;
        EnforceSelectedLayoutIfNeeded(force: true);
        await SaveAsync();
    }

    private void EnforceSelectedLayoutIfNeeded(bool force = false)
    {
        if (_windows.Count == 0) return;
        if (_configuration.ForceBorderlessWindows)
            foreach (var window in _windows) WindowLayoutService.SetBorderless(window, true);
        if (!_configuration.AutoEnforceLayout || _configuration.AutoEnforcedLayoutId is not Guid id)
        {
            if (_configuration.ForceBorderlessWindows && SelectedMonitor() is { } fullscreenMonitor)
                ApplyFullscreenToAll(fullscreenMonitor, force);
            return;
        }
        var preset = _layouts.FirstOrDefault(layout => layout.Id == id);
        var monitor = SelectedMonitor() ?? _monitors.FirstOrDefault();
        if (preset is null || monitor is null) return;
        if (force || !WindowLayoutService.IsSatisfied(preset, _windows, monitor))
            WindowLayoutService.Apply(preset, _windows, monitor, preserveMinimized: true, forceBorderless: _configuration.ForceBorderlessWindows);
    }

    private void ApplyFullscreenToAll(DisplayMonitor monitor, bool force = false)
    {
        var preset = new WindowLayoutPreset
        {
            Name = "Windowed fullscreen stack",
            MonitorDevice = monitor.DeviceName,
            FillDisplay = true
        };
        if (force || !WindowLayoutService.IsSatisfied(preset, _windows, monitor))
            WindowLayoutService.Apply(preset, _windows, monitor, forceBorderless: true);
    }

    private async void SaveLayout_Click(object sender, RoutedEventArgs e)
    {
        if (_windows.Count == 0) { StatusText.Text = "Open Foxhole windows before saving a layout."; return; }
        var monitor = SelectedMonitor();
        if (monitor is null) { StatusText.Text = "No display monitor is available."; return; }
        var dialog = new LayoutNameWindow { Owner = this };
        if (dialog.ShowDialog() != true) return;
        var preset = WindowLayoutService.Capture(dialog.LayoutName, monitor, _windows);
        if (preset.Slots.Count == 0) { StatusText.Text = "No window positions could be captured."; return; }
        var existing = _layouts.FirstOrDefault(layout => layout.Name.Equals(preset.Name, StringComparison.OrdinalIgnoreCase));
        if (existing is not null) { preset.Id = existing.Id; _layouts.Remove(existing); }
        _layouts.Add(preset);
        LayoutPresetCombo.SelectedItem = preset;
        await SaveAsync();
        StatusText.Text = $"Saved '{preset.Name}' with {preset.Slots.Count} window position(s).";
    }

    private async void EditLayout_Click(object sender, RoutedEventArgs e)
    {
        if (LayoutPresetCombo.SelectedItem is not WindowLayoutPreset selected) { StatusText.Text = "Select a saved layout to edit its slots."; return; }
        var monitor = SelectedMonitor() ?? _monitors.FirstOrDefault();
        if (monitor is null) { StatusText.Text = "No display monitor is available."; return; }
        var editor = new LayoutEditorWindow(selected, _monitors, monitor, _windows) { Owner = this };
        if (editor.ShowDialog() != true || editor.Result is not { } updated) return;
        if (!updated.Name.Equals(selected.Name, StringComparison.OrdinalIgnoreCase) &&
            _layouts.Any(item => !ReferenceEquals(item, selected) && item.Name.Equals(updated.Name, StringComparison.OrdinalIgnoreCase)))
        { MessageBox.Show(this, $"A layout named '{updated.Name}' already exists.", "Duplicate layout", MessageBoxButton.OK, MessageBoxImage.Warning); return; }
        selected.Name = updated.Name;
        selected.MonitorDevice = updated.MonitorDevice;
        selected.PreventOverlap = updated.PreventOverlap;
        selected.Slots = updated.Slots;
        LayoutPresetCombo.Items.Refresh();
        LayoutPresetCombo.SelectedItem = selected;
        RenderLayout();
        RefreshLayoutFavorites();
        await SaveAsync();
        StatusText.Text = $"Updated '{selected.Name}' with {selected.Slots.Count} layout slot(s).";
    }

    private async void NewLayout_Click(object sender, RoutedEventArgs e)
    {
        var monitor = SelectedMonitor() ?? _monitors.FirstOrDefault();
        if (monitor is null) { StatusText.Text = "No display monitor is available."; return; }
        var draft = new WindowLayoutPreset { Name = "Custom layout", MonitorDevice = monitor.DeviceName };
        draft.Slots = WindowLayoutService.CalculateGrid(Math.Max(1, _windows.Count), monitor.Width, monitor.Height).ToList();
        foreach (var slot in draft.Slots) slot.MonitorDevice = monitor.DeviceName;
        var editor = new LayoutEditorWindow(draft, _monitors, monitor, _windows) { Owner = this };
        if (editor.ShowDialog() != true || editor.Result is not { } created) return;
        if (_layouts.Any(item => item.Name.Equals(created.Name, StringComparison.OrdinalIgnoreCase)))
        { MessageBox.Show(this, $"A layout named '{created.Name}' already exists. Edit that layout or choose another name.", "Duplicate layout", MessageBoxButton.OK, MessageBoxImage.Warning); return; }
        _layouts.Add(created);
        LayoutPresetCombo.SelectedItem = created;
        await SaveAsync();
        StatusText.Text = $"Created '{created.Name}' with {created.Slots.Count} layout slot(s).";
    }

    private void ApplyLayout_Click(object sender, RoutedEventArgs e)
    {
        if (LayoutPresetCombo.SelectedItem is not WindowLayoutPreset preset) { StatusText.Text = "Select a saved layout first."; return; }
        if (_windows.Count == 0) { StatusText.Text = "No Foxhole windows are available to arrange."; return; }
        var monitor = SelectedMonitor();
        if (monitor is null) { StatusText.Text = "No display monitor is available."; return; }
        var count = WindowLayoutService.Apply(preset, _windows, monitor, forceBorderless: _configuration.ForceBorderlessWindows);
        RenderLayout();
        StatusText.Text = $"Applied '{preset.Name}' to {count} of {_windows.Count} detected window(s).";
    }

    private async void DeleteLayout_Click(object sender, RoutedEventArgs e)
    {
        if (LayoutPresetCombo.SelectedItem is not WindowLayoutPreset preset) { StatusText.Text = "Select a saved layout first."; return; }
        if (MessageBox.Show(this, $"Delete saved layout '{preset.Name}'?", "Delete layout", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
        _layouts.Remove(preset);
        if (_configuration.AutoEnforcedLayoutId == preset.Id)
        {
            _configuration.AutoEnforcedLayoutId = null;
            if (_layouts.Count == 0) { _configuration.AutoEnforceLayout = false; AutoEnforceLayoutCheck.IsChecked = false; }
        }
        for (var i = 0; i < _configuration.WindowLayoutFavorites.Count; i++)
            if (_configuration.WindowLayoutFavorites[i] == preset.Id) _configuration.WindowLayoutFavorites[i] = null;
        LayoutPresetCombo.SelectedItem = _layouts.FirstOrDefault(item => item.Id == _configuration.AutoEnforcedLayoutId) ?? _layouts.FirstOrDefault();
        RefreshLayoutFavorites();
        await SaveAsync();
        StatusText.Text = $"Deleted layout '{preset.Name}'.";
    }

    private async void ForceBorderless_Click(object sender, RoutedEventArgs e)
    {
        _configuration.ForceBorderlessWindows = ForceBorderlessCheck.IsChecked == true;
        foreach (var window in _windows) WindowLayoutService.SetBorderless(window, _configuration.ForceBorderlessWindows);
        if (_configuration.ForceBorderlessWindows && SelectedMonitor() is { } monitor)
        {
            if (_configuration.AutoEnforceLayout && _configuration.AutoEnforcedLayoutId is Guid id && _layouts.FirstOrDefault(layout => layout.Id == id) is { } preset)
                WindowLayoutService.Apply(preset, _windows, monitor, forceBorderless: true);
            else
                ApplyFullscreenToAll(monitor, force: true);
        }
        await SaveAsync();
        StatusText.Text = _configuration.ForceBorderlessWindows ? "Foxhole windows set to windowed fullscreen." : "Foxhole window borders restored.";
    }

    private async void CreateFullscreenLayout_Click(object sender, RoutedEventArgs e)
    {
        var monitor = SelectedMonitor();
        if (monitor is null) return;
        var preset = new WindowLayoutPreset { Name = "Windowed fullscreen stack", MonitorDevice = monitor.DeviceName, FillDisplay = true };
        preset.Slots.Add(new NormalizedWindowBounds { X = 0, Y = 0, Width = 1, Height = 1, MonitorDevice = monitor.DeviceName });
        var existing = _layouts.FirstOrDefault(item => item.Name.Equals(preset.Name, StringComparison.OrdinalIgnoreCase) ||
            item.Name.Equals("Fullscreen stack", StringComparison.OrdinalIgnoreCase) && item.FillDisplay);
        if (existing is not null) { preset.Id = existing.Id; _layouts.Remove(existing); }
        _layouts.Add(preset);
        LayoutPresetCombo.SelectedItem = preset;
        await SaveAsync();
        StatusText.Text = "Windowed fullscreen stack layout created.";
    }

    private void SetLastFoxholeAccount(GameAccount account)
    {
        _configuration.LastFoxholeAccountId = account.Id;
        RefreshAccountRows();
        UpdateSelectionState();
        _ = SaveAsync();
    }

    private string BuildActivityStatus()
    {
        var open = _windows.Select(window => window.AccountLabel).Where(label => !string.IsNullOrWhiteSpace(label)).Distinct().ToArray();
        var suffix = open.Length == 0 ? "No Foxhole clients open" : $"Open: {string.Join(", ", open)}";
        var current = StatusText.Text;
        return string.IsNullOrWhiteSpace(current) || current == "Ready" ? suffix : $"{current}   ·   {suffix}";
    }

    private void RefreshLayoutFavorites()
    {
        if (_configuration.WindowLayoutFavorites is null || LayoutFavoritesGrid.Children.Count != 4) return;
        for (var i = 0; i < 4; i++)
        {
            var id = _configuration.WindowLayoutFavorites[i];
            var layout = id is null ? null : _layouts.FirstOrDefault(candidate => candidate.Id == id.Value);
            if (LayoutFavoritesGrid.Children[i] is Button button)
            {
                button.Content = $"Favorite {i + 1}: {layout?.Name ?? "—"}";
                button.IsEnabled = layout is not null;
            }
        }
    }

    private async void AssignLayoutFavorite_Click(object sender, RoutedEventArgs e)
    {
        if (LayoutPresetCombo.SelectedItem is not WindowLayoutPreset layout) { StatusText.Text = "Select a saved layout to assign."; return; }
        var slot = Math.Clamp(LayoutFavoriteSlotCombo.SelectedIndex, 0, 3);
        _configuration.WindowLayoutFavorites[slot] = layout.Id;
        RefreshLayoutFavorites();
        await SaveAsync();
        StatusText.Text = $"Assigned '{layout.Name}' to Favorite {slot + 1}.";
    }

    private async void ClearLayoutFavorite_Click(object sender, RoutedEventArgs e)
    {
        var slot = Math.Clamp(LayoutFavoriteSlotCombo.SelectedIndex, 0, 3);
        _configuration.WindowLayoutFavorites[slot] = null;
        RefreshLayoutFavorites();
        await SaveAsync();
        StatusText.Text = $"Cleared Favorite {slot + 1}.";
    }

    private void LayoutFavorite_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: int slot } || slot < 0 || slot >= _configuration.WindowLayoutFavorites.Count) return;
        var id = _configuration.WindowLayoutFavorites[slot];
        var layout = id is null ? null : _layouts.FirstOrDefault(candidate => candidate.Id == id.Value);
        if (layout is null) { StatusText.Text = $"Favorite {slot + 1} is not assigned."; return; }
        LayoutPresetCombo.SelectedItem = layout;
        if (_windows.Count == 0) { StatusText.Text = $"Selected favorite layout '{layout.Name}'. Open Foxhole windows to apply it."; return; }
        var monitor = SelectedMonitor() ?? _monitors.FirstOrDefault();
        if (monitor is null) { StatusText.Text = "No display monitor is available."; return; }
        var count = WindowLayoutService.Apply(layout, _windows, monitor, forceBorderless: _configuration.ForceBorderlessWindows);
        RenderLayout();
        StatusText.Text = $"Applied favorite '{layout.Name}' to {count} window(s).";
    }

    private async void StartWorkflow_Click(object sender, RoutedEventArgs e)
    {
        if (_workflowCancellation is not null) return;
        var definition = WorkflowPresetCombo.SelectedItem as WorkflowPreset;
        if (definition is null) { WorkflowStatusText.Text = "Create or select a workflow preset first."; return; }
        await RunWorkflowPresetAsync(definition);
    }

    private async Task RunWorkflowPresetAsync(WorkflowPreset definition)
    {
        if (_workflowCancellation is not null) return;
        if (_launchInProgress || _launchingAllSteam || _activeLaunchStatuses.Count > 0)
        {
            WorkflowStatusText.Text = "Wait for current account launches to finish before starting a workflow.";
            return;
        }
        var selected = ResolveWorkflowAccounts(definition);
        if (selected.Count == 0) { WorkflowStatusText.Text = "This workflow has no existing accounts in scope. Edit it to choose accounts."; return; }
        if (!definition.CloseFoxhole && !definition.CloseSteam && !definition.LaunchSteam && !definition.LaunchFoxhole && !definition.KeepOnline)
        { WorkflowStatusText.Text = "This workflow has no operations. Edit it to add at least one."; return; }
        if ((definition.CloseSteam && definition.LaunchSteam) ||
            (definition.KeepOnline && (definition.CloseFoxhole || definition.CloseSteam || definition.LaunchSteam || definition.LaunchFoxhole || definition.ClosePassedSteam || definition.RepeatSequence)))
        { WorkflowStatusText.Text = "This workflow has an unsafe close/relaunch or keep-online combination. Edit the preset and separate those steps."; return; }
        if (definition.ClosePassedSteam && !definition.LaunchFoxhole)
        { WorkflowStatusText.Text = "Close Steam after a client closes requires the Foxhole launch step."; return; }
        var cancellation = new CancellationTokenSource();
        _workflowCancellation = cancellation;
        UpdateSelectionState();
        StartWorkflowButton.IsEnabled = false;
        CancelWorkflowButton.IsEnabled = true;
        WorkflowProgressBar.IsIndeterminate = definition.RepeatSequence;
        WorkflowProgressBar.Minimum = 0;
        var operationCount = selected.Count * ((definition.CloseFoxhole ? 1 : 0) + (definition.CloseSteam ? 1 : 0) + (definition.LaunchSteam ? 1 : 0) + (definition.LaunchFoxhole ? 1 : 0));
        WorkflowProgressBar.Maximum = Math.Max(1, operationCount);
        WorkflowProgressBar.Value = 0;
        _workflowTask = RunWorkflowPresetAsync(definition, selected, cancellation);
        await _workflowTask;
    }

    private List<GameAccount> ResolveWorkflowAccounts(WorkflowPreset definition)
    {
        var ordered = _accounts.ToList();
        if (definition.StartAccountId is Guid startId && definition.EndAccountId is Guid endId)
        {
            var first = ordered.FindIndex(account => account.Id == startId);
            var last = ordered.FindIndex(account => account.Id == endId);
            if (first >= 0 && last >= 0)
                return first <= last ? ordered.Skip(first).Take(last - first + 1).ToList()
                    : ordered.Skip(first).Concat(ordered.Take(last + 1)).ToList();
        }
        return ordered.Where(account => definition.AccountIds.Contains(account.Id)).ToList();
    }

    private async Task WaitForWorkflowSteamAsync(GameAccount account, IProgress<WorkflowProgress> progress, CancellationToken cancellationToken)
    {
        await _steamProcessWaiter.WaitAsync(account,
            candidate => SteamWindowManager.FindSteamProcesses(_accounts.ToArray()).Any(target => target.AccountId == candidate.Id),
            TimeSpan.FromSeconds(90), progress, cancellationToken,
            candidate => SteamWindowManager.FindAccountsWithConfirmedSteamWebHelperHangDialog(_accounts.ToArray(), _configuration.SteamPath)
                .Any(match => match.Id == candidate.Id));
    }

    private async Task RunWorkflowPresetAsync(WorkflowPreset definition, IReadOnlyList<GameAccount> accounts, CancellationTokenSource cancellation)
    {
        var sequentialLaunch = definition.SequentialLaunch || definition.RepeatSequence || definition.ClosePassedSteam;
        var completed = 0;
        var cts = cancellation.Token;
        void Report(string account, string action) => WorkflowStatusText.Text = $"{completed}/{WorkflowProgressBar.Maximum:N0} — {account}: {action}";
        var progress = new Progress<WorkflowProgress>(state =>
        {
            WorkflowProgressBar.Value = Math.Min(WorkflowProgressBar.Maximum, state.CompletedAccounts + (state.Status == "Foxhole window detected" ? 0 : 0.25));
            WorkflowStatusText.Text = $"{state.CompletedAccounts}/{state.TotalAccounts} — {state.AccountName}: {state.Status}";
        });
        try
        {
            if (definition.KeepOnline) await SaveKeepOnlineRecoveryAsync(definition, accounts);
            if (definition.KeepOnline && (definition.CloseFoxhole || definition.CloseSteam || definition.LaunchSteam || definition.LaunchFoxhole))
                throw new InvalidOperationException("Sequential launch mode must be the only operation in a workflow.");
            if (definition.KeepOnline)
            {
                await _keepOnlineWorkflow.RunAsync(accounts, definition.MaxOnline, async (account, token) =>
                {
                    var process = await _launcher.LaunchAsync(_configuration, account, launchGame: true, token);
                    process?.Dispose();
                    await ((App)Application.Current).WriteLogAsync("Information", $"Workflow launch requested: account={account.Id}; backend={account.Backend}");
                }, () => _discovery.Scan(_accounts), progress, cts);
                completed = (int)WorkflowProgressBar.Maximum;
            }
            else
            {
                if (definition.CloseFoxhole)
                {
                    var targets = _discovery.Scan(_accounts).Where(window => window.AccountId is Guid id && accounts.Any(account => account.Id == id)).ToArray();
                    if (targets.Length == 0)
                        WorkflowStatusText.Text = "Close Foxhole: no client could be safely associated with the selected accounts. Ambiguous identities are skipped.";
                    else
                    {
                        var review = string.Join(Environment.NewLine, targets.Select(window => $"• {window.AccountLabel} — PID {window.ProcessId} — {FormatReviewedTitle(window.Title)}"));
                        if (MessageBox.Show(this, $"Foxhole Multiboxer will send a normal close request to these identified Foxhole windows. It will not force-terminate a process. A client may remain open if it blocks the request. Continue?\n\n{review}", "Review Foxhole close targets", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes)
                            throw new OperationCanceledException(cts);
                        foreach (var target in targets) { cts.ThrowIfCancellationRequested(); _ = WindowDiscovery.Close(target); }
                        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
                        while (DateTime.UtcNow < deadline && _discovery.Scan(_accounts).Any(window => targets.Any(target => target.Handle == window.Handle))) await Task.Delay(250, cts);
                        var stillOpen = _discovery.Scan(_accounts).Count(window => targets.Any(target => target.Handle == window.Handle));
                        if (stillOpen > 0) throw new TimeoutException($"{stillOpen} Foxhole close request(s) are still open. Foxhole Multiboxer did not force-terminate them.");
                    }
                    completed++; WorkflowProgressBar.Value = Math.Min(completed, WorkflowProgressBar.Maximum);
                }
                if (definition.CloseSteam)
                {
                    var selectedAccountIds = accounts.Where(SteamShutdownService.CanCloseAccount).Select(account => account.Id).ToHashSet();
                    var targets = SteamWindowManager.FindSteamWindowTargets(_accounts)
                        .Where(target => selectedAccountIds.Contains(target.AccountId)).ToArray();
                    if (targets.Length == 0)
                        WorkflowStatusText.Text = "Close Steam: no Steam process could be safely associated with the selected accounts. Ambiguous identities are skipped.";
                    else
                    {
                        var review = string.Join(Environment.NewLine, targets.Select(target => $"• {target.AccountLabel} — {target.ProcessName} PID {target.ProcessId} — {FormatReviewedTitle(target.WindowTitle)}"));
                        if (MessageBox.Show(this, $"Foxhole Multiboxer will send a normal close request to these visible Steam windows. Steam may continue running in the system tray. Foxhole Multiboxer will not terminate any process. Continue?\n\n{review}", "Review Steam close targets", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes)
                            throw new OperationCanceledException(cts);
                        var failed = targets.Where(target => !SteamWindowManager.RequestGracefulClose(target, _accounts)).ToArray();
                        if (failed.Length > 0) throw new InvalidOperationException($"Could not send a normal close request to Steam for: {string.Join(", ", failed.Select(target => $"{target.AccountLabel} (PID {target.ProcessId})"))}. No process was force-terminated.");
                        foreach (var target in targets)
                        {
                            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
                            while (DateTime.UtcNow < deadline && SteamWindowManager.IsWindowOpen(target.Handle)) await Task.Delay(250, cts);
                            if (SteamWindowManager.IsWindowOpen(target.Handle))
                                throw new TimeoutException($"Steam window for '{target.AccountLabel}' ({target.ProcessName} PID {target.ProcessId}) did not close within ten seconds. Foxhole Multiboxer did not terminate its process.");
                        }
                        completed += targets.Length; WorkflowProgressBar.Value = Math.Min(completed, WorkflowProgressBar.Maximum);
                    }
                    if (targets.Length == 0) { completed++; WorkflowProgressBar.Value = Math.Min(completed, WorkflowProgressBar.Maximum); }
                }
                if (definition.LaunchSteam)
                {
                    if (sequentialLaunch)
                    {
                        foreach (var account in accounts)
                        {
                            cts.ThrowIfCancellationRequested(); Report(account.Label, "Starting Steam");
                            var process = await _launcher.LaunchAsync(_configuration, account, launchGame: false, cts); process?.Dispose();
                            await ((App)Application.Current).WriteLogAsync("Information", $"Workflow Steam launch requested: account={account.Id}; backend={account.Backend}");
                            await WaitForWorkflowSteamAsync(account, progress, cts);
                            completed++; WorkflowProgressBar.Value = completed;
                        }
                    }
                    else
                    {
                        await Task.WhenAll(accounts.Select(async account =>
                        {
                            cts.ThrowIfCancellationRequested(); Report(account.Label, "Starting Steam");
                            var process = await _launcher.LaunchAsync(_configuration, account, launchGame: false, cts); process?.Dispose();
                            await ((App)Application.Current).WriteLogAsync("Information", $"Workflow Steam launch requested: account={account.Id}; backend={account.Backend}");
                            await WaitForWorkflowSteamAsync(account, progress, cts);
                        }));
                        completed += accounts.Count;
                        WorkflowProgressBar.Value = Math.Min(completed, WorkflowProgressBar.Maximum);
                    }
                }
                if (definition.LaunchFoxhole)
                {
                    if (!sequentialLaunch)
                    {
                        await LaunchFoxholeAccountsTogetherAsync(accounts, progress, cts);
                        completed += accounts.Count;
                        WorkflowProgressBar.Value = Math.Min(completed, WorkflowProgressBar.Maximum);
                    }
                    else
                    {
                    await _workflow.RunSequentialAsync(accounts, Math.Clamp(definition.MaxOnline, 1, 10), async (account, token) =>
                    {
                        if (!SteamWindowManager.FindSteamProcesses(_accounts.ToArray()).Any(target => target.AccountId == account.Id))
                        {
                            var steamProcess = await _launcher.LaunchAsync(_configuration, account, launchGame: false, token);
                            steamProcess?.Dispose();
                        }
                        await WaitForWorkflowSteamAsync(account, progress, token);
                    }, async (account, token) =>
                    {
                        SetLastFoxholeAccount(account);
                        var process = await _launcher.LaunchAsync(_configuration, account, launchGame: true, token);
                        process?.Dispose();
                        await ((App)Application.Current).WriteLogAsync("Information", $"Workflow Foxhole launch requested: account={account.Id}; backend={account.Backend}");
                    }, () => _discovery.Scan(_accounts.ToArray()), definition.ClosePassedSteam
                        ? async (passedAccounts, token) =>
                        {
                            foreach (var passedAccount in passedAccounts)
                            {
                                token.ThrowIfCancellationRequested();
                                var result = await new SteamShutdownService().ExitSelectedAsync(_accounts.ToArray(), passedAccount, _configuration.SteamPath);
                                if (result.Issues.Count > 0)
                                    throw new InvalidOperationException(string.Join(" ", result.Issues));
                            }
                        }
                        : null,
                        definition.ClosePassedSteam, TimeSpan.FromMinutes(2), progress, cts, definition.RepeatSequence);
                    completed += accounts.Count;
                    }
                }
            }
            WorkflowProgressBar.Value = WorkflowProgressBar.Maximum;
            WorkflowStatusText.Text = $"Completed workflow '{definition.Name}'. Foxhole window detection is the completion check for game launches.";
            StatusText.Text = $"Workflow '{definition.Name}' completed.";
            await ((App)Application.Current).WriteLogAsync("Information", $"Workflow completed: id={definition.Id}; accounts={accounts.Count}");
        }
        catch (OperationCanceledException)
        {
            WorkflowStatusText.Text = "Workflow cancelled or declined. Completed steps are not rolled back.";
            StatusText.Text = "Workflow cancelled.";
            await ((App)Application.Current).WriteLogAsync("Information", $"Workflow cancelled: id={definition.Id}");
        }
        catch (Exception ex)
        {
            WorkflowStatusText.Text = $"Workflow stopped: {ex.Message}";
            StatusText.Text = "Workflow stopped on error.";
            await ((App)Application.Current).WriteLogAsync("Error", $"Workflow stopped: id={definition.Id}; {ex.Message}");
        }
        finally
        {
            if (definition.KeepOnline && !_shutdownCleanupDone) await ClearKeepOnlineRecoveryAsync();
            WorkflowProgressBar.IsIndeterminate = false;
            cancellation.Dispose();
            if (ReferenceEquals(_workflowCancellation, cancellation)) _workflowCancellation = null;
            UpdateSelectionState();
            StartWorkflowButton.IsEnabled = WorkflowPresetCombo.SelectedItem is WorkflowPreset;
            CancelWorkflowButton.IsEnabled = false;
            RefreshWindows();
        }
    }

    private async Task LaunchFoxholeAccountsTogetherAsync(IReadOnlyList<GameAccount> accounts,
        IProgress<WorkflowProgress> progress, CancellationToken cancellationToken)
    {
        var before = await Task.Run(() => _discovery.Scan(_accounts.ToArray())
            .Where(window => window.AccountId is not null)
            .GroupBy(window => window.AccountId!.Value)
            .ToDictionary(group => group.Key, group => group.Select(window => window.ProcessId).ToHashSet()), cancellationToken);
        var alreadyOpen = accounts.Where(account => before.ContainsKey(account.Id)).ToArray();
        var pending = accounts.Except(alreadyOpen).ToDictionary(account => account.Id, account => account);
        foreach (var account in alreadyOpen)
            progress.Report(new WorkflowProgress(1, accounts.Count, account.Label, "Foxhole already open"));

        var tasks = pending.Values.Select(LaunchAccountAsync);
        await Task.WhenAll(tasks);
        if (pending.Count == 0) return;

        var deadline = DateTime.UtcNow + TimeSpan.FromMinutes(2);
        while (pending.Count > 0 && DateTime.UtcNow < deadline)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var windows = await Task.Run(() => _discovery.Scan(_accounts.ToArray()), cancellationToken);
            foreach (var account in pending.Values.ToArray())
            {
                var knownPids = before.GetValueOrDefault(account.Id) ?? new HashSet<uint>();
                if (!windows.Any(window => window.AccountId == account.Id && !knownPids.Contains(window.ProcessId))) continue;
                var completed = accounts.ToList().IndexOf(account) + 1;
                progress.Report(new WorkflowProgress(completed, accounts.Count, account.Label, "Foxhole window detected"));
                pending.Remove(account.Id);
            }
            if (pending.Count > 0) await Task.Delay(500, cancellationToken);
        }
        if (pending.Count > 0)
            throw new TimeoutException($"Timed out waiting for Foxhole windows for: {string.Join(", ", pending.Values.Select(account => account.Label))}.");

        async Task LaunchAccountAsync(GameAccount account)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!SteamWindowManager.FindSteamProcesses(_accounts.ToArray()).Any(target => target.AccountId == account.Id))
            {
                var steamProcess = await _launcher.LaunchAsync(_configuration, account, launchGame: false, cancellationToken);
                steamProcess?.Dispose();
            }
            await WaitForWorkflowSteamAsync(account, progress, cancellationToken);
            progress.Report(new WorkflowProgress(accounts.ToList().IndexOf(account), accounts.Count, account.Label, "Launching Foxhole"));
            var process = await _launcher.LaunchAsync(_configuration, account, launchGame: true, cancellationToken);
            process?.Dispose();
            await ((App)Application.Current).WriteLogAsync("Information", $"Workflow Foxhole launch requested: account={account.Id}; backend={account.Backend}; mode=parallel");
        }
    }

    private static string FormatReviewedTitle(string title)
    {
        var printable = new string(title.Where(ch => !char.IsControl(ch)).ToArray()).Trim();
        return printable.Length <= 100 ? printable : printable[..100] + "…";
    }

    private void NewWorkflow_Click(object sender, RoutedEventArgs e)
    {
        var editor = new WorkflowEditorWindow(null, _accounts.ToList()) { Owner = this };
        if (editor.ShowDialog() != true) return;
        if (_configuration.WorkflowPresets.Any(p => p.Name.Equals(editor.Result.Name, StringComparison.OrdinalIgnoreCase)))
        { MessageBox.Show(this, "A workflow with that name already exists.", "Workflow", MessageBoxButton.OK, MessageBoxImage.Information); return; }
        _configuration.WorkflowPresets.Add(editor.Result);
        WorkflowPresetCombo.Items.Refresh();
        WorkflowPresetCombo.SelectedItem = editor.Result;
        RefreshWorkflowFavorites();
        _ = SaveAsync();
    }

    private void EditWorkflow_Click(object sender, RoutedEventArgs e)
    {
        if (WorkflowPresetCombo.SelectedItem is not WorkflowPreset source) return;
        var editor = new WorkflowEditorWindow(source, _accounts.ToList()) { Owner = this };
        if (editor.ShowDialog() != true) return;
        if (_configuration.WorkflowPresets.Any(p => p.Id != source.Id && p.Name.Equals(editor.Result.Name, StringComparison.OrdinalIgnoreCase)))
        { MessageBox.Show(this, "A workflow with that name already exists.", "Workflow", MessageBoxButton.OK, MessageBoxImage.Information); return; }
        var index = _configuration.WorkflowPresets.FindIndex(p => p.Id == source.Id);
        _configuration.WorkflowPresets[index] = editor.Result;
        WorkflowPresetCombo.Items.Refresh(); WorkflowPresetCombo.SelectedItem = editor.Result;
        RefreshWorkflowFavorites();
        _ = SaveAsync();
    }

    private void DeleteWorkflow_Click(object sender, RoutedEventArgs e)
    {
        if (WorkflowPresetCombo.SelectedItem is not WorkflowPreset item) return;
        if (MessageBox.Show(this, $"Delete workflow preset '{item.Name}'? This does not affect accounts or running clients.", "Delete workflow", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
        _configuration.WorkflowPresets.Remove(item);
        for (var i = 0; i < _configuration.WorkflowFavorites.Count; i++) if (_configuration.WorkflowFavorites[i] == item.Id) _configuration.WorkflowFavorites[i] = null;
        WorkflowPresetCombo.SelectedItem = null; WorkflowPresetCombo.Items.Refresh();
        RefreshWorkflowFavorites(); _ = SaveAsync();
    }

    private void AssignWorkflowFavorite_Click(object sender, RoutedEventArgs e)
    {
        if (WorkflowPresetCombo.SelectedItem is not WorkflowPreset item) return;
        var slot = WorkflowFavoriteSlotCombo.SelectedIndex;
        if (slot < 0 || slot >= 8) return;
        _configuration.WorkflowFavorites[slot] = item.Id;
        RefreshWorkflowFavorites(); _ = SaveAsync();
    }

    private void ClearWorkflowFavorite_Click(object sender, RoutedEventArgs e)
    {
        var slot = WorkflowFavoriteSlotCombo.SelectedIndex;
        if (slot < 0 || slot >= 8) return;
        _configuration.WorkflowFavorites[slot] = null;
        RefreshWorkflowFavorites(); _ = SaveAsync();
    }

    private void WorkflowFavorite_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: int slot } || slot >= _configuration.WorkflowFavorites.Count || _configuration.WorkflowFavorites[slot] is not Guid id) return;
        var item = _configuration.WorkflowPresets.FirstOrDefault(preset => preset.Id == id);
        if (item is null) { _configuration.WorkflowFavorites[slot] = null; RefreshWorkflowFavorites(); return; }
        WorkflowPresetCombo.SelectedItem = item;
        _ = RunWorkflowPresetAsync(item);
    }

    private void WorkflowPreset_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (StartWorkflowButton is not null) StartWorkflowButton.IsEnabled = WorkflowPresetCombo.SelectedItem is not null && _workflowCancellation is null;
        RefreshWorkflowSummary();
    }

    private void RefreshWorkflowSummary()
    {
        if (WorkflowSummaryText is null) return;
        if (WorkflowPresetCombo.SelectedItem is not WorkflowPreset preset)
        {
            WorkflowSummaryText.Text = "Create or select a workflow to see its account range and launch steps.";
            return;
        }
        var range = ResolveWorkflowAccounts(preset);
        var actions = new List<string>();
        if (preset.CloseFoxhole) actions.Add("close Foxhole");
        if (preset.CloseSteam) actions.Add("close Steam");
        if (preset.LaunchSteam) actions.Add("launch and verify Steam");
        if (preset.LaunchFoxhole) actions.Add("launch Foxhole");
        if (preset.KeepOnline) actions.Add("keep Foxhole online");
        var summary = actions.Count == 0 ? "No steps configured" : string.Join(" → ", actions);
        var rangeText = range.Count == 0 ? "No valid accounts" : $"{range.Count} accounts · {range[0].Label} to {range[^1].Label}";
        if (preset.LaunchFoxhole) summary += (preset.SequentialLaunch || preset.RepeatSequence || preset.ClosePassedSteam)
            ? $" · sequential, up to {Math.Clamp(preset.MaxOnline, 1, 10)} open"
            : " · all selected accounts launch together";
        if (preset.ClosePassedSteam) summary += " · exits Steam after each Foxhole closes";
        if (preset.RepeatSequence) summary += " · repeats until cancelled";
        WorkflowSummaryText.Text = $"{rangeText}\n{summary}";
    }

    private void RefreshWorkflowFavorites()
    {
        WorkflowSlots.Children.Clear();
        for (var slot = 0; slot < WorkflowFavoritesGrid.Children.Count; slot++)
        {
            if (WorkflowFavoritesGrid.Children[slot] is not Button button) continue;
            var preset = _configuration.WorkflowPresets.FirstOrDefault(item => item.Id == _configuration.WorkflowFavorites[slot]);
            button.Content = preset is null ? $"Favorite {slot + 1}: —" : $"{slot + 1}. {preset.Name}";
            button.IsEnabled = preset is not null;
            if (slot >= 4) continue;
            var quick = new Button
            {
                Tag = slot, Content = preset?.Name ?? $"Add favorite {slot + 1}",
                Style = (Style)FindResource("WorkflowSlotButtonStyle"),
                ToolTip = preset?.Name ?? "Assign a workflow to this shortcut"
            };
            if (preset is null)
                quick.Click += (_, _) => { OpenWorkspace("Workflows"); WorkflowFavoriteSlotCombo.SelectedIndex = (int)quick.Tag; };
            else quick.Click += WorkflowFavorite_Click;
            WorkflowSlots.Children.Add(quick);
        }
    }

    private void CancelWorkflow_Click(object sender, RoutedEventArgs e) => _workflowCancellation?.Cancel();

    private async void InputStopAll_Click(object sender, RoutedEventArgs e)
    {
        if (WindowsGrid.SelectedItem is not GameWindow window) return;
        await _inputs.StopWindowAsync(window.Handle);
        StatusText.Text = $"Stopped all input actions for PID {window.ProcessId}.";
    }

    private void InputStateChanged(object? sender, BackgroundInputState state)
    {
        _ = Dispatcher.BeginInvoke(() =>
        {
            if (!_shutdownCleanupDone) _hotkeys.SetWheelAdjustmentsEnabled(_inputs.HasWheelAdjustments);
            if (state.Error is not null) StatusText.Text = $"{state.Action} stopped: {state.Error}";
            UpdateFloatingPreviewHotkeys();
        });
    }

    private async void MainWindow_Closing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        UiBackgrounds.Changed -= UiBackgrounds_Changed;
        if (_shutdownCleanupDone) return;
        e.Cancel = true;
        _shutdownCleanupDone = true;
        _scanTimer.Stop();
        _overlayTimer.Stop();
        _overlays.Dispose();
        _windowEventDebounce.Stop();
        _windowEvents.Dispose();
        if (_metricsTask is not null)
        {
            try { await _metricsTask; } catch {  }
        }
        _metrics.Dispose();
        _workflowCancellation?.Cancel();
        if (_workflowTask is not null) await _workflowTask;
        await _inputs.DisposeAsync();
        _hotkeys.Dispose();
        ClosePreviews();
        await _saveGate.WaitAsync();
        _saveGate.Release();
        _ = Dispatcher.BeginInvoke(Close);
    }

    private sealed class AccountRowPresentation(GameAccount account, bool steamRunning, bool gameRunning, bool lastLaunched, bool launchAvailable) : INotifyPropertyChanged
    {
        private static readonly System.Windows.Media.Brush OpenSteamBackground = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(31, 61, 49));
        private static readonly System.Windows.Media.Brush ClosedBackground = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(35, 43, 55));
        private static readonly System.Windows.Media.Brush OpenSteamForeground = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(193, 246, 207));
        private static readonly System.Windows.Media.Brush ClosedForeground = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(210, 218, 229));
        private System.Windows.Media.ImageSource? _avatarSource;
        private bool _isDragging;
        private int _dropMarker;
        public GameAccount Account { get; } = account;
        public bool SteamRunning { get; } = steamRunning;
        public bool GameRunning { get; } = gameRunning;
        public bool LaunchAvailable { get; } = launchAvailable;
        public bool Matches(GameAccount account, bool steamIsRunning, bool gameIsRunning, bool wasLastLaunched, bool canLaunch)
            => ReferenceEquals(Account, account) && SteamRunning == steamIsRunning && GameRunning == gameIsRunning &&
                LastLaunchedText == (wasLastLaunched ? "LAST LAUNCHED" : "") && LaunchAvailable == canLaunch;
        public bool IsDragging
        {
            get => _isDragging;
            set
            {
                if (_isDragging == value) return;
                _isDragging = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(RowOpacity)));
            }
        }
        public double RowOpacity => IsDragging ? 0.38 : 1;
        public int DropMarker
        {
            get => _dropMarker;
            set
            {
                if (_dropMarker == value) return;
                _dropMarker = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(DropBeforeVisibility)));
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(DropAfterVisibility)));
            }
        }
        public Visibility DropBeforeVisibility => DropMarker == 1 ? Visibility.Visible : Visibility.Collapsed;
        public Visibility DropAfterVisibility => DropMarker == 2 ? Visibility.Visible : Visibility.Collapsed;
        public System.Windows.Media.ImageSource? AvatarSource
        {
            get => _avatarSource;
            set
            {
                if (ReferenceEquals(_avatarSource, value)) return;
                _avatarSource = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(AvatarSource)));
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(AvatarVisibility)));
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(AvatarFallbackVisibility)));
            }
        }
        public Visibility AvatarVisibility => AvatarSource is null ? Visibility.Collapsed : Visibility.Visible;
        public Visibility AvatarFallbackVisibility => AvatarSource is null ? Visibility.Visible : Visibility.Collapsed;
        public string Initial => string.IsNullOrWhiteSpace(Account.Label) ? "?" : Account.Label[..1].ToUpperInvariant();
        public string LastLaunchedText => lastLaunched ? "LAST LAUNCHED" : "";
        public string SteamStatus => SteamRunning ? "OPEN" : "CLOSED";
        public string GameStatus => GameRunning ? "OPEN" : "CLOSED";
        public System.Windows.Media.Brush SteamBrush => SteamRunning
            ? (System.Windows.Media.Brush)Application.Current.Resources["SuccessBrush"]
            : (System.Windows.Media.Brush)Application.Current.Resources["MutedBrush"];
        public System.Windows.Media.Brush GameBrush => GameRunning
            ? (System.Windows.Media.Brush)Application.Current.Resources["SuccessBrush"]
            : (System.Windows.Media.Brush)Application.Current.Resources["MutedBrush"];
        public System.Windows.Media.Brush SteamStatusBackground => SteamRunning ? OpenSteamBackground : ClosedBackground;
        public System.Windows.Media.Brush SteamStatusForeground => SteamRunning ? OpenSteamForeground : ClosedForeground;
        public System.Windows.Media.Brush GameStatusBackground => GameRunning ? OpenSteamBackground : ClosedBackground;
        public System.Windows.Media.Brush GameStatusForeground => GameRunning ? OpenSteamForeground : ClosedForeground;
        public Visibility MainVisibility => Account.IsMain || Account.Backend == LaunchBackend.DesktopWindowsUser ? Visibility.Visible : Visibility.Collapsed;
        public string MainBadgeText => Account.Backend == LaunchBackend.DesktopWindowsUser ? "DESKTOP" : "MAIN STEAM";
        public Visibility MainActionVisibility => Account.Backend == LaunchBackend.DesktopWindowsUser ? Visibility.Collapsed : Visibility.Visible;
        public string MainTooltipText => Account.IsMain ? "This is the main Steam account" : "Set this managed Steam client as the main Steam account";
        public event PropertyChangedEventHandler? PropertyChanged;
    }
    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern nint GetForegroundWindow();
}
