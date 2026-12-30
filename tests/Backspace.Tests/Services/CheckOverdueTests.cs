using System;
using System.Collections.Generic;
using System.Linq;
using Backspace.Models;
using Backspace.Services;
using Xunit;

namespace Backspace.Tests.Services;

/// <summary>U174 (9 November 2026): a monthly check (and its test restore)
/// that found local_dropbox's drive unplugged runs right after the next
/// backup that reaches the drive, once; nothing else changes.</summary>
public sealed class CheckOverdueTests
{
    private static readonly DateTime T0 = new(2026, 12, 1, 7, 0, 0, DateTimeKind.Utc);
    private readonly Destination _drive = new() { Name = "My Passport", Kind = DestinationKind.ExternalDrive, ExpectedDriveLetter = "M", ExpectedVolumeLabel = "My Passport" };
    private readonly Destination _cloud = new() { Name = "Google Drive", Kind = DestinationKind.GoogleDrive };

    private Backup Backup()
    {
        var backup = new Backup { Name = "local_dropbox", Checks = BackupCheck.FromLegacy(new BackupSchedule { Frequency = ScheduleFrequency.Monthly }, false, true, null) };
        backup.Targets.Add(new BackupTarget { DestinationId = _drive.Id, StorageName = "default" });
        backup.Targets.Add(new BackupTarget { DestinationId = _cloud.Id, StorageName = "default" });
        return backup;
    }

    private static RunRecord Run(Backup backup, RunKind kind, DateTime at, BackupRunStatus status, params CellOutcome[] cells)
    {
        var run = new RunRecord { BackupId = backup.Id, Kind = kind, StartedUtc = at, EndedUtc = at.AddMinutes(5), Status = status };
        run.Cells.AddRange(cells);
        return run;
    }

    private static CellOutcome Cell(Destination d, BackupRunStatus status, bool unavailable = false) => new()
    {
        DestinationName = d.Name, StorageName = "default", Status = status, DestinationUnavailable = unavailable,
        Summary = unavailable ? "Drive M: is not connected" : "",
    };

    private IEnumerable<Destination> Destinations => new[] { _drive, _cloud };

    /// <summary>U463: --check NAME through the background service answers for
    /// every check of the backup, whichever failed.</summary>
    [Theory]
    [InlineData(BackupRunStatus.Failed, BackupRunStatus.Success, BackupRunStatus.Failed, 0)]
    [InlineData(BackupRunStatus.Success, BackupRunStatus.Failed, BackupRunStatus.Failed, 1)]
    [InlineData(BackupRunStatus.Success, BackupRunStatus.Skipped, BackupRunStatus.Warning, 1)]
    [InlineData(BackupRunStatus.Success, BackupRunStatus.Success, BackupRunStatus.Success, 1)]
    public void A_run_of_several_checks_has_the_result_of_them_all(BackupRunStatus first, BackupRunStatus second, BackupRunStatus expected, int decides)
    {
        var backup = Backup();
        RunRecord[] checks = [Run(backup, RunKind.Check, T0, first), Run(backup, RunKind.Check, T0.AddMinutes(6), second)];
        var earlier = Run(backup, RunKind.Check, T0.AddDays(-1), BackupRunStatus.Failed);
        var outcome = CheckRunWording.OutcomeOf(RunKind.Check, [checks[1], earlier, checks[0]], T0)!;
        Assert.Equal(expected, outcome.Status);
        Assert.Equal(checks[decides].Id, outcome.Id); // one the history has
        Assert.Null(CheckRunWording.OutcomeOf(RunKind.Prune, checks, T0));
        var cleanup = Run(backup, RunKind.Prune, T0, BackupRunStatus.Success);
        Assert.Same(cleanup, CheckRunWording.OutcomeOf(RunKind.Prune, [cleanup, .. checks], T0));
    }

    /// <summary>U463: a cleanup says it runs again after a later backup when a
    /// lost connection, a mounted snapshot, Quit or Stop kept it from its end.</summary>
    [Fact]
    public void A_cleanup_waits_until_one_ran_to_its_end()
    {
        var backup = Backup();
        backup.PruneSchedule = new BackupSchedule();
        string[] Waiting(params RunRecord[] runs) => CheckOverdue.CleanupWaiting(backup, runs, Destinations).Select(t => t.DestinationId).ToArray();
        var missed = Run(backup, RunKind.Prune, T0, BackupRunStatus.Warning, Cell(_drive, BackupRunStatus.Skipped, unavailable: true), Cell(_cloud, BackupRunStatus.Success));
        var cut = Run(backup, RunKind.Prune, T0.AddDays(1), BackupRunStatus.Skipped, Cell(_drive, BackupRunStatus.Skipped));
        Assert.Equal([_drive.Id], Waiting(missed));
        Assert.Equal([_drive.Id], Waiting(missed, cut));
        Assert.Equal([_drive.Id], Waiting(cut));
        foreach (var ended in new[] { BackupRunStatus.Success, BackupRunStatus.Warning, BackupRunStatus.Failed })
            Assert.Empty(Waiting(missed, cut, Run(backup, RunKind.Prune, T0.AddDays(2), ended, Cell(_drive, ended))));
        // Cut by the longest run: once per schedule, not after each backup.
        cut.EndedUtc = cut.StartedUtc.AddDays(1);
        Assert.Empty(CheckOverdue.CleanupWaiting(backup, [cut], Destinations, TimeSpan.FromDays(1)));
        Assert.Single(CheckOverdue.CleanupWaiting(backup, [cut], Destinations, TimeSpan.FromDays(7)));
        backup.PruneSchedule = null;
        Assert.Empty(Waiting(missed, cut));
    }

