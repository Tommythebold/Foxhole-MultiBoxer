using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using FoxholeMultiboxer.Models;
using FoxholeMultiboxer.Services;

namespace FoxholeMultiboxer;

internal sealed class LayoutEditorWindow : Window
{
    private readonly ObservableCollection<NormalizedWindowBounds> _slots;
    private readonly TextBox _name = new() { MinWidth = 260 };
    private readonly ComboBox _monitor = new() { MinWidth = 260, DisplayMemberPath = nameof(DisplayMonitor.Label) };
    private readonly CheckBox _preventOverlap = new() { Content = "Prevent overlapping slots", VerticalAlignment = VerticalAlignment.Center };
    private readonly DataGrid _grid = new() { AutoGenerateColumns = false, CanUserAddRows = false, IsReadOnly = false, SelectionMode = DataGridSelectionMode.Extended, SelectionUnit = DataGridSelectionUnit.FullRow, MinHeight = 280 };
    private readonly Canvas _preview = new() { Background = new SolidColorBrush(Color.FromRgb(15, 19, 25)), ClipToBounds = true };
    private readonly Dictionary<NormalizedWindowBounds, Grid> _visuals = [];
    private readonly Dictionary<NormalizedWindowBounds, TextBlock> _visualLabels = [];
    private NormalizedWindowBounds? _draggingSlot;
    private Point _dragStartPointer;
    private double _dragStartX;
    private double _dragStartY;

    public WindowLayoutPreset? Result { get; private set; }

