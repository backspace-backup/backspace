using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Xunit;

namespace Backspace.Tests.Views;

/// <summary>
/// U262 (owner, 26 and 29 November 2026): "hovering on the buttons or last
/// backup ... will show the text garbled (blurry) for half a second before it
/// becomes clear"; "fix it so it looks snappy". A hover's text appears at
/// once, fully opaque: while a control is partly transparent its text is drawn
/// through a layer, without ClearType, and looks blurred until it is opaque.
/// </summary>
public sealed class ToolTipSharpTests(ITestOutputHelper output)
{
    [AvaloniaFact]
    public async Task A_hover_appears_at_once_fully_opaque()
    {
        var button = new Button { Content = "Restore files" };
        ToolTip.SetTip(button, "Restore files from a backup.");
        var window = new Window { Width = 400, Height = 200, Content = button };
        window.Show();
        Dispatcher.UIThread.RunJobs();
        ToolTip.SetIsOpen(button, true);
        Dispatcher.UIThread.RunJobs();
        var tip = FindTip(button);
        Assert.NotNull(tip);
        output.WriteLine($"opacity {tip!.Opacity}, transitions: {string.Join(", ", tip.Transitions?.Select(t => ((t as Avalonia.Animation.TransitionBase)?.Property?.Name ?? "?") + " " + t.GetType().Name) ?? [])}");
        Assert.Equal(1, tip.Opacity);
        Assert.DoesNotContain(tip.Transitions ?? [], t => (t as Avalonia.Animation.TransitionBase)?.Property == Visual.OpacityProperty);
        ToolTip.SetIsOpen(button, false);
        window.Close();
        await Task.CompletedTask;
    }

    /// <summary>The ToolTip control Avalonia made for <paramref name="control"/>.</summary>
    private static ToolTip? FindTip(Control control)
        => typeof(ToolTip).GetField("ToolTipProperty", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public)
            ?.GetValue(null) is AvaloniaProperty property ? control.GetValue(property) as ToolTip : null;
}
