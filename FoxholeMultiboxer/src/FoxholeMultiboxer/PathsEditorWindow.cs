using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using FoxholeMultiboxer.Models;

namespace FoxholeMultiboxer;

internal sealed class PathsEditorWindow : Window
{
    private readonly TextBox _steam = new();
    private readonly TextBox _foxhole = new();
    public string SteamPath => _steam.Text.Trim();
    public string FoxholePath => _foxhole.Text.Trim();

    public PathsEditorWindow(AppConfiguration config)
    {
        Title = "Launch paths"; Width = 880; Height = 250; ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        GlassWindowTheme.Apply(this);
        _steam.Text = config.SteamPath; _foxhole.Text = config.FoxholePath;
        var root = new Grid { Margin = new Thickness(18) };
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        var title = new TextBlock { Text = "Launch paths", FontSize = 20, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 12) };
        Grid.SetRow(title, 0); root.Children.Add(title);
        var form = new Grid(); form.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(170) }); form.ColumnDefinitions.Add(new ColumnDefinition());
        for (var i = 0; i < 2; i++) form.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        AddField(form, 0, "Steam.exe", _steam); AddField(form, 1, "Foxhole executable", _foxhole);
        Grid.SetRow(form, 1); root.Children.Add(form);
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 12, 0, 0) };
        var save = new Button { Content = "Save paths", MinWidth = 100, IsDefault = true }; var cancel = new Button { Content = "Cancel", MinWidth = 84, IsCancel = true, Margin = new Thickness(8, 0, 0, 0) };
        save.Click += (_, _) => { if (Validate()) DialogResult = true; }; buttons.Children.Add(save); buttons.Children.Add(cancel);
        Grid.SetRow(buttons, 2); root.Children.Add(buttons); Content = root;
    }

    private bool Validate()
    {
        if (SteamPath.Length == 0 || FoxholePath.Length == 0)
        {
            MessageBox.Show(this, "Each executable path must contain a value.", Title, MessageBoxButton.OK, MessageBoxImage.Warning); return false;
        }
        if (!System.IO.Path.GetFileName(FoxholePath).Equals("War-Win64-Shipping.exe", StringComparison.OrdinalIgnoreCase))
        {
            MessageBox.Show(this, "Foxhole path must point to War\\Binaries\\Win64\\War-Win64-Shipping.exe.", Title, MessageBoxButton.OK, MessageBoxImage.Warning); return false;
        }
        return true;
    }

    private static void AddField(Grid grid, int row, string label, TextBox input)
    {
        var labelBlock = new TextBlock { Text = label, VerticalAlignment = VerticalAlignment.Center, Foreground = new SolidColorBrush(Color.FromRgb(190, 198, 210)), Margin = new Thickness(0, 7, 10, 7) };
        Grid.SetRow(labelBlock, row); Grid.SetColumn(labelBlock, 0); grid.Children.Add(labelBlock);
        input.Margin = new Thickness(0, 4, 0, 4); Grid.SetRow(input, row); Grid.SetColumn(input, 1); grid.Children.Add(input);
    }
}
