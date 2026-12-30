using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Backspace.Models;
using Backspace.Services;
using Backspace.Services.Platform;
using Xunit;

namespace Backspace.Tests.Services;

/// <summary>
/// U266 (owner, 27 November 2026: "If after running a backup, a check is
/// overdue, it'd make sense to queue it after the backup so it isn't delayed
/// further") and U268 ("if I run a manual check, a scheduled check within X
/// time should be ignored (no point)"); the proposal approved with "OK for
/// 1-4". A check interrupted, failed or overdue runs once after its backup's
/// next successful run; a scheduled check is passed over when the same check
/// passed less than half its period before.
/// </summary>
public sealed class CheckTimingTests : IDisposable
{
    private readonly string _state = Path.Combine(Path.GetTempPath(), "backspace-checks-" + Guid.NewGuid().ToString("N") + ".json");
    public void Dispose() { try { File.Delete(_state); } catch { } }

    private static DateTime Local(int day, int hour, int minute = 0)
        => new DateTime(2026, 11, day, hour, minute, 0, DateTimeKind.Local).ToUniversalTime();

    // Wednesday 25 November 2026; the check runs on Sundays at 21:00.
    private static (Backup Backup, BackupCheck Check) Setup()
    {
        var check = new BackupCheck
        {
            Kind = CheckKind.DataSample,
            Schedule = new BackupSchedule { Frequency = ScheduleFrequency.Weekly, WeeklyDaysBitmask = 1 << (int)DayOfWeek.Sunday, TimeOfDay = TimeSpan.FromHours(21) },
        };
        var backup = new Backup
        {
            Name = "local_c", CreatedUtc = Local(1, 9),
            Schedule = new BackupSchedule { Frequency = ScheduleFrequency.Daily, TimeOfDay = TimeSpan.FromHours(20), RequireNetwork = false },
            Checks = [check],
        };
        return (backup, check);
    }

    private static RunRecord BackupRun(Backup b, DateTime ended, BackupRunStatus status = BackupRunStatus.Success)
        => new() { BackupId = b.Id, Kind = RunKind.Backup, StartedUtc = ended.AddMinutes(-10), EndedUtc = ended, Status = status };

    private static RunRecord CheckRun(Backup b, BackupCheck c, DateTime ended, BackupRunStatus status = BackupRunStatus.Success, bool stoppedByYou = false, CheckKind? kind = null)
        => new() { BackupId = b.Id, Kind = RunKind.Check, CheckId = c.Id, CheckKind = kind ?? c.Kind, StartedUtc = ended.AddMinutes(-5), EndedUtc = ended, Status = status, StoppedByYou = stoppedByYou };

    [Fact]
    public void A_check_that_failed_runs_after_the_next_successful_backup_once()
    {
        var (b, c) = Setup();
        var now = Local(25, 20, 30);
        // local_c on 27 November: its check of 17 November failed; then it backed up.
        var history = new List<RunRecord> { CheckRun(b, c, Local(17, 7), BackupRunStatus.Failed), BackupRun(b, Local(25, 20, 10)) };
        Assert.Equal("its last run did not pass", CheckTiming.FollowUp(b, c, history, now)?.Why);
        Assert.Equal(Local(25, 20, 10), CheckTiming.FollowUp(b, c, history, now)?.BackupUtc);
        // Tried after that backup, whatever it found: not again until the next backup.
        history.Add(CheckRun(b, c, Local(25, 20, 40), BackupRunStatus.Failed));
        Assert.Null(CheckTiming.FollowUp(b, c, history, Local(25, 21)));
        history.Add(BackupRun(b, Local(26, 20, 10)));
        Assert.NotNull(CheckTiming.FollowUp(b, c, history, Local(26, 20, 30)));
    }