    [Fact]
    public void A_check_that_missed_the_unplugged_drive_runs_after_the_next_backup_that_reaches_it()
    {
        var backup = Backup();
        var history = new List<RunRecord>
        {
            Run(backup, RunKind.Check, T0, BackupRunStatus.Warning, Cell(_drive, BackupRunStatus.Skipped, unavailable: true), Cell(_cloud, BackupRunStatus.Success)),
        };
        // A check recorded before checks were a list counts for both entries.
        var waiting = CheckOverdue.For(backup, history, Destinations);
        Assert.Equal(2, waiting.Count);
        Assert.All(waiting, w => Assert.Equal(_drive.Id, w.Target.DestinationId));

        // The daily backup with the drive still unplugged: still waiting.
        var unplugged = Run(backup, RunKind.Backup, T0.AddHours(14), BackupRunStatus.Warning, Cell(_drive, BackupRunStatus.Skipped), Cell(_cloud, BackupRunStatus.Success));
        Assert.Empty(CheckOverdue.DueAfter(backup, unplugged, history, Destinations));
        // A failed backup: still waiting, and still shown as overdue.
        var failed = Run(backup, RunKind.Backup, T0.AddDays(1), BackupRunStatus.Failed, Cell(_drive, BackupRunStatus.Failed), Cell(_cloud, BackupRunStatus.Success));
        Assert.Empty(CheckOverdue.DueAfter(backup, failed, history, Destinations));
        history.AddRange([unplugged, failed]);
        Assert.Equal(2, CheckOverdue.For(backup, history, Destinations).Count);

        // The drive is back and the backup reaches it: the check is due, for that drive only.
        var plugged = Run(backup, RunKind.Backup, T0.AddDays(9), BackupRunStatus.Success, Cell(_drive, BackupRunStatus.Success), Cell(_cloud, BackupRunStatus.Success));
        var due = CheckOverdue.DueAfter(backup, plugged, history, Destinations);
        Assert.Equal(2, due.Count);
        Assert.All(due, w => Assert.Equal(_drive.Id, w.Target.DestinationId));

        // Once it ran there, whatever its result, nothing is due any more.
        history.Add(plugged);
        history.Add(Run(backup, RunKind.Check, T0.AddDays(9).AddMinutes(10), BackupRunStatus.Failed, Cell(_drive, BackupRunStatus.Failed)));
        Assert.Empty(CheckOverdue.For(backup, history, Destinations));
        Assert.Empty(CheckOverdue.DueAfter(backup, plugged, history, Destinations));
    }

    /// <summary>U344 (owner, 8 December 2026: "the health checks show a
    /// warning waiting for the Destination even though backup never completed
    /// fully. Only one of the two sources"): a backup cut short after a source,
    /// by an update, Quit or you, reaches no destination: the waiting check
    /// runs after the backup that completes.</summary>
    [Fact]
    public void A_backup_cut_short_after_a_source_runs_no_waiting_check()
    {
        var backup = Backup();
        var history = new List<RunRecord>
        {
            Run(backup, RunKind.Check, T0, BackupRunStatus.Warning, Cell(_drive, BackupRunStatus.Skipped, unavailable: true), Cell(_cloud, BackupRunStatus.Success)),
        };
        foreach (var cut in new[] { (Action<RunRecord>)(r => r.Interrupted = true), r => r.CutShort = true, r => r.StoppedByYou = true })
        {
            var partial = Run(backup, RunKind.Backup, T0.AddDays(1), BackupRunStatus.Warning, Cell(_drive, BackupRunStatus.Success), Cell(_cloud, BackupRunStatus.Success));
            cut(partial);
            Assert.Empty(CheckOverdue.Reached(backup, partial, Destinations));
            Assert.Empty(CheckOverdue.DueAfter(backup, partial, history, Destinations));
        }
        // The same backup run to its end: due.
        var whole = Run(backup, RunKind.Backup, T0.AddDays(2), BackupRunStatus.Success, Cell(_drive, BackupRunStatus.Success), Cell(_cloud, BackupRunStatus.Success));
        Assert.NotEmpty(CheckOverdue.DueAfter(backup, whole, history, Destinations));
    }

