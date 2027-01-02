using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Input;
using System.Windows.Threading;
using System.Windows.Data;
using FoxholeMultiboxer.Models;
using FoxholeMultiboxer.Services;

namespace FoxholeMultiboxer;

public partial class MainWindow
{
    private FloatingPreviewWorkspace? _floating;
    private string _floatingMonitorDevice = "";
    private bool _showFloating = true;
    private bool _previewReady;
    private nint _highlighted;
    private readonly Dictionary<string, PreviewCountdownTimer> _countdownTimers = new(StringComparer.OrdinalIgnoreCase);
    private readonly DispatcherTimer _countdownTick = new() { Interval = TimeSpan.FromMilliseconds(500) };
    private bool _timerFlashPhase;
    private PreviewLayoutPreset PreviewSettings => _configuration.PreviewSettings;
    private DisplayMonitor? PreviewDisplay => PreviewMonitor.SelectedItem as DisplayMonitor;

    private void PreviewLayoutChanged(object sender, SelectionChangedEventArgs e)
    {
        if (ApplyPreviewButton is null) return;
        ApplyPreviewButton.IsEnabled = DeletePreviewButton.IsEnabled = PreviewLayoutCombo.SelectedItem is not null;
    }

    private void InitializePreviews()
    {
        PreviewMonitor.ItemsSource = _monitors;
        LoadPreviewControls();
        _showFloating = true;
        ShowPreviewsTopToggle.IsChecked = _showFloating;
        ShowPreviewTimersTopToggle.IsChecked = _configuration.ShowPreviewTimers;
        GameHotkeysTopToggle.IsChecked = _configuration.GameHotkeysEnabled;
        _countdownTick.Tick += (_, _) => TickPreviewTimers();
        SyncFloatingPreviews();
    }

    private void LoadPreviewControls()
    {
        _previewReady = false;
        PreviewMonitor.SelectedItem = _monitors.FirstOrDefault(m => m.DeviceName == PreviewSettings.MonitorDevice) ?? _monitors.FirstOrDefault();
        PreviewSize.Value = PreviewSettings.Width;
        PreviewSizeText.Text = $"{PreviewSettings.Width} px";
        PreviewOpacitySlider.Value = PreviewSettings.Opacity;
        PreviewOpacityText.Text = $"{PreviewSettings.Opacity / 255d:P0}";
        PreviewTextOpacitySlider.Value = PreviewSettings.TextOpacity;
        PreviewTextOpacityText.Text = $"{PreviewSettings.TextOpacity / 255d:P0}";
        PreviewSnapCheck.IsChecked = PreviewSettings.Snap;
        PreviewSettings.MoveTogether = true;
        PreviewSettings.ResizeTogether = true;
        foreach (var slot in PreviewSettings.Slots) slot.Opacity = null;
        PreviewOrientationText.Text = PreviewSettings.Horizontal ? "Stacking left to right" : "Stacking top to bottom";
        _previewReady = true;
    }

    private void ClearPreviewThumbnails()
    {
        PreviewCards.Children.Clear();
    }

    private void ClosePreviews()
    {
        ClearPreviewThumbnails();
        _floating?.Close();
        _floating = null;
        _floatingMonitorDevice = "";
    }