    [Fact]
    public void A_check_stopped_or_skipped_runs_after_the_next_backup()
    {
        var (b, c) = Setup();
        // local_d on 25 November: its checks were stopped during the cleanup trouble.
        var stopped = new List<RunRecord> { CheckRun(b, c, Local(22, 21, 30)), CheckRun(b, c, Local(25, 9), BackupRunStatus.Skipped, stoppedByYou: true), BackupRun(b, Local(25, 20, 10)) };
        Assert.Equal("its last run did not finish", CheckTiming.FollowUp(b, c, stopped, Local(25, 20, 30))?.Why);
        var skipped = new List<RunRecord> { CheckRun(b, c, Local(22, 21, 30)), CheckRun(b, c, Local(23, 9), BackupRunStatus.Skipped), BackupRun(b, Local(25, 20, 10)) };
        Assert.Equal("its last run did not finish", CheckTiming.FollowUp(b, c, skipped, Local(25, 20, 30))?.Why);
    }

    [Fact]
    public void An_overdue_check_runs_after_the_backup_and_one_on_time_does_not()
    {
        var (b, c) = Setup();
        // Passed on Sunday 15 November; Sunday 22 November's run never happened.
        var overdue = new List<RunRecord> { CheckRun(b, c, Local(15, 21, 30)), BackupRun(b, Local(25, 20, 10)) };
        Assert.Equal("it is overdue", CheckTiming.FollowUp(b, c, overdue, Local(25, 20, 30))?.Why);
        // The negative cases: passed on 22 November (next is the 29th), no backup since the check, a failed backup.
        var onTime = new List<RunRecord> { CheckRun(b, c, Local(22, 21, 30)), BackupRun(b, Local(25, 20, 10)) };
        Assert.Null(CheckTiming.FollowUp(b, c, onTime, Local(25, 20, 30)));
        var noBackupSince = new List<RunRecord> { BackupRun(b, Local(14, 20, 10)), CheckRun(b, c, Local(15, 21, 30), BackupRunStatus.Failed) };
        Assert.Null(CheckTiming.FollowUp(b, c, noBackupSince, Local(25, 20, 30)));
        var backupFailed = new List<RunRecord> { CheckRun(b, c, Local(15, 21, 30), BackupRunStatus.Failed), BackupRun(b, Local(25, 20, 10), BackupRunStatus.Failed) };
        Assert.Null(CheckTiming.FollowUp(b, c, backupFailed, Local(25, 20, 30)));
        // Without a schedule, a check is not this rule's.
        c.Schedule = null;
        Assert.Null(CheckTiming.FollowUp(b, c, overdue, Local(25, 20, 30)));
    }

