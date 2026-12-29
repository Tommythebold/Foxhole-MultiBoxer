using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using FoxholeMultiboxer.Models;
using FoxholeMultiboxer.Services;

namespace FoxholeMultiboxer;

internal sealed class FoxholeSettingsCopyDialog : Window
{
    private readonly ManagedWindowsAccountService _accounts;
    private readonly IReadOnlyList<GameAccount> _configuredAccounts;
    private readonly ComboBox _source = new() { MinWidth = 420 };
    private readonly StackPanel _targetList = new();
    private readonly TextBlock _sourcePath = new() { TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock _fileList = new() { TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock _targetHint = new() { TextWrapping = TextWrapping.Wrap };
    private readonly Button _copy = new() { Content = "Review and copy", MinWidth = 135, IsDefault = true };
    private readonly Button _cancel = new() { Content = "Cancel", MinWidth = 85, IsCancel = true, Margin = new Thickness(8, 0, 0, 0) };
    private readonly List<CheckBox> _targetChecks = [];

    public FoxholeSettingsSource? Source => _source.SelectedItem as FoxholeSettingsSource;
    public IReadOnlyList<GameAccount> Destinations => _targetChecks
        .Where(check => check.IsEnabled && check.IsChecked == true)
        .Select(check => (check.Tag as FoxholeSettingsTarget)?.Account)
        .Where(account => account is not null)
        .Cast<GameAccount>()
        .ToArray();

    public FoxholeSettingsCopyDialog(ManagedWindowsAccountService accounts, IReadOnlyList<GameAccount> configuredAccounts)
    {
        _accounts = accounts;
        _configuredAccounts = configuredAccounts;
        var sources = _accounts.GetFoxholeSettingsSources(configuredAccounts);
        if (sources.Count == 0) throw new InvalidOperationException("No readable Windows profile is available as a Foxhole settings source.");

        var workAreaHeight = SystemParameters.WorkArea.Height;
        Title = "Copy Foxhole settings to native accounts";
        Width = 720; Height = Math.Min(700, workAreaHeight * 0.9); MinHeight = Math.Min(520, workAreaHeight * 0.75); MaxHeight = workAreaHeight * 0.95;
        ResizeMode = ResizeMode.CanResize; WindowStartupLocation = WindowStartupLocation.CenterOwner;
        GlassWindowTheme.Apply(this);

        var root = new Grid { Margin = new Thickness(22) };
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var details = new StackPanel();
        details.Children.Add(new TextBlock { Text = "Seed native users with Foxhole settings", FontSize = 20, FontWeight = FontWeights.SemiBold });
        details.Children.Add(new TextBlock
        {
            Text = "Choose a source profile and the managed by Foxhole Multiboxer native accounts to receive its settings. Each destination receives the listed INI preferences and Steam-ID player saves. Each returning alt can load its own previous setup.",
            TextWrapping = TextWrapping.Wrap, Foreground = Muted(), Margin = new Thickness(0, 8, 0, 14)
        });
        details.Children.Add(new TextBlock { Text = "SOURCE WINDOWS ACCOUNT", FontSize = 10, Foreground = Muted() });
        _source.ItemsSource = sources;
        _source.DisplayMemberPath = nameof(FoxholeSettingsSource.Label);
        _source.SelectedIndex = 0;
        _source.Margin = new Thickness(0, 5, 0, 8);
        _source.SelectionChanged += (_, _) => RefreshSourceAndTargets();
        details.Children.Add(_source);
        _sourcePath.Margin = new Thickness(0, 0, 0, 10);
        _sourcePath.Foreground = Muted();
        details.Children.Add(_sourcePath);
        _fileList.Margin = new Thickness(0, 0, 0, 14);
        details.Children.Add(_fileList);
        details.Children.Add(new TextBlock { Text = "DESTINATION Foxhole Multiboxer-MANAGED NATIVE ACCOUNTS", FontSize = 10, Foreground = Muted() });
        _targetHint.Margin = new Thickness(0, 4, 0, 7);
        _targetHint.Foreground = Muted();
        details.Children.Add(_targetHint);
        _targetList.Margin = new Thickness(2, 0, 0, 12);
        details.Children.Add(_targetList);
        details.Children.Add(new TextBlock
        {
            Text = "Foxhole can stay open on the source account. Foxhole Multiboxer copies the source files as they exist during the copy, so changes Foxhole saves while copying may not be included. Close Foxhole on each destination account before copying. Steam can remain open, and Windows profiles do not need to be signed out. Foxhole Multiboxer checks destinations again before writing. Before overwriting a destination file, it saves the current version under its local SettingsBackups folder. Windows will request administrator approval to write into managed profiles. Launch Steam once for a new account to initialize its Windows profile first.",
            TextWrapping = TextWrapping.Wrap, Foreground = Muted(), Margin = new Thickness(0, 5, 0, 0)
        });
        var scroll = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Content = details };
        Grid.SetRow(scroll, 0); root.Children.Add(scroll);

        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 12, 0, 0) };
        _copy.Click += Copy_Click;
        buttons.Children.Add(_copy); buttons.Children.Add(_cancel);
        Grid.SetRow(buttons, 1); root.Children.Add(buttons);
        Content = root;
        RefreshSourceAndTargets();
    }

    private void RefreshSourceAndTargets()
    {
        _targetChecks.Clear();
        _targetList.Children.Clear();
        var source = Source;
        if (source is null)
        {
            _copy.IsEnabled = false;
            return;
        }

        IReadOnlyList<string> files = [];
        string? readError = null;
        try { files = _accounts.GetFoxholeSettingsFiles(source); }
        catch (Exception ex)
        {
            readError = ex.Message;
        }
        _sourcePath.Text = $"Profile: {source.ProfilePath}";
        if (files.Count > 0)
            _fileList.Text = "Files to copy:\n" + string.Join("\n", files.Select(name => "• " + name));
        else if (readError is not null)
            _fileList.Text = $"Source cannot be read: {readError}";
        else
            _fileList.Text = "No supported Foxhole settings were found in this profile yet. Launch Foxhole once with the source account, then try again.";

        var targets = _accounts.GetFoxholeSettingsTargets(_configuredAccounts, source);
        _targetHint.Text = targets.Count == 0
            ? "No other managed by Foxhole Multiboxer native Windows accounts are configured."
            : "Select the accounts you want. Only destination accounts need Foxhole closed. The source can stay open; changes saved during the copy may not be included. Steam can stay open; no sign-out is needed.";
        foreach (var target in targets)
        {
            var check = new CheckBox
            {
                Tag = target,
                IsEnabled = true,
                IsChecked = true,
                Margin = new Thickness(0, 3, 0, 3),
                Content = target.IsEligible
                    ? $"{target.Account.Label}  ({target.Account.WindowsUserName})" + (target.BlockReason is null ? "" : $" — {target.BlockReason}")
                    : $"{target.Account.Label}  ({target.Account.WindowsUserName}) — select to review: {target.BlockReason}"
            };
            check.Checked += (_, _) => UpdateCopyEnabled(files.Count > 0);
            check.Unchecked += (_, _) => UpdateCopyEnabled(files.Count > 0);
            _targetChecks.Add(check);
            _targetList.Children.Add(check);
        }
        UpdateCopyEnabled(files.Count > 0);
    }

    private void UpdateCopyEnabled(bool hasSourceFiles) =>
        _copy.IsEnabled = hasSourceFiles && _targetChecks.Any(check => check.IsEnabled && check.IsChecked == true);

    private void Copy_Click(object sender, RoutedEventArgs e)
    {
        if (Source is not { } source || Destinations.Count == 0) return;
        var selectedTargets = _targetChecks
            .Where(check => check.IsChecked == true)
            .Select(check => check.Tag as FoxholeSettingsTarget)
            .Where(target => target is not null)
            .Cast<FoxholeSettingsTarget>()
            .ToArray();
        var blockedTargets = selectedTargets.Where(target => !target.IsEligible
            || target.BlockReason?.StartsWith("Foxhole is open", StringComparison.Ordinal) == true).ToArray();
        if (blockedTargets.Length > 0)
        {
            var reasons = new List<string>();
            reasons.AddRange(blockedTargets.Select(target =>
                $"• {target.Account.Label} ({target.Account.WindowsUserName}): {target.BlockReason ?? "This account is not ready for copying."}"));
            MessageBox.Show(this,
                "Fix the items below, then click Review and copy again. Steam may stay open; signing out is not required.\n\n" + string.Join("\n", reasons),
                "Settings copy needs attention", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        var files = _accounts.GetFoxholeSettingsFiles(source);
        var targetDetails = _targetChecks
            .Where(check => check.IsEnabled && check.IsChecked == true)
            .Select(check => check.Tag as FoxholeSettingsTarget)
            .Where(target => target is not null)
            .Cast<FoxholeSettingsTarget>()
            .Select(target => $"• {target.Account.Label} ({target.Account.WindowsUserName})\n  {Path.Combine(target.ProfilePath!, "AppData", "Local", "Foxhole", "Saved")}");
        var summary = $"Source: {source.Label}\n{source.ProfilePath}\n\nFiles:\n{string.Join("\n", files.Select(name => "• " + name))}\n\nDestinations:\n{string.Join("\n", targetDetails)}\n\nExisting matching settings files at each destination will be backed up, then replaced. Continue?";
        if (MessageBox.Show(this, summary, "Review Foxhole settings copy", MessageBoxButton.YesNo, MessageBoxImage.Question) == MessageBoxResult.Yes)
            DialogResult = true;
    }

    private static Brush Muted() => new SolidColorBrush(Color.FromRgb(160, 169, 183));
}
