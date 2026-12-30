using System;
using Backspace.Models;
using Backspace.Services;
using Xunit;

namespace Backspace.Tests.Services;

/// <summary>U157: a backup run by the background service leaves the settings'
/// LastSuccessUtc empty; its success is in the run history. Restore files,
/// Mount and Test restore must still be offered.</summary>
public sealed class RestorableRunsTests
{
    private static RunRecord Run(string backupId, BackupRunStatus status, RunKind kind = RunKind.Backup, BackupRunStatus? cell = null)
    {
        var run = new RunRecord { BackupId = backupId, Kind = kind, Status = status,
            StartedUtc = DateTime.UtcNow.AddMinutes(-20), EndedUtc = DateTime.UtcNow };
        if (cell is { } c) run.Cells.Add(new CellOutcome { SourcePath = @"C:\", DestinationName = "Google Drive", Status = c });
        return run;
    }

    [Fact]
    public void A_background_success_counts_when_the_settings_show_none()
    {
        var backup = new Backup { Name = "local_c" };
        Assert.Null(backup.LastSuccessUtc);
        Assert.True(RestorableRuns.Any(backup, new[] { Run(backup.Id, BackupRunStatus.Success) }));
    }

    [Fact]
    public void An_earlier_success_counts_after_a_later_failure()
        => Assert.True(RestorableRuns.Any(new Backup { Id = "b" },
            new[] { Run("b", BackupRunStatus.Failed), Run("b", BackupRunStatus.Warning) }));

    [Fact]
    public void A_failed_run_whose_one_step_succeeded_stored_something()
        => Assert.True(RestorableRuns.Any(new Backup { Id = "b" }, new[] { Run("b", BackupRunStatus.Failed, cell: BackupRunStatus.Success) }));

    /// <summary>U463: erasing clears the last backup in the window's settings
    /// only; the Windows service keeps its own, and checked a backup with
    /// nothing in it.</summary>
    [Fact]
    public void A_last_backup_the_settings_still_name_is_none_once_erased()
    {
        var backup = new Backup { Id = "b", LastSuccessUtc = DateTime.UtcNow, LastRunEndUtc = DateTime.UtcNow, LastRunStatus = BackupRunStatus.Success,
            Targets = { new BackupTarget { DestinationId = "disk" } } };
        var run = Run("b", BackupRunStatus.Success);
        var erase = new RunRecord { BackupId = "b", Kind = RunKind.Erase, Status = BackupRunStatus.Success, ErasedDestinationId = "disk", ErasedStorageName = "default",
            StartedUtc = DateTime.UtcNow.AddMinutes(1), EndedUtc = DateTime.UtcNow.AddMinutes(2) };
        Assert.True(RestorableRuns.FirstBackupDone(backup, [run]));
        Assert.False(RestorableRuns.FirstBackupDone(backup, [run, erase]));
        Assert.False(RestorableRuns.Any(backup, [run, erase]));
        Assert.Null(RestorableRuns.SuccessInSettings(backup, [run, erase]));
        // Another destination still has it, or it was backed up again since.
        backup.Targets.Add(new BackupTarget { DestinationId = "usb" });
        Assert.True(RestorableRuns.FirstBackupDone(backup, [run, erase]));
        backup.Targets.RemoveAt(1);
        backup.LastSuccessUtc = DateTime.UtcNow.AddMinutes(5);
        Assert.True(RestorableRuns.FirstBackupDone(backup, [run, erase]));
    }

    /// <summary>U463: --status said the last check passed 90 days ago, from the
    /// settings, over one that failed yesterday in the service.</summary>
    [Fact]
    public void The_status_command_gives_the_newest_check_of_any_kind()
    {
        var backup = new Backup { Id = "b", LastVerifyUtc = DateTime.UtcNow.AddDays(-90), LastVerifyPass = true, LastVerifySummary = "10 of 10 files identical" };
        Assert.True((bool)AgentCommands.LastCheck(backup, [])!["passed"]!);
        var failed = new RunRecord { BackupId = "b", Kind = RunKind.Check, CheckKind = CheckKind.Structure, StartedUtc = DateTime.UtcNow.AddDays(-1), EndedUtc = DateTime.UtcNow.AddDays(-1),
            Status = BackupRunStatus.Failed, Summary = "The storage is damaged" };
        var last = AgentCommands.LastCheck(backup, [failed])!;
        Assert.False((bool)last["passed"]!);
        Assert.Equal("The storage is damaged", (string)last["summary"]!);
        Assert.Null(AgentCommands.LastCheck(new Backup(), []));
    }

    [Fact]
    public void Nothing_stored_by_failures_skips_checks_or_other_backups()
    {
        var backup = new Backup { Id = "b" };
        Assert.False(RestorableRuns.Any(backup, Array.Empty<RunRecord>()));
        Assert.False(RestorableRuns.Any(backup, new[]
        {
            Run("b", BackupRunStatus.Failed, cell: BackupRunStatus.Failed),
            Run("b", BackupRunStatus.Skipped),
            Run("b", BackupRunStatus.Success, RunKind.TestRestore),
            Run("other", BackupRunStatus.Success),
            new RunRecord { BackupId = "b", Status = BackupRunStatus.Running, StartedUtc = DateTime.UtcNow },
        }));
    }
}
