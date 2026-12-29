using System.Windows;
using FoxholeMultiboxer.Models;
using FoxholeMultiboxer.Services;
using Xunit;

namespace FoxholeMultiboxer.Tests;

public sealed class OverlayPlacementTests
{
    [Theory]
    [InlineData("Top", "Left", 110, 210)]
    [InlineData("Middle", "Center", 200, 350)]
    [InlineData("Bottom", "Right", 290, 490)]
    public void Identity_overlay_placement_anchors_inside_target(string vertical, string horizontal, double expectedX, double expectedY)
    {
        var target = new Rect(100, 200, 300, 400);
        var actual = OverlayManager.IdentityOverlayPlacement.Compute(target, 100, 100, vertical, horizontal, 10);
        Assert.Equal(expectedX, actual.X);
        Assert.Equal(expectedY, actual.Y);
        Assert.True(target.Contains(actual.TopLeft));
        Assert.True(target.Contains(actual.BottomRight));
    }

    [Fact]
    public void Identity_text_uses_deterministic_window_order_and_optional_account_name()
    {
        var windows = new[]
        {
            new GameWindow((nint)10, 10, "War-Win64-Shipping", "Foxhole", false),
            new GameWindow((nint)20, 20, "War-Win64-Shipping", "Foxhole", false, "Harbor")
        };
        var options = new OverlayOptions { ShowSlot = true, ShowAccount = true };

        Assert.Equal("Client 2  ·  Harbor", OverlayManager.IdentityOverlayPlacement.BuildText(windows[1], windows, options));
        options.ShowAccount = false;
        Assert.Equal("Client 2", OverlayManager.IdentityOverlayPlacement.BuildText(windows[1], windows, options));
    }
}
