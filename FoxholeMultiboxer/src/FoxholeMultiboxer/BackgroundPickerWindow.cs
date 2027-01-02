using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using FoxholeMultiboxer.Services;

namespace FoxholeMultiboxer;

internal sealed class BackgroundPickerWindow : Window
{
    private readonly TextBlock _selectedSummary = new();
    private readonly TextBlock _cycleTime = new();
    private readonly CheckBox _cycleToggle = new();
    private readonly Slider _cycleSlider = new();
    private readonly Dictionary<string, Border> _cards = new(StringComparer.OrdinalIgnoreCase);

    public BackgroundPickerWindow()
    {
        Title = "Choose app background";
        Width = 940;
        Height = 760;
        MinWidth = 780;
        MinHeight = 600;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ResizeMode = ResizeMode.CanResize;

        var root = new Grid { Margin = new Thickness(20, 18, 20, 16) };
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var intro = new StackPanel { Margin = new Thickness(0, 0, 0, 14) };
        intro.Children.Add(new TextBlock { Text = "App background", FontSize = 22, FontWeight = FontWeights.SemiBold });
        _selectedSummary.Foreground = Brush("MutedBrush", Brushes.LightGray);
        _selectedSummary.FontSize = 12;
        _selectedSummary.Margin = new Thickness(0, 5, 0, 0);
        intro.Children.Add(_selectedSummary);
        root.Children.Add(intro);

        var gallery = new WrapPanel { Margin = new Thickness(2), ItemWidth = 276 };
        foreach (var option in UiBackgrounds.Options)
        {
            var card = new Border
            {
                Width = 264,
                Margin = new Thickness(0, 0, 10, 10),
                Padding = new Thickness(6),
                CornerRadius = new CornerRadius(10),
                BorderThickness = new Thickness(1),
                Background = Brush("PanelAltBrush", new SolidColorBrush(Color.FromRgb(34, 38, 45))),
                Cursor = Cursors.Hand,
                Tag = option.FileName,
                ToolTip = option.Name
            };
            var content = new StackPanel();
            var imageFrame = new Border
            {
                Height = 112,
                CornerRadius = new CornerRadius(7),
                ClipToBounds = true,
                Background = Brush("CanvasBrush", Brushes.Black)
            };
            var thumbnail = new Image
            {
                Source = UiBackgrounds.LoadImage(option.FileName),
                Stretch = Stretch.UniformToFill
            };
            RenderOptions.SetBitmapScalingMode(thumbnail, BitmapScalingMode.LowQuality);
            imageFrame.Child = thumbnail;
            content.Children.Add(imageFrame);
            var labelRow = new DockPanel { Margin = new Thickness(5, 8, 4, 2), LastChildFill = true };
            var check = new TextBlock { Text = "✓", FontSize = 14, FontWeight = FontWeights.Bold, Foreground = Brush("SuccessBrush", Brushes.LightGreen), Margin = new Thickness(8, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
            DockPanel.SetDock(check, Dock.Right);
            labelRow.Children.Add(check);
            labelRow.Children.Add(new TextBlock { Text = option.Name, FontSize = 12, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis });
            content.Children.Add(labelRow);
            card.Child = content;
            card.MouseLeftButtonUp += (_, _) => UiBackgrounds.Select(option.FileName);
            _cards[option.FileName] = card;
            gallery.Children.Add(card);
        }
        var scroll = new ScrollViewer
        {
            Content = gallery,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled
        };
        Grid.SetRow(scroll, 1);
        root.Children.Add(scroll);

        var controls = new Border
        {
            Background = Brush("PanelAltBrush", new SolidColorBrush(Color.FromRgb(34, 38, 45))),
            BorderBrush = Brush("BorderBrush", new SolidColorBrush(Color.FromRgb(70, 78, 90))),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(14, 11, 14, 10),
            Margin = new Thickness(0, 10, 0, 0)
        };
        var controlGrid = new Grid();
        controlGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        controlGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        controlGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        controlGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        controlGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        _cycleToggle.Content = "Cycle through all backgrounds";
        _cycleToggle.FontWeight = FontWeights.SemiBold;
        _cycleToggle.VerticalAlignment = VerticalAlignment.Center;
        _cycleToggle.IsChecked = UiBackgrounds.IsCycling;
        _cycleToggle.Checked += CycleToggle_Changed;
        _cycleToggle.Unchecked += CycleToggle_Changed;
        controlGrid.Children.Add(_cycleToggle);
        _cycleTime.Text = $"{UiBackgrounds.CycleMinutes} min";
        _cycleTime.Foreground = Brush("AccentBrush", Brushes.DeepSkyBlue);
        _cycleTime.FontSize = 13;
        _cycleTime.FontWeight = FontWeights.SemiBold;
        _cycleTime.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(_cycleTime, 2);
        controlGrid.Children.Add(_cycleTime);

        _cycleSlider.Minimum = 1;
        _cycleSlider.Maximum = 60;
        _cycleSlider.Value = UiBackgrounds.CycleMinutes;
        _cycleSlider.TickFrequency = 1;
        _cycleSlider.IsSnapToTickEnabled = true;
        _cycleSlider.Margin = new Thickness(10, 9, 10, 2);
        _cycleSlider.ValueChanged += CycleSlider_ValueChanged;
        Grid.SetRow(_cycleSlider, 1);
        Grid.SetColumn(_cycleSlider, 1);
        controlGrid.Children.Add(_cycleSlider);
        var minLabel = new TextBlock { Text = "1 min", FontSize = 10, Foreground = Brush("MutedBrush", Brushes.LightGray), VerticalAlignment = VerticalAlignment.Center };
        Grid.SetRow(minLabel, 1);
        controlGrid.Children.Add(minLabel);
        var maxLabel = new TextBlock { Text = "1 hr", FontSize = 10, Foreground = Brush("MutedBrush", Brushes.LightGray), VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Right };
        Grid.SetRow(maxLabel, 1);
        Grid.SetColumn(maxLabel, 2);
        controlGrid.Children.Add(maxLabel);
        controls.Child = controlGrid;
        Grid.SetRow(controls, 2);
        root.Children.Add(controls);

        Content = root;
        GlassWindowTheme.Apply(this);
        UiBackgrounds.Changed += Backgrounds_Changed;
        Closed += (_, _) => UiBackgrounds.Changed -= Backgrounds_Changed;
        RefreshSelection();
    }

    private void CycleToggle_Changed(object sender, RoutedEventArgs e) => UpdateCycleSettings();

    private void CycleSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_cycleTime is null) return;
        _cycleTime.Text = $"{(int)e.NewValue} min";
        UpdateCycleSettings();
    }