    private void RefreshPreviewThumbnails()
    {
        ClearPreviewThumbnails();
        PreviewCount.Text = $"{_windows.Count} connected";
        PreviewEmpty.Visibility = _windows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        FloatButton.IsEnabled = _windows.Count != 0 && !_showFloating;
        HideFloatingButton.IsEnabled = _windows.Count != 0 && _showFloating;
        FloatButton.Content = _showFloating ? "Previews are floating" : "Show floating previews";
        SavePreviewButton.IsEnabled = _windows.Count != 0;
        var index = 0;
        foreach (var client in OrderGameWindows())
        {
            var slot = GetPreviewSlot(index);
            var label = string.IsNullOrWhiteSpace(client.AccountLabel) ? $"Foxhole · PID {client.ProcessId}" : client.AccountLabel;
            var title = new TextBlock { Text = label, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
            var enabled = new CheckBox { Content = "Show preview", IsChecked = slot.Enabled, ToolTip = "Show this client as an always-on-top desktop preview" };
            enabled.Click += (_, _) =>
            {
                slot.Enabled = enabled.IsChecked == true;
                SyncFloatingPreviews();
                FloatButton.Content = _showFloating ? "Previews are floating" : "Show floating previews";
                _ = SaveAsync();
            };
            var focus = new Button { Content = "Focus", Padding = new Thickness(7, 3, 7, 3), Margin = new Thickness(10, 0, 0, 0), ToolTip = "Bring this account's Foxhole window to the foreground" };
            focus.Click += (_, _) => _ = FocusTrackedGameWindow(client);
            var details = new TextBlock
            {
                Text = $"PID {client.ProcessId}  ·  {(slot.Enabled && _showFloating ? "In connected preview strip" : "Preview hidden")}",
                Foreground = (System.Windows.Media.Brush)FindResource("MutedBrush"),
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 16, 0)
            };
            var row = new DockPanel { Margin = new Thickness(0, 0, 0, 8), LastChildFill = true };
            var actions = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            DockPanel.SetDock(enabled, Dock.Right);
            DockPanel.SetDock(actions, Dock.Right);
            actions.Children.Add(enabled);
            actions.Children.Add(focus);
            row.Children.Add(actions);
            row.Children.Add(title);
            var card = new Border { Padding = new Thickness(12, 10, 12, 10), Margin = new Thickness(0, 0, 0, 8), CornerRadius = new CornerRadius(7) };
            card.SetResourceReference(Border.BackgroundProperty, "PanelAltBrush");
            var content = new StackPanel();
            content.Children.Add(row);
            content.Children.Add(details);
            card.Child = content;
            PreviewCards.Children.Add(card);
            index++;
        }
        HighlightPreviews(true);
        UpdateCountdownTickState();
        UpdateFloatingPreviewHotkeys();
    }

    private void HighlightPreviews(bool force = false)
    {
        if (_floating is null) return;
        var active = _lastFocusedGameWindow;
        if (!force && active == _highlighted) return;
        _highlighted = active;
        _floating.SetFocused(active);
    }

    private void UpdateFloatingPreviewHotkeys()
    {
        if (_floating is null || PreviewDisplay is not { } display) return;
        var clients = OrderGameWindows().Where((_, index) => GetPreviewSlot(index).Enabled).ToArray();
        _floating.UpdateTiles(BuildFloatingPreviewTiles(clients), PreviewSettings.Horizontal, PreviewSettings.Width,
            PreviewSettings.Opacity, PreviewSettings.TextOpacity, _lastFocusedGameWindow, display);
    }

    private void AddGameHotkey(List<(string Text, Color Color)> badges, GameWindow client,
        BackgroundInputAction action, string bindingName, string label, Color color)
    {
        if (!_inputs.IsRunning(client.Handle, action)) return;
        var binding = _configuration.GameHotkeysEnabled && _configuration.GlobalHotkeys.TryGetValue(bindingName, out var value)
            ? value : "";
        var output = action switch
        {
            BackgroundInputAction.AutoWalk or BackgroundInputAction.AutoReverse or BackgroundInputAction.VSpam or BackgroundInputAction.TrainSlow
                when _configuration.InputOutputKeys.TryGetValue(bindingName, out var key) => key,
            _ => ""
        };
        var text = output.Length > 0
            ? (string.IsNullOrWhiteSpace(binding) ? output : $"{binding}→{output}")
            : (string.IsNullOrWhiteSpace(binding) ? label : $"{binding} {label}");
        badges.Add((text, color));
    }

    private NormalizedPreviewBounds GetPreviewSlot(int index)
    {
        while (PreviewSettings.Slots.Count <= index)
        {
            var slot = new NormalizedPreviewBounds();
            SetDefaultPosition(slot, PreviewSettings.Slots.Count, PreviewSettings.Horizontal);
            PreviewSettings.Slots.Add(slot);
            if (PreviewSettings.Slots.Take(PreviewSettings.Slots.Count - 1).Any(other =>
                slot.X < other.X + other.Width && other.X < slot.X + slot.Width &&
                slot.Y < other.Y + other.Height && other.Y < slot.Y + slot.Height))
            {
                for (var n = 0; n < PreviewSettings.Slots.Count; n++)
                    SetDefaultPosition(PreviewSettings.Slots[n], n, PreviewSettings.Horizontal);
            }
        }
        return PreviewSettings.Slots[index];
    }

