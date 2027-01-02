using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using FoxholeMultiboxer.Models;

namespace FoxholeMultiboxer.Services;

public sealed record UiBackgroundOption(string FileName, string Name);

internal static class UiBackgrounds
{
    public static IReadOnlyList<UiBackgroundOption> Options { get; } =
    [
        new("FoxholeWallpaper.png", "Foxhole wallpaper"),
        new("Foxhole-Airborne-3840x2160.png", "Airborne"),
        new("FoxholeInferno_3440x1440.png", "Inferno"),
        new("Entrenched-nologo.jpg", "Entrenched"),
        new("IndustryOfWarPromo_NoLogo.jpg", "Industry of War"),
        new("NavalUpdate-NoLogo-3860.jpg", "Naval update"),
        new("T3C_JeepTrain.jpg", "Jeep train"),
        new("TrenchWarefare-1920-Nologo.jpg", "Trench warfare"),
        new("WarMachinePromo_NoLogo.jpg", "War machine"),
        new("WinterArmyPromo-Nologo.jpg", "Winter army")
    ];

    private static AppConfiguration? _configuration;
    private static DispatcherTimer? _cycleTimer;
    public static event EventHandler? Changed;

    public static string CurrentFileName => _configuration?.UiBackgroundImage ?? Options[0].FileName;
    public static bool IsCycling => _configuration?.UiBackgroundCycleEnabled == true;
    public static int CycleMinutes => Math.Clamp(_configuration?.UiBackgroundCycleMinutes ?? 10, 1, 60);
    public static UiBackgroundOption CurrentOption => Options.FirstOrDefault(option =>
        option.FileName.Equals(CurrentFileName, StringComparison.OrdinalIgnoreCase)) ?? Options[0];

    public static void Initialize(AppConfiguration configuration)
    {
        _configuration = configuration;
        if (!Options.Any(option => option.FileName.Equals(configuration.UiBackgroundImage, StringComparison.OrdinalIgnoreCase)))
            configuration.UiBackgroundImage = Options[0].FileName;
        configuration.UiBackgroundCycleMinutes = Math.Clamp(configuration.UiBackgroundCycleMinutes, 1, 60);
        _cycleTimer = new DispatcherTimer(DispatcherPriority.Background, Dispatcher.CurrentDispatcher);
        _cycleTimer.Tick += (_, _) => Advance();
        ConfigureTimer();
    }

    public static Uri GetPackUri(string? fileName = null)
    {
        var selected = Options.FirstOrDefault(option => option.FileName.Equals(fileName ?? CurrentFileName, StringComparison.OrdinalIgnoreCase)) ?? Options[0];
        return new Uri($"pack://application:,,,/FoxholeMultiboxer;component/Assets/{Uri.EscapeDataString(selected.FileName)}", UriKind.Absolute);
    }

    public static BitmapImage LoadImage(string? fileName = null)
    {
        var image = new BitmapImage();
        image.BeginInit();
        image.UriSource = GetPackUri(fileName);
        image.CacheOption = BitmapCacheOption.OnLoad;
        image.EndInit();
        image.Freeze();
        return image;
    }

    public static ImageBrush CreateBrush(double opacity = 0.58) => new(LoadImage())
    {
        Stretch = Stretch.UniformToFill,
        Opacity = opacity
    };

    public static void Select(string fileName)
    {
        if (_configuration is null) return;
        var option = Options.FirstOrDefault(candidate => candidate.FileName.Equals(fileName, StringComparison.OrdinalIgnoreCase));
        if (option is null || option.FileName.Equals(_configuration.UiBackgroundImage, StringComparison.OrdinalIgnoreCase)) return;
        _configuration.UiBackgroundImage = option.FileName;
        Changed?.Invoke(null, EventArgs.Empty);
    }

    public static void SetCycling(bool enabled, int minutes)
    {
        if (_configuration is null) return;
        var clampedMinutes = Math.Clamp(minutes, 1, 60);
        var changed = _configuration.UiBackgroundCycleEnabled != enabled || _configuration.UiBackgroundCycleMinutes != clampedMinutes;
        _configuration.UiBackgroundCycleMinutes = clampedMinutes;
        _configuration.UiBackgroundCycleEnabled = enabled;
        ConfigureTimer();
        if (changed) Changed?.Invoke(null, EventArgs.Empty);
    }

    private static void ConfigureTimer()
    {
        if (_cycleTimer is null || _configuration is null) return;
        _cycleTimer.Stop();
        if (_configuration.UiBackgroundCycleEnabled)
        {
            _cycleTimer.Interval = TimeSpan.FromMinutes(Math.Clamp(_configuration.UiBackgroundCycleMinutes, 1, 60));
            _cycleTimer.Start();
        }
    }

    private static void Advance()
    {
        if (_configuration is null) return;
        var currentIndex = Math.Max(0, Options.ToList().FindIndex(option => option.FileName.Equals(_configuration.UiBackgroundImage, StringComparison.OrdinalIgnoreCase)));
        _configuration.UiBackgroundImage = Options[(currentIndex + 1) % Options.Count].FileName;
        Changed?.Invoke(null, EventArgs.Empty);
    }
}
