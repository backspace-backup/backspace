using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Media;
using Avalonia.Styling;
using Backspace.Models;
using Backspace.Services;
using Backspace.ViewModels;
using Backspace.Views;
using Xunit;

namespace Backspace.Tests.Scenarios;

/// <summary>
/// U308 (owner, 5 December 2026): "The text animation on Backups (color
/// looping right) always use blue ocean, not the chosen accent color." The
/// band sweeping through "Backups" in the sidebar is the chosen accent, in
/// both themes, also when the accent changes while it sweeps.
/// </summary>
[Collection(ScenarioCollection.Name)]
public sealed class S126_ShimmerTakesTheAccent : ScenarioBase
{
    protected override string ScenarioName => "S126-shimmer-takes-the-accent";
    [AvaloniaFact] public Task Run_S126() => Run();

    private static void Apply(AccentColor accent)
    {
        ServiceLocator.Config.Update(c => c.Preferences.Accent = accent);
        ((App)Application.Current!).ApplyAccentFromConfig();
    }

    private static Color Accent(Control at) =>
        at.TryFindResource("BS.Brush.Accent", at.ActualThemeVariant, out var v) && v is ISolidColorBrush b ? b.Color : default;

    /// <summary>The colour at the band's centre.</summary>
    private static Color Band(TextBlock label)
    {
        var brush = Assert.IsAssignableFrom<LinearGradientBrush>(label.Foreground);
        return brush.GradientStops.OrderBy(s => System.Math.Abs(s.Offset - 0.5)).First().Color;
    }

    protected override async Task RunAsync(ScenarioContext ctx)
    {
        try
        {
            Apply(AccentColor.Emerald);
            using var main = new MainWindowViewModel();
            var host = ctx.Driver.Show(new MainWindow { Width = 1100, Height = 700, DataContext = main });
            main.SelectedNav = NavItem.Destinations;
            await ctx.Driver.PumpAsync(300);
            var label = host.FindControl<TextBlock>("BackupsLabel")!;
            TextShimmer.SetIsActive(label, true);
            await ctx.Driver.PumpAsync(100);

            foreach (var theme in new[] { ThemeVariant.Light, ThemeVariant.Dark })
            {
                host.RequestedThemeVariant = theme;
                await ctx.Driver.PumpAsync(150);
                var emerald = Color.Parse(theme == ThemeVariant.Light ? "#059669" : "#34D399");
                Assert.Equal(emerald, Accent(label));
                Assert.Equal(emerald, Band(label));
                ctx.Snapshot(host, $"emerald {theme}",
                    $"{theme} theme, accent Emerald, on Destinations while a backup runs: a green band (held mid-word) sweeps through \"Backups\" in the sidebar, not blue.");
            }

            // The accent changes while it sweeps: the band follows at once.
            Apply(AccentColor.Terracotta);
            await ctx.Driver.PumpAsync(150);
            Assert.Equal(Color.Parse("#F97316"), Band(label));
            ctx.Snapshot(host, "terracotta while sweeping",
                "Dark theme: the accent changed to Terracotta while \"Backups\" was sweeping; the band is now orange.");
            host.Close();
        }
        finally
        {
            Apply(AccentColor.Ocean);
            await ctx.Driver.PumpAsync(50);
        }
    }
}