    private void SetDefaultPosition(NormalizedPreviewBounds slot, int index, bool horizontal)
    {
        if (PreviewDisplay is not { } display) return;
        var count = Math.Max(1, _windows.Count);
        var columns = horizontal ? count : 1;
        columns = Math.Min(columns, count);
        var rows = (int)Math.Ceiling(count / (double)columns);
        const int gap = 8;
        var cellWidth = (display.Width - gap) / columns - gap;
        var cellHeight = (display.Height - gap) / rows - gap;
        var width = Math.Min(PreviewSettings.Width, cellWidth);
        var maxWidthByHeight = (int)Math.Floor(Math.Max(160d, (cellHeight - 36) * 16d / 9 + 2));
        width = Math.Min(width, maxWidthByHeight);
        var height = width * 9d / 16 + 36;
        slot.Width = width / (double)display.Width;
        slot.Height = height / display.Height;
        slot.X = (gap + index % columns * (width + gap)) / (double)display.Width;
        slot.Y = (gap + index / columns * (height + gap)) / display.Height;
    }

    private void TogglePreviewWorkspace()
    {
        if (_windows.Count == 0) return;
        _showFloating = !_showFloating;
        ShowPreviewsTopToggle.IsChecked = _showFloating;
        SyncFloatingPreviews();
        if (_page == "Previews") RefreshPreviewThumbnails();
    }

    private void ShowPreviewsTop_Click(object sender, RoutedEventArgs e)
    {
        _showFloating = ShowPreviewsTopToggle.IsChecked == true;
        if (_showFloating && !PreviewSettings.Slots.Take(_windows.Count).Any(slot => slot.Enabled))
            foreach (var slot in PreviewSettings.Slots) slot.Enabled = true;
        SyncFloatingPreviews();
        if (_page == "Previews") RefreshPreviewThumbnails();
    }

    private void ShowPreviewTimersTop_Click(object sender, RoutedEventArgs e)
    {
        _configuration.ShowPreviewTimers = ShowPreviewTimersTopToggle.IsChecked == true;
        UpdateFloatingPreviewHotkeys();
        _ = SaveAsync();
    }

    private void GameHotkeysTop_Click(object sender, RoutedEventArgs e)
    {
        _configuration.GameHotkeysEnabled = GameHotkeysTopToggle.IsChecked == true;
        RegisterHotkeys(new System.Windows.Interop.WindowInteropHelper(this).Handle);
        _ = SaveAsync();
    }

    private void FloatPreviews_Click(object sender, RoutedEventArgs e)
    {
        _showFloating = true;
        if (!PreviewSettings.Slots.Take(_windows.Count).Any(slot => slot.Enabled))
        {
            foreach (var slot in PreviewSettings.Slots) slot.Enabled = true;
            RefreshPreviewThumbnails();
        }
        SyncFloatingPreviews();
        RefreshPreviewThumbnails();
    }

    private void HidePreviews_Click(object sender, RoutedEventArgs e)
    {
        _showFloating = false;
        SyncFloatingPreviews();
        RefreshPreviewThumbnails();
    }

    private void SyncFloatingPreviews()
    {
        if (!_previewReady || _shutdownCleanupDone || PreviewDisplay is not { } monitor) return;
        var clients = OrderGameWindows();
        if (_showFloating && clients.Length > 0) GetPreviewSlot(clients.Length - 1);
        var visible = new List<GameWindow>();
        for (var i = 0; _showFloating && i < clients.Length; i++)
        {
            var client = clients[i];
            var slot = GetPreviewSlot(i);
            if (!slot.Enabled) continue;
            visible.Add(client);
        }
        if (visible.Count == 0)
        {
            _floating?.Close();
            _floating = null;
            return;
        }
        var created = false;
        if (_floating is null)
        {
            _floating = new FloatingPreviewWorkspace(
                clientWindow => _ = FocusTrackedGameWindow(clientWindow), PreviewWorkspaceMoved,
                AdjustPreviewTimer, StartPreviewTimer, StopPreviewTimer, TogglePreviewTimer);
            created = true;
        }
        var tiles = BuildFloatingPreviewTiles(visible);
        _floating.UpdateTiles(tiles, PreviewSettings.Horizontal, PreviewSettings.Width, PreviewSettings.Opacity,
            PreviewSettings.TextOpacity, _lastFocusedGameWindow, monitor);
        if (created || !_floatingMonitorDevice.Equals(monitor.DeviceName, StringComparison.OrdinalIgnoreCase))
        {
            var anchor = GetPreviewSlot(0);
            var x = Math.Clamp((int)(anchor.X * monitor.Width), 0, Math.Max(0, monitor.Width - (int)_floating.Width));
            var y = Math.Clamp((int)(anchor.Y * monitor.Height), 0, Math.Max(0, monitor.Height - (int)_floating.Height));
            DesktopWindow.Place(_floating, monitor.Left + x, monitor.Top + y, (int)_floating.Width, (int)_floating.Height);
            _floatingMonitorDevice = monitor.DeviceName;
            if (created) _floating.Show();
        }
        HighlightPreviews(true);
    }

