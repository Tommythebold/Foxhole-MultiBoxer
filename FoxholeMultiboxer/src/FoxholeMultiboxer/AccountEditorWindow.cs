using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using FoxholeMultiboxer.Models;

namespace FoxholeMultiboxer;

internal sealed class AccountEditorWindow : Window
{
    private readonly IReadOnlyList<GameAccount> _existingAccounts;
    private readonly TextBox _name = new();
    private readonly TextBox _display = new();
    private readonly TextBox _username = new();
    private readonly TextBox _arguments = new();
    private readonly CheckBox _main = new() { Content = "This is my Main Steam account", Margin = new Thickness(0, 4, 0, 10) };
    private readonly CheckBox _useDisplay = new() { Content = "Use display name in the account list" };

    public GameAccount Result { get; }

    public AccountEditorWindow(GameAccount source, IEnumerable<GameAccount>? existingAccounts = null)
    {
        _existingAccounts = existingAccounts?.Where(account => account.Id != source.Id).ToArray() ?? [];
        Title = "Edit account";
        Width = 560;
        Height = 475;
        ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        GlassWindowTheme.Apply(this);

        Result = new GameAccount
        {
            Id = source.Id,
            Name = source.Name,
            DisplayName = source.DisplayName,
            UseDisplayName = source.UseDisplayName,
            SteamUserName = source.SteamUserName,
            WindowsUserName = source.WindowsUserName,
            WindowsDomain = source.WindowsDomain,
            WindowsUserSid = source.WindowsUserSid,
            ManagedWindowsAccount = source.ManagedWindowsAccount,
            SteamArguments = source.SteamArguments,
            Backend = source.Backend,
            Selected = source.Selected,
            IsMain = source.IsMain
        };
        _name.Text = Result.Name;
        _display.Text = Result.DisplayName;
        _username.Text = Result.SteamUserName;
        _arguments.Text = Result.SteamArguments;
        _main.IsChecked = Result.IsMain;
        _main.Visibility = Result.Backend == LaunchBackend.DesktopWindowsUser ? Visibility.Collapsed : Visibility.Visible;
        _useDisplay.IsChecked = Result.UseDisplayName;

        var root = new Grid { Margin = new Thickness(20) };
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        var heading = new TextBlock { Text = Title, FontSize = 21, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 16) };
        Grid.SetRow(heading, 0);
        root.Children.Add(heading);

        var form = new Grid();
        form.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(155) });
        form.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        for (var i = 0; i < 7; i++) form.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        AddField(form, 0, "Account name", _name);
        AddField(form, 1, "Display name", _display);
        AddField(form, 2, "Steam username", _username);
        AddField(form, 3, "Steam arguments", _arguments);
        Grid.SetRow(_useDisplay, 4); Grid.SetColumn(_useDisplay, 1); form.Children.Add(_useDisplay);
        _main.Margin = new Thickness(0, 8, 0, 0);
        Grid.SetRow(_main, 5); Grid.SetColumn(_main, 1); form.Children.Add(_main);
        var note = new TextBlock
        {
            Text = Result.Backend == LaunchBackend.DesktopWindowsUser
                ? "This is the normal Steam and Foxhole installation for the Windows desktop running Foxhole Multiboxer."
                : "This account uses a native Windows user managed by Foxhole Multiboxer. Its Windows sign-in is managed automatically.",
            Foreground = new SolidColorBrush(Color.FromRgb(160, 169, 183)), TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 12, 0, 0)
        };
        Grid.SetRow(note, 6); Grid.SetColumn(note, 1); form.Children.Add(note);
        Grid.SetRow(form, 1); root.Children.Add(form);

        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 18, 0, 0) };
        var save = new Button { Content = "Save", MinWidth = 82, IsDefault = true, Margin = new Thickness(0, 0, 8, 0) };
        var cancel = new Button { Content = "Cancel", MinWidth = 82, IsCancel = true, Margin = new Thickness(0) };
        save.Click += (_, _) => SaveAndClose();
        buttons.Children.Add(save); buttons.Children.Add(cancel);
        Grid.SetRow(buttons, 2); root.Children.Add(buttons);
        Content = root;
    }

    private static void AddField(Grid grid, int row, string label, Control control)
    {
        var labelText = new TextBlock { Text = label, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 7, 12, 7), Foreground = new SolidColorBrush(Color.FromRgb(190, 198, 210)) };
        Grid.SetRow(labelText, row); Grid.SetColumn(labelText, 0); grid.Children.Add(labelText);
        control.Margin = new Thickness(0, 4, 0, 4);
        Grid.SetRow(control, row); Grid.SetColumn(control, 1); grid.Children.Add(control);
    }

    private void SaveAndClose()
    {
        if (string.IsNullOrWhiteSpace(_name.Text))
        {
            MessageBox.Show(this, "Enter an account name.", Title, MessageBoxButton.OK, MessageBoxImage.Warning);
            _name.Focus(); return;
        }
        var candidateName = _name.Text.Trim();
        if (_existingAccounts.Any(account => account.Name.Equals(candidateName, StringComparison.OrdinalIgnoreCase)))
        {
            MessageBox.Show(this, "Account names must be unique.", Title, MessageBoxButton.OK, MessageBoxImage.Warning);
            _name.Focus(); return;
        }
        if (System.Text.RegularExpressions.Regex.IsMatch(_arguments.Text, @"(?i)(?:^|\s)-login\s+(?:""[^""]*""|\S+)\s+(?:""[^""]*""|\S+)"))
        {
            MessageBox.Show(this, "Do not put a Steam password in launch arguments. Authenticate through Steam so credentials stay out of Foxhole Multiboxer configuration and process command lines.", Title, MessageBoxButton.OK, MessageBoxImage.Warning);
            _arguments.Focus(); return;
        }
        Result.Name = candidateName;
        Result.DisplayName = _display.Text.Trim();
        Result.UseDisplayName = _useDisplay.IsChecked == true;
        Result.SteamUserName = _username.Text.Trim();
        Result.SteamArguments = _arguments.Text.Trim();
        Result.IsMain = _main.IsChecked == true;
        DialogResult = true;
    }
}
