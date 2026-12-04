using Backspace.Services;
using Xunit;
using A = Backspace.Services.TrayClickGesture.Action;

namespace Backspace.Tests.Services;

/// <summary>U300 (owner, 4 December 2026): a double-click on the tray icon
/// focuses the window when it is open but not focused, and puts it away to the
/// tray when it already had the focus. Avalonia reports two clicks.</summary>
public class TrayClickGestureTests
{
    [Fact]
    public void DoubleClick_OnAFocusedWindow_PutsItAway()
    {
        var g = new TrayClickGesture();
        Assert.Equal(A.Refocus, g.Click(1000, windowHadFocus: true, 500));
        // The first click gave the focus back; the second is the double-click.
        Assert.Equal(A.HideToTray, g.Click(1300, windowHadFocus: true, 500));
    }

    [Fact]
    public void DoubleClick_OnAWindowInTheBackground_BringsItForwardAndLeavesIt()
    {
        var g = new TrayClickGesture();
        Assert.Equal(A.Show, g.Click(1000, windowHadFocus: false, 500));
        // By the second click the first one has focused it: still not put away.
        Assert.Equal(A.None, g.Click(1300, windowHadFocus: true, 500));
    }

    [Fact]
    public void DoubleClick_WithTheWindowInTheTray_OpensIt()
    {
        var g = new TrayClickGesture();
        Assert.Equal(A.Show, g.Click(1000, windowHadFocus: false, 500));
        Assert.Equal(A.None, g.Click(1200, windowHadFocus: false, 500));
    }

    [Fact]
    public void TwoSlowClicks_AreTwoSingleClicks_AndNeverPutTheWindowAway()
    {
        var g = new TrayClickGesture();
        Assert.Equal(A.Refocus, g.Click(1000, windowHadFocus: true, 500));
        Assert.Equal(A.Refocus, g.Click(1600, windowHadFocus: true, 500));
    }

    [Fact]
    public void AThirdClick_StartsANewGesture()
    {
        var g = new TrayClickGesture();
        Assert.Equal(A.Refocus, g.Click(1000, true, 500));
        Assert.Equal(A.HideToTray, g.Click(1200, true, 500));
        // The window is in the tray now: the next click opens it.
        Assert.Equal(A.Show, g.Click(1400, false, 500));
        Assert.Equal(A.None, g.Click(1500, true, 500));
    }
}