    private List<FloatingPreviewTile> BuildFloatingPreviewTiles(IReadOnlyList<GameWindow> clients)
    {
        var options = _configuration.Overlays;
        var ordered = OrderGameWindows();
        var tiles = new List<FloatingPreviewTile>();
        foreach (var client in clients)
        {
            var index = Array.FindIndex(ordered, window => window.Handle == client.Handle);
            var identityParts = new List<string>();
            if (options.ShowSlot) identityParts.Add($"{Math.Max(1, index + 1)}");
            if (options.ShowAccount && !string.IsNullOrWhiteSpace(client.AccountLabel)) identityParts.Add(client.AccountLabel);
            if (identityParts.Count == 0) identityParts.Add(string.IsNullOrWhiteSpace(client.AccountLabel) ? $"Foxhole · {Math.Max(1, index + 1)}" : client.AccountLabel);
            var badges = new List<(string Text, Color Color)>();
            AddGameHotkey(badges, client, BackgroundInputAction.AutoClick, "AutoClick", "CLICK", Color.FromRgb(255, 195, 105));
            AddGameHotkey(badges, client, BackgroundInputAction.AutoWalk, "AutoWalk", "W", Color.FromRgb(104, 232, 169));
            AddGameHotkey(badges, client, BackgroundInputAction.AutoReverse, "AutoReverse", "S", Color.FromRgb(251, 113, 133));
            AddGameHotkey(badges, client, BackgroundInputAction.RightHold, "RightHold", "RMB", Color.FromRgb(196, 181, 253));
            AddGameHotkey(badges, client, BackgroundInputAction.VSpam, "VSpam", "V", Color.FromRgb(96, 165, 250));
            AddGameHotkey(badges, client, BackgroundInputAction.TrainSlow, "TrainSlow", "TRAIN", Color.FromRgb(45, 212, 191));
            var timer = GetCountdownTimer(client);
            var timerColor = timer.IsAlerting ? Color.FromRgb(255, 75, 96)
                : timer.IsRunning ? Color.FromRgb(83, 231, 163) : Color.FromRgb(94, 196, 255);
            tiles.Add(new FloatingPreviewTile(client, string.Join(" · ", identityParts), badges,
                FormatTimerValue(timer), timerColor, timer.IsRunning, _configuration.ShowPreviewTimers,
                timer.IsAlerting, _timerFlashPhase));
        }
        return tiles;
    }

    private string GetTimerKey(GameWindow client) => client.AccountId is Guid id
        ? $"account:{id:N}"
        : !string.IsNullOrWhiteSpace(client.AccountLabel) ? $"label:{client.AccountLabel.Trim()}" : $"process:{client.ProcessId}";

    private PreviewCountdownTimer GetCountdownTimer(GameWindow client)
    {
        var key = GetTimerKey(client);
        if (_countdownTimers.TryGetValue(key, out var timer)) return timer;
        var minutes = client.AccountId is Guid id && _configuration.PreviewTimerMinutes.TryGetValue($"account:{id:N}", out var saved)
            ? saved : 1;
        timer = new PreviewCountdownTimer(minutes);
        _countdownTimers[key] = timer;
        return timer;
    }

    private static string FormatTimerValue(PreviewCountdownTimer timer, DateTimeOffset? now = null)
    {
        if (!timer.IsRunning) return timer.IsAlerting ? "00:00" : $"{timer.Minutes} min";
        var seconds = (int)Math.Ceiling(timer.Remaining(now ?? DateTimeOffset.UtcNow).TotalSeconds);
        return seconds >= 3600 ? $"{seconds / 3600}:{seconds % 3600 / 60:00}:{seconds % 60:00}" : $"{seconds / 60:00}:{seconds % 60:00}";
    }