    private void UpdateCycleSettings() => UiBackgrounds.SetCycling(_cycleToggle.IsChecked == true, (int)_cycleSlider.Value);

    private void Backgrounds_Changed(object? sender, EventArgs e) => RefreshSelection();

    private void RefreshSelection()
    {
        _selectedSummary.Text = UiBackgrounds.IsCycling
            ? $"Selected: {UiBackgrounds.CurrentOption.Name} · cycling every {UiBackgrounds.CycleMinutes} minute(s)"
            : $"Selected: {UiBackgrounds.CurrentOption.Name} · fixed background";
        foreach (var (fileName, card) in _cards)
        {
            var selected = fileName.Equals(UiBackgrounds.CurrentFileName, StringComparison.OrdinalIgnoreCase);
            card.BorderBrush = Brush(selected ? "AccentBrush" : "BorderBrush", selected ? Brushes.DeepSkyBlue : new SolidColorBrush(Color.FromRgb(70, 78, 90)));
            card.BorderThickness = new Thickness(selected ? 2 : 1);
            if (card.Child is StackPanel stack && stack.Children.Count > 1 && stack.Children[1] is DockPanel row && row.Children.Count > 0 && row.Children[0] is TextBlock mark)
                mark.Visibility = selected ? Visibility.Visible : Visibility.Hidden;
        }
    }

    private static Brush Brush(string key, Brush fallback) => Application.Current.TryFindResource(key) as Brush ?? fallback;
}