    /// <summary>U463: a backup to a disk and a USB drive. The drive was away on
    /// Sunday and its check ran on Friday, once it was back: that pass says
    /// nothing of the disk.</summary>
    [Theory]
    [InlineData(BackupRunStatus.Failed)]
    [InlineData(BackupRunStatus.Success)]
    public void A_pass_at_one_destination_counts_for_that_one_only(BackupRunStatus diskOnSunday)
    {
        var (b, c) = Setup();
        b.Targets = [new() { DestinationId = "disk" }, new() { DestinationId = "usb" }];
        RunRecord Checked(DateTime at, BackupRunStatus status, params (string To, BackupRunStatus Status)[] found)
        {
            var run = CheckRun(b, c, at, status);
            run.Checks = found.Select(f => new BackupCheckResult { Depth = CheckDepth.SavedDataSample, Status = f.Status, EndedUtc = at, TargetKey = f.To + "/default", DestinationName = f.To }).ToList();
            return run;
        }
        RunRecord BackedUp(DateTime at, params string[] to)
        {
            var run = BackupRun(b, at);
            run.Cells = to.Select(d => new CellOutcome { SourcePath = "C:", DestinationName = d, DestinationId = d, Status = BackupRunStatus.Success }).ToList();
            return run;
        }
        string Tone(IReadOnlyList<RunRecord> runs, DateTime now) => BackupCheckHistory.State(b, BackupCheckHistory.Entries(b, runs), now).Tone;
        const BackupRunStatus ok = BackupRunStatus.Success;
        var history = new List<RunRecord> { Checked(Local(22, 21, 30), diskOnSunday == ok ? BackupRunStatus.Skipped : diskOnSunday, ("disk", diskOnSunday)),
            BackedUp(Local(27, 20, 10), "disk", "usb"), Checked(Local(27, 20, 30), ok, ("usb", ok)) };
        // Sunday's check runs: the disk was not checked since the last one.
        Assert.Null(CheckTiming.PassedRecently(b, c, history, Local(29, 21)));
        Assert.Equal(diskOnSunday == ok ? "ok" : "fail", Tone(history, Local(27, 21)));
        Assert.Equal(diskOnSunday != ok, CheckTiming.WantedAt(b, c, history, b.Targets[0], Local(27, 21)));
        Assert.False(CheckTiming.WantedAt(b, c, history, b.Targets[1], Local(27, 21)));
        // The disk is checked again after the next backup only when it failed.
        history.Add(BackedUp(Local(28, 20, 10), "disk", "usb"));
        Assert.Equal(diskOnSunday == ok ? null : "its last run did not pass", CheckTiming.FollowUp(b, c, history, Local(28, 20, 30))?.Why);
        // A backup of the drive alone doesn't ask for the disk's.
        Assert.Null(CheckTiming.FollowUp(b, c, [.. history[..^1], BackedUp(Local(28, 20, 10), "usb")], Local(28, 20, 30)));
        // Both checked, in one run or one after the other: green, and Sunday's is passed over.
        history.Add(Checked(Local(28, 20, 40), ok, ("disk", ok)));
        Assert.Equal("ok", Tone(history, Local(28, 21)));
        Assert.Equal(Local(27, 20, 30), CheckTiming.PassedRecently(b, c, history, Local(29, 21)));
        // The disk taken out of the backup: its failure no longer holds it red.
        b.Targets.RemoveAt(0);
        Assert.Equal("ok", Tone(history[..3], Local(27, 21)));
    }

    [Fact]
    public void A_scheduled_check_is_passed_over_after_a_pass_within_half_its_period()
    {
        var (b, c) = Setup();
        var due = Local(29, 21); // Sunday; half a week is 3.5 days
        Assert.Equal(Local(27, 10), CheckTiming.PassedRecently(b, c, [CheckRun(b, c, Local(27, 10))], due));
        // A deeper check answers for it too: a full read is also a data sample.
        Assert.NotNull(CheckTiming.PassedRecently(b, c, [CheckRun(b, c, Local(27, 10), kind: CheckKind.FullDataRead)], due));
        // The negative cases: 4 days before, failed, stopped, or only a shallower check.
        Assert.Null(CheckTiming.PassedRecently(b, c, [CheckRun(b, c, Local(25, 20))], due));
        Assert.Null(CheckTiming.PassedRecently(b, c, [CheckRun(b, c, Local(28, 10), BackupRunStatus.Failed)], due));
        Assert.Null(CheckTiming.PassedRecently(b, c, [CheckRun(b, c, Local(28, 10), BackupRunStatus.Skipped, stoppedByYou: true)], due));
        Assert.Null(CheckTiming.PassedRecently(b, c, [CheckRun(b, c, Local(28, 10), kind: CheckKind.Structure)], due));
    }

    // ---- through the schedule ----

    private DateTime _now;
    private readonly List<(SchedulePlan Plan, DateTime At)> _runs = [];
    private readonly List<RunRecord> _history = [];

    private ScheduleLoop Loop(Backup backup) => new(new(_state,
        () => SchedulePlan.From(new AppConfig { Backups = [backup] }),
        (plan, _) => { _runs.Add((plan, _now)); return Task.FromResult(true); },
        _ => null, () => false, () => _now, TimeSpan.FromMinutes(1), TimeSpan.FromMilliseconds(20),
        History: _ => _history));

    private ScheduleState.Entry CheckEntry(SchedulePlan plan) => ScheduleState.Load(_state).Entries[plan.Key];

