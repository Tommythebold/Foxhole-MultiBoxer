using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;
using FoxholeMultiboxer.Models;

namespace FoxholeMultiboxer;

internal sealed class WorkflowEditorWindow : Window
{
    private readonly TextBox _name = new();
    private readonly ComboBox _start = new() { MinWidth = 210 };
    private readonly ComboBox _end = new() { MinWidth = 210 };
    private readonly CheckBox _closeFoxhole = new() { Content = "Close identified Foxhole windows before starting" };
    private readonly CheckBox _closeSteam = new() { Content = "Close Steam before starting (review required)" };
    private readonly CheckBox _steam = new() { Content = "Launch Steam for each account" };
    private readonly CheckBox _foxhole = new() { Content = "Launch Foxhole for each account" };
    private readonly CheckBox _keepOnline = new() { Content = "Keep Foxhole online by rotating accounts" };
    private readonly CheckBox _sequential = new() { Content = "Launch Foxhole sequentially (off = all selected accounts together)" };
    private readonly CheckBox _closePassedSteam = new() { Content = "Exit Steam after that account's Foxhole closes" };
    private readonly CheckBox _repeat = new() { Content = "Repeat from the start account after reaching the end" };
    private readonly ComboBox _maxOnline = new() { Width = 96 };
    private readonly TextBlock _rangeSummary = new() { TextWrapping = TextWrapping.Wrap };
    private readonly IReadOnlyList<GameAccount> _accounts;

    public WorkflowPreset Result { get; private set; }

    public WorkflowEditorWindow(WorkflowPreset? source, IReadOnlyList<GameAccount> accounts)
    {
        _accounts = accounts;
        Title = source is null ? "Create workflow" : "Edit workflow";
        Width = 720; Height = 700; MinHeight = 600; MinWidth = 640;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        GlassWindowTheme.Apply(this);
        Result = Clone(source) ?? new WorkflowPreset();
        _name.Text = Result.Name;
        _closeFoxhole.IsChecked = Result.CloseFoxhole;
        _closeSteam.IsChecked = Result.CloseSteam;
        _steam.IsChecked = Result.LaunchSteam;
        _foxhole.IsChecked = Result.LaunchFoxhole;
        _keepOnline.IsChecked = Result.KeepOnline;
        _sequential.IsChecked = Result.SequentialLaunch || Result.RepeatSequence || Result.ClosePassedSteam;
        _closePassedSteam.IsChecked = Result.ClosePassedSteam;
        _repeat.IsChecked = Result.RepeatSequence;
        foreach (var count in Enumerable.Range(1, 10)) _maxOnline.Items.Add(count);
        _maxOnline.SelectedItem = Math.Clamp(Result.MaxOnline, 1, 10);
        _start.ItemsSource = accounts;
        _end.ItemsSource = accounts;
        _start.ItemTemplate = AccountTemplate();
        _end.ItemTemplate = AccountTemplate();
        var oldAccounts = accounts.Where(account => Result.AccountIds.Contains(account.Id)).ToArray();
        var startId = Result.StartAccountId ?? oldAccounts.FirstOrDefault()?.Id ?? accounts.FirstOrDefault()?.Id;
        var endId = Result.EndAccountId ?? oldAccounts.LastOrDefault()?.Id ?? accounts.LastOrDefault()?.Id;
        _start.SelectedItem = accounts.FirstOrDefault(account => account.Id == startId);
        _end.SelectedItem = accounts.FirstOrDefault(account => account.Id == endId);
        _start.SelectionChanged += (_, _) => RefreshRangeSummary();
        _end.SelectionChanged += (_, _) => RefreshRangeSummary();
        _repeat.Checked += (_, _) => RefreshRangeSummary();
        _repeat.Unchecked += (_, _) => RefreshRangeSummary();
        _sequential.Checked += (_, _) => UpdateSequentialSettings();
        _sequential.Unchecked += (_, _) => UpdateSequentialSettings();

        var root = new Grid { Margin = new Thickness(24) };
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        var heading = new StackPanel { Margin = new Thickness(0, 0, 0, 16) };
        heading.Children.Add(new TextBlock { Text = Title, FontSize = 23, FontWeight = FontWeights.SemiBold });
        heading.Children.Add(new TextBlock { Text = "Choose an account range and the steps to run in order. The workflow stops on the first failed readiness check.", Foreground = MutedBrush, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 5, 0, 0) });
        Grid.SetRow(heading, 0); root.Children.Add(heading);

        var body = new StackPanel();
        body.Children.Add(SectionLabel("WORKFLOW NAME"));
        _name.Margin = new Thickness(0, 0, 0, 14);
        body.Children.Add(_name);

