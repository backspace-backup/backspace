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
/// The owner's laptop on 30 November 2026, as its history says: it woke at
/// 10:36 without a working network (Google Drive's name did not resolve), so
/// local_c's and local_d's backups were skipped and their checks failed with
/// "no such host"; local_dropbox's drive was away, its data check waiting.
/// U287: "Completely wrong Backup health for local_c as yesterday it was all
/// green!" (a card opened while its backup ran said "No checks yet: nothing
/// backed up so far"). U288: local_d's queued check hover said "Running for
/// 31m" and "Latest result: Restore check failed". U289: "Within grace period
/// if we have at least one successful backup and set of checks, i don't want
/// to see a warning".
/// </summary>
[Collection(ScenarioCollection.Name)]
public sealed class S117_HealthAfterAWakeWithoutNetwork : ScenarioBase
{
    protected override string ScenarioName => "S117-health-after-a-wake-without-network";

    [AvaloniaFact] public async Task Run_S117() => await Run();

    private const string NoSuchHost = "Data check (1 GiB sample) did not pass: 2026/11/30 00:37:44 ERROR : error listing: couldn't list directory: Get \"https://www.googleapis.com/drive/v3/files\": couldn't fetch token: Post \"https://oauth2.googleapis.com/token\": dial tcp: lookup oauth2.googleapis.com: no such host";

