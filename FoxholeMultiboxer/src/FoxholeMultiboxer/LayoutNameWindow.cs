using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace FoxholeMultiboxer;

internal sealed class LayoutNameWindow : Window
{
    private readonly TextBox _name = new() { MinWidth = 260 };
    public string LayoutName => _name.Text.Trim();

    public LayoutNameWindow()
    {
        Title = "Save window layout"; Width = 380; Height = 206; ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        GlassWindowTheme.Apply(this);
        var root = new StackPanel { Margin = new Thickness(18) };
        root.Children.Add(new TextBlock { Text = "Name", Margin = new Thickness(0, 0, 0, 6) });
        root.Children.Add(_name);
        Loaded += (_, _) => _name.Focus();
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 16, 0, 0) };
        var save = new Button { Content = "Save", IsDefault = true };
        var cancel = new Button { Content = "Cancel", IsCancel = true, Margin = new Thickness(8, 0, 0, 0) };
        save.Click += (_, _) =>
        {
            if (LayoutName.Length == 0) { MessageBox.Show(this, "Enter a layout name.", Title, MessageBoxButton.OK, MessageBoxImage.Warning); return; }
            DialogResult = true;
        };
        buttons.Children.Add(save); buttons.Children.Add(cancel); root.Children.Add(buttons); Content = root;
    }
}
