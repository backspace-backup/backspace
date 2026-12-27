using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.VisualTree;
using Backspace.ViewModels;
using Backspace.Views;
using Xunit;

namespace Backspace.Tests.Scenarios;

/// <summary>
/// U194 (11 November 2026): hovering a sidebar item flashed. The row faded
/// its hover wash in from Transparent (#00FFFFFF), so on the dark sidebar
/// the fade passed through whitish tones. It now rests on the hover hue at
/// alpha 0, so every frame of the fade has the hover colour and only its
/// opacity changes. Sampled frame by frame in both themes.
/// </summary>
[Collection(ScenarioCollection.Name)]
public sealed class S101_SidebarHoverFade : ScenarioBase
{
    protected override string ScenarioName => "S101-sidebar-hover-fade";

    [AvaloniaFact] public async Task Run_S101() => await Run();

    protected override async Task RunAsync(ScenarioContext ctx)
    {
        using var main = new MainWindowViewModel();
        var host = ctx.Driver.Show(new MainWindow { Width = 1100, Height = 820, DataContext = main });
        await ctx.Driver.PumpAsync(200);
        // One hover first, unmeasured: the first animation of a fresh window
        // pays for loading and compiling, and on a slow machine (Linux CI)
        // that alone outlasted the fade.
        {
            var warm = host.GetVisualDescendants().OfType<RadioButton>()
                .Single(r => r.Classes.Contains("nav") && r.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text == "Destinations"));
            host.MouseMove(warm.TranslatePoint(new Point(warm.Bounds.Width / 2, warm.Bounds.Height / 2), host)!.Value);
            for (var i = 0; i < 40; i++) { AvaloniaHeadlessPlatform.ForceRenderTimerTick(); ctx.Driver.Pump(); await Task.Delay(10); }
            host.MouseMove(new Point(600, 700));
            await Settle(ctx);
        }
        foreach (var theme in new[] { ThemeVariant.Dark, ThemeVariant.Light })
        {
            host.RequestedThemeVariant = theme;
            Screenshots.ScreenshotDiffTests.SettleInitialTransitions(host);
            host.MouseMove(new Point(600, 700));
            await Settle(ctx);
            // Destinations: not the selected page, so it rests unhighlighted.
            var row = host.GetVisualDescendants().OfType<RadioButton>()
                .Single(r => r.Classes.Contains("nav") && r.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text == "Destinations"));
            Assert.False(row.IsChecked);
            var surface = row.GetVisualDescendants().OfType<Border>().Single(b => b.Name == "NavSurface");
            Assert.True(host.TryFindResource("BS.Brush.NeutralHover", theme, out var hoverBrush));
            var hover = ((ISolidColorBrush)hoverBrush!).Color;

            // A busy machine (GitHub Linux, 10 and 11 December 2026) can stall
            // through the whole fade before the first sample: hover again, up
            // to five times, each from a row that has faded out completely,
            // before deciding the fade did not run.
            var frames = new List<Color>();
            var restedAt = new List<string>();
            // The first frames of the last hover, for a miss: when each was
            // sampled, the row's and the surface's opacity, and the hover.
            var firstFrames = new List<string>();
            for (var attempt = 0; attempt < 5; attempt++)
            {
                if (attempt > 0) { host.MouseMove(new Point(600, 700)); await Settle(ctx); }
                var restDeadline = DateTime.UtcNow.AddSeconds(2);
                while (DateTime.UtcNow < restDeadline && surface.Background is ISolidColorBrush { Color.A: > 0 })
                { AvaloniaHeadlessPlatform.ForceRenderTimerTick(); ctx.Driver.Pump(); await Task.Delay(10); }
                restedAt.Add(surface.Background is ISolidColorBrush rest ? rest.Color.A.ToString() : "none");
                // Every colour the surface takes, from the moment the pointer
                // moves: MouseMove itself plays frames until nothing is left to
                // do, so on some computers the whole fade ran inside it and the
                // samples after it saw only the end.
                var taken = new List<Color>();
                void Took(object? sender, AvaloniaPropertyChangedEventArgs e)
                { if (e.Property == Border.BackgroundProperty && e.NewValue is ISolidColorBrush b) taken.Add(b.Color); }
                surface.PropertyChanged += Took;
                host.MouseMove(row.TranslatePoint(new Point(row.Bounds.Width / 2, row.Bounds.Height / 2), host)!.Value);
                surface.PropertyChanged -= Took;
                frames = taken;
                firstFrames = new List<string>();
                var hoveredAt = System.Diagnostics.Stopwatch.StartNew();
                var deadline = DateTime.UtcNow.AddSeconds(1);
                while (DateTime.UtcNow < deadline)
                {
                    AvaloniaHeadlessPlatform.ForceRenderTimerTick();
                    ctx.Driver.Pump();
                    if (surface.Background is ISolidColorBrush b) frames.Add(b.Color);
                    if (firstFrames.Count < 8)
                        firstFrames.Add($"{hoveredAt.ElapsedMilliseconds} ms: {(surface.Background as ISolidColorBrush)?.Color.A}/{(row.Background as ISolidColorBrush)?.Color.A}{(row.IsPointerOver ? " over" : "")}");
                    await Task.Delay(8);
                }
                if (frames.Count(c => c.A is > 0 and < 255) >= 2) break;
            }
            Assert.True(row.IsPointerOver);
            Assert.Equal(hover, frames[^1]);
            // The fade really ran (at least two partial frames; a slow machine samples fewer), and every frame is
            // the hover colour at some opacity: never a lighter tone.
            Assert.True(frames.Count(c => c.A is > 0 and < 255) >= 2, $"{theme}: the fade was not sampled ({frames.Count} frames; alpha seen: {string.Join(", ", frames.Select(c => c.A).Distinct())}; alpha before each hover: {string.Join(", ", restedAt)}; transitions on the row: {row.Transitions?.Count.ToString() ?? "none"}; first frames of the last hover (surface/row alpha): {string.Join("; ", firstFrames)}).");
            var off = frames.Where(c => c.A > 0 && (c.R, c.G, c.B) != (hover.R, hover.G, hover.B)).ToArray();
            Assert.True(off.Length == 0, $"{theme}: frames off the hover hue: {string.Join(", ", off.Select(c => c.ToString()))}");
            ctx.Snapshot(host, $"destinations hovered {theme}",
                $"{theme} theme: Destinations under the pointer with its grey hover wash. {frames.Count} frames sampled during the fade, all the hover colour {hover} at rising opacity, none lighter.");
            host.MouseMove(new Point(600, 700));
            await Settle(ctx);
        }
        host.Close();
    }

    private static async Task Settle(ScenarioContext ctx)
    {
        for (var i = 0; i < 40; i++) { AvaloniaHeadlessPlatform.ForceRenderTimerTick(); ctx.Driver.Pump(); await Task.Delay(8); }
    }
}
