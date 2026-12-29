using System.Linq;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.VisualTree;
using Backspace.Models;
using Backspace.Services;
using Backspace.ViewModels;
using Backspace.Views;
using Xunit;

namespace Backspace.Tests.Scenarios;

/// <summary>
/// U423 (owner, 19 December 2026): "For the history I'd use another selector in
/// Logs &amp; Diagnostic, explaining somehow this is a basic history, not raw level
/// logs so users are not confused. Use 1 year as default." Settings → Logs &amp;
/// diagnostics has "Keep run history for", 365 days unless changed, below "Keep
/// logs for", with a note saying what it keeps and what always stays.
/// </summary>
[Collection(ScenarioCollection.Name)]
public sealed class S153_RunHistoryRetention : ScenarioBase
{
    protected override string ScenarioName => "S153-run-history-retention";

    [AvaloniaFact] public async Task Run_S153() => await Run();

    protected override async Task RunAsync(ScenarioContext ctx)
    {
        Assert.Equal(365, ServiceLocator.Config.Current.Logging.HistoryRetentionDays);
        using var main = new MainWindowViewModel();
        var host = ctx.Driver.Show(new MainWindow { Width = 1100, Height = 820, DataContext = main });
        main.SelectedNav = NavItem.Settings;
        await ctx.Driver.PumpAsync(300);
        var settings = host.GetVisualDescendants().OfType<SettingsView>().Single();
        var expander = settings.GetVisualDescendants().OfType<Expander>()
            .Single(e => e.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text == "Logs & diagnostics"));
        expander.IsExpanded = true;
        await ctx.Driver.PumpAsync(300);
        var section = settings.GetVisualDescendants().OfType<StackPanel>().Single(p => p.Name == "RunHistoryRetention");
        section.BringIntoView();
        await ctx.Driver.PumpAsync(300);

        Assert.True(section.IsEffectivelyVisible);
        var texts = section.GetVisualDescendants().OfType<TextBlock>().Select(t => t.Text).ToList();
        Assert.Contains("KEEP RUN HISTORY FOR", texts);
        Assert.Contains(texts, t => t is not null && t.Contains("Not the logs, which follow Keep logs for")
            && t.Contains("latest complete backup") && t.Contains("latest pass are always kept"));
        var days = section.GetVisualDescendants().OfType<NumericUpDown>().Single();
        Assert.Equal(365m, days.Value);
        ctx.Snapshot(host, "keep run history for", "Settings → Logs & diagnostics: under Keep logs for and Detail level, \"KEEP RUN HISTORY FOR\" shows 365 days, with the note that this is the short list of runs, not the logs, and what is always kept.");

        // Changed, it is saved at once, held between 30 days and 10 years.
        async Task SavedAsync(int expected)
        {
            for (var i = 0; i < 200 && ServiceLocator.Config.Current.Logging.HistoryRetentionDays != expected; i++) await ctx.Driver.PumpAsync(50);
            Assert.Equal(expected, ServiceLocator.Config.Current.Logging.HistoryRetentionDays);
        }
        days.Value = 730;
        await SavedAsync(730);
        main.Settings.HistoryRetentionDays = 5;
        await SavedAsync(LoggingSettings.MinimumHistoryRetentionDays);
        main.Settings.HistoryRetentionDays = 365;
        await ctx.Driver.PumpAsync(150);

        Backspace.App.QuitRequested = true;
        host.Close();
        Backspace.App.QuitRequested = false;
    }
}
