using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using FoxholeMultiboxer.Models;
using FoxholeMultiboxer.Services;

namespace FoxholeMultiboxer;

public partial class MainWindow
{
    private void RefreshDisplays()
    {
        var monitors = WindowLayoutService.GetMonitors();
        if (monitors.SequenceEqual(_monitors)) return;
        var selected = SelectedMonitor()?.DeviceName;
        _monitors = monitors;
        MonitorCombo.ItemsSource = monitors;
        MonitorCombo.SelectedItem = monitors.FirstOrDefault(m => m.DeviceName == selected) ?? monitors.FirstOrDefault();
        _previewReady = false;
        PreviewMonitor.ItemsSource = monitors;
        LoadPreviewControls();
        SyncFloatingPreviews();
    }

    private void LayoutDisplayChanged(object sender, SelectionChangedEventArgs e) => RenderLayout();
    private void LayoutStage_SizeChanged(object sender, SizeChangedEventArgs e) => RenderLayout();

    private void RenderLayout()
    {
        if (LayoutCanvas is null || SelectedMonitor() is not { } monitor || LayoutStage.ActualWidth <= 0 || LayoutStage.ActualHeight <= 0) return;
        LayoutCanvas.Children.Clear();
        var scale = Math.Min(LayoutStage.ActualWidth / monitor.Width, LayoutStage.ActualHeight / monitor.Height);
        LayoutCanvas.Width = monitor.Width * scale;
        LayoutCanvas.Height = monitor.Height * scale;
        var clients = OrderGameWindows();
        var preset = LayoutPresetCombo.SelectedItem as WindowLayoutPreset;
        var slots = preset ?? WindowLayoutService.Capture("", monitor, clients);
        var visible = 0;
        for (var index = 0; index < slots.Slots.Count; index++)
        {
            var slot = slots.Slots[index];
            var device = string.IsNullOrEmpty(slot.MonitorDevice) ? slots.MonitorDevice : slot.MonitorDevice;
            if (!string.IsNullOrEmpty(device) && device != monitor.DeviceName) continue;
            visible++;
            var target = slots.FillDisplay
                ? new WindowLayoutService.NativeRect { Left = monitor.Left, Top = monitor.Top, Right = monitor.Width, Bottom = monitor.Height }
                : WindowLayoutService.GetTargetRect(slot, monitor);
            var client = clients.ElementAtOrDefault(index);
            var label = client is null ? "Available" : string.IsNullOrEmpty(client.AccountLabel) ? $"PID {client.ProcessId}" : client.AccountLabel;
            var text = new TextBlock
            {
                Text = $"{index + 1}   {label}", FontWeight = FontWeights.SemiBold,
                TextAlignment = TextAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(5)
            };
            var tile = new Border
            {
                Width = target.Width * scale, Height = target.Height * scale,
                CornerRadius = new CornerRadius(6), BorderThickness = new Thickness(1),
                Child = text, ClipToBounds = true, ToolTip = $"{label} · {target.Width} × {target.Height} px"
            };
            tile.SetResourceReference(Border.BackgroundProperty, client is null ? "PanelAltBrush" : "AccentSurfaceBrush");
            tile.SetResourceReference(Border.BorderBrushProperty, client is null ? "BorderBrush" : "AccentBrush");
            Canvas.SetLeft(tile, (target.Left - monitor.Left) * scale);
            Canvas.SetTop(tile, (target.Top - monitor.Top) * scale);
            LayoutCanvas.Children.Add(tile);
        }
        LayoutHint.Text = visible == 0 ? "No slots on this display. Create a layout or capture open clients."
            : $"{(preset?.Name ?? "Current positions")}   ·   {visible} on this display   ·   {clients.Length} clients in process order";
    }
}
