using System;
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
/// U282 (owner, 28 November 2026, with a screenshot of local_c's Backup
/// health: "Check failed · 11d ago", its hover opening with "Unresolved failed
/// check: Repository check · depth was not recorded / The background worker
/// stopped unexpectedly. Completion was not confirmed." above "Data check ·
/// passed 1d ago" and "Restore check · passed 13h ago"): "The hover on Backup
/// health is also not very clear, maybe even inconsistent, please do much
/// better." The same history: the later data check, which reads the structure
/// too, clears the old failure, so the tile is green, and its hover says what
/// the tile says. A data check that failed after them is red, with Retry, and
/// its hover says what it found and what to do.
/// </summary>
[Collection(ScenarioCollection.Name)]
public sealed class S115_BackupHealthHover : ScenarioBase
{
    protected override string ScenarioName => "S115-backup-health-hover";

    [AvaloniaFact] public async Task Run_S115() => await Run();

    protected override async Task RunAsync(ScenarioContext ctx)
    {
        var now = DateTime.UtcNow;
        var drive = new Destination { Name = "Google Drive", Kind = DestinationKind.LocalFolder, PathOrSubpath = ctx.MakeLocalDestination("drive") };
        Backup Make(string name)
        {
            var b = new Backup { Name = name, SourcePaths = { ctx.MakeSource(name, targetBytes: 4096) }, Schedule = TestSchedules.DueInAnHour(),
                CreatedUtc = now.AddDays(-60), LastRunStatus = BackupRunStatus.Success, LastRunStartUtc = now.AddHours(-27), LastRunEndUtc = now.AddHours(-27).AddMinutes(3),
                LastSuccessUtc = now.AddHours(-27), LastRunSummary = "27.42 MB uploaded · 150 new / 195 mod / 0 rem · in 3m",
                Checks = { new BackupCheck { Kind = CheckKind.DataSample, MaximumBytes = BackupCheck.OneGiB },
                           new BackupCheck { Kind = CheckKind.TestRestore, SamplePercent = 1, MaximumBytes = BackupCheck.OneGiB } } };
            b.Targets.Add(new BackupTarget { DestinationId = drive.Id, StorageName = "default" });
            return b;
        }
        var owners = Make("local_c");
        var damaged = Make("photos");
        ServiceLocator.Config.Update(cfg => { cfg.Destinations.Add(drive); cfg.Backups.Add(owners); cfg.Backups.Add(damaged); });
        void Ran(Backup b, CheckKind? kind, DateTime ended, TimeSpan took, BackupRunStatus status, string summary, bool interrupted = false)
            => ServiceLocator.Logs.AppendRun(new RunRecord { BackupId = b.Id, BackupName = b.Name, Kind = RunKind.Check, CheckKind = kind,
                StartedUtc = ended - took, EndedUtc = ended, Status = status, Summary = summary, Interrupted = interrupted });
        foreach (var b in new[] { owners, damaged })
        {
            // The owner's history: a worker that stopped 11 days ago (recorded
            // before 1.1.66, without the mark), then a data check and a restore
            // check that passed.
            Ran(b, null, now.AddDays(-11), TimeSpan.FromMinutes(2), BackupRunStatus.Failed, "The background worker stopped unexpectedly. Completion was not confirmed.");
            Ran(b, CheckKind.DataSample, now.AddDays(-1), TimeSpan.FromSeconds(612), BackupRunStatus.Success, "«Google Drive»: no errors were found");
            Ran(b, CheckKind.TestRestore, now.AddHours(-13), TimeSpan.FromSeconds(2098), BackupRunStatus.Success,
                "Restore check (1% of files)\n«Google Drive»: rev 26 · 6708 files recovered successfully. Comparison with today's originals was not requested.\nThis checks a sample, not every file in the backup.");
        }
        Ran(damaged, CheckKind.DataSample, now.AddHours(-2), TimeSpan.FromSeconds(431), BackupRunStatus.Failed,
            "«Google Drive»: 1 damaged piece of stored data (pack 3f2a91c0). Files that use it cannot be restored as they were.");

        using var main = new MainWindowViewModel();
        var host = ctx.Driver.Show(new MainWindow { Width = 1300, Height = 900, DataContext = main });
        var backups = host.GetVisualDescendants().OfType<BackupsView>().Single();
        var vm = (BackupsViewModel)backups.DataContext!;
        BackupCardViewModel Card(Backup b) => vm.Cards.Single(c => c.Id == b.Id);
        for (var i = 0; i < 100 && (Card(owners).VerifyClass == "loading" || Card(damaged).VerifyClass == "loading"); i++) await ctx.Driver.PumpAsync(30);
        await ctx.Driver.PumpAsync(200);

        Assert.Equal(("Restore check passed · 13h ago", "ok"), (Card(owners).VerifyLabel, Card(owners).VerifyClass));
        Assert.Equal("Restore check (1% of files) passed 13h ago, took 34m 58s.\n«Google Drive»: rev 26 · 6708 files recovered successfully. Comparison with today's originals was not requested.\n"
            + "This checks a sample, not every file in the backup.\n\nLatest result of each check:\nData check · passed 1d ago, took 10m 12s\nRestore check · passed 13h ago, took 34m 58s",
            Card(owners).VerifyDetails);
        Assert.Equal(("Data check failed · 2h ago", "fail"), (Card(damaged).VerifyLabel, Card(damaged).VerifyClass));
        Assert.StartsWith("Data check failed 2h ago, took 7m 11s.\n«Google Drive»: 1 damaged piece of stored data (pack 3f2a91c0). Files that use it cannot be restored as they were.\n\n"
            + "Retry runs it again; View logs shows what it found.\n\nLatest result of each check:\nData check · failed 2h ago, took 7m 11s\n", Card(damaged).VerifyDetails);
        Assert.True(Card(damaged).CanRetryCheck);
        Assert.Equal("Run the data check again now.", Card(damaged).RetryCheckTooltip);

        async Task Hover(Backup b, string label, string note)
        {
            var view = host.GetVisualDescendants().OfType<BackupCard>().Single(v => v.DataContext == Card(b));
            var line = view.GetVisualDescendants().OfType<TextBlock>().Single(t => t.Text == Card(b).VerifyLabel && t.IsEffectivelyVisible);
            line.BringIntoView(); await ctx.Driver.PumpAsync(100);
            ToolTip.SetIsOpen(line, true);
            await ctx.Driver.PumpAsync(300);
            ctx.Snapshot(host, label, note);
            ToolTip.SetIsOpen(line, false);
            await ctx.Driver.PumpAsync(100);
        }
        await Hover(owners, "owners-history-hover",
            "local_c, with the owner's history: green 'Restore check passed · 13h ago'. Hover: what passed and when, what it found, then each check's latest result with how long it took. The worker stopped 11 days ago no longer shows: the data check of 1 day ago covers it.");
        await Hover(damaged, "failed-check-hover",
            "photos: red 'Data check failed · 2h ago' with Retry and View logs. Hover: the failed check, when and how long, what it found, 'Retry runs it again; View logs shows what it found.', then each check's latest result.");
    }
}
