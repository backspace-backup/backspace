using System;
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
/// U344 (owner, 8 December 2026): an update stopped a two-source first backup
/// after its first source; "now the health checks show a warning waiting for
/// the Destination even though backup never completed fully. Only one of the
/// two sources." A backup cut short after a source is no first backup: a
/// check that found its destination away earlier is no warning until the
/// first backup has run to its end, and Backup health stays neutral.
/// </summary>
[Collection(ScenarioCollection.Name)]
public sealed class S133_HealthAfterAFirstBackupCutShort : ScenarioBase
{
    protected override string ScenarioName => "S133-health-after-a-first-backup-cut-short";

    [AvaloniaFact] public async Task Run_S133() => await Run();

    protected override async Task RunAsync(ScenarioContext ctx)
    {
        var now = DateTime.UtcNow;
        var drive = new Destination { Name = "Backup drive", Kind = DestinationKind.LocalFolder, PathOrSubpath = ctx.MakeLocalDestination("drive") };
        var backup = new Backup { Name = "Christine", SourcePaths = { ctx.MakeSource("C", targetBytes: 4096), ctx.MakeSource("D", targetBytes: 4096) },
            Schedule = TestSchedules.DueInAnHour(), CreatedUtc = now.AddDays(-3),
            Checks = { new BackupCheck { Kind = CheckKind.DataSample, Schedule = new BackupSchedule { Frequency = ScheduleFrequency.Monthly, TimeOfDay = TimeSpan.FromHours(21) } } } };
        backup.Targets.Add(new BackupTarget { DestinationId = drive.Id, StorageName = "default" });
        ServiceLocator.Config.Update(cfg => { cfg.Destinations.Add(drive); cfg.Backups.Add(backup); });

        // A check that found the drive away, then the first backup, stopped
        // for the update after its first source, as 1.1.95 recorded it.
        ServiceLocator.Logs.AppendRun(new RunRecord { BackupId = backup.Id, BackupName = backup.Name, Kind = RunKind.Check, CheckKind = CheckKind.DataSample,
            CheckId = backup.Checks[0].Id, StartedUtc = now.AddHours(-3), EndedUtc = now.AddHours(-3).AddMinutes(1), Status = BackupRunStatus.Skipped,
            Summary = "Data check (1 GiB sample) waits for «Backup drive»: the drive is not plugged in",
            Cells = { new CellOutcome { DestinationId = drive.Id, DestinationName = drive.Name, StorageName = "default", Status = BackupRunStatus.Skipped,
                Summary = "the drive is not plugged in", DestinationUnavailable = true } } });
        ServiceLocator.Logs.AppendRun(new RunRecord { BackupId = backup.Id, BackupName = backup.Name, Kind = RunKind.Backup,
            StartedUtc = now.AddHours(-2), EndedUtc = now.AddMinutes(-5), Status = BackupRunStatus.Warning, StoppedByYou = true,
            Summary = "Stopped by you · C:\\ backed up, D:\\ not started",
            Cells = { new CellOutcome { DestinationId = drive.Id, DestinationName = drive.Name, StorageName = "default", Status = BackupRunStatus.Warning, Summary = "C:\\ backed up; D:\\ stopped" } } });

        using var main = new MainWindowViewModel();
        var host = ctx.Driver.Show(new MainWindow { Width = 1300, Height = 900, DataContext = main });
        var vm = (BackupsViewModel)host.GetVisualDescendants().OfType<BackupsView>().Single().DataContext!;
        var card = vm.Cards.Single(c => c.Id == backup.Id);
        await card.CheckHistoryRead.WaitAsync(TimeSpan.FromSeconds(10));
        for (var i = 0; i < 100 && card.VerifyClass == "loading"; i++) await ctx.Driver.PumpAsync(30);
        await ctx.Driver.PumpAsync(200);

        Assert.True(card.VerifyClass is not ("warn" or "fail"), $"{card.VerifyLabel} ({card.VerifyClass})");
        Assert.DoesNotContain("could not reach", card.VerifyDetails);
        Assert.DoesNotContain("waits for", card.VerifyLabel);
        // Neutral, and honest: it ran, but its first backup has not finished.
        var named = Assert.Single(vm.AffectedBackups, b => b.Id == backup.Id);
        Assert.Equal("idle", named.StatusClass);
        Assert.Equal("Its first backup hasn't finished yet", named.Reason);
        Assert.Equal("1 backup hasn't finished its first backup", vm.HealthHeadline);
        Assert.Equal("Last activity: 5m ago", vm.HealthDetail);
        Assert.DoesNotContain(vm.AffectedBackups, b => b.StatusClass is "warn" or "fail");
        ctx.Snapshot(host, "first backup cut short, check not waiting",
            "A two-source first backup stopped after its first source, with an earlier data check that found the drive away: Backup health is neutral: “1 backup hasn't finished its first backup”, naming Christine, with no warning and nothing waiting for the destination. Checks start once the first backup has run to its end.");
    }
}