        var rangeCard = Card();
        rangeCard.Children.Add(SectionLabel("ACCOUNT RANGE"));
        var rangeGrid = new Grid { Margin = new Thickness(0, 0, 0, 8) };
        rangeGrid.ColumnDefinitions.Add(new ColumnDefinition()); rangeGrid.ColumnDefinitions.Add(new ColumnDefinition());
        var startPanel = LabeledControl("Start with", _start);
        var endPanel = LabeledControl("End with", _end);
        Grid.SetColumn(endPanel, 1); rangeGrid.Children.Add(startPanel); rangeGrid.Children.Add(endPanel);
        rangeCard.Children.Add(rangeGrid);
        _rangeSummary.Foreground = MutedBrush;
        _rangeSummary.Margin = new Thickness(0, 2, 0, 6);
        rangeCard.Children.Add(_rangeSummary);
        _repeat.Margin = new Thickness(0, 4, 0, 2);
        _repeat.ToolTip = "After the end account completes, start another cycle at the start account. Cancel the workflow to stop it.";
        rangeCard.Children.Add(_repeat);
        body.Children.Add(WrapCard(rangeCard));

        var actionCard = Card();
        actionCard.Margin = new Thickness(0, 0, 0, 12);
        actionCard.Children.Add(SectionLabel("WORKFLOW STEPS"));
        foreach (var operation in new[] { _closeFoxhole, _closeSteam, _steam, _foxhole })
        {
            operation.Margin = new Thickness(2, 4, 2, 4);
            actionCard.Children.Add(operation);
        }
        _sequential.ToolTip = "When enabled, launch Foxhole accounts in order and keep at most the chosen number open. When disabled, launch all selected Foxhole accounts concurrently.";
        _sequential.Margin = new Thickness(22, 5, 2, 4);
        actionCard.Children.Add(_sequential);
        _keepOnline.Margin = new Thickness(2, 4, 2, 4);
        actionCard.Children.Add(_keepOnline);
        body.Children.Add(WrapCard(actionCard));

