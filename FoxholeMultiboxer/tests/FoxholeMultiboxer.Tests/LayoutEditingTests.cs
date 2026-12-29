using FoxholeMultiboxer.Models;
using FoxholeMultiboxer.Services;
using Xunit;

namespace FoxholeMultiboxer.Tests;

public sealed class LayoutEditingTests
{
    [Fact]
    public void Minimum_window_size_stays_inside_offset_display()
    {
        var display = new DisplayMonitor(1, "Secondary", -1920, 120, 1920, 1080);
        var slot = new NormalizedWindowBounds { X = 0.99, Y = 0.99, Width = 0.01, Height = 0.01 };
        var rect = WindowLayoutService.GetTargetRect(slot, display);
        Assert.Equal(160, rect.Width);
        Assert.Equal(120, rect.Height);
        Assert.Equal(0, rect.Left + rect.Width);
        Assert.Equal(1200, rect.Top + rect.Height);
    }

    [Fact]
    public void Window_navigation_cycles_in_supplied_account_order_and_starts_at_first_or_last()
    {
        var windows = new[]
        {
            new GameWindow((nint)11, 30, "Foxhole", "C", false),
            new GameWindow((nint)12, 10, "Foxhole", "A", false),
            new GameWindow((nint)13, 20, "Foxhole", "B", false)
        };

        Assert.Equal(0, WindowDiscovery.FindNextIndex(windows, 0, 1));
        Assert.Equal(2, WindowDiscovery.FindNextIndex(windows, 0, -1));
        Assert.Equal(2, WindowDiscovery.FindNextIndex(windows, (nint)12, 1));
        Assert.Equal(0, WindowDiscovery.FindNextIndex(windows, (nint)12, -1));
        Assert.Equal(-1, WindowDiscovery.FindNextIndex([], 0, 1));
    }

    [Fact]
    public void Window_ownership_is_left_unassigned_when_multiple_accounts_share_a_sid()
    {
        var first = new GameAccount { Name = "First" };
        var second = new GameAccount { Name = "Second" };

        Assert.Equal(first.Id, WindowDiscovery.ResolveUnambiguousAccountId([first]));
        Assert.Null(WindowDiscovery.ResolveUnambiguousAccountId([first, second]));
        Assert.Null(WindowDiscovery.ResolveUnambiguousAccountId([]));
    }

    [Theory]
    [InlineData("War-Win64-Shipping", true)]
    [InlineData("FoxholeMultiboxer", false)]
    [InlineData("Foxhole", false)]
    public void Foxhole_process_match_does_not_capture_manager_or_generic_titles(string processName, bool expected)
    {
        Assert.Equal(expected, WindowDiscovery.IsFoxholeClientProcessName(processName));
    }

    [Fact]
    public void Split_slots_fill_selected_monitor_without_overlap()
    {
        var monitor = new DisplayMonitor(0, "DISPLAY-A", -1920, 0, 1920, 1080);
        var slots = Enumerable.Range(0, 4).Select(_ => new NormalizedWindowBounds()).ToArray();

        WindowLayoutService.SplitHorizontally(slots, monitor);

        var preset = new WindowLayoutPreset { Name = "Four", PreventOverlap = true, Slots = slots.ToList() };
        Assert.All(slots, slot => Assert.Equal(monitor.DeviceName, slot.MonitorDevice));
        Assert.Empty(WindowLayoutService.ValidatePreset(preset));
        Assert.Equal(8d / monitor.Width, slots[0].X, 6);
        Assert.Equal(1 - 8d / monitor.Width, slots[^1].X + slots[^1].Width, 6);
    }

    [Fact]
    public void Fit_rest_places_remaining_slots_around_anchor_without_overlap()
    {
        var monitor = new DisplayMonitor(0, "DISPLAY-A", 0, 0, 1920, 1080);
        var slots = Enumerable.Range(0, 5).Select(_ => new NormalizedWindowBounds { MonitorDevice = monitor.DeviceName }).ToArray();
        var anchor = slots[0];
        anchor.X = 0.3; anchor.Y = 0.3; anchor.Width = 0.4; anchor.Height = 0.4;

        var fitted = WindowLayoutService.FitRemainingSlots(slots, anchor, monitor);

        Assert.Equal(4, fitted);
        var preset = new WindowLayoutPreset { MonitorDevice = monitor.DeviceName, PreventOverlap = true, Slots = slots.ToList() };
        Assert.Empty(WindowLayoutService.ValidatePreset(preset));
        Assert.Equal(0.3, anchor.X, 3);
        Assert.Equal(0.4, anchor.Width, 3);
    }

    [Fact]
    public void Layout_validation_rejects_out_of_bounds_and_same_monitor_overlap()
    {
        var preset = new WindowLayoutPreset
        {
            PreventOverlap = true,
            Slots =
            [
                new NormalizedWindowBounds { X = 0.1, Y = 0.1, Width = 0.5, Height = 0.5, MonitorDevice = "DISPLAY-A" },
                new NormalizedWindowBounds { X = 0.4, Y = 0.4, Width = 0.5, Height = 0.5, MonitorDevice = "DISPLAY-A" },
                new NormalizedWindowBounds { X = 0.8, Y = 0, Width = 0.3, Height = 0.5, MonitorDevice = "DISPLAY-B" }
            ]
        };

        var errors = WindowLayoutService.ValidatePreset(preset);
        Assert.Equal(2, errors.Count);
        Assert.Contains(errors, error => error.Contains("overlap", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(errors, error => error.Contains("within its monitor", StringComparison.OrdinalIgnoreCase));
    }
}
