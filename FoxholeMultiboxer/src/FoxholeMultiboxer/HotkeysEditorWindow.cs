using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Input;
using System.Windows.Threading;
using FoxholeMultiboxer.Models;
using FoxholeMultiboxer.Services;

namespace FoxholeMultiboxer;

internal sealed class HotkeysEditorPage : UserControl
{
    private readonly GlobalHotkeyManager _captureManager;
    private readonly Dictionary<string, TextBox> _fields = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, TextBox> _outputFields = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<Guid, TextBox> _accountFields = [];
    private readonly TextBox _clickX = new() { MaxLength = 5 };
    private readonly TextBox _clickY = new() { MaxLength = 5 };
    private readonly TextBox _clickInterval = new() { MaxLength = 4 };
    private readonly TextBox _trainInterval = new() { MaxLength = 5 };
    private readonly TextBox _trainHold = new() { MaxLength = 5 };
    private readonly TextBlock _captureStatus = new() { Foreground = new SolidColorBrush(Color.FromRgb(195, 199, 206)), Margin = new Thickness(0, 8, 0, 0) };
    private readonly DispatcherTimer _autoSaveTimer = new() { Interval = TimeSpan.FromMilliseconds(300) };
    private CheckBox? _gameEnabledToggle;
    private TextBox? _captureField;
    private string _captureLabel = "";
    private static readonly (string Action, string Label)[] Actions =
    [
        ("AutoClick", "Auto-click"), ("AutoWalk", "Forward / W"), ("AutoReverse", "Reverse / S"),
        ("RightHold", "Right-click hold"),
        ("VSpam", "V spam"), ("TrainSlow", "Train-slow"),
        ("LastGame", "Previous Foxhole window"), ("NextGame", "Next Foxhole window"),
        ("SwitchSlot", "Assign focused window to account"), ("Swap", "Swap with another window"), ("SwapFirst", "Swap with first layout position"),
        ("ShowFoxhole", "Minimize / restore Foxhole"), ("ShowSteam", "Send selected Steam to tray / restore"),
        ("TogglePreviews", "Show / hide previews")
    ];
    private static readonly HashSet<string> OutputActions = new(StringComparer.OrdinalIgnoreCase) { "AutoWalk", "AutoReverse", "VSpam", "TrainSlow" };