    private void AdjustPreviewTimer(GameWindow client, int minutes)
    {
        var timer = GetCountdownTimer(client);
        timer.Adjust(minutes, DateTimeOffset.UtcNow);
        SavePreviewTimerMinutes(client, timer);
        UpdateCountdownTickState();
        UpdateFloatingPreviewHotkeys();
        _ = SaveAsync();
    }

    private void TogglePreviewTimer(GameWindow client)
    {
        var timer = GetCountdownTimer(client);
        if (timer.IsRunning) timer.Stop(); else timer.Start(DateTimeOffset.UtcNow);
        UpdateCountdownTickState();
        UpdateFloatingPreviewHotkeys();
    }

    private void StartPreviewTimer(GameWindow client)
    {
        GetCountdownTimer(client).Start(DateTimeOffset.UtcNow);
        UpdateCountdownTickState();
        UpdateFloatingPreviewHotkeys();
    }

    private void StopPreviewTimer(GameWindow client)
    {
        GetCountdownTimer(client).Stop();
        UpdateCountdownTickState();
        UpdateFloatingPreviewHotkeys();
    }

    private void SavePreviewTimerMinutes(GameWindow client, PreviewCountdownTimer timer)
    {
        if (client.AccountId is Guid id) _configuration.PreviewTimerMinutes[$"account:{id:N}"] = timer.Minutes;
    }

    private void UpdateCountdownTickState()
    {
        if (_countdownTimers.Values.Any(timer => timer.IsRunning || timer.IsAlerting))
        {
            if (!_countdownTick.IsEnabled) _countdownTick.Start();
        }
        else _countdownTick.Stop();
    }

    private void TickPreviewTimers()
    {
        var now = DateTimeOffset.UtcNow;
        var activeHandle = _lastFocusedGameWindow;
        foreach (var client in _windows)
        {
            var timer = GetCountdownTimer(client);
            timer.Advance(now);
            if (timer.IsAlerting && client.Handle == activeHandle) timer.Dismiss();
        }
        _timerFlashPhase = !_timerFlashPhase;
        UpdateFloatingPreviewHotkeys();
        UpdateCountdownTickState();
    }

    private void PreviewWorkspaceMoved(FloatingPreviewWorkspace workspace)
    {
        if (!ReferenceEquals(_floating, workspace) || PreviewDisplay is not { } display) return;
        var bounds = DesktopWindow.Bounds(workspace);
        if (PreviewSettings.Snap)
        {
            var x = (int)Math.Round(bounds.X);
            var y = (int)Math.Round(bounds.Y);
            if (Math.Abs(x - display.Left) <= 14) x = display.Left;
            else if (Math.Abs(display.Left + display.Width - x - bounds.Width) <= 14) x = display.Left + display.Width - (int)bounds.Width;
            if (Math.Abs(y - display.Top) <= 14) y = display.Top;
            else if (Math.Abs(display.Top + display.Height - y - bounds.Height) <= 14) y = display.Top + display.Height - (int)bounds.Height;
            if (x != (int)Math.Round(bounds.X) || y != (int)Math.Round(bounds.Y))
                DesktopWindow.Place(workspace, x, y, (int)bounds.Width, (int)bounds.Height);
            bounds = DesktopWindow.Bounds(workspace);
        }
        var anchor = GetPreviewSlot(0);
        anchor.X = Math.Clamp((bounds.X - display.Left) / display.Width, 0, 1);
        anchor.Y = Math.Clamp((bounds.Y - display.Top) / display.Height, 0, 1);
        _ = SaveAsync();
    }

    private void UpdatePreviewOpacity()
    {
        UpdateFloatingPreviewHotkeys();
    }

