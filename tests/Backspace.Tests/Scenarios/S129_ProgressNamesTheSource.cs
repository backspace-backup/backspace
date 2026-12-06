using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Headless.XUnit;
using Avalonia.VisualTree;
using Backspace.Models;
using Backspace.Services;
using Backspace.ViewModels;
using Backspace.Views;
using Xunit;

namespace Backspace.Tests.Scenarios;

/// <summary>
/// U315 (owner, 5 December 2026), a tester's backup of C:\ and D:\ while it
/// backed up C:\: "355,372 of ~446,896 files backed up (92 of 141 GB)" read as
/// the whole backup, though D:\ alone holds 839 GB. Then: "the summary progress
/// line should not only talk about the first source ... There is already a
/// progress bar on top of each source." The card's line is now the whole
/// backup's: what is done of all sources, and the time left of all of them
/// (the running source's own estimate plus the sources to come at the pace of
/// the last half hour). Each source's own figures
/// stay on hover. U318 (same backup): a file named "100%_Opaque.myb" set C:\ to
/// 100% and the backup sat at 50%; a file's name no longer moves the bar.
/// A backup of one source shows its line as before.
/// </summary>
[Collection(ScenarioCollection.Name)]
public sealed class S129_ProgressNamesTheSource : ScenarioBase
{
    protected override string ScenarioName => "S129-progress-names-the-source";

    [AvaloniaFact] public async Task Run_S129() => await Run();

