using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Styling;
using Avalonia.VisualTree;
using Backspace.Models;
using Backspace.Services;
using Backspace.Tests.TestHelpers;
using Backspace.ViewModels;
using Backspace.Views;
using Xunit;

namespace Backspace.Tests.Scenarios;

/// <summary>
/// U447: with three backups, Last backup had room to spare while Health,
/// Destination and Next run were cut and the buttons ran over the table's
/// right edge. Whatever the backups say, the width and the language, no
/// title and no button is cut, and nothing is while there is room.
/// </summary>
[Collection(ScenarioCollection.Name)]
public sealed class S162_BackupsListColumns : ScenarioBase
{
    protected override string ScenarioName => "S162-backups-list-columns";

    [AvaloniaFact] public async Task Run_S162() => await Run();

    protected override async Task RunAsync(ScenarioContext ctx)
    {
        var now = DateTime.UtcNow;
        var google = new Destination { Name = "Google Drive - backups-952aab70", Kind = DestinationKind.LocalFolder, PathOrSubpath = ctx.MakeLocalDestination("google") };
        var drive = new Destination { Name = @"External - \Backup\Backups\local_docs (My Passport)", Kind = DestinationKind.ExternalDrive, PathOrSubpath = ctx.MakeLocalDestination("drive") };
        var runs = new List<RunRecord>();
        ServiceLocator.Config.Update(cfg =>
        {
            cfg.Destinations.Add(google); cfg.Destinations.Add(drive);
            foreach (var (name, hours, to) in new[] { ("local_c", 21d, google), ("local_d", 21d, google), ("local_docs", 27 * 24d, drive) })
            {
                var ended = now.AddHours(-hours);
                var b = new Backup { Name = name, SourcePaths = { ctx.MakeSource(name, targetBytes: 10_000) }, UseVss = false, VssDisabledAcknowledged = true, SkipNotificationGraceDays = 180, Schedule = TestSchedules.DueInAnHour(),
                    CreatedUtc = now.AddDays(-60), LastRunStatus = BackupRunStatus.Success, LastRunStartUtc = ended.AddMinutes(-5), LastRunEndUtc = ended, LastSuccessUtc = ended };
                b.Checks.Add(new BackupCheck { Kind = CheckKind.Structure, Schedule = new BackupSchedule { Frequency = ScheduleFrequency.Monthly } });
                b.Targets.Add(new BackupTarget { DestinationId = to.Id, StorageName = "default" });
                cfg.Backups.Add(b);
                runs.Add(new RunRecord { BackupId = b.Id, BackupName = name, StartedUtc = ended.AddMinutes(-5), EndedUtc = ended, Status = BackupRunStatus.Success, Summary = "2 MB uploaded" });
                runs.Add(new RunRecord { BackupId = b.Id, BackupName = name, Kind = RunKind.Check, CheckKind = CheckKind.Structure, StartedUtc = now.AddDays(-5), EndedUtc = now.AddDays(-5).AddMinutes(2), Status = BackupRunStatus.Success, Summary = "No errors were found." });
            }
            cfg.Preferences.BackupsLayout = BackupsLayout.List;
        });
        foreach (var r in runs) ServiceLocator.Logs.AppendRun(r);
        var chosen = ServiceLocator.Config.Current.Preferences.Language;
        try
        {
            foreach (var language in new[] { "", "de", "fr", "es", "it", "pt-BR" })
            {
                Backspace.Localization.Tr.Use(language);
                var day = DateTime.Today;
                using var main = new MainWindowViewModel();
                var host = ctx.Driver.Show(new MainWindow { Width = 1280, Height = 820, DataContext = main });
                try
                {
                    var page = host.GetVisualDescendants().OfType<BackupList>().Single();
                    T Find<T>(string name) where T : Control => page.GetVisualDescendants().OfType<T>().Single(c => c.Name == name);
                    for (var i = 0; i < 300 && !main.Backups.Cards.All(c => !c.RowIsReading); i++) await ctx.Driver.PumpAsync(30);
                    // What the rows said while they were read ("Reading its history…") widened nothing:
                    // a sentence takes 60 px more; a few may stay from before the text's style applied.
                    await ctx.Driver.PumpAsync(120);
                    var before = page.Widths.Whole.ToArray();
                    bool Same() => before.Zip(page.Widths.Whole).All(w => Math.Abs(w.First - w.Second) <= 8);
                    for (var i = 0; i < 3 && (i == 0 || !Same()); i++)
                    {
                        // Read again in this language: a file watcher from an earlier test carries that
                        // test's English into the rows it refreshes (the app has one language per run).
                        foreach (var row in main.Backups.List.Rows) row.Refresh();
                        page.Widths.Reset(); await ctx.Driver.PumpAsync(120);
                    }
                    // At midnight "Tomorrow" becomes "Today", which is narrower: nothing to compare.
                    Assert.True(Same() || DateTime.Today != day, $"{language}: {string.Join(", ", before)} while read, {string.Join(", ", page.Widths.Whole)} needed; {string.Join(" | ", main.Backups.List.Rows.Select(r => r.LastRun + ", " + r.Health + ", " + r.NextRun + r.NextRunPeriod))}");
                    // From the smallest window to a wide one.
                    foreach (var width in new[] { 920, 1020, 1060, 1100, 1180, 1280, 1500, 1900 })
                    {
                        host.Width = width; await ctx.Driver.PumpAsync(120);
                        var table = Find<Border>("Table");
                        var right = table.TranslatePoint(new Point(table.Bounds.Width, 0), page)!.Value.X;
                        var where = $"{language} at {width}";
                        double Right(Visual v) => v.TranslatePoint(new Point(v.Bounds.Width, 0), page)!.Value.X;
                        double Left(Visual v) => v.TranslatePoint(default, page)!.Value.X;

                        // The titles: whole, in order, none over the next.
                        var titles = Find<BackupColumns>("Header").Children.Where(c => c.IsVisible).ToList();
                        // What it looked like, and whether it is still so a moment later.
                        string State() => $"narrow {page.IsNarrow}, page {page.Bounds.Width:0}, needs {page.Widths.Needed:0}: " + string.Join(" | ", Find<BackupColumns>("Header").Children.Select(c =>
                            $"{c.IsVisible} {c.Bounds.Width:0} of {Whole(c):0} valid {c.IsMeasureValid}/{c.IsArrangeValid} " + string.Join("+", c.GetVisualDescendants().OfType<StackPanel>().First().Children.Select(p => $"{(p as TextBlock)?.Text ?? p.GetType().Name}{(p.IsVisible ? "" : " hidden")} {p.Bounds.Width:0}"))));
                        if (Enumerable.Range(0, titles.Count).Any(i => titles[i].Bounds.Width + 0.6 < Whole(titles[i])))
                        {
                            var first = State(); await ctx.Driver.PumpAsync(2000);
                            Assert.Fail($"{where}: a title is cut. {first} — two seconds later: {State()}");
                        }
                        for (var i = 0; i < titles.Count; i++)
                        {
                            Assert.True(titles[i].Bounds.Width + 0.6 >= Whole(titles[i]), $"{where}: title {i} has {titles[i].Bounds.Width:0} of {Whole(titles[i]):0} px");
                            if (i > 0) Assert.True(Left(titles[i]) >= Right(titles[i - 1]), $"{where}: title {i} is over the one before");
                        }
                        foreach (var line in page.GetVisualDescendants().OfType<Border>().Where(b => b.Classes.Contains("list-row") && b.IsEffectivelyVisible))
                        {
                            var row = (BackupRowViewModel)line.DataContext!;
                            // The last button keeps its distance from the table's edge.
                            var buttons = line.GetVisualDescendants().OfType<Button>().Where(b => b.IsEffectivelyVisible && b.Classes.Contains("row-icon")).ToList();
                            Assert.True(Right(buttons[^1]) <= right - 6, $"{where}: {row.Name}'s More ends at {Right(buttons[^1]):0} of {right:0}");
                            // What the backup says is whole: its name, both ages, the next run.
                            foreach (var text in line.GetVisualDescendants().OfType<TextBlock>().Where(t => t.IsEffectivelyVisible && t.Text is { Length: > 0 } && t.Text != row.Destination && t.Bounds.X > -1000))
                                Assert.True(text.Bounds.Width + 0.6 >= WidthOf(text), $"{where}: «{text.Text}» has {text.Bounds.Width:0} of {WidthOf(text):0} px");
                            // The destination too, once there is room for it.
                            var destination = line.GetVisualDescendants().OfType<TextBlock>().SingleOrDefault(t => t.IsEffectivelyVisible && t.Text == row.Destination);
                            Assert.Equal(page.IsNarrow, destination is null);
                            if (width >= 1500) Assert.True(destination!.Bounds.Width + 0.6 >= WidthOf(destination), $"{where}: {row.Destination} is cut");
                        }
                        // The room goes where it is needed: never spare room beside a cut text.
                        // English has room for every column from there; a longer language a little later.
                        if (width < 1032) Assert.True(page.IsNarrow, where);
                        if (width >= (language == "" ? 1032 : 1100)) Assert.False(page.IsNarrow, where);
                        if (!page.IsNarrow)
                        {
                            var cells = page.GetVisualDescendants().OfType<Border>().First(b => b.Classes.Contains("list-row") && b.IsEffectivelyVisible).GetVisualDescendants().OfType<BackupColumns>().Single().Children;
                            var named = page.GetVisualDescendants().OfType<TextBlock>().Where(t => t.IsEffectivelyVisible && t.Text == drive.Name).Single();
                            if (named.Bounds.Width + 0.6 < WidthOf(named))
                                Assert.True(cells[1].Bounds.Width <= 170 && cells[2].Bounds.Width <= 150, $"{where}: the destination is cut while Last backup has {cells[1].Bounds.Width:0} and Health {cells[2].Bounds.Width:0} px");
                        }
                        if (language == "" && width is 920 or 1100 or 1280 or 1900 || language == "de" && width is 1100)
                            ctx.Snapshot(host, $"{(language == "" ? "en" : language)} {width}", $"Three backups in a window {width} px wide: names, ages and next runs whole, the buttons inside the table.");
                    }
                    if (language != "") continue;
                    host.Width = 1100; host.RequestedThemeVariant = ThemeVariant.Dark; await ctx.Driver.PumpAsync(200);
                    ctx.Snapshot(host, "dark", "The same in dark.");
                    host.RequestedThemeVariant = ThemeVariant.Light;
                    // Longer words when a run starts take room; they are never cut.
                    var card = main.Backups.Cards[0];
                    card.SetRunning(); card.OverallPercent = 43; await ctx.Driver.PumpAsync(200);
                    var said = page.GetVisualDescendants().OfType<TextBlock>().First(t => t.IsEffectivelyVisible && t.Text == " · 43%");
                    Assert.True(said.Bounds.X > 0, "its percentage shows");
                    card.EndQueuedWait();
                }
                finally { host.Close(); ctx.Driver.Pump(); }
            }
        }
        finally
        {
            Backspace.Localization.Tr.Use(chosen);
            ServiceLocator.Config.Update(cfg => cfg.Preferences.BackupsLayout = BackupsLayout.Cards); // shared with the tests after this one
        }

        static double WidthOf(TextBlock text)
        {
            var probe = new TextBlock { Text = text.Text, FontFamily = text.FontFamily, FontSize = text.FontSize, FontWeight = text.FontWeight };
            probe.Measure(Size.Infinity);
            return probe.DesiredSize.Width;
        }
        static double Whole(Control title) => title.GetVisualDescendants().OfType<StackPanel>().First().Children.Where(c => c.IsVisible)
            .Sum(c => c is TextBlock t ? WidthOf(t) : c.Width) + 12;
    }
}