    public Dictionary<string, string> Bindings { get; private set; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, string> OutputKeys { get; private set; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<Guid, string> AccountSwapHotkeys { get; private set; } = [];
    public bool GameHotkeysEnabled { get; private set; }
    public int ClickX { get; private set; }
    public int ClickY { get; private set; }
    public int ClickIntervalMs { get; private set; }
    public int TrainSlowIntervalMs { get; private set; }
    public int TrainSlowHoldMs { get; private set; }
    public event EventHandler? Saved;

    public HotkeysEditorPage(GlobalHotkeyManager captureManager, IReadOnlyDictionary<string, string> bindings, IReadOnlyDictionary<string, string> outputKeys,
        IReadOnlyDictionary<Guid, string> accountSwapHotkeys, IReadOnlyList<GameAccount> accounts, bool gameHotkeysEnabled,
        int clickX, int clickY, int clickIntervalMs, int trainSlowIntervalMs, int trainSlowHoldMs)
    {
        _captureManager = captureManager;
        Bindings = new Dictionary<string, string>(bindings, StringComparer.OrdinalIgnoreCase);
        OutputKeys = new Dictionary<string, string>(outputKeys, StringComparer.OrdinalIgnoreCase);
        AccountSwapHotkeys = new Dictionary<Guid, string>(accountSwapHotkeys);
        GameHotkeysEnabled = gameHotkeysEnabled;

        var root = new Grid();
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var gameEnabled = new CheckBox { Content = "Enable game input hotkeys", IsChecked = gameHotkeysEnabled, Margin = new Thickness(0, 0, 0, 12) };
        _gameEnabledToggle = gameEnabled;
        var form = new Grid { Margin = new Thickness(0, 4, 0, 0), HorizontalAlignment = HorizontalAlignment.Stretch };
        form.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(2, GridUnitType.Star), MinWidth = 240, MaxWidth = 420 });
        form.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(165) });
        form.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        form.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        form.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        form.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(130) });
        form.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var header = AddRow(form);
        AddHeader(form, "ACTION", header, 0); AddHeader(form, "HOTKEY", header, 1); AddHeader(form, "", header, 2);
        AddHeader(form, "", header, 3); AddHeader(form, "", header, 4); AddHeader(form, "OUTPUT KEY", header, 5);
        AddHeader(form, "", header, 6);

        foreach (var (action, labelText) in Actions)
        {
            if (action == "AutoClick") AddSectionHeader(form, "GAME INPUT");
            else if (action == "LastGame") AddSectionHeader(form, "WINDOW MANAGEMENT");
            var row = AddRow(form);
            AddLabel(form, labelText, row);
            var field = AddValueField(form, row, 1, bindings.TryGetValue(action, out var value)
                ? FormatBinding(value) : "");
            _fields[action] = field;
            MakeCaptureFieldClickable(field, labelText, outputOnly: false);
            AddButton(form, row, 2, "Listen", () => BeginCapture(field, labelText));
            AddButton(form, row, 3, "Clear", () => field.Text = "");
            if (OutputActions.Contains(action))
            {
                var output = AddValueField(form, row, 5, outputKeys.TryGetValue(action, out var outputKey) ? outputKey : DefaultOutput(action));
                output.MaxLength = 32;
                _outputFields[action] = output;
                MakeCaptureFieldClickable(output, $"{labelText} output", outputOnly: true);
                AddButton(form, row, 6, "Capture", () => BeginCapture(output, $"{labelText} output"));
            }
        }

        var accountHeader = AddRow(form);
        var accountText = new TextBlock { Text = "ACCOUNT FOCUS", FontSize = 12, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 12, 0, 5), Foreground = new SolidColorBrush(Color.FromRgb(195, 199, 206)) };
        Grid.SetRow(accountText, accountHeader); Grid.SetColumnSpan(accountText, 7); form.Children.Add(accountText);
        foreach (var account in accounts)
        {
            var row = AddRow(form);
            AddLabel(form, $"Focus {account.Label}", row);
            var field = AddValueField(form, row, 1, accountSwapHotkeys.TryGetValue(account.Id, out var binding) ? FormatBinding(binding) : "");
            _accountFields[account.Id] = field;
            MakeCaptureFieldClickable(field, $"Focus {account.Label}", outputOnly: false);
            AddButton(form, row, 2, "Listen", () => BeginCapture(field, $"Focus {account.Label}"));
            AddButton(form, row, 3, "Clear", () => field.Text = "");
            var target = new TextBlock { Text = account.Label, VerticalAlignment = VerticalAlignment.Center, Foreground = new SolidColorBrush(Color.FromRgb(174, 179, 188)), Margin = new Thickness(5, 4, 0, 4) };
            Grid.SetRow(target, row); Grid.SetColumn(target, 5); Grid.SetColumnSpan(target, 2); form.Children.Add(target);
        }

        _clickX.Text = clickX.ToString(); _clickY.Text = clickY.ToString(); _clickInterval.Text = clickIntervalMs.ToString();
        _trainInterval.Text = trainSlowIntervalMs.ToString(); _trainHold.Text = trainSlowHoldMs.ToString();
        AddNumericRow(form, "Auto-click client X / Y", _clickX, _clickY);
        AddNumericRow(form, "Auto-click interval (ms)", _clickInterval);
        AddNumericRow(form, "Train-slow interval (ms)", _trainInterval);
        AddNumericRow(form, "Train-slow hold (ms)", _trainHold);
        var note = new TextBlock
        {
            Text = "Click any hotkey field or Listen, then press a key or Ctrl/Shift/Alt/Win combination. Press Esc to cancel. Changes save automatically. While Auto-click or Train-slow is running, Shift+wheel adjusts its interval; Alt/Ctrl+wheel adjusts Train-slow hold time. Output keys are sent to the focused Foxhole client.",
            TextWrapping = TextWrapping.Wrap, Foreground = new SolidColorBrush(Color.FromRgb(174, 179, 188)), Margin = new Thickness(0, 12, 0, 0)
        };
        var noteRow = AddRow(form); Grid.SetRow(note, noteRow); Grid.SetColumn(note, 0); Grid.SetColumnSpan(note, 7); form.Children.Add(note);
        var editorContent = new DockPanel();
        DockPanel.SetDock(gameEnabled, Dock.Top);
        editorContent.Children.Add(gameEnabled);
        var scroll = new ScrollViewer { Content = form, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };
        void FitFormToViewport()
        {
            form.Width = Math.Min(Math.Max(0, scroll.ViewportWidth), 1000);
            form.HorizontalAlignment = HorizontalAlignment.Center;
        }
        scroll.SizeChanged += (_, _) => FitFormToViewport();
        scroll.ScrollChanged += (_, _) => FitFormToViewport();
        scroll.Loaded += (_, _) => FitFormToViewport();
        editorContent.Children.Add(scroll);
        Grid.SetRow(editorContent, 0); root.Children.Add(editorContent);
        var footer = new DockPanel { Margin = new Thickness(0, 12, 0, 0) };
        _captureStatus.Text = "Changes save automatically. Click a hotkey field to listen; press Esc to cancel.";
        DockPanel.SetDock(_captureStatus, Dock.Left); footer.Children.Add(_captureStatus);
        Grid.SetRow(footer, 1); root.Children.Add(footer);
        foreach (var field in _fields.Values.Concat(_outputFields.Values).Concat(_accountFields.Values)
                     .Concat([_clickX, _clickY, _clickInterval, _trainInterval, _trainHold]))
            field.TextChanged += (_, _) => ScheduleAutoSave();
        gameEnabled.Checked += (_, _) => ScheduleAutoSave();
        gameEnabled.Unchecked += (_, _) => ScheduleAutoSave();
        _autoSaveTimer.Tick += (_, _) =>
        {
            _autoSaveTimer.Stop();
            Save(_gameEnabledToggle?.IsChecked == true, showWarnings: false);
        };
        Content = root;
    }

    private void MakeCaptureFieldClickable(TextBox field, string label, bool outputOnly)
    {
        field.Cursor = Cursors.Hand;
        field.ToolTip = outputOnly ? "Click to listen for an output key" : "Click to listen for a hotkey";
        field.PreviewMouseLeftButtonDown += (_, e) =>
        {
            e.Handled = true;
            BeginCapture(field, label);
        };
    }

    private void ScheduleAutoSave()
    {
        if (_captureField is not null) return;
        _captureStatus.Text = "Unsaved changes…";
        _autoSaveTimer.Stop();
        _autoSaveTimer.Start();
    }

    private void BeginCapture(TextBox field, string label)
    {
        _autoSaveTimer.Stop();
        _captureField = field; _captureLabel = label;
        var outputOnly = _outputFields.Values.Contains(field);
        _captureStatus.Text = outputOnly ? $"Press an output key for {label}; Esc cancels this capture." : $"Press a key for {label}; Esc cancels this capture.";
        Window.GetWindow(this)?.Activate();
        try
        {
            _captureManager.BeginCapture(binding =>
            {
                if (_captureField is null) return;
                if (binding is null) _captureStatus.Text = $"Capture cancelled for {_captureLabel}.";
                else
                {
                    _captureField.Text = binding;
                    _captureStatus.Text = $"Captured {binding} for {_captureLabel}.";
                }
                _captureField = null;
                if (binding is null)
                {
                    _autoSaveTimer.Stop();
                    if (!Save(_gameEnabledToggle?.IsChecked == true, showWarnings: false))
                        Saved?.Invoke(this, EventArgs.Empty);
                    _captureStatus.Text = $"Capture cancelled for {_captureLabel}.";
                }
                else
                {
                    _autoSaveTimer.Stop();
                    if (!Save(_gameEnabledToggle?.IsChecked == true, showWarnings: false))
                        Saved?.Invoke(this, EventArgs.Empty);
                }
            }, outputOnly);
        }
        catch (Exception ex)
        {
            _captureField = null;
            _captureStatus.Text = $"Could not start key capture: {ex.Message}";
        }
    }

    private bool Save(bool gameHotkeysEnabled, bool showWarnings)
    {
        var values = _fields.ToDictionary(x => x.Key, x => CanonicalOrEmpty(x.Value.Text), StringComparer.OrdinalIgnoreCase);
        var accountValues = _accountFields.ToDictionary(x => x.Key, x => CanonicalOrEmpty(x.Value.Text));
        var active = values.Where(x => x.Value.Length > 0).Select(x => (x.Key, x.Value))
            .Concat(accountValues.Where(x => x.Value.Length > 0).Select(x => ($"Account {x.Key}", x.Value))).ToArray();
        var duplicate = active.GroupBy(x => x.Value, StringComparer.OrdinalIgnoreCase).FirstOrDefault(group => group.Count() > 1);
        if (duplicate is not null) return ValidationFailed($"{duplicate.Key} is assigned more than once. Give each action a different binding.", showWarnings);

        var outputValues = _outputFields.ToDictionary(x => x.Key, x => x.Value.Text.Trim(), StringComparer.OrdinalIgnoreCase);
        foreach (var (action, key) in outputValues)
            if (!GlobalHotkeyManager.IsSupportedOutputKey(key)) return ValidationFailed($"'{key}' is not a supported game output key for {action}.", showWarnings);
        if (!int.TryParse(_clickX.Text, out var clickX) || !int.TryParse(_clickY.Text, out var clickY) || clickX is < 0 or > 32767 || clickY is < 0 or > 32767)
            return ValidationFailed("Click X and Y must be whole numbers from 0 to 32767.", showWarnings);
        if (!int.TryParse(_clickInterval.Text, out var clickInterval) || clickInterval is < 10 or > 500 ||
            !int.TryParse(_trainInterval.Text, out var trainInterval) || trainInterval is < 10 or > 5000 ||
            !int.TryParse(_trainHold.Text, out var trainHold) || trainHold is < 10 or > 5000)
            return ValidationFailed("Intervals must be whole numbers: auto-click 10–500 ms; train-slow interval and hold 10–5000 ms.", showWarnings);

        Bindings = values; OutputKeys = outputValues;
        AccountSwapHotkeys = accountValues.Where(x => x.Value.Length > 0).ToDictionary(x => x.Key, x => x.Value);
        GameHotkeysEnabled = gameHotkeysEnabled;
        ClickX = clickX; ClickY = clickY; ClickIntervalMs = clickInterval; TrainSlowIntervalMs = trainInterval; TrainSlowHoldMs = trainHold;
        Saved?.Invoke(this, EventArgs.Empty);
        _captureStatus.Text = "Saved automatically.";
        return true;
    }

    private bool ValidationFailed(string message, bool showWarning)
    {
        _captureStatus.Text = $"Not saved: {message}";
        if (showWarning) ShowWarning(message);
        return false;
    }

    private void ShowWarning(string message) => MessageBox.Show(Window.GetWindow(this), message,
        "Hotkeys and input", MessageBoxButton.OK, MessageBoxImage.Warning);

    private static string CanonicalOrEmpty(string text)
    {
        text = text.Trim();
        return text.Length == 0 ? "" : GlobalHotkeyManager.NormalizeBinding(text);
    }

    private static string FormatBinding(string binding)
    {
        try { return GlobalHotkeyManager.NormalizeBinding(binding); }
        catch (ArgumentException) { return binding; }
    }

    private static string DefaultOutput(string action) => action switch { "AutoWalk" or "TrainSlow" => "W", "AutoReverse" => "S", "VSpam" => "V", _ => "" };

    private static int AddRow(Grid grid) { var index = grid.RowDefinitions.Count; grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); return index; }
    private static void AddSectionHeader(Grid grid, string text)
    {
        var row = AddRow(grid);
        var heading = new TextBlock { Text = text, FontSize = 11, FontWeight = FontWeights.Bold, Foreground = new SolidColorBrush(Color.FromRgb(117, 178, 255)), Margin = new Thickness(0, 12, 0, 5) };
        Grid.SetRow(heading, row); Grid.SetColumnSpan(heading, 7); grid.Children.Add(heading);
    }
    private static void AddHeader(Grid grid, string text, int row, int column)
    {
        var header = new TextBlock { Text = text, FontSize = 10, FontWeight = FontWeights.SemiBold, Foreground = new SolidColorBrush(Color.FromRgb(145, 157, 175)), Margin = new Thickness(0, 4, 0, 5) };
        Grid.SetRow(header, row); Grid.SetColumn(header, column); grid.Children.Add(header);
    }
    private static void AddLabel(Grid grid, string text, int row)
    {
        var label = new TextBlock { Text = text, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 6, 8, 6), Foreground = new SolidColorBrush(Color.FromRgb(190, 198, 210)), TextTrimming = TextTrimming.CharacterEllipsis, ToolTip = text };
        Grid.SetRow(label, row); grid.Children.Add(label);
    }
    private static TextBox AddValueField(Grid grid, int row, int column, string value)
    {
        var field = new TextBox { Text = value, IsReadOnly = true, Margin = new Thickness(0, 3, 7, 3), VerticalContentAlignment = VerticalAlignment.Center };
        Grid.SetRow(field, row); Grid.SetColumn(field, column); grid.Children.Add(field); return field;
    }
    private static void AddButton(Grid grid, int row, int column, string text, Action action)
    {
        var button = new Button { Content = text, Margin = new Thickness(0, 3, 5, 3), Padding = new Thickness(5, 2, 5, 2), MinWidth = 48 };
        button.Click += (_, _) => action(); Grid.SetRow(button, row); Grid.SetColumn(button, column); grid.Children.Add(button);
    }
    private static void AddNumericRow(Grid grid, string label, TextBox first, TextBox? second = null)
    {
        var row = AddRow(grid); AddLabel(grid, label, row);
        first.Margin = new Thickness(0, 3, 7, 3); Grid.SetRow(first, row); Grid.SetColumn(first, 1); grid.Children.Add(first);
        if (second is not null) { second.Margin = new Thickness(0, 3, 7, 3); Grid.SetRow(second, row); Grid.SetColumn(second, 2); grid.Children.Add(second); }
    }
}
