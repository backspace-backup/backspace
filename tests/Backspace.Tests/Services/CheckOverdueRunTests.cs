using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Backspace.Models;
using Backspace.Services;
using Backspace.Tests.TestHelpers;
using Xunit;

namespace Backspace.Tests.Services;

/// <summary>U174 through the orchestrator and the real engine: the scheduled
/// check finds the drive missing and waits; the next backup that reaches the
/// drive runs it, once; a backup that doesn't leaves it waiting.</summary>
public sealed class CheckOverdueRunTests
{
    [Fact]
    public async Task A_check_that_found_the_drive_missing_runs_after_the_next_backup_there_once()
    {
        if (!OperatingSystem.IsWindows()) return; // Drive letters are Windows-only.
        if (!ServiceLocator.Initialized) ServiceLocator.InitializeCore();
        ServiceLocator.Config.Update(cfg => { cfg.Backups.Clear(); cfg.Destinations.Clear(); });
        using var ws = new TempWorkspace("check-overdue");
        var src = ws.Sub("src");
        SyntheticFileTree.Generate(src, seed: 21, targetBytes: 50_000);
        var used = DriveInfo.GetDrives().Select(d => char.ToUpperInvariant(d.Name[0])).ToHashSet();
        var absent = Enumerable.Range('G', 20).Select(c => (char)c).Last(c => !used.Contains(c)).ToString();
        var dest = new Destination { Name = "Passport", Kind = DestinationKind.LocalFolder, PathOrSubpath = ws.Sub("storage"), Encrypted = false };
        var backup = new Backup
        {
            Name = "OverdueTest", SourcePaths = { src }, PruneSchedule = new BackupSchedule(),
            Checks = { new BackupCheck { Kind = CheckKind.Structure, Schedule = new BackupSchedule() } },
            UseVss = false, VssDisabledAcknowledged = true, AbortOnMeteredNetwork = false, Threads = 1,
        };
        backup.Targets.Add(new BackupTarget { DestinationId = dest.Id, StorageName = "default" });
        ServiceLocator.Config.Update(cfg => { cfg.Destinations.Add(dest); cfg.Backups.Add(backup); });
        var orchestrator = ServiceLocator.Orchestrator;
        int Checks() => ServiceLocator.Logs.LoadHistoryByBackupId(backup.Id).Count(r => r.Kind == RunKind.Check);

        // A first backup so the storage exists; its check, never run, follows it (U283).
        Assert.Equal(BackupRunStatus.Success, (await orchestrator.RunBackupAsync(backup, CancellationToken.None)).Status);
        Assert.Equal(1, Checks());

        // The drive is "unplugged": it is expected at a letter no drive has.
        ServiceLocator.Config.Update(cfg => cfg.Destinations.Single(d => d.Id == dest.Id).ExpectedDriveLetter = absent);
        var missed = await orchestrator.RunCheckAsync(ServiceLocator.Config.Current.Backups.Single(), CancellationToken.None);
        Assert.Equal(BackupRunStatus.Skipped, missed.Status);
        Assert.True(Assert.Single(missed.Cells).DestinationUnavailable);
        Assert.Contains("right after the next backup", missed.Summary);

        // A backup while it is still unplugged doesn't reach it: no check.
        var skipped = await orchestrator.RunBackupAsync(ServiceLocator.Config.Current.Backups.Single(), CancellationToken.None);
        Assert.NotEqual(BackupRunStatus.Success, skipped.Status);
        Assert.Equal(2, Checks());

        // Plugged in again: the backup succeeds and the check follows it.
        ServiceLocator.Config.Update(cfg => cfg.Destinations.Single(d => d.Id == dest.Id).ExpectedDriveLetter = null);
        Assert.Equal(BackupRunStatus.Success, (await orchestrator.RunBackupAsync(ServiceLocator.Config.Current.Backups.Single(), CancellationToken.None)).Status);
        var after = ServiceLocator.Logs.LoadHistoryByBackupId(backup.Id).Where(r => r.Kind == RunKind.Check).OrderBy(r => r.StartedUtc).ToList();
        Assert.Equal(3, after.Count);
        Assert.Equal(BackupRunStatus.Success, after[^1].Status);
        Assert.False(after[^1].Cells.Single().DestinationUnavailable);

        // Once: the next backup adds no check.
        Assert.Equal(BackupRunStatus.Success, (await orchestrator.RunBackupAsync(ServiceLocator.Config.Current.Backups.Single(), CancellationToken.None)).Status);
        Assert.Equal(3, Checks());

        // U463: a second destination failed its check while the drive was away.
        // The check that waited for the drive takes it along.
        var disk = new Destination { Name = "Disk", Kind = DestinationKind.LocalFolder, PathOrSubpath = ws.Sub("disk"), Encrypted = false };
        ServiceLocator.Config.Update(cfg => { cfg.Destinations.Add(disk); cfg.Backups.Single().Targets.Add(new BackupTarget { DestinationId = disk.Id, StorageName = "default" }); });
        var now = DateTime.UtcNow;
        ServiceLocator.Logs.AppendRun(new RunRecord
        {
            BackupId = backup.Id, BackupName = backup.Name, Kind = RunKind.Check, CheckId = backup.Checks[0].Id, CheckKind = CheckKind.Structure, StartedUtc = now, EndedUtc = now, Status = BackupRunStatus.Failed,
            Cells = { new CellOutcome { SourcePath = src, DestinationName = "Disk", Status = BackupRunStatus.Failed },
                new CellOutcome { SourcePath = src, DestinationName = "Passport", Status = BackupRunStatus.Skipped, DestinationUnavailable = true } },
            Checks = { new BackupCheckResult { Depth = CheckDepth.RepositoryStructure, Status = BackupRunStatus.Failed, EndedUtc = now, TargetKey = disk.Id + "/default", DestinationName = "Disk" } },
        });
        Assert.Equal(BackupRunStatus.Success, (await orchestrator.RunBackupAsync(ServiceLocator.Config.Current.Backups.Single(), CancellationToken.None)).Status);
        var both = ServiceLocator.Logs.LoadHistoryByBackupId(backup.Id).Where(r => r.Kind == RunKind.Check).MaxBy(r => r.StartedUtc)!;
        Assert.Equal(new[] { "Disk", "Passport" }, both.Cells.Select(c => c.DestinationName).Order());
        Assert.All(both.Cells, c => Assert.Equal(BackupRunStatus.Success, c.Status));
    }
    /// <summary>A cleanup with its own schedule that found the drive missing
    /// says it runs after the next backup there. It never did (U463).</summary>
    [Fact]
    public async Task A_cleanup_that_found_the_drive_missing_runs_after_the_next_backup_there_once()
    {
        if (!OperatingSystem.IsWindows()) return; // Drive letters are Windows-only.
        if (!ServiceLocator.Initialized) ServiceLocator.InitializeCore();
        ServiceLocator.Config.Update(cfg => { cfg.Backups.Clear(); cfg.Destinations.Clear(); });
        using var ws = new TempWorkspace("cleanup-overdue");
        var src = ws.Sub("src");
        SyntheticFileTree.Generate(src, seed: 21, targetBytes: 50_000);
        var used = DriveInfo.GetDrives().Select(d => char.ToUpperInvariant(d.Name[0])).ToHashSet();
        var absent = Enumerable.Range('G', 20).Select(c => (char)c).Last(c => !used.Contains(c)).ToString();
        var dest = new Destination { Name = "Passport", Kind = DestinationKind.LocalFolder, PathOrSubpath = ws.Sub("storage"), Encrypted = false };
        var backup = new Backup { Name = "OverdueCleanup", SourcePaths = { src }, PruneSchedule = new BackupSchedule(), KeepPolicy = "1",
            UseVss = false, VssDisabledAcknowledged = true, AbortOnMeteredNetwork = false, Threads = 1 };
        backup.Targets.Add(new BackupTarget { DestinationId = dest.Id, StorageName = "default" });
        ServiceLocator.Config.Update(cfg => { cfg.Destinations.Add(dest); cfg.Backups.Add(backup); });
        var orchestrator = ServiceLocator.Orchestrator;
        Backup Now() => ServiceLocator.Config.Current.Backups.Single();
        int Cleanups() => ServiceLocator.Logs.LoadHistoryByBackupId(backup.Id).Count(r => r.Kind == RunKind.Prune);

        // Backups alone never clean up: its schedule does.
        for (var i = 0; i < 2; i++) Assert.Equal(BackupRunStatus.Success, (await orchestrator.RunBackupAsync(Now(), CancellationToken.None)).Status);
        Assert.Equal(0, Cleanups());

        ServiceLocator.Config.Update(cfg => cfg.Destinations.Single().ExpectedDriveLetter = absent);
        var missed = await orchestrator.RunPruneAsync(Now(), CancellationToken.None);
        Assert.True(Assert.Single(missed.Cells).DestinationUnavailable);
        await orchestrator.RunBackupAsync(Now(), CancellationToken.None);
        Assert.Equal(1, Cleanups());

        ServiceLocator.Config.Update(cfg => cfg.Destinations.Single().ExpectedDriveLetter = null);
        Assert.Equal(BackupRunStatus.Success, (await orchestrator.RunBackupAsync(Now(), CancellationToken.None)).Status);
        Assert.Equal(2, Cleanups());
        Assert.False(ServiceLocator.Logs.LoadHistoryByBackupId(backup.Id).Where(r => r.Kind == RunKind.Prune).MaxBy(r => r.StartedUtc)!.Cells.Single().DestinationUnavailable);
        // Once: its schedule goes on from there.
        Assert.Equal(BackupRunStatus.Success, (await orchestrator.RunBackupAsync(Now(), CancellationToken.None)).Status);
        Assert.Equal(2, Cleanups());
    }
}
