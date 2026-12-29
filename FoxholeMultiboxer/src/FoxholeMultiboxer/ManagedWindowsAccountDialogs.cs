using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using FoxholeMultiboxer.Services;

namespace FoxholeMultiboxer;

internal sealed class ManagedWindowsAccountDialog : Window
{
    private readonly TextBox _accountName = new() { MinWidth = 270 };
    public string AccountName => _accountName.Text.Trim();

    public ManagedWindowsAccountDialog(string generatedUserName, IEnumerable<string> existingNames)
    {
        Title = "Create native Windows account";
        var workAreaHeight = SystemParameters.WorkArea.Height;
        Width = 500; Height = Math.Min(420, workAreaHeight * 0.85); MinHeight = Math.Min(300, workAreaHeight * 0.7); MaxHeight = workAreaHeight * 0.92;
        ResizeMode = ResizeMode.NoResize; WindowStartupLocation = WindowStartupLocation.CenterOwner;
        GlassWindowTheme.Apply(this);
        var root = new Grid { Margin = new Thickness(22) };
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        var form = new StackPanel();
        form.Children.Add(new TextBlock { Text = "Create a managed by Foxhole Multiboxer local user", FontSize = 20, FontWeight = FontWeights.SemiBold });
        form.Children.Add(new TextBlock { Text = "Foxhole Multiboxer creates a standard Windows user just for this game account. It generates a random password, stores it securely for your Windows profile, and records the SID and ownership marker. Windows will ask for administrator approval.", TextWrapping = TextWrapping.Wrap, Foreground = Muted(), Margin = new Thickness(0, 8, 0, 16) });
        form.Children.Add(new TextBlock { Text = "ACCOUNT NAME", FontSize = 10, Foreground = Muted() });
        _accountName.Text = $"Native Account {existingNames.Count() + 1}";
        _accountName.Margin = new Thickness(0, 5, 0, 12); form.Children.Add(_accountName);
        form.Children.Add(new TextBlock { Text = "GENERATED WINDOWS USER", FontSize = 10, Foreground = Muted() });
        form.Children.Add(new TextBlock { Text = $"{Environment.MachineName}\\{generatedUserName}", Margin = new Thickness(0, 5, 0, 13) });
        form.Children.Add(new TextBlock { Text = "This creates a local standard user only. It does not modify or remove your Windows account or any pre-existing user.", TextWrapping = TextWrapping.Wrap, Foreground = Muted() });
        var formScroll = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Content = form };
        Grid.SetRow(formScroll, 0); root.Children.Add(formScroll);
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 12, 0, 0) };
        var create = new Button { Content = "Create managed user", MinWidth = 140, IsDefault = true };
        var cancel = new Button { Content = "Cancel", MinWidth = 85, IsCancel = true, Margin = new Thickness(8, 0, 0, 0) };
        create.Click += (_, _) =>
        {
            if (string.IsNullOrWhiteSpace(AccountName) || existingNames.Any(n => n.Equals(AccountName, StringComparison.OrdinalIgnoreCase)))
            { MessageBox.Show(this, "Enter a unique account name.", Title, MessageBoxButton.OK, MessageBoxImage.Warning); _accountName.Focus(); return; }
            DialogResult = true;
        };
        buttons.Children.Add(create); buttons.Children.Add(cancel);
        Grid.SetRow(buttons, 1); root.Children.Add(buttons);
        Content = root;
    }

    private static Brush Muted() => new SolidColorBrush(Color.FromRgb(160, 169, 183));
}

internal sealed class ManagedWindowsAccountRemovalDialog : Window
{
    private readonly TextBox _confirmation = new() { MinWidth = 250 };
    private readonly Button _remove = new() { Content = "Remove Windows user and profile", MinWidth = 225, IsEnabled = false };
    private readonly string _expected;