    protected override async Task RunAsync(ScenarioContext ctx)
    {
        var dest = new Destination { Name = "Google Drive", Kind = DestinationKind.LocalFolder, PathOrSubpath = ctx.MakeLocalDestination("repo") };
        var c = ctx.MakeSource("c", targetBytes: 4096);
        var d = ctx.MakeSource("d", targetBytes: 4096);
        var both = new Backup { Name = "Christine", SourcePaths = { c, d } };
        // The sizes her last backups measured, as on her card.
        both.SourceLastSizeBytes[c] = 141L << 30;
        both.SourceLastSizeBytes[d] = 839L << 30;
        both.Targets.Add(new BackupTarget { DestinationId = dest.Id, StorageName = "default" });
        var one = new Backup { Name = "Documents", SourcePaths = { c } };
        one.Targets.Add(new BackupTarget { DestinationId = dest.Id, StorageName = "default" });
        ServiceLocator.Config.Update(cfg => { cfg.Destinations.Add(dest); cfg.Backups.Add(both); cfg.Backups.Add(one); });

        var clock = new DateTime(2026, 12, 5, 9, 10, 0, DateTimeKind.Utc);
        var realClock = BackupProgressService.UtcNow;
        BackupProgressService.UtcNow = () => clock;
        try
        {
            using var main = new MainWindowViewModel();
            var host = ctx.Driver.Show(new MainWindow { Width = 1100, Height = 820, DataContext = main });
            await ctx.Driver.PumpAsync(200);
            var cards = host.GetVisualDescendants().OfType<BackupCard>().Select(x => (BackupCardViewModel)x.DataContext!).ToList();
            var card = cards.Single(x => x.Id == both.Id);
            var single = cards.Single(x => x.Id == one.Id);

            const long gb = 1L << 30;
            var progress = ServiceLocator.Progress;
            progress.RegisterRunCells(both.Id, [c, d], [dest.Name], new Dictionary<string, long> { [c] = 141 * gb, [d] = 839 * gb });
            // Each source's files, counted as the backup starts (U324).
            progress.LearnSourceFiles(both.Id, c, 446_896);
            progress.LearnSourceFiles(both.Id, d, 32_330);
            progress.ReportCellStarted(both.Id, c, dest.Name);
            card.SetRunning();
            // An hour in, 92 GB done: about 1.5 GB a minute.
            clock = clock.AddMinutes(60);
            const string line = BackupLiveProgress.Prefix + "65.2% · Backing up · 355,372 of ~446,896 files backed up (92 of ~141 GB) · 17 GB of new data uploaded · about 23m left";
            progress.ReportLine(both.Id, c, dest.Name, line);
            // U318: a file's name with a percentage in it.
            progress.ReportLine(both.Id, c, dest.Name, @"[file] New · C:\Program Files\GIMP 2\share\mypaint-data\1.0\brushes\ramon\100%_Opaque.myb · 0 B uploaded");
            progress.RegisterRunCells(one.Id, [c], [dest.Name]);
            progress.ReportCellStarted(one.Id, c, dest.Name);
            single.SetRunning();
            progress.ReportLine(one.Id, c, dest.Name, line);
            await ctx.Driver.PumpAsync(300);

            var shortC = BackupCardViewModel.ShortPath(c);
            Assert.Equal("…" + System.IO.Path.DirectorySeparatorChar + "c", shortC); // a long folder by its name
            Assert.Equal(@"C:\", BackupCardViewModel.ShortPath(@"C:\")); // a drive as it is
            // The bar: C:\ is 65.2% of 141 of 980 GB, about 9.4%, not 50% (U318) nor 65%.
            Assert.InRange(card.OverallPercent, 9.0, 9.8);
            Assert.Equal(65.2, card.Sources.Single(s => s.Path == c).PercentComplete, 1);
            // The line: the whole backup. Which source runs shows above it.
            // 49 GB of C:\ in 23 min, then 839 GB at 1.5 GB a minute: about 9h 30m.
            // U324: the files of all sources and their size (no speed: none said).
            Assert.Matches(@"^355,372 of ~479,226 files backed up · 92 of ~980 GB · about 9h [23]\dm left$", card.ProgressCardLine);
            // The hover keeps the source's own figures too.
            Assert.Contains("All sources: 355,372 of ~479,226 files backed up\n92 of ~980 GB\nabout 9h", card.ProgressTooltip);
            Assert.Contains("\n" + shortC + " (source 1 of 2)\n", card.ProgressTooltip);
            Assert.Contains("(92 of ~141 GB)", card.ProgressTooltip);
            // One source: nothing to add up.
            Assert.Equal("", single.WholeDetail);
            Assert.DoesNotContain("source 1 of", single.ProgressDetail);
            Assert.StartsWith("355,372 of ~446,896 files backed up", single.ProgressCardLine);
            ctx.Snapshot(host, "progress of the whole backup",
                "Christine's card (C:\\ 141 GB at 65% and D:\\ 839 GB at 0%) while C:\\ is backed up: 9% beside the bar, and \"355,372 of ~479,226 files backed up · 92 of ~980 GB · about 9h 30m left\" under it; Documents (one folder) shows its own line.");

            // The second source in progress: C:\ done, D:\ under way.
            clock = clock.AddMinutes(25);
            progress.ReportCellEnded(both.Id, c, dest.Name, success: true);
            progress.ReportCellStarted(both.Id, d, dest.Name);
            clock = clock.AddMinutes(10);
            progress.ReportLine(both.Id, d, dest.Name, BackupLiveProgress.Prefix + "3.0% · Backing up · 1,200 of ~32,330 files backed up (25 of ~839 GB) · 12 GB of new data uploaded, 25 MB/s · about 9h left");
            await ctx.Driver.PumpAsync(300);
            // Only D:\ left: its own time left (U325), and the upload's speed (U324).
            Assert.Equal("448,096 of ~479,226 files backed up · 166 of ~980 GB · 25 MB/s · about 9h left", card.ProgressCardLine);
            ctx.Snapshot(host, "only the last source left",
                "Christine's card with C:\\ done and D:\\ at 3%: \"448,096 of ~479,226 files backed up · 166 of ~980 GB · 25 MB/s · about 9h left\" under the bar, the same time left as D:\\'s own.");
            Assert.StartsWith(BackupCardViewModel.ShortPath(d) + " (source 2 of 2) · ", card.ProgressDetail);
            Assert.InRange(card.OverallPercent, 16.5, 17.3);
            host.Close();
        }
        finally { BackupProgressService.UtcNow = realClock; }
    }
}