        var runCard = Card();
        runCard.Children.Add(SectionLabel("SEQUENTIAL SETTINGS"));
        var settings = new Grid();
        settings.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        settings.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        settings.Children.Add(new TextBlock { Text = "Maximum Foxhole clients open at once", VerticalAlignment = VerticalAlignment.Center });
        Grid.SetColumn(_maxOnline, 1); settings.Children.Add(_maxOnline);
        runCard.Children.Add(settings);
        _closePassedSteam.Margin = new Thickness(0, 8, 0, 0);
        _closePassedSteam.ToolTip = "When a tracked Foxhole window closes, exit that account's Steam before continuing the sequence.";
        runCard.Children.Add(_closePassedSteam);
        runCard.Children.Add(new TextBlock
        {
            Text = "Steam launches are checked for an account-owned process and Steam's unresponsive webhelper dialog before Foxhole starts. Foxhole completion is confirmed by detecting its window. Login success cannot be confirmed automatically.",
            Foreground = MutedBrush, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 10, 0, 0)
        });
        UpdateSequentialSettings();
        body.Children.Add(WrapCard(runCard));
        if (accounts.Count == 0) body.Children.Add(new TextBlock { Text = "Add an account before creating a workflow.", Foreground = new SolidColorBrush(Color.FromRgb(220, 175, 105)), Margin = new Thickness(2, 8, 2, 0) });

        var scroll = new ScrollViewer { Content = body, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        Grid.SetRow(scroll, 1); root.Children.Add(scroll);
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 14, 0, 0) };
        var save = new Button { Content = "Save workflow", MinWidth = 112, IsDefault = true, Margin = new Thickness(0, 0, 8, 0) };
        var cancel = new Button { Content = "Cancel", MinWidth = 84, IsCancel = true };
        save.Click += (_, _) => SaveAndClose(); buttons.Children.Add(save); buttons.Children.Add(cancel);
        Grid.SetRow(buttons, 2); root.Children.Add(buttons);
        Content = root;
        RefreshRangeSummary();
    }

    private void UpdateSequentialSettings()
    {
        var enabled = _sequential.IsChecked == true;
        _maxOnline.IsEnabled = enabled;
        _closePassedSteam.IsEnabled = enabled;
        _repeat.IsEnabled = enabled;
    }

    private void RefreshRangeSummary()
    {
        var selected = BuildRange(_accounts, _start.SelectedItem as GameAccount, _end.SelectedItem as GameAccount);
        _rangeSummary.Text = selected.Count == 0 ? "Choose a start and end account." :
            $"{selected.Count} account(s): {selected[0].Label} → {selected[^1].Label}" + (_repeat.IsChecked == true ? " · repeats until cancelled" : " · runs once");
    }

    private void SaveAndClose()
    {
        var name = _name.Text.Trim();
        if (name.Length is < 1 or > 64)
        {
            MessageBox.Show(this, "Enter a workflow name between 1 and 64 characters.", "Workflow", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        var selected = BuildRange(_accounts, _start.SelectedItem as GameAccount, _end.SelectedItem as GameAccount);
        if (selected.Count == 0)
        {
            MessageBox.Show(this, "Choose a start and end account.", "Workflow", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        var closeFoxhole = _closeFoxhole.IsChecked == true;
        var closeSteam = _closeSteam.IsChecked == true;
        var steam = _steam.IsChecked == true;
        var foxhole = _foxhole.IsChecked == true;
        var keepOnline = _keepOnline.IsChecked == true;
        if (closeSteam && steam)
        {
            MessageBox.Show(this, "Close Steam and launch Steam must be separate workflow runs because Steam can remain in the tray after a close request.", "Workflow steps", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        if (keepOnline && (closeFoxhole || closeSteam || steam || foxhole || _repeat.IsChecked == true || _closePassedSteam.IsChecked == true))
        {
            MessageBox.Show(this, "Keep-online rotation runs by itself. Clear the other actions and repeat option.", "Workflow steps", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        if (!closeFoxhole && !closeSteam && !steam && !foxhole && !keepOnline)
        {
            MessageBox.Show(this, "Choose at least one workflow step.", "Workflow steps", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        if (_repeat.IsChecked == true && (!foxhole || _sequential.IsChecked != true))
        {
            MessageBox.Show(this, "Repeat requires sequential Foxhole launch. Enable sequential launch or turn repeat off.", "Workflow steps", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        if (_closePassedSteam.IsChecked == true && _sequential.IsChecked != true)
        {
            MessageBox.Show(this, "Exit Steam after Foxhole closes requires sequential launch. Enable sequential launch or turn this option off.", "Workflow steps", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        Result.Name = name;
        Result.AccountIds = selected.Select(account => account.Id).ToList();
        Result.StartAccountId = (_start.SelectedItem as GameAccount)?.Id;
        Result.EndAccountId = (_end.SelectedItem as GameAccount)?.Id;
        Result.CloseFoxhole = closeFoxhole; Result.CloseSteam = closeSteam;
        Result.LaunchSteam = steam; Result.LaunchFoxhole = foxhole; Result.KeepOnline = keepOnline;
        Result.SequentialLaunch = _sequential.IsChecked == true;
        Result.ClosePassedSteam = _closePassedSteam.IsChecked == true;
        Result.RepeatSequence = _repeat.IsChecked == true;
        Result.MaxOnline = Math.Clamp(_maxOnline.SelectedItem is int count ? count : 1, 1, 10);
        DialogResult = true;
    }

    private static List<GameAccount> BuildRange(IReadOnlyList<GameAccount> accounts, GameAccount? start, GameAccount? end)
    {
        if (start is null || end is null) return [];
        var first = -1; var last = -1;
        for (var i = 0; i < accounts.Count; i++)
        {
            if (accounts[i].Id == start.Id) first = i;
            if (accounts[i].Id == end.Id) last = i;
        }
        if (first < 0 || last < 0) return [];
        return first <= last ? accounts.Skip(first).Take(last - first + 1).ToList()
            : accounts.Skip(first).Concat(accounts.Take(last + 1)).ToList();
    }

    private static StackPanel LabeledControl(string label, Control control)
    {
        var panel = new StackPanel { Margin = new Thickness(0, 0, 10, 0) };
        panel.Children.Add(new TextBlock { Text = label, Foreground = MutedBrush, FontSize = 11, Margin = new Thickness(0, 0, 0, 5) });
        panel.Children.Add(control);
        return panel;
    }

    private static DataTemplate AccountTemplate()
    {
        var text = new FrameworkElementFactory(typeof(TextBlock));
        text.SetBinding(TextBlock.TextProperty, new Binding(nameof(GameAccount.Label)));
        return new DataTemplate { VisualTree = text };
    }

    private static StackPanel Card()
    {
        return new StackPanel();
    }

    private static Border WrapCard(StackPanel content) => new()
    {
        Background = Application.Current.TryFindResource("PanelBrush") as Brush ?? new SolidColorBrush(Color.FromRgb(36, 40, 47)),
        BorderBrush = Application.Current.TryFindResource("BorderBrush") as Brush ?? new SolidColorBrush(Color.FromRgb(65, 70, 80)),
        BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(10), Padding = new Thickness(14),
        Margin = new Thickness(0, 0, 0, 12), Child = content
    };

    private static TextBlock SectionLabel(string text) => new()
    {
        Text = text, Foreground = MutedBrush, FontSize = 11, FontWeight = FontWeights.SemiBold,
        Margin = new Thickness(0, 0, 0, 7)
    };

    private static readonly Brush MutedBrush = new SolidColorBrush(Color.FromRgb(160, 169, 183));

    internal static WorkflowPreset Clone(WorkflowPreset? item) => item is null ? null! : new WorkflowPreset
    {
        Id = item.Id, Name = item.Name, AccountIds = [.. item.AccountIds],
        StartAccountId = item.StartAccountId, EndAccountId = item.EndAccountId,
        LaunchSteam = item.LaunchSteam, LaunchFoxhole = item.LaunchFoxhole,
        CloseFoxhole = item.CloseFoxhole, CloseSteam = item.CloseSteam, KeepOnline = item.KeepOnline,
        MaxOnline = item.MaxOnline, ClosePassedSteam = item.ClosePassedSteam, RepeatSequence = item.RepeatSequence,
        SequentialLaunch = item.SequentialLaunch
    };
}