    /// <summary>U400 (owner, 13 December 2026): the catch-up after an update
    /// ended at 19:10 and the same daily backup ran again at 20:00. A scheduled
    /// backup is passed over when a complete one started less than half its
    /// period before; an interrupted one does not count.</summary>
    [Fact]
    public async Task A_scheduled_backup_soon_after_a_complete_catch_up_is_passed_over()
    {
        var (b, _) = Setup();
        b.Checks = [];
        var loop = Loop(b);
        _now = Local(25, 18);
        await loop.TickAsync(default); // the schedule starts: next 20:00
        var plan = SchedulePlan.From(new AppConfig { Backups = [b] }).Single(p => p.Kind == ScheduledTaskKind.Backup);
        Assert.Equal(Local(25, 20), CheckEntry(plan).NextUtc);

        // The catch-up: cut by the update at 18:39 (not complete), then resumed to its end at 19:10.
        _history.Add(new RunRecord { BackupId = b.Id, Kind = RunKind.Backup, StartedUtc = Local(25, 18, 23), EndedUtc = Local(25, 18, 39),
            Status = BackupRunStatus.Skipped, Interrupted = true });
        Assert.Null(BackupTiming.RanRecently(b, b.Schedule, _history, Local(25, 20)));
        _history.Add(new RunRecord { BackupId = b.Id, Kind = RunKind.Backup, StartedUtc = Local(25, 18, 39), EndedUtc = Local(25, 19, 10),
            Status = BackupRunStatus.Success });

        _now = Local(25, 20);
        await loop.TickAsync(default);
        Assert.DoesNotContain(_runs, r => r.Plan.Kind == ScheduledTaskKind.Backup);
        Assert.Equal(Local(26, 20), CheckEntry(plan).NextUtc);

        // The next day it runs: the last complete backup started 25 hours before.
        _now = Local(26, 20);
        await loop.TickAsync(default);
        Assert.Contains(_runs, r => r.Plan.Kind == ScheduledTaskKind.Backup);
        // More than half a day before does not count: 13 hours.
        Assert.Null(BackupTiming.RanRecently(b, b.Schedule, [BackupRun(b, Local(27, 7, 10))], Local(27, 20)));
        Assert.NotNull(BackupTiming.RanRecently(b, b.Schedule, [BackupRun(b, Local(27, 8, 20))], Local(27, 20)));
    }

    /// <summary>U463: Run now in the morning, then the backup erased: the
    /// evening's runs, since nothing is stored any more. So does the first one
    /// here after taking over from another computer.</summary>
    [Fact]
    public void A_backup_erased_since_or_made_by_the_earlier_computer_passes_nothing_over()
    {
        var (b, _) = Setup();
        b.Targets = [new() { DestinationId = "disk" }, new() { DestinationId = "usb" }];
        b.SourcePaths = ["C:"];
        var run = BackupRun(b, Local(25, 10));
        run.Cells = b.Targets.Select(t => new CellOutcome { SourcePath = "C:", DestinationName = t.DestinationId, DestinationId = t.DestinationId, Status = BackupRunStatus.Success }).ToList();
        RunRecord Erased(DateTime at, string from) => new() { BackupId = b.Id, Kind = RunKind.Erase, StartedUtc = at, EndedUtc = at.AddMinutes(1), Status = BackupRunStatus.Success,
            ErasedDestinationId = from, ErasedStorageName = "default" };
        Assert.NotNull(BackupTiming.RanRecently(b, b.Schedule, [run], Local(25, 20)));
        Assert.NotNull(BackupTiming.RanRecently(b, b.Schedule, [Erased(Local(25, 8), "usb"), run], Local(25, 20)));
        Assert.Null(BackupTiming.RanRecently(b, b.Schedule, [run, Erased(Local(25, 11), "usb")], Local(25, 20)));
        Assert.Null(BackupTiming.RanRecently(b, b.Schedule, [run, Erased(Local(25, 11), "usb"), Erased(Local(25, 11), "disk")], Local(25, 20)));
        b.EarlierComputers.Add(new EarlierComputer { Computer = "OLD-PC", TakenOverUtc = Local(25, 12), KeepUntilUtc = Local(25, 12).AddMonths(6) });
        Assert.Null(BackupTiming.RanRecently(b, b.Schedule, [run], Local(25, 20)));
    }

