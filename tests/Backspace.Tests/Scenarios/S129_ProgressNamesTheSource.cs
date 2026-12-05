using System;
using System.Linq;
using System.Text.Json;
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
/// the whole backup, though D:\ alone holds 839 GB. The line now names the
/// source in progress; a backup of one source says nothing more.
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
        both.Targets.Add(new BackupTarget { DestinationId = dest.Id, StorageName = "default" });
        var one = new Backup { Name = "Documents", SourcePaths = { c } };
        one.Targets.Add(new BackupTarget { DestinationId = dest.Id, StorageName = "default" });
        ServiceLocator.Config.Update(cfg => { cfg.Destinations.Add(dest); cfg.Backups.Add(both); cfg.Backups.Add(one); });

        using var main = new MainWindowViewModel();
        var host = ctx.Driver.Show(new MainWindow { Width = 1100, Height = 820, DataContext = main });
        await ctx.Driver.PumpAsync(200);
        var cards = host.GetVisualDescendants().OfType<BackupCard>().Select(x => (BackupCardViewModel)x.DataContext!).ToList();
        var card = cards.Single(x => x.Id == both.Id);
        var single = cards.Single(x => x.Id == one.Id);

        const string line = BackupLiveProgress.Prefix + "65.2% · Backing up · 355,372 of ~446,896 files backed up (92 of ~141 GB) · 17 GB of new data uploaded · about 2h 10m left";
        var progress = ServiceLocator.Progress;
        progress.RegisterRunCells(both.Id, [c, d], [dest.Name]);
        progress.ReportCellStarted(both.Id, c, dest.Name);
        card.SetRunning();
        progress.ReportLine(both.Id, c, dest.Name, line);
        progress.RegisterRunCells(one.Id, [c], [dest.Name]);
        progress.ReportCellStarted(one.Id, c, dest.Name);
        single.SetRunning();
        progress.ReportLine(one.Id, c, dest.Name, line);
        await ctx.Driver.PumpAsync(300);

        var shortC = BackupCardViewModel.ShortPath(c);
        Assert.Equal("…" + System.IO.Path.DirectorySeparatorChar + "c", shortC); // a long folder by its name
        Assert.Equal(@"C:\", BackupCardViewModel.ShortPath(@"C:\")); // a drive as it is
        Assert.StartsWith(shortC + " (source 1 of 2) · ", card.ProgressDetail);
        Assert.Contains("(92 of ~141 GB)", card.ProgressDetail);
        Assert.StartsWith(shortC + " (source 1 of 2) · 355,372 of ~446,896 files backed up", card.ProgressCardLine);
        Assert.Contains("\n" + shortC + " (source 1 of 2)\n", card.ProgressTooltip);
        // One source: nothing to tell apart.
        Assert.DoesNotContain("source 1 of", single.ProgressDetail);
        Assert.StartsWith("Backing up · 355,372", single.ProgressDetail);
        ctx.Snapshot(host, "progress names the source",
            "Christine's card (C:\\ and D:\\) while C:\\ is backed up: the line under the bar starts with the folder and \"(source 1 of 2)\", so 92 of ~141 GB reads as that source's; Documents (one folder) shows the line without it.");

        // The second source in progress.
        progress.ReportCellEnded(both.Id, c, dest.Name, success: true);
        progress.ReportCellStarted(both.Id, d, dest.Name);
        progress.ReportLine(both.Id, d, dest.Name, BackupLiveProgress.Prefix + "3.0% · Backing up · 1,200 of ~900,000 files backed up (20 of ~839 GB)");
        await ctx.Driver.PumpAsync(300);
        Assert.StartsWith(BackupCardViewModel.ShortPath(d) + " (source 2 of 2) · ", card.ProgressDetail);
        host.Close();
    }
}
