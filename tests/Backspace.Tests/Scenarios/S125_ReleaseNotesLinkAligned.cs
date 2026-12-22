using System;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using SixLabors.ImageSharp.Processing;
using Avalonia.Styling;
using Avalonia.VisualTree;
using Backspace.Tests.Services;
using Backspace.ViewModels;
using Backspace.Views;
using Xunit;

namespace Backspace.Tests.Scenarios;

/// <summary>
/// U307 (owner, 5 December 2026): "In App updates, Release Notes is not
/// properly aligned with the beginning of the line. It is slightly too high."
/// The link sits on the same line as the version and the last check, with
/// the same top and height as their text, in both themes.
/// </summary>
[Collection(ScenarioCollection.Name)]
public sealed class S125_ReleaseNotesLinkAligned : ScenarioBase
{
    protected override string ScenarioName => "S125-release-notes-link-aligned";
    [AvaloniaFact] public Task Run_S125() => Run();

    protected override async Task RunAsync(ScenarioContext ctx)
    {
        using var http = new HttpClient(new WindowsUpdateTests.ReplyHandler(WindowsUpdateTests.ReleaseJson()));
        using var updates = new WindowsUpdateViewModel(http, _ => Task.FromResult(false), true);
        using var settings = new SettingsViewModel(updates);
        var view = new SettingsView { DataContext = settings };
        var window = ctx.Driver.Show(new Window { Width = 920, Height = 760, Content = view, RequestedThemeVariant = ThemeVariant.Light });
        await ctx.Driver.PumpAsync(100);
        var card = view.FindControl<Border>("AppUpdatesCard")!;
        card.BringIntoView();
        await ctx.Driver.PumpAsync(200);

        var lastChecked = view.FindControl<TextBlock>("LastChecked")!;
        var link = view.FindControl<Button>("ReleasePage")!;
        var linkText = link.GetVisualDescendants().OfType<TextBlock>().Single(t => t.Text == "Release notes");
        var line = lastChecked.GetVisualParent<StackPanel>()!;
        var neighbours = line.Children.OfType<TextBlock>().ToArray();
        Assert.Equal(4, neighbours.Length); // version · checked ·

        foreach (var theme in new[] { ThemeVariant.Light, ThemeVariant.Dark })
        {
            window.RequestedThemeVariant = theme;
            await ctx.Driver.PumpAsync(50);
            var at = linkText.TranslatePoint(default, line)!.Value;
            foreach (var text in neighbours)
            {
                var other = text.TranslatePoint(default, line)!.Value;
                // Same top and same line height: the words share one baseline.
                Assert.True(Math.Abs(at.Y - other.Y) < 0.5, $"\"Release notes\" starts at {at.Y:0.##}, \"{text.Text}\" at {other.Y:0.##}.");
                Assert.True(Math.Abs(linkText.Bounds.Height - text.Bounds.Height) < 0.5, $"\"Release notes\" is {linkText.Bounds.Height:0.##} high, \"{text.Text}\" {text.Bounds.Height:0.##}.");
                Assert.Equal(text.FontSize, linkText.FontSize);
            }
            var shot = ctx.Snapshot(window, $"app updates {theme}",
                $"{theme} theme, Settings › App updates: \"You're on …  ·  Checked …  ·  Release notes\" on one line, the link's letters on the same baseline as the grey text before it.");
            SaveCloseUp(shot, window, line, Path.Combine(ctx.ScreenshotsDir, $"close-up-{theme.ToString().ToLowerInvariant()}.png"));
        }
        window.Close();
    }

    /// <summary>The line, cut from the window's picture and shown four times
    /// larger, so a pixel of misalignment shows.</summary>
    private static void SaveCloseUp(string shot, Window window, Control line, string path)
    {
        const int scale = 4, margin = 10;
        var at = line.TranslatePoint(default, window)!.Value;
        using var image = SixLabors.ImageSharp.Image.Load(shot);
        var x = Math.Max(0, (int)at.X - margin);
        var y = Math.Max(0, (int)at.Y - margin);
        var w = Math.Min(image.Width - x, (int)Math.Ceiling(line.Bounds.Width) + 2 * margin);
        var h = Math.Min(image.Height - y, (int)Math.Ceiling(line.Bounds.Height) + 2 * margin);
        image.Mutate(i => i.Crop(new SixLabors.ImageSharp.Rectangle(x, y, w, h))
            .Resize(w * scale, h * scale, SixLabors.ImageSharp.Processing.KnownResamplers.NearestNeighbor));
        SixLabors.ImageSharp.ImageExtensions.SaveAsPng(image, path);
    }
}