    [Fact]
    public async Task The_schedule_runs_a_failed_check_after_the_backup_once_and_keeps_its_sunday_time()
    {
        var (b, c) = Setup();
        var loop = Loop(b);
        _now = Local(25, 19);
        await loop.TickAsync(default); // first sight: backup at 20:00, check on Sunday
        var checkPlan = SchedulePlan.From(new AppConfig { Backups = [b] }).Single(p => p.Kind == ScheduledTaskKind.Check);
        var sunday = CheckEntry(checkPlan).NextUtc;
        Assert.Equal(Local(29, 21), sunday);
        _history.Add(CheckRun(b, c, Local(17, 7), BackupRunStatus.Failed));
        await loop.TickAsync(default);
        Assert.Empty(_runs); // no backup since: nothing to follow

        // You ran the backup: the check follows it.
        _now = Local(25, 19, 30);
        _history.Add(BackupRun(b, Local(25, 19, 20)));
        await loop.TickAsync(default);
        var run = Assert.Single(_runs);
        Assert.Equal(ScheduledTaskKind.Check, run.Plan.Kind);
        Assert.Equal("its last run did not pass", run.Plan.FollowUp);
        Assert.Equal(sunday, CheckEntry(checkPlan).NextUtc); // its Sunday time stays

        // Once per backup, even if the try recorded nothing.
        _now = Local(25, 19, 40);
        await loop.TickAsync(default);
        Assert.Single(_runs);
    }

    private static RunRecord WaitedCheck(Backup b, BackupCheck c, DateTime ended, string? waitingFor)
    {
        var run = CheckRun(b, c, ended, BackupRunStatus.Skipped);
        run.Cells.Add(new CellOutcome { DestinationName = "Google Drive", Status = BackupRunStatus.Skipped, DestinationUnavailable = true,
            WaitingFor = waitingFor, DestinationId = waitingFor is null ? null : "gdrive" });
        return run;
    }