    public LayoutEditorWindow(WindowLayoutPreset source, IReadOnlyList<DisplayMonitor> monitors, DisplayMonitor defaultMonitor, IReadOnlyList<GameWindow> clients)
    {
        _clients = clients.ToArray();
        _monitors = monitors;
        _slots = new ObservableCollection<NormalizedWindowBounds>(source.Slots.Select(Clone));
        foreach (var slot in _slots)
            if (string.IsNullOrWhiteSpace(slot.MonitorDevice)) slot.MonitorDevice = source.MonitorDevice.Length > 0 ? source.MonitorDevice : defaultMonitor.DeviceName;
        Title = "Edit window layout"; Width = 1190; Height = 730; MinWidth = 1010; MinHeight = 620;
        WindowStartupLocation = WindowStartupLocation.CenterOwner; ResizeMode = ResizeMode.CanResize;
        SetResourceReference(BackgroundProperty, "CanvasBrush");
        SetResourceReference(ForegroundProperty, "TextBrush");
        GlassWindowTheme.Apply(this);

        var root = new DockPanel { Margin = new Thickness(18) };
        var top = new StackPanel();
        top.Children.Add(new TextBlock { Text = "Layout slots", FontSize = 19, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 5) });
        top.Children.Add(new TextBlock { Text = "Edit normalized slot geometry in the table or drag and resize the slot previews. Each rectangle represents a window position on the selected display.", TextWrapping = TextWrapping.Wrap, Foreground = new SolidColorBrush(Color.FromRgb(160, 169, 183)), Margin = new Thickness(0, 0, 0, 14) });
        var nameRow = new WrapPanel { Margin = new Thickness(0, 0, 0, 12), VerticalAlignment = VerticalAlignment.Center };
        nameRow.Children.Add(new TextBlock { Text = "Layout name", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 0) });
        _name.Text = source.Name;
        nameRow.Children.Add(_name);
        nameRow.Children.Add(new TextBlock { Text = "Default display", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(16, 0, 8, 0) });
        _monitor.ItemsSource = monitors;
        _monitor.SelectedItem = monitors.FirstOrDefault(m => m.DeviceName.Equals(source.MonitorDevice, StringComparison.OrdinalIgnoreCase)) ?? defaultMonitor;
        nameRow.Children.Add(_monitor);
        nameRow.Children.Add(_preventOverlap);
        _preventOverlap.IsChecked = source.PreventOverlap;
        top.Children.Add(nameRow);

        var actions = new WrapPanel { Margin = new Thickness(0, 0, 0, 10) };
        AddAction(actions, "Add slot", AddSlot);
        AddAction(actions, "Remove selected", RemoveSelected);
        AddAction(actions, "Fit all", FitAll);
        AddAction(actions, "Fit rest around selected", FitRest);
        AddAction(actions, "Split selected", SplitSelected);
        AddAction(actions, "Match below", MatchBelow);
        AddAction(actions, "Apply slot", ApplySlot);
        AddAction(actions, "Show slot", (_, _) => ShowSlots(false));
        AddAction(actions, "Show all", (_, _) => ShowSlots(true));
        AddAction(actions, "Hide guides", (_, _) => CloseGuides());
        Closed += (_, _) => CloseGuides();
        top.Children.Add(actions);
        DockPanel.SetDock(top, Dock.Top);
        root.Children.Add(top);

        var bottom = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 14, 0, 0) };
        var save = new Button { Content = "Save layout", IsDefault = true };
        save.Click += Save_Click;
        var cancel = new Button { Content = "Cancel", IsCancel = true, Margin = new Thickness(8, 0, 0, 0) };
        bottom.Children.Add(save); bottom.Children.Add(cancel);
        DockPanel.SetDock(bottom, Dock.Bottom);
        root.Children.Add(bottom);

        var content = new Grid();
        content.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.8, GridUnitType.Star) });
        content.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star), MinWidth = 240 });
        _grid.ItemsSource = _slots;
        _grid.RowHeaderWidth = 32;
        _grid.HeadersVisibility = DataGridHeadersVisibility.All;
        _grid.LoadingRow += (_, e) => e.Row.Header = e.Row.GetIndex() + 1;
        _grid.Columns.Add(new DataGridComboBoxColumn
        {
            Header = "DISPLAY", ItemsSource = monitors, DisplayMemberPath = nameof(DisplayMonitor.ShortLabel), SelectedValuePath = nameof(DisplayMonitor.DeviceName),
            SelectedValueBinding = new Binding(nameof(NormalizedWindowBounds.MonitorDevice)) { Mode = BindingMode.TwoWay, UpdateSourceTrigger = UpdateSourceTrigger.PropertyChanged }, Width = new DataGridLength(2, DataGridLengthUnitType.Star)
        });
        AddNumberColumn("X", nameof(NormalizedWindowBounds.X));
        AddNumberColumn("Y", nameof(NormalizedWindowBounds.Y));
        AddNumberColumn("WIDTH", nameof(NormalizedWindowBounds.Width));
        AddNumberColumn("HEIGHT", nameof(NormalizedWindowBounds.Height));
        _grid.Columns.Add(new DataGridCheckBoxColumn { Header = "LOCK", Binding = new Binding(nameof(NormalizedWindowBounds.KeepAspect)) { Mode = BindingMode.TwoWay }, Width = new DataGridLength(1.2, DataGridLengthUnitType.Star) });
        AddNumberColumn("ASPECT", nameof(NormalizedWindowBounds.AspectRatio));
        content.Children.Add(_grid);

        var previewPanel = new DockPanel { Margin = new Thickness(12, 0, 0, 0) };
        var previewHeading = new TextBlock { Text = "DISPLAY PREVIEW", FontSize = 11, FontWeight = FontWeights.SemiBold, Foreground = new SolidColorBrush(Color.FromRgb(160, 169, 183)), Margin = new Thickness(0, 0, 0, 8) };
        DockPanel.SetDock(previewHeading, Dock.Top);
        previewPanel.Children.Add(previewHeading);
        var previewBorder = new Border { BorderBrush = new SolidColorBrush(Color.FromRgb(55, 68, 86)), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(4), Padding = new Thickness(8), Child = _preview };
        previewPanel.Children.Add(previewBorder);
        previewBorder.SizeChanged += (_, _) => FitCanvas();
        _monitor.SelectionChanged += (_, _) => FitCanvas();
        Grid.SetColumn(previewPanel, 1);
        content.Children.Add(previewPanel);
        root.Children.Add(content);
        Content = root;

        _grid.SelectedIndex = 0;
        _grid.SelectionChanged += (_, _) =>
        {
            if (_draggingSlot is null) RenderPreview();
            else UpdateSelectionStyles();
        };
        _grid.CellEditEnding += (_, _) => Dispatcher.BeginInvoke(RenderPreview);
        _monitor.SelectionChanged += (_, _) => RenderPreview();
        _preview.SizeChanged += (_, _) => RenderPreview();
        _preview.MouseMove += PreviewSlot_MouseMove;
        _preview.MouseLeftButtonUp += PreviewSlot_MouseLeftButtonUp;
        _slots.CollectionChanged += (_, _) => RenderPreview();
        Loaded += (_, _) => RenderPreview();
    }

    private static NormalizedWindowBounds Clone(NormalizedWindowBounds slot) => new()
    {
        X = slot.X, Y = slot.Y, Width = slot.Width, Height = slot.Height, MonitorDevice = slot.MonitorDevice,
        KeepAspect = slot.KeepAspect, AspectRatio = slot.AspectRatio
    };

    private void AddNumberColumn(string header, string path) => _grid.Columns.Add(new DataGridTextColumn
    {
        Header = header,
        Binding = new Binding(path) { Mode = BindingMode.TwoWay, UpdateSourceTrigger = UpdateSourceTrigger.LostFocus, StringFormat = "F4" },
        Width = new DataGridLength(1, DataGridLengthUnitType.Star)
    });

    private static void AddAction(Panel panel, string title, RoutedEventHandler action)
    {
        var button = new Button { Content = title };
        button.Click += action;
        panel.Children.Add(button);
    }

    private DisplayMonitor? SelectedMonitor => _monitor.SelectedItem as DisplayMonitor;

    private void AddSlot(object sender, RoutedEventArgs e)
    {
        var display = SelectedMonitor;
        var slot = new NormalizedWindowBounds { X = 0.02, Y = 0.02, Width = 0.45, Height = 0.45, MonitorDevice = display?.DeviceName ?? "", AspectRatio = 1 };
        _slots.Add(slot);
        _grid.SelectedItem = slot;
        _grid.ScrollIntoView(slot);
    }

    private void RemoveSelected(object sender, RoutedEventArgs e)
    {
        var chosen = _grid.SelectedItems.Cast<NormalizedWindowBounds>().ToArray();
        foreach (var slot in chosen) _slots.Remove(slot);
    }

    private void FitAll(object sender, RoutedEventArgs e)
    {
        if (_slots.Count == 0 || SelectedMonitor is not { } monitor) return;
        var grid = WindowLayoutService.CalculateGrid(_slots.Count, monitor.Width, monitor.Height);
        for (var i = 0; i < _slots.Count; i++)
        {
            _slots[i].X = grid[i].X; _slots[i].Y = grid[i].Y;
            _slots[i].Width = grid[i].Width; _slots[i].Height = grid[i].Height;
            _slots[i].MonitorDevice = monitor.DeviceName;
            _slots[i].KeepAspect = false;
            _slots[i].AspectRatio = grid[i].Width * monitor.Width / Math.Max(1, grid[i].Height * monitor.Height);
        }
        _grid.Items.Refresh();
        RenderPreview();
    }

    private void SplitSelected(object sender, RoutedEventArgs e)
    {
        var selected = _grid.SelectedItems.Cast<NormalizedWindowBounds>().ToArray();
        if (selected.Length == 0) { MessageBox.Show(this, "Select one or more slots to split.", Title, MessageBoxButton.OK, MessageBoxImage.Information); return; }
        if (SelectedMonitor is not { } monitor) return;
        try { WindowLayoutService.SplitHorizontally(selected, monitor); _grid.Items.Refresh(); RenderPreview(); }
        catch (ArgumentOutOfRangeException ex) { MessageBox.Show(this, ex.Message, Title, MessageBoxButton.OK, MessageBoxImage.Warning); }
    }

    private void FitRest(object sender, RoutedEventArgs e)
    {
        if (_grid.SelectedItems.Cast<NormalizedWindowBounds>().FirstOrDefault() is not { } anchor)
        { MessageBox.Show(this, "Select the anchor slot to preserve, then fit the other slots around it.", Title, MessageBoxButton.OK, MessageBoxImage.Information); return; }
        if (SelectedMonitor is not { } monitor) return;
        try
        {
            var count = WindowLayoutService.FitRemainingSlots(_slots.ToArray(), anchor, monitor);
            _grid.Items.Refresh();
            RenderPreview();
            MessageBox.Show(this, $"Fitted {count} slot(s) around the selected anchor on {monitor.DeviceName}.", "Fit remaining slots", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (ArgumentOutOfRangeException ex) { MessageBox.Show(this, ex.Message, "Fit remaining slots", MessageBoxButton.OK, MessageBoxImage.Warning); }
    }

    private void RenderPreview()
    {
        if (!IsLoaded || _preview.ActualWidth < 40 || _preview.ActualHeight < 40) return;
        CloseGuides();
        _preview.Children.Clear();
        _visuals.Clear();
        _visualLabels.Clear();
        if (SelectedMonitor is not { } monitor) return;
        var slots = _slots.Select((slot, index) => (slot, index)).Where(item => item.slot.MonitorDevice.Equals(monitor.DeviceName, StringComparison.OrdinalIgnoreCase)).ToArray();
        if (slots.Length == 0)
        {
            var empty = new TextBlock { Text = "No slots on this display", Foreground = new SolidColorBrush(Color.FromRgb(160, 169, 183)), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(6) };
            _preview.Children.Add(empty);
            return;
        }

        foreach (var (slot, index) in slots)
        {
            var label = new TextBlock { TextWrapping = TextWrapping.Wrap, Foreground = Brushes.White, FontSize = 11, Margin = new Thickness(5), VerticalAlignment = VerticalAlignment.Top };
            var panel = new Grid { Tag = slot };
            var selected = ReferenceEquals(_grid.SelectedItem, slot);
            var frame = new Border { BorderThickness = new Thickness(selected ? 2 : 1), CornerRadius = new CornerRadius(3), Child = label };
            frame.SetResourceReference(Border.BackgroundProperty, selected ? "AccentSurfaceBrush" : "PanelAltBrush");
            frame.SetResourceReference(Border.BorderBrushProperty, selected ? "AccentBrush" : "BorderBrush");
            panel.Children.Add(frame);
            label.Text = $"Slot {index + 1}\n{slot.Width:P0} × {slot.Height:P0}";
            panel.MouseLeftButtonDown += PreviewSlot_MouseLeftButtonDown;
            var resize = new Thumb { Tag = slot, Width = 14, Height = 14, HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Bottom, Cursor = Cursors.SizeNWSE, Background = new SolidColorBrush(Color.FromRgb(195, 199, 206)), ToolTip = "Drag to resize" };
            resize.DragDelta += PreviewSlot_Resize;
            resize.DragCompleted += (_, _) => { _grid.Items.Refresh(); RenderPreview(); };
            panel.Children.Add(resize);
            _preview.Children.Add(panel);
            _visuals[slot] = panel;
            _visualLabels[slot] = label;
            PositionVisual(slot);
        }
    }

    private void FitCanvas()
    {
        if (_preview.Parent is not Border border || SelectedMonitor is not { } display) return;
        var scale = Math.Min((border.ActualWidth - 18) / display.Width, (border.ActualHeight - 18) / display.Height);
        if (scale <= 0) return;
        _preview.Width = display.Width * scale;
        _preview.Height = display.Height * scale;
    }

    private void PositionVisual(NormalizedWindowBounds slot)
    {
        if (!_visuals.TryGetValue(slot, out var visual)) return;
        var width = Math.Max(34, _preview.ActualWidth * Math.Clamp(slot.Width, 0.01, 1));
        var height = Math.Max(28, _preview.ActualHeight * Math.Clamp(slot.Height, 0.01, 1));
        visual.Width = Math.Min(width, _preview.ActualWidth);
        visual.Height = Math.Min(height, _preview.ActualHeight);
        Canvas.SetLeft(visual, Math.Clamp(slot.X * _preview.ActualWidth, 0, Math.Max(0, _preview.ActualWidth - visual.Width)));
        Canvas.SetTop(visual, Math.Clamp(slot.Y * _preview.ActualHeight, 0, Math.Max(0, _preview.ActualHeight - visual.Height)));
        if (_visualLabels.TryGetValue(slot, out var label)) label.Text = $"Slot {_slots.IndexOf(slot) + 1}\n{slot.Width:P0} × {slot.Height:P0}";
    }

    private void PreviewSlot_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: NormalizedWindowBounds slot }) return;
        _grid.SelectedItem = slot;
        _draggingSlot = slot;
        _dragStartPointer = e.GetPosition(_preview);
        _dragStartX = slot.X;
        _dragStartY = slot.Y;
        _preview.CaptureMouse();
        e.Handled = true;
        UpdateSelectionStyles();
    }

    private void PreviewSlot_MouseMove(object sender, MouseEventArgs e)
    {
        if (_draggingSlot is not { } slot || e.LeftButton != MouseButtonState.Pressed) return;
        var pointer = e.GetPosition(_preview);
        slot.X = Math.Clamp(_dragStartX + (pointer.X - _dragStartPointer.X) / _preview.ActualWidth, 0, Math.Max(0, 1 - slot.Width));
        slot.Y = Math.Clamp(_dragStartY + (pointer.Y - _dragStartPointer.Y) / _preview.ActualHeight, 0, Math.Max(0, 1 - slot.Height));
        PositionVisual(slot);
    }

    private void PreviewSlot_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (_draggingSlot is null) return;
        _draggingSlot = null;
        _preview.ReleaseMouseCapture();
        _grid.Items.Refresh();
        RenderPreview();
    }

    private void PreviewSlot_Resize(object sender, DragDeltaEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: NormalizedWindowBounds slot } || SelectedMonitor is not { } monitor) return;
        var width = Math.Clamp(slot.Width + e.HorizontalChange / _preview.ActualWidth, 0.04, 1 - slot.X);
        var height = Math.Clamp(slot.Height + e.VerticalChange / _preview.ActualHeight, 0.04, 1 - slot.Y);
        if (slot.KeepAspect && slot.AspectRatio > 0)
        {
            if (Math.Abs(e.HorizontalChange) >= Math.Abs(e.VerticalChange))
                height = Math.Clamp(width * monitor.Width / Math.Max(1, slot.AspectRatio * monitor.Height), 0.04, 1 - slot.Y);
            else
                width = Math.Clamp(height * slot.AspectRatio * monitor.Height / Math.Max(1, monitor.Width), 0.04, 1 - slot.X);
        }
        slot.Width = width;
        slot.Height = height;
        PositionVisual(slot);
    }

    private void UpdateSelectionStyles()
    {
        foreach (var (slot, visual) in _visuals)
        {
            if (visual.Children[0] is not Border border) continue;
            var selected = ReferenceEquals(_grid.SelectedItem, slot);
            border.SetResourceReference(Border.BackgroundProperty, selected ? "AccentSurfaceBrush" : "PanelAltBrush");
            border.SetResourceReference(Border.BorderBrushProperty, selected ? "AccentBrush" : "BorderBrush");
            border.BorderThickness = new Thickness(selected ? 2 : 1);
        }
    }

    private readonly IReadOnlyList<GameWindow> _clients;
    private readonly IReadOnlyList<DisplayMonitor> _monitors;
    private readonly List<Window> _guides = [];

    private void MatchBelow(object sender, RoutedEventArgs e)
    {
        if (_grid.SelectedItem is not NormalizedWindowBounds source) return;
        foreach (var slot in _slots.Skip(_slots.IndexOf(source) + 1))
        {
            slot.Width = source.Width;
            slot.Height = source.Height;
            slot.KeepAspect = source.KeepAspect;
            slot.AspectRatio = source.AspectRatio;
            slot.X = Math.Min(slot.X, 1 - slot.Width);
            slot.Y = Math.Min(slot.Y, 1 - slot.Height);
        }
        _grid.Items.Refresh();
        RenderPreview();
    }

    private void ApplySlot(object sender, RoutedEventArgs e)
    {
        if (_grid.SelectedItem is not NormalizedWindowBounds slot || SelectedMonitor is not { } monitor) return;
        var index = _slots.IndexOf(slot);
        if (index >= _clients.Count)
        {
            MessageBox.Show(this, $"No live client for slot {index + 1}.", Title);
            return;
        }
        CloseGuides();
        var preset = new WindowLayoutPreset { Slots = [slot] };
        if (WindowLayoutService.Apply(preset, [_clients[index]], monitor) == 0)
            MessageBox.Show(this, "Windows could not position this client.", Title);
    }

    private void CloseGuides()
    {
        foreach (var guide in _guides) guide.Close();
        _guides.Clear();
        if (IsVisible) Topmost = false;
    }

    private void ShowSlots(bool all)
    {
        CloseGuides();
        Topmost = true;
        foreach (var slot in _slots)
        {
            if (!all && slot != _grid.SelectedItem) continue;
            var display = _monitors.FirstOrDefault(item => item.DeviceName == slot.MonitorDevice) ?? SelectedMonitor;
            if (display is null) continue;
            var rect = WindowLayoutService.GetTargetRect(slot, display);
            var label = new TextBlock
            {
                Text = $"Slot {_slots.IndexOf(slot) + 1}  ·  {rect.Width} × {rect.Height}",
                FontSize = 18, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center
            };
            var frame = new Border { BorderThickness = new Thickness(3), Child = label };
            frame.SetResourceReference(Border.BorderBrushProperty, "AccentBrush");
            var guide = new Window
            {
                WindowStyle = WindowStyle.None, ShowActivated = false, ShowInTaskbar = false,
                ResizeMode = ResizeMode.NoResize, Topmost = false, Opacity = 0.48,
                IsHitTestVisible = false, Content = frame
            };
            guide.SetResourceReference(BackgroundProperty, "AccentSurfaceBrush");
            guide.Show();
            DesktopWindow.Place(guide, rect.Left, rect.Top, rect.Width, rect.Height, passive: true);
            _guides.Add(guide);
        }
    }

    private void Save_Click(object sender, RoutedEventArgs e)
    {
        _grid.CommitEdit(DataGridEditingUnit.Cell, true);
        _grid.CommitEdit(DataGridEditingUnit.Row, true);
        if (string.IsNullOrWhiteSpace(_name.Text)) { MessageBox.Show(this, "Enter a layout name.", Title, MessageBoxButton.OK, MessageBoxImage.Warning); return; }
        var preset = new WindowLayoutPreset
        {
            Name = _name.Text.Trim(), MonitorDevice = SelectedMonitor?.DeviceName ?? "",
            PreventOverlap = _preventOverlap.IsChecked == true, Slots = _slots.Select(Clone).ToList()
        };
        var errors = WindowLayoutService.ValidatePreset(preset);
        if (errors.Count > 0) { MessageBox.Show(this, string.Join(Environment.NewLine, errors), "Layout needs attention", MessageBoxButton.OK, MessageBoxImage.Warning); return; }
        Result = preset;
        DialogResult = true;
    }
}
