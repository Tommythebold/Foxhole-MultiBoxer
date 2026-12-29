using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace FoxholeMultiboxer;

internal sealed class SelectionPickerWindow<T> : Window where T : class
{
    private readonly ListBox _items = new() { Margin = new Thickness(0, 10, 0, 14), MinHeight = 180 };
    public T? Result { get; private set; }

    public SelectionPickerWindow(string title, string prompt, IEnumerable<T> choices, Func<T, string> label)
    {
        Title = title;
        Width = 480;
        Height = 420;
        MinWidth = 360;
        MinHeight = 300;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ResizeMode = ResizeMode.CanResize;
        GlassWindowTheme.Apply(this);
        var root = new Grid { Margin = new Thickness(18) };
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        var footer = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        var choose = new Button { Content = "Choose", IsDefault = true, MinWidth = 90 };
        var cancel = new Button { Content = "Cancel", IsCancel = true, MinWidth = 90, Margin = new Thickness(8, 0, 0, 0) };
        choose.Click += (_, _) =>
        {
            if (_items.SelectedItem is not ListBoxItem { Tag: T item })
            {
                MessageBox.Show(this, "Select an item first.", Title, MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }
            Result = item;
            DialogResult = true;
        };
        footer.Children.Add(choose);
        footer.Children.Add(cancel);
        var promptText = new TextBlock { Text = prompt, TextWrapping = TextWrapping.Wrap, Foreground = new SolidColorBrush(Color.FromRgb(190, 198, 210)) };
        Grid.SetRow(promptText, 0);
        Grid.SetRow(_items, 1);
        Grid.SetRow(footer, 2);
        root.Children.Add(promptText);
        root.Children.Add(_items);
        root.Children.Add(footer);
        _items.ItemsSource = choices.Select(item => new ListBoxItem { Content = label(item), Tag = item, Padding = new Thickness(7, 5, 7, 5) }).ToArray();
        _items.SelectedIndex = _items.Items.Count > 0 ? 0 : -1;
        Content = root;
    }
}