    /// <summary>U463: a check of a disk and Google Drive. The part whose
    /// connection went away waits: it is no red result, and it alone runs when
    /// the network is back. A USB drive that is away does not make the check
    /// that passed at Google Drive run again after every backup.</summary>
    [Fact]
    public async Task Each_destination_of_a_check_waits_and_runs_again_on_its_own()
    {
        var (b, c) = Setup();
        b.Targets = [new() { DestinationId = "disk" }, new() { DestinationId = "gdrive" }];
        BackupCheckResult Found(DateTime at, string to, BackupRunStatus status) => new() { Depth = CheckDepth.SavedDataSample, Status = status, EndedUtc = at, TargetKey = to + "/default", DestinationName = to };
        CellOutcome Cell(string to, BackupRunStatus status, string? waitingFor = null, bool away = false) => new() { DestinationName = to, DestinationId = to, StorageName = "default", Status = status, WaitingFor = waitingFor, DestinationUnavailable = away };
        RunRecord BackedUp(DateTime at, params string[] to)
        {
            var run = BackupRun(b, at);
            run.Cells = to.Select(d => new CellOutcome { SourcePath = "C:", DestinationName = d, DestinationId = d, Status = BackupRunStatus.Success }).ToList();
            return run;
        }
        // The connection went away while Google Drive was checked. An earlier version kept the engine's failure too.
        var at = Local(25, 9);
        var cut = CheckRun(b, c, at, BackupRunStatus.Warning);
        cut.Cells = [Cell("disk", BackupRunStatus.Success), Cell("gdrive", BackupRunStatus.Skipped, "connection")];
        cut.Checks = [Found(at, "disk", BackupRunStatus.Success), Found(at, "gdrive", BackupRunStatus.Failed)];
        var entry = Assert.Single(BackupCheckHistory.Entries(b, [cut]));
        Assert.Equal(BackupRunStatus.Warning, entry.Status); // not checked everywhere, and no failure
        Assert.Null(entry.StatusAt("gdrive/default"));
        var again = CheckTiming.AfterNetworkWait(b, c, [cut], Local(25, 10), Local(25, 9, 30));
        Assert.Equal(["gdrive/default"], again?.Only);
        // A real failure there is still one, and nothing waits.
        cut.Cells[1] = Cell("gdrive", BackupRunStatus.Failed);
        Assert.Contains(BackupCheckHistory.Entries(b, [cut]), e => e.Status == BackupRunStatus.Failed);
        Assert.Null(CheckTiming.AfterNetworkWait(b, c, [cut], Local(25, 10), Local(25, 9, 30)));
        // A check cut off everywhere found nothing, good or bad.
        cut.Cells = [Cell("gdrive", BackupRunStatus.Skipped, "connection")];
        cut.Checks = [Found(at, "gdrive", BackupRunStatus.Failed)];
        Assert.Empty(BackupCheckHistory.Entries(b, [cut]));

        // The schedule runs it for Google Drive alone.
        cut.Cells = [Cell("disk", BackupRunStatus.Success), Cell("gdrive", BackupRunStatus.Skipped, "connection")];
        cut.Checks = [Found(at, "disk", BackupRunStatus.Success)];
        b.Schedule.Frequency = ScheduleFrequency.Weekly; b.Schedule.WeeklyDaysBitmask = 1 << (int)DayOfWeek.Monday;
        var loop = Loop(b);
        _now = Local(25, 10);
        await loop.TickAsync(default);
        _history.Add(cut);
        loop.NetworkChanged();
        await loop.TickAsync(default);
        Assert.Equal(["gdrive/default"], Assert.Single(_runs).Plan.OnlyTargets);

        // After the next backup of both: Google Drive only, which had waited.
        Assert.Equal(["gdrive/default"], CheckTiming.FollowUp(b, c, [cut, BackedUp(Local(25, 20), "disk", "gdrive")], Local(25, 20, 30))?.Only);
        // The disk was away, not Google Drive, which passed: nothing to run after a backup to Google Drive.
        var away = CheckRun(b, c, at, BackupRunStatus.Warning);
        away.Cells = [Cell("disk", BackupRunStatus.Skipped, away: true), Cell("gdrive", BackupRunStatus.Success)];
        away.Checks = [Found(at, "gdrive", BackupRunStatus.Success)];
        Assert.Null(CheckTiming.FollowUp(b, c, [away, BackedUp(Local(25, 20), "gdrive")], Local(25, 20, 30)));
        // Until it is overdue there.
        Assert.Equal("it is overdue", CheckTiming.FollowUp(b, c, [away, BackedUp(Local(30, 20), "gdrive")], Local(30, 20, 30))?.Why);
    }

    /// <summary>U416 (owner, 18 December 2026: "isn't this the exact same kind
    /// of issue [as U414] ... with the same logic?"): Sam's check after her
    /// backup could not reach Google Drive while her laptop's Wi-Fi was down.
    /// Like a waiting cleanup, it runs again after a network change or a day
    /// later, not only after the next backup; never in a loop.</summary>
    [Fact]
    public async Task A_check_that_waited_for_the_network_runs_again_after_a_network_change_or_a_day()
    {
        var (b, c) = Setup();
        b.Targets = [new() { DestinationId = "gdrive" }];
        b.Schedule.Frequency = ScheduleFrequency.Weekly; b.Schedule.WeeklyDaysBitmask = 1 << (int)DayOfWeek.Monday; // no backup in the way
        var loop = Loop(b);
        _now = Local(25, 8);
        await loop.TickAsync(default);
        _history.Add(BackupRun(b, Local(25, 3)));
        _history.Add(WaitedCheck(b, c, Local(25, 3, 10), "reachable"));
        Assert.Null(CheckTiming.FollowUp(b, c, _history, _now)); // tried after that backup already

        // Nothing changed: it waits, however often the schedule looks.
        for (var i = 0; i < 3; i++) { _now = _now.AddMinutes(10); await loop.TickAsync(default); }
        Assert.Empty(_runs);

        // The network changes: the check runs once, beside its Sunday time.
        loop.NetworkChanged();
        await loop.TickAsync(default);
        var run = Assert.Single(_runs);
        Assert.Equal(ScheduledTaskKind.Check, run.Plan.Kind);
        Assert.True(run.Plan.AfterNetworkWait);
        Assert.Equal("the network changed since it waited", run.Plan.FollowUp);
        _now = _now.AddMinutes(5);
        await loop.TickAsync(default);
        Assert.Single(_runs);

        // It could not reach Google Drive again: no retry until the next change or a day.
        var waitedAgain = _now;
        _history.Add(WaitedCheck(b, c, waitedAgain, "reachable"));
        _now = waitedAgain.AddHours(23);
        await loop.TickAsync(default);
        Assert.Single(_runs);
        _now = waitedAgain.AddHours(24).AddMinutes(1);
        await loop.TickAsync(default);
        Assert.Equal(2, _runs.Count);
        Assert.Equal("it waited a day for its destination", _runs[1].Plan.FollowUp);
    }

