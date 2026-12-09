using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.VisualTree;
using Backspace.Services;
using Backspace.Views;
using Xunit;

namespace Backspace.Tests.Scenarios;

/// <summary>
/// U347 (owner, 9 December 2026: "Do the avast tip in backspace (make it hyper
/// robust, it shouldn't cause crash or perf issue)"): with Avast or AVG
/// installed, Backspace shows once how to add itself to the exceptions, with
/// its path ready to copy. Finding Avast never throws: a failure means no tip.
/// </summary>
[Collection(ScenarioCollection.Name)]
public sealed class S135_AvastTip : ScenarioBase
{
    protected override string ScenarioName => "S135-avast-tip";

    [AvaloniaFact] public async Task Run_S135() => await Run();

    protected override async Task RunAsync(ScenarioContext ctx)
    {
        try
        {
            // A failing look-up is no tip, not a crash.
            AvastTip.DetectOverride = () => throw new UnauthorizedAccessException("registry refused");
            Assert.Null(AvastTip.Detect());
            AvastTip.DetectOverride = () => "AVG";
            Assert.Equal("AVG", AvastTip.Detect());
            Assert.StartsWith("Open AVG and choose Menu", AvastTip.Steps("AVG")[0]);
        }
        finally { AvastTip.DetectOverride = null; }
        // Without Avast (this machine, and every Mac and Linux): nothing found.
        if (!OperatingSystem.IsWindows()) Assert.Null(AvastTip.Detect());
        var started = DateTime.UtcNow;
        _ = AvastTip.Detect();
        Assert.True(DateTime.UtcNow - started < TimeSpan.FromSeconds(1), "Looking for Avast took more than a second.");

        var program = Path.Combine(ctx.RootDir, "Apps", "Backspace", "Backspace.exe");
        var owner = ctx.Driver.Show(new Window { Width = 400, Height = 300 });
        var window = new AvastTipWindow("Avast", program);
        var closed = window.ShowDialog(owner);
        await ctx.Driver.PumpAsync(300);
        Assert.Equal(program, window.PathText);
        Assert.Contains(window.GetVisualDescendants().OfType<TextBox>(), t => t.Text == program);
        ctx.Snapshot(window, "avast tip",
            "\"Avast may hold Backspace up each time it opens\", a short reason (CyberCapture, each release is new to it, it can open Backspace a second time), three numbered steps (Menu, Settings; General, Exceptions, Add exception; paste the path), the path of Backspace.exe in a box with Copy path, a line saying it's shown once, and Done.");
        Assert.True(ctx.Driver.ClickButton(window, "Copy path"));
        await ctx.Driver.PumpAsync(100);
        Assert.True(ctx.Driver.ClickButton(window, "Done"));
        await ctx.Driver.PumpAsync(100);
        await closed;
    }
}