    private void PreviewOpacity_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!_previewReady) return;
        PreviewSettings.Opacity = (int)e.NewValue;
        PreviewOpacityText.Text = $"{e.NewValue / 255:P0}";
        UpdatePreviewOpacity();
        RefreshPreviewThumbnails();
        _ = SaveAsync();
    }

    private void PreviewTextOpacity_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!_previewReady) return;
        PreviewSettings.TextOpacity = (int)e.NewValue;
        PreviewTextOpacityText.Text = $"{e.NewValue / 255:P0}";
        UpdatePreviewOpacity();
        _ = SaveAsync();
    }

    private void PreviewSize_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!_previewReady) return;
        PreviewSettings.Width = (int)e.NewValue;
        PreviewSizeText.Text = $"{PreviewSettings.Width} px";
        ArrangePreviews(PreviewSettings.Horizontal);
    }

    private void PreviewOptions_Click(object sender, RoutedEventArgs e)
    {
        PreviewSettings.Snap = PreviewSnapCheck.IsChecked == true;
        _ = SaveAsync();
    }

    private void PreviewMonitor_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (!_previewReady || PreviewDisplay is not { } monitor) return;
        PreviewSettings.MonitorDevice = monitor.DeviceName;
        SyncFloatingPreviews();
        _ = SaveAsync();
    }

    private void HorizontalPreviews_Click(object sender, RoutedEventArgs e) => ArrangePreviews(true);
    private void VerticalPreviews_Click(object sender, RoutedEventArgs e) => ArrangePreviews(false);
    private void ResetPreviews_Click(object sender, RoutedEventArgs e)
    {
        _configuration.PreviewSettings = new PreviewLayoutPreset();
        LoadPreviewControls();
        RefreshPreviewThumbnails();
        ArrangePreviews(PreviewSettings.Horizontal);
    }

    private void ArrangePreviews(bool horizontal)
    {
        PreviewSettings.Horizontal = horizontal;
        PreviewSettings.MoveTogether = true;
        PreviewSettings.ResizeTogether = true;
        PreviewOrientationText.Text = horizontal ? "Stacking left to right" : "Stacking top to bottom";
        for (var i = 0; i < _windows.Count; i++) SetDefaultPosition(GetPreviewSlot(i), i, horizontal);
        SyncFloatingPreviews();
        _ = SaveAsync();
    }

    private static PreviewLayoutPreset CopyPreview(PreviewLayoutPreset source) => new()
    {
        Name = source.Name, Opacity = source.Opacity, TextOpacity = source.TextOpacity, Width = source.Width, Horizontal = source.Horizontal, MonitorDevice = source.MonitorDevice,
        Snap = source.Snap, MoveTogether = true, ResizeTogether = true,
        Slots = source.Slots.Select(slot => new NormalizedPreviewBounds
        {
            X = slot.X, Y = slot.Y, Width = slot.Width, Height = slot.Height, Enabled = slot.Enabled
        }).ToList()
    };

    private async void SavePreviewLayout_Click(object sender, RoutedEventArgs e)
    {
        if (_windows.Count == 0) return;
        var dialog = new LayoutNameWindow { Owner = this, Title = "Save preview arrangement" };
        if (dialog.ShowDialog() != true) return;
        var existing = _previewLayouts.FirstOrDefault(item => item.Name.Equals(dialog.LayoutName, StringComparison.OrdinalIgnoreCase));
        if (existing is not null && MessageBox.Show(this, $"Replace '{existing.Name}'?", "Save arrangement", MessageBoxButton.YesNo) != MessageBoxResult.Yes) return;
        if (existing is not null) _previewLayouts.Remove(existing);
        var preset = CopyPreview(PreviewSettings);
        preset.Name = dialog.LayoutName;
        _previewLayouts.Add(preset);
        PreviewLayoutCombo.Items.Refresh();
        PreviewLayoutCombo.SelectedItem = preset;
        await SaveAsync();
    }

    private void ApplyPreviewLayout_Click(object sender, RoutedEventArgs e)
    {
        if (PreviewLayoutCombo.SelectedItem is not PreviewLayoutPreset preset) return;
        _configuration.PreviewSettings = CopyPreview(preset);
        LoadPreviewControls();
        RefreshPreviewThumbnails();
        SyncFloatingPreviews();
        _ = SaveAsync();
    }

    private async void DeletePreviewLayout_Click(object sender, RoutedEventArgs e)
    {
        if (PreviewLayoutCombo.SelectedItem is not PreviewLayoutPreset preset) return;
        if (MessageBox.Show(this, $"Delete '{preset.Name}'?", "Delete arrangement", MessageBoxButton.YesNo) != MessageBoxResult.Yes) return;
        _previewLayouts.Remove(preset);
        PreviewLayoutCombo.Items.Refresh();
        PreviewLayoutCombo.SelectedIndex = _previewLayouts.Count > 0 ? 0 : -1;
        await SaveAsync();
    }
}