    [Fact]
    public void Only_a_check_that_waited_for_the_network_runs_again_before_the_next_backup()
    {
        var (b, c) = Setup();
        b.Targets = [new() { DestinationId = "gdrive" }];
        var waited = Local(25, 3);
        var changed = Local(25, 9);
        Assert.NotNull(CheckTiming.AfterNetworkWait(b, c, [WaitedCheck(b, c, waited, "connection")], Local(25, 10), changed));
        Assert.NotNull(CheckTiming.AfterNetworkWait(b, c, [WaitedCheck(b, c, waited, "unmetered")], Local(25, 10), changed));
        // A drive not plugged in waits for the next backup there (U174), not for the network.
        Assert.Null(CheckTiming.AfterNetworkWait(b, c, [WaitedCheck(b, c, waited, null)], Local(27, 10), changed));
        // A failed or passed check is not a wait; a network change before it waited doesn't count.
        Assert.Null(CheckTiming.AfterNetworkWait(b, c, [CheckRun(b, c, waited, BackupRunStatus.Failed)], Local(27, 10), changed));
        Assert.Null(CheckTiming.AfterNetworkWait(b, c, [CheckRun(b, c, waited)], Local(27, 10), changed));
        Assert.Null(CheckTiming.AfterNetworkWait(b, c, [WaitedCheck(b, c, waited, "reachable")], Local(25, 10), Local(25, 2)));
        // Nor one waiting for a destination since taken out of the backup.
        b.Targets = [new() { DestinationId = "disk" }];
        Assert.Null(CheckTiming.AfterNetworkWait(b, c, [WaitedCheck(b, c, waited, "connection")], Local(25, 10), changed));
        b.Targets = [new() { DestinationId = "gdrive" }];
        // A check with no schedule runs only with its backup.
        c.Schedule = null;
        Assert.Null(CheckTiming.AfterNetworkWait(b, c, [WaitedCheck(b, c, waited, "reachable")], Local(25, 10), changed));
    }

    [Fact]
    public async Task The_schedule_passes_over_a_sunday_check_after_one_passed_on_friday_but_runs_it_after_a_tuesday_pass()
    {
        var (b, c) = Setup();
        b.Schedule.Frequency = ScheduleFrequency.Weekly; b.Schedule.WeeklyDaysBitmask = 1 << (int)DayOfWeek.Monday; // keep backups out of the way
        var loop = Loop(b);
        _now = Local(25, 19);
        await loop.TickAsync(default);
        var checkPlan = SchedulePlan.From(new AppConfig { Backups = [b] }).Single(p => p.Kind == ScheduledTaskKind.Check);
        // You ran the check on Friday: Sunday's is passed over, the next is a week later.
        _history.Add(CheckRun(b, c, Local(27, 10)));
        _now = Local(29, 21);
        await loop.TickAsync(default);
        Assert.DoesNotContain(_runs, r => r.Plan.Kind == ScheduledTaskKind.Check);
        Assert.Equal(Local(29, 21).AddDays(7), CheckEntry(checkPlan).NextUtc);
        // A pass on Tuesday 1 December is more than half a week before Sunday 6 December: it runs.
        _history.Add(CheckRun(b, c, new DateTime(2026, 12, 1, 10, 0, 0, DateTimeKind.Local).ToUniversalTime()));
        _now = new DateTime(2026, 12, 6, 21, 0, 0, DateTimeKind.Local).ToUniversalTime();
        await loop.TickAsync(default); // Monday's missed backup first, one at a time
        await loop.TickAsync(default);
        Assert.Contains(_runs, r => r.Plan.Kind == ScheduledTaskKind.Check && r.Plan.FollowUp is null);
    }