    public ManagedWindowsAccountRemovalDialog(string accountName, ManagedAccountRemovalPlan plan)
    {
        _expected = plan.UserName;
        var workAreaHeight = SystemParameters.WorkArea.Height;
        Title = "Review Windows account removal"; Width = 640; Height = Math.Min(600, workAreaHeight * 0.9); MinHeight = Math.Min(430, workAreaHeight * 0.7); MaxHeight = workAreaHeight * 0.95;
        ResizeMode = ResizeMode.CanResize; WindowStartupLocation = WindowStartupLocation.CenterOwner;
        GlassWindowTheme.Apply(this);
        var root = new Grid { Margin = new Thickness(22) };
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        var details = new StackPanel();
        details.Children.Add(new TextBlock { Text = "Review everything Foxhole Multiboxer will remove", FontSize = 20, FontWeight = FontWeights.SemiBold });
        var removalText = plan.AccountExists
            ? "The Windows account and its local profile will be deleted. Profile data can include Steam sign-in state, game settings, caches and saves. The shared Steam/Foxhole installation is not deleted."
            : plan.ProfilePath is null
                ? "This Windows user is already absent and has no registered profile. Continuing will remove only this Foxhole Multiboxer account record and its saved credential."
                : "This Windows user is already absent. Continuing will delete the exact Foxhole Multiboxer-recorded profile folder shown below, then remove this Foxhole Multiboxer account record and its saved credential.";
        details.Children.Add(new TextBlock { Text = removalText, TextWrapping = TextWrapping.Wrap, Foreground = Muted(), Margin = new Thickness(0, 8, 0, 14) });
        AddDetail(details, "Foxhole Multiboxer account", accountName);
        AddDetail(details, "Windows user", plan.AccountExists ? $"{Environment.MachineName}\\{plan.UserName}" : $"{Environment.MachineName}\\{plan.UserName} (not present)");
        AddDetail(details, "Security identifier", plan.Sid);
        AddDetail(details, "Profile folder", plan.ProfilePath ?? "No local profile has been created yet.");
        AddDetail(details, "Estimated profile data", plan.ProfilePath is null ? "0 bytes" : FormatBytes(plan.ProfileBytes));
        AddDetail(details, "Processes", plan.RunningProcesses.Count == 0 ? "None detected" : string.Join(", ", plan.RunningProcesses));
        if (plan.BlockReason is not null)
            details.Children.Add(new TextBlock { Text = plan.BlockReason, Foreground = Brushes.Orange, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 10, 0, 8) });
        details.Children.Add(new TextBlock { Text = $"To enable removal, type the exact Windows username: {plan.UserName}", Foreground = Muted(), Margin = new Thickness(0, 7, 0, 2) });
        var detailsScroll = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Content = details };
        Grid.SetRow(detailsScroll, 0); root.Children.Add(detailsScroll);
        _confirmation.TextChanged += (_, _) => _remove.IsEnabled = plan.IsOwned && plan.BlockReason is null && _confirmation.Text.Equals(_expected, StringComparison.Ordinal);
        _confirmation.Margin = new Thickness(0, 4, 0, 14); details.Children.Add(_confirmation);
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        _remove.IsDefault = false;
        _remove.Click += (_, _) => DialogResult = true;
        var cancel = new Button { Content = "Cancel", MinWidth = 85, IsCancel = true, Margin = new Thickness(8, 0, 0, 0) };
        buttons.Children.Add(_remove); buttons.Children.Add(cancel);
        Grid.SetRow(buttons, 1); root.Children.Add(buttons);
        Content = root;
    }

    private static void AddDetail(Panel panel, string label, string value)
    {
        panel.Children.Add(new TextBlock { Text = label.ToUpperInvariant(), FontSize = 10, Foreground = Muted(), Margin = new Thickness(0, 6, 0, 0) });
        panel.Children.Add(new TextBlock { Text = value, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 2, 0, 0) });
    }
    private static Brush Muted() => new SolidColorBrush(Color.FromRgb(160, 169, 183));
    private static string FormatBytes(long bytes)
    {
        string[] units = ["bytes", "KB", "MB", "GB", "TB"];
        double size = Math.Max(0, bytes); var unit = 0;
        while (size >= 1024 && unit < units.Length - 1) { size /= 1024; unit++; }
        return unit == 0 ? $"{size:0} {units[unit]}" : $"{size:0.0} {units[unit]}";
    }
}