    protected override async Task RunAsync(ScenarioContext ctx)
    {
        var now = DateTime.UtcNow;
        var drive = new Destination { Name = "Google Drive - backspace-5e1f2a3b", Kind = DestinationKind.LocalFolder, PathOrSubpath = ctx.MakeLocalDestination("gdrive") };
        var passport = new Destination { Name = "My Passport", Kind = DestinationKind.LocalFolder, PathOrSubpath = ctx.MakeLocalDestination("passport") };
        Backup Make(string name, Destination dest, int graceDays)
        {
            var b = new Backup { Name = name, SourcePaths = { ctx.MakeSource(name, targetBytes: 4096) }, Schedule = TestSchedules.DueInAnHour(),
                CreatedUtc = now.AddDays(-27), SkipNotificationGraceDays = graceDays,
                Checks = { new BackupCheck { Kind = CheckKind.DataSample, Schedule = new BackupSchedule { Frequency = ScheduleFrequency.Monthly, TimeOfDay = TimeSpan.FromHours(21) } },
                           new BackupCheck { Kind = CheckKind.TestRestore, Schedule = new BackupSchedule { Frequency = ScheduleFrequency.Monthly, TimeOfDay = TimeSpan.FromHours(21) } } } };
            b.Targets.Add(new BackupTarget { DestinationId = dest.Id, StorageName = "default" });
            return b;
        }
        var localC = Make("local_c", drive, 7);
        var localD = Make("local_d", drive, 7);
        var dropbox = Make("local_dropbox", passport, 180);
        ServiceLocator.Config.Update(cfg => { cfg.Destinations.Add(drive); cfg.Destinations.Add(passport); cfg.Backups.Add(localC); cfg.Backups.Add(localD); cfg.Backups.Add(dropbox); });

        void Run(Backup b, RunKind kind, CheckKind? check, double hoursAgo, BackupRunStatus status, string summary, Destination dest, bool unavailable = false)
        {
            var ended = now.AddHours(-hoursAgo);
            ServiceLocator.Logs.AppendRun(new RunRecord { BackupId = b.Id, BackupName = b.Name, Kind = kind, CheckKind = check,
                CheckId = check is { } k ? b.Checks.Single(c => c.Kind == k).Id : null, StartedUtc = ended.AddMinutes(-5), EndedUtc = ended, Status = status, Summary = summary,
                Cells = { new CellOutcome { DestinationId = dest.Id, DestinationName = dest.Name, StorageName = "default", Status = status, Summary = summary, DestinationUnavailable = unavailable } } });
        }
        foreach (var (b, dest) in new[] { (localC, drive), (localD, drive), (dropbox, passport) })
        {
            // Yesterday: a backup, then both checks passed.
            Run(b, RunKind.Backup, null, 28, BackupRunStatus.Success, "38.76 GB uploaded · 39706 new / 1227 mod / 0 rem · in 3h 6m", dest);
            Run(b, RunKind.Check, CheckKind.DataSample, 27, BackupRunStatus.Success, "Data check (1 GiB sample) passed in 10m 12s.", dest);
            Run(b, RunKind.Check, CheckKind.TestRestore, 26, BackupRunStatus.Success, "Restore check (1% of files, at most 1 GiB) passed in 34m 58s.", dest);
            // The restore check's own record, as the test restore saves it.
            Run(b, RunKind.TestRestore, null, 26, BackupRunStatus.Success, "Restore check (1% of files)\n«" + dest.Name + "»: rev 26 · 6708 files recovered successfully.", dest);
        }
        // This morning, without a network: skipped backups, checks failing on a name that did not resolve.
        foreach (var b in new[] { localC, localD })
        {
            Run(b, RunKind.Backup, null, 0.6, BackupRunStatus.Skipped, "Cloud destination unreachable (DNS) · skipped after 6s", drive);
            Run(b, RunKind.Check, CheckKind.DataSample, 0.6, BackupRunStatus.Failed, NoSuchHost, drive);
        }
        Run(localD, RunKind.Check, CheckKind.TestRestore, 0.6, BackupRunStatus.Failed, NoSuchHost.Replace("Data check (1 GiB sample)", "Restore check (1% of files, at most 1 GiB)"), drive);
        // local_dropbox: its drive away, the backup skipped and its data check waiting for it.
        Run(dropbox, RunKind.Backup, null, 0.6, BackupRunStatus.Skipped, "No drive with label 'My Passport' is mounted · skipped after 0s", passport);
        Run(dropbox, RunKind.Check, CheckKind.DataSample, 0.6, BackupRunStatus.Skipped, "Data check (1 GiB sample) waits for «My Passport»: the drive is not plugged in", passport, unavailable: true);

        using var main = new MainWindowViewModel();
        var host = ctx.Driver.Show(new MainWindow { Width = 1300, Height = 1100, DataContext = main });
        var backups = host.GetVisualDescendants().OfType<BackupsView>().Single();
        var vm = (BackupsViewModel)backups.DataContext!;
        BackupCardViewModel Card(Backup b) => vm.Cards.Single(c => c.Id == b.Id);
        await Task.WhenAll(vm.Cards.Select(c => c.CheckHistoryRead)).WaitAsync(TimeSpan.FromSeconds(10));
        for (var i = 0; i < 100 && vm.Cards.Any(c => c.VerifyClass == "loading"); i++) await ctx.Driver.PumpAsync(30);
        await ctx.Driver.PumpAsync(200);

        // A check that could not reach Google Drive is no result: yesterday's passes stand.
        foreach (var b in new[] { localC, localD })
        {
            Assert.True(Card(b).VerifyClass == "ok", $"{b.Name}: {Card(b).VerifyLabel} ({Card(b).VerifyClass})");
            Assert.Equal("Restore check passed · 1d ago", Card(b).VerifyLabel);
        }
        // local_dropbox within its 180 days: no warning, the hover says the check waits.
        Assert.Equal("ok", Card(dropbox).VerifyClass);
        Assert.Contains("could not reach «My Passport»", Card(dropbox).VerifyDetails);
        Assert.DoesNotContain(vm.AffectedBackups, b => b.Id == dropbox.Id);
        // The skips this morning are within the quiet period, counted from
        // yesterday's backups (the window's settings hold no run results).
        foreach (var b in new[] { localC, localD, dropbox })
            Assert.True(Card(b).StatusClass == "ok" && Card(b).QuietSkip, $"{b.Name}: {Card(b).StatusClass}");
        Assert.Empty(vm.AffectedBackups);

        // local_c's backup runs, its card opened meanwhile (no run shown yet).
        var running = new BackupCardViewModel(ServiceLocator.Config.Current.Backups.Single(b => b.Id == localC.Id), false, false);
        running.SetRunning(now.AddMinutes(-29));
        await running.CheckHistoryRead.WaitAsync(TimeSpan.FromSeconds(10));
        await ctx.Driver.PumpAsync(100);
        Assert.True(running.HasRestorableRun);
        Assert.NotEqual("No checks yet: nothing backed up so far", running.VerifyLabel);
        running.Dispose();

        // local_d's data check queued behind local_c's backup.
        var d = Card(localD);
        d.RunningOperation = "check"; d.RunningActivity = "Data check (1 GiB sample) (1 of 2)";
        d.SetRun(CardRun.Queued); d.QueuedReason = "waiting for local_c (same destination) before cleanup and checks";
        var tip = d.CheckTooltip;
        Assert.StartsWith("Data check (1 GiB sample) (1 of 2)\nQueued: waiting for local_c (same destination) before cleanup and checks\n", tip);
        Assert.DoesNotContain("Running for", tip);
        Assert.Contains("Its latest result: passed 1d ago", tip);
        Assert.DoesNotContain("Restore check failed", tip);
        d.SetRun(CardRun.None); d.RunningActivity = ""; d.RunningOperation = "backup";
        await ctx.Driver.PumpAsync(100);

        ctx.Snapshot(host, "health-after-a-wake-without-network",
            "Every tile green, no banner. local_c and local_d: Last backup quiet (this morning's skip within the grace period, counted from yesterday's backup), Backup health green 'Restore check passed · 1d ago' although this morning's checks could not reach Google Drive (no such host); local_dropbox: green within its 180-day grace period although its data check waits for its drive. Hover of local_d's queued data check: " + tip.Replace("\n", " / "));
    }
}