    /// <summary>U283 (owner, 28 November 2026: "Shouldn't we always make all
    /// the scheduled checks after the first successful backup"; "1-3 OK"):
    /// a check that has never run follows the first backup, once; one cut by
    /// the longest run waits for its next scheduled time.</summary>
    [Fact]
    public void A_check_that_never_ran_follows_the_first_backup_and_one_cut_by_the_longest_run_waits()
    {
        var (b, c) = Setup();
        var history = new List<RunRecord>();
        // Nothing backed up yet: nothing to follow.
        Assert.Null(CheckTiming.FollowUp(b, c, history, Local(25, 20, 30)));
        history.Add(BackupRun(b, Local(25, 20, 10)));
        Assert.Equal("it has not run yet", CheckTiming.FollowUp(b, c, history, Local(25, 20, 30))?.Why);
        // Tried after it: not again until the next backup.
        history.Add(CheckRun(b, c, Local(25, 20, 20), BackupRunStatus.Skipped));
        Assert.Null(CheckTiming.FollowUp(b, c, history, Local(25, 21)));

        // Cut by the longest run (3 days): not after the next backup either.
        var cut = new List<RunRecord> { CheckRun(b, c, Local(22, 21, 30)), BackupRun(b, Local(23, 20)) };
        cut.Add(new RunRecord { BackupId = b.Id, Kind = RunKind.Check, CheckId = c.Id, CheckKind = c.Kind, StartedUtc = Local(22, 21, 0).AddMinutes(-1),
            EndedUtc = Local(22, 21, 0).AddMinutes(-1) + TimeSpan.FromDays(3), Status = BackupRunStatus.Skipped });
        cut.Add(BackupRun(b, Local(26, 20, 10)));
        Assert.Null(CheckTiming.FollowUp(b, c, cut, Local(26, 20, 30), TimeSpan.FromDays(3)));
        // The negative case: with a longer limit it was not cut by it, so it follows.
        Assert.Equal("its last run did not finish", CheckTiming.FollowUp(b, c, cut, Local(26, 20, 30), TimeSpan.FromDays(30))?.Why);
    }

    [Fact]
    public async Task The_longest_run_stops_a_run_after_its_time_and_a_month_is_accepted()
    {
        using (var run = new System.Threading.CancellationTokenSource())
        using (ScheduleLoop.StopAfter(run, TimeSpan.FromMilliseconds(200)))
        {
            await Task.Delay(1500);
            Assert.True(run.IsCancellationRequested);
        }
        // 30 days: longer than one timer allows; not stopped, and no error.
        using (var run = new System.Threading.CancellationTokenSource())
        using (ScheduleLoop.StopAfter(run, TimeSpan.FromDays(30)))
        {
            await Task.Delay(300);
            Assert.False(run.IsCancellationRequested);
        }
        Assert.Equal(TimeSpan.FromDays(7), new BackupLimits().LongestRun); // the default (U372)
        Assert.Equal(TimeSpan.FromDays(365), new BackupLimits { LongestRunDays = 5000 }.LongestRun);
        Assert.Equal(TimeSpan.FromDays(1), new BackupLimits { LongestRunDays = 0 }.LongestRun);
    }
}