    [Fact]
    public void A_check_that_failed_for_another_reason_or_ran_never_adds_a_run()
    {
        var backup = Backup();
        var plugged = Run(backup, RunKind.Backup, T0.AddDays(2), BackupRunStatus.Success, Cell(_drive, BackupRunStatus.Success), Cell(_cloud, BackupRunStatus.Success));
        // Not missed at all.
        var ran = new List<RunRecord> { Run(backup, RunKind.Check, T0, BackupRunStatus.Success, Cell(_drive, BackupRunStatus.Success), Cell(_cloud, BackupRunStatus.Success)) };
        Assert.Empty(CheckOverdue.DueAfter(backup, plugged, ran, Destinations));
        // Failed on the drive for another reason (the repository is damaged).
        var broken = new List<RunRecord> { Run(backup, RunKind.Check, T0, BackupRunStatus.Failed, Cell(_drive, BackupRunStatus.Failed), Cell(_cloud, BackupRunStatus.Success)) };
        Assert.Empty(CheckOverdue.DueAfter(backup, plugged, broken, Destinations));
        // Skipped for another reason (stopped, metered network).
        var stopped = new List<RunRecord> { Run(backup, RunKind.Check, T0, BackupRunStatus.Skipped, Cell(_drive, BackupRunStatus.Skipped), Cell(_cloud, BackupRunStatus.Skipped)) };
        Assert.Empty(CheckOverdue.DueAfter(backup, plugged, stopped, Destinations));
        // No check schedule any more: nothing waits.
        var missed = new List<RunRecord> { Run(backup, RunKind.Check, T0, BackupRunStatus.Skipped, Cell(_drive, BackupRunStatus.Skipped, unavailable: true)) };
        Assert.Equal(2, CheckOverdue.DueAfter(backup, plugged, missed, Destinations).Count);
        foreach (var check in backup.Checks) check.Schedule = null;
        Assert.Empty(CheckOverdue.DueAfter(backup, plugged, missed, Destinations));
        Assert.Empty(CheckOverdue.For(backup, missed, Destinations));
    }

    [Fact]
    public void Each_check_entry_waits_on_its_own()
    {
        // U179: the structure check ran on the drive after it came back; the
        // test restore did not. Only the test restore still waits.
        var backup = Backup();
        var structure = backup.Checks.Single(c => c.Kind == CheckKind.Structure);
        var restore = backup.Checks.Single(c => c.Kind == CheckKind.TestRestore);
        var missed = Run(backup, RunKind.Check, T0, BackupRunStatus.Skipped, Cell(_drive, BackupRunStatus.Skipped, unavailable: true));
        missed.CheckId = restore.Id;
        var history = new List<RunRecord> { missed };
        Assert.Equal(restore.Id, Assert.Single(CheckOverdue.For(backup, history, Destinations)).Check.Id);
        var ranStructure = Run(backup, RunKind.Check, T0.AddDays(1), BackupRunStatus.Success, Cell(_drive, BackupRunStatus.Success));
        ranStructure.CheckId = structure.Id;
        history.Add(ranStructure);
        Assert.Equal(restore.Id, Assert.Single(CheckOverdue.For(backup, history, Destinations)).Check.Id);
        var ranRestore = Run(backup, RunKind.Check, T0.AddDays(2), BackupRunStatus.Success, Cell(_drive, BackupRunStatus.Success));
        ranRestore.CheckId = restore.Id;
        history.Add(ranRestore);
        Assert.Empty(CheckOverdue.For(backup, history, Destinations));
    }

    [Fact]
    public void The_card_says_it_waits_for_the_drive_without_alarm_but_a_failure_comes_first()
    {
        var backup = Backup();
        var history = new[] { Run(backup, RunKind.Check, T0, BackupRunStatus.Skipped, Cell(_drive, BackupRunStatus.Skipped, unavailable: true)) };
        var waiting = CheckOverdue.For(backup, history, Destinations);
        var incomplete = new BackupCheckState("Check incomplete · 3d ago", "stale", "", "");
        var shown = CheckOverdue.Shown(incomplete, backup, waiting);
        Assert.Equal("Checks overdue: waits for the drive", shown.Label);
        Assert.NotEqual("fail", shown.Tone);
        Assert.Contains("«My Passport»", shown.Details);
        Assert.Contains("right after the next backup", shown.Details);
        backup.Checks.RemoveAll(c => c.Kind == CheckKind.TestRestore);
        Assert.Equal("Structure check overdue: waits for the drive", CheckOverdue.Shown(incomplete, backup, CheckOverdue.For(backup, history, Destinations)).Label);

        var failure = new BackupCheckState("Check needs attention · 3d ago", "fail", "", "");
        Assert.Same(failure, CheckOverdue.Shown(failure, backup, waiting));
        Assert.Same(incomplete, CheckOverdue.Shown(incomplete, backup, []));
    }
}
