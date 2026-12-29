using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using FoxholeMultiboxer.Models;

namespace FoxholeMultiboxer;

internal sealed class WorkflowEditorWindow : Window
{
    private readonly TextBox _name = new();
    private readonly List<(GameAccount Account, CheckBox Check)> _accountChecks = [];
    private readonly CheckBox _closeFoxhole = new() { Content = "Request graceful close for selected, identified Foxhole clients" };
    private readonly CheckBox _closeSteam = new() { Content = "Request graceful close for selected, identified Steam clients" };
    private readonly CheckBox _steam = new() { Content = "Launch Steam for selected accounts" };
    private readonly CheckBox _foxhole = new() { Content = "Launch Foxhole one account at a time" };
    private readonly CheckBox _keepOnline = new() { Content = "Keep clients online by rotating accounts when a window closes" };
    private readonly ComboBox _maxOnline = new() { Width = 110, Margin = new Thickness(24, 3, 2, 8) };

    public WorkflowPreset Result { get; private set; }

    public WorkflowEditorWindow(WorkflowPreset? source, IReadOnlyList<GameAccount> accounts)
    {
        Title = source is null ? "Create workflow" : "Edit workflow";
        Width = 620; Height = 740; MinHeight = 560; MinWidth = 520;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        GlassWindowTheme.Apply(this);
        Result = Clone(source) ?? new WorkflowPreset
        {
            AccountIds = accounts.Where(a => a.Selected).Select(a => a.Id).ToList()
        };
        _name.Text = Result.Name;
        _closeFoxhole.IsChecked = Result.CloseFoxhole;
        _closeSteam.IsChecked = Result.CloseSteam;
        _steam.IsChecked = Result.LaunchSteam;
        _foxhole.IsChecked = Result.LaunchFoxhole;
        _keepOnline.IsChecked = Result.KeepOnline;
        foreach (var count in Enumerable.Range(1, 10)) _maxOnline.Items.Add(count);
        _maxOnline.SelectedItem = Math.Clamp(Result.MaxOnline, 1, 10);

        var root = new Grid { Margin = new Thickness(20) };
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        var heading = new TextBlock { Text = Title, FontSize = 21, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 12) };
        Grid.SetRow(heading, 0); root.Children.Add(heading);
        _name.Margin = new Thickness(0, 0, 0, 12);
        Grid.SetRow(_name, 1); root.Children.Add(_name);

        var body = new StackPanel();
        body.Children.Add(new TextBlock { Text = "ACCOUNTS IN THIS WORKFLOW", Foreground = new SolidColorBrush(Color.FromRgb(160, 169, 183)), FontSize = 11, Margin = new Thickness(0, 0, 0, 6) });
        var accountList = new StackPanel();
        foreach (var account in accounts)
        {
            var check = new CheckBox { Content = $"{account.Label}  ·  {account.BackendLabel}", IsChecked = Result.AccountIds.Contains(account.Id), Margin = new Thickness(2, 4, 2, 4), Tag = account.Id };
            accountList.Children.Add(check);
            _accountChecks.Add((account, check));
        }
        if (accounts.Count == 0)
            accountList.Children.Add(new TextBlock { Text = "Add an account before saving a workflow.", Foreground = new SolidColorBrush(Color.FromRgb(220, 175, 105)), Margin = new Thickness(2, 6, 2, 6) });
        var scroll = new ScrollViewer { Content = accountList, MaxHeight = 180, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Margin = new Thickness(0, 0, 0, 12) };
        body.Children.Add(scroll);
        body.Children.Add(new TextBlock { Text = "OPERATIONS", Foreground = new SolidColorBrush(Color.FromRgb(160, 169, 183)), FontSize = 11, Margin = new Thickness(0, 0, 0, 6) });
        foreach (var operation in new[] { _closeFoxhole, _closeSteam, _steam, _foxhole, _keepOnline })
        {
            operation.Margin = new Thickness(2, 5, 2, 5);
            body.Children.Add(operation);
        }
        var concurrency = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(2, 0, 2, 5) };
        concurrency.Children.Add(new TextBlock { Text = "Maximum clients online", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 0) });
        concurrency.Children.Add(_maxOnline);
        body.Children.Add(concurrency);
        body.Children.Add(new TextBlock { Text = "Review window targets before closing. Steam may stay in the tray. When launching both, Foxhole Multiboxer waits for Steam to start, then allows two minutes for each new Foxhole window.", Foreground = new SolidColorBrush(Color.FromRgb(160, 169, 183)), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(2, 12, 2, 4) });
        Grid.SetRow(body, 2); root.Children.Add(body);

        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 14, 0, 0) };
        var save = new Button { Content = "Save", MinWidth = 84, IsDefault = true, Margin = new Thickness(0, 0, 8, 0) };
        var cancel = new Button { Content = "Cancel", MinWidth = 84, IsCancel = true, Margin = new Thickness(0) };
        save.Click += (_, _) => SaveAndClose(); buttons.Children.Add(save); buttons.Children.Add(cancel);
        Grid.SetRow(buttons, 3); root.Children.Add(buttons);
        Content = root;
    }

    private void SaveAndClose()
    {
        var name = _name.Text.Trim();
        if (name.Length is < 1 or > 64)
        {
            MessageBox.Show(this, "Enter a workflow name between 1 and 64 characters.", "Workflow", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        var closeFoxhole = _closeFoxhole.IsChecked == true;
        var closeSteam = _closeSteam.IsChecked == true;
        var steam = _steam.IsChecked == true;
        var foxhole = _foxhole.IsChecked == true;
        var keepOnline = _keepOnline.IsChecked == true;
        if (closeSteam && steam)
        {
            MessageBox.Show(this, "Close Steam and launch Steam must be separate workflow runs because Foxhole Multiboxer cannot verify the old Steam process has fully exited.", "Workflow order", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        if (closeFoxhole && foxhole)
        {
            MessageBox.Show(this, "Close Foxhole and launch Foxhole must be separate workflow runs because Foxhole Multiboxer cannot verify complete client shutdown.", "Workflow order", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        if (keepOnline && (closeFoxhole || closeSteam || steam || foxhole))
        {
            MessageBox.Show(this, "Keep-online rotation runs by itself. Clear the other operations.", "Workflow order", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        if (_accountChecks.All(item => item.Check.IsChecked != true))
        {
            MessageBox.Show(this, "Include at least one account.", "Workflow", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        Result.Name = name;
        Result.AccountIds = _accountChecks.Where(item => item.Check.IsChecked == true).Select(item => item.Account.Id).ToList();
        Result.CloseFoxhole = closeFoxhole; Result.CloseSteam = closeSteam;
        Result.LaunchSteam = steam; Result.LaunchFoxhole = foxhole; Result.KeepOnline = keepOnline;
        Result.MaxOnline = Math.Clamp(_maxOnline.SelectedItem is int count ? count : 1, 1, 10);
        DialogResult = true;
    }

    internal static WorkflowPreset Clone(WorkflowPreset? item) => item is null ? null! : new WorkflowPreset
    {
        Id = item.Id, Name = item.Name, AccountIds = [.. item.AccountIds],
        LaunchSteam = item.LaunchSteam, LaunchFoxhole = item.LaunchFoxhole,
        CloseFoxhole = item.CloseFoxhole, CloseSteam = item.CloseSteam, KeepOnline = item.KeepOnline, MaxOnline = item.MaxOnline
    };
}
