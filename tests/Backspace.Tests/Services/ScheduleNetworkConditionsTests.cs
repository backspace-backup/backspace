using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using Backspace.Models;
using Backspace.Services;
using Backspace.Services.Platform;
using Xunit;
using Task = System.Threading.Tasks.Task;

namespace Backspace.Tests.Services;

/// <summary>U226 (owner, 12 November 2026): two conditions ("Run only while
/// on AC power", "Run only while on an unmetered connection"), no internet
/// setting, missed runs always run. A destination on this computer never
/// waits for the network; a backup's network destinations wait on their own
/// and run once the network allows, the local ones keeping their schedule
/// ("imagine we're offline for 7 days, the local destination should still be
/// getting fresh data every day"). One that can't be reached is tried again
/// after a network change or a day, never in a loop. Checks follow their
/// backup's conditions unless they have their own.</summary>
public sealed class ScheduleNetworkConditionsTests : IDisposable
{
    private readonly string _state = Path.Combine(Path.GetTempPath(), "backspace-schedule-net-" + Guid.NewGuid().ToString("N") + ".json");
    private DateTime _now = new DateTime(2026, 11, 4, 19, 0, 0, DateTimeKind.Local).ToUniversalTime(); // Wednesday 19:00
    private bool _battery, _offline, _metered;
    private readonly List<SchedulePlan> _runs = [];
    private Action<SchedulePlan> _work = _ => { };

    private readonly Destination _drive = new() { Name = "Drive", Kind = DestinationKind.ExternalDrive, PathOrSubpath = @"E:\Backups" };
    private readonly Destination _cloud = new() { Name = "Cloud", Kind = DestinationKind.GoogleDrive, PathOrSubpath = "backups" };

    public void Dispose() { try { File.Delete(_state); } catch { } }

    private static DateTime Local(int day, int hour, int minute = 0) => new DateTime(2026, 11, day, hour, minute, 0, DateTimeKind.Local).ToUniversalTime();

    private Backup Daily(params Destination[] to)
    {
        var backup = new Backup { Name = "Documents", Schedule = new BackupSchedule { Frequency = ScheduleFrequency.Daily, TimeOfDay = TimeSpan.FromHours(20) } };
        foreach (var d in to) backup.Targets.Add(new BackupTarget { DestinationId = d.Id, StorageName = "default" });
        return backup;
    }

    private string Key(Destination d) => Backup.TargetKey(d.Id, "default");

    private ScheduleLoop Loop(params Backup[] backups) => new(new(_state,
        () => SchedulePlan.From(new AppConfig { Backups = [.. backups], Destinations = [_drive, _cloud] }),
        (plan, ct) => { _runs.Add(plan); _work(plan); return System.Threading.Tasks.Task.FromResult(true); },
        plan => ScheduleConditions.Blocked(plan, [_drive, _cloud], () => _battery, () => !_offline, () => _metered),
        () => _battery, () => _now, TimeSpan.FromDays(1), TimeSpan.FromMilliseconds(20), Metered: () => _metered, Online: () => !_offline));

    [Fact]
    public void A_destination_on_this_computer_never_waits_for_the_network()
    {
        var local = Daily(_drive);
        var plan = SchedulePlan.From(new AppConfig { Backups = [local], Destinations = [_drive, _cloud] }).Single(p => p.Kind == ScheduledTaskKind.Backup);
        Assert.Null(ScheduleConditions.Blocked(plan, [_drive, _cloud], () => false, () => false, () => true));
        // The battery still holds it back.
        Assert.Equal("the computer is on battery", ScheduleConditions.Blocked(plan, [_drive, _cloud], () => true, () => true, () => false));
        // Only network: it waits.
        var cloud = SchedulePlan.From(new AppConfig { Backups = [Daily(_cloud)], Destinations = [_drive, _cloud] }).Single(p => p.Kind == ScheduledTaskKind.Backup);
        Assert.Equal("no network connection", ScheduleConditions.Blocked(cloud, [_drive, _cloud], () => false, () => false, () => false));
        Assert.Equal("the connection is metered", ScheduleConditions.Blocked(cloud, [_drive, _cloud], () => false, () => true, () => true));
        // A mixed backup isn't held back: its local part has work to do.
        var mixed = SchedulePlan.From(new AppConfig { Backups = [Daily(_drive, _cloud)], Destinations = [_drive, _cloud] }).Single(p => p.Kind == ScheduledTaskKind.Backup);
        Assert.Null(ScheduleConditions.Blocked(mixed, [_drive, _cloud], () => false, () => false, () => true));
        // Its waiting cloud part alone is.
        Assert.Equal("the connection is metered", ScheduleConditions.Blocked(mixed with { OnlyTargets = [Key(_cloud)] }, [_drive, _cloud], () => false, () => true, () => true));
    }

    [Fact]
    public async Task Offline_for_days_the_local_destination_keeps_its_schedule_and_the_cloud_runs_when_the_network_allows()
    {
        var backup = Daily(_drive, _cloud);
        var loop = Loop(backup);
        await loop.TickAsync(default);
        _metered = true;
        // The run on a metered connection reports the cloud as waiting.
        _work = plan => ScheduleLoop.ReportWaiting(plan.OnlyTargets is null ? [Key(_cloud)] : _metered ? [Key(_cloud)] : [], needsChange: false);
        for (var day = 4; day <= 6; day++)
        {
            _now = Local(day, 20, 1);
            for (var i = 0; i < 3; i++) await loop.TickAsync(default);
        }
        // Each day the regular run (all destinations) ran; the cloud alone never did while metered.
        Assert.Equal(3, _runs.Count(p => p.OnlyTargets is null));
        Assert.DoesNotContain(_runs, p => p.OnlyTargets is not null);
        // The connection is unmetered again: the cloud runs on its own, at once.
        _metered = false;
        _now = Local(6, 22);
        await loop.TickAsync(default);
        var catchUp = Assert.Single(_runs, p => p.OnlyTargets is not null);
        Assert.Equal(new[] { Key(_cloud) }, catchUp.OnlyTargets);
        // Nothing waits any more: no other run until the regular time.
        await loop.TickAsync(default);
        Assert.Single(_runs, p => p.OnlyTargets is not null);
        _now = Local(7, 20, 1);
        await loop.TickAsync(default);
        Assert.Equal(4, _runs.Count(p => p.OnlyTargets is null));
    }

    /// <summary>U463: the night's cloud part, made up for in the morning, or a
    /// Run now without the USB drive, is no backup of the other destination;
    /// neither is one made before a source or a destination was added, or the
    /// part a resumed run found done the evening before.</summary>
    [Theory]
    [InlineData("cloud alone", true)]
    [InlineData("drive unplugged", true)]
    [InlineData("both", false)]
    [InlineData("each on its own", false)]
    [InlineData("renamed since", false)]
    [InlineData("before runs named destinations", false)]
    [InlineData("saved by 1.28.5, both", false)]
    [InlineData("saved by 1.28.5, cloud alone", true)]
    [InlineData("a source added since", true)]
    [InlineData("a destination replaced since", true)]
    [InlineData("one part done the evening before", true)]
    [InlineData("one part done that morning", false)]
    public async Task The_evening_is_passed_over_only_when_every_destination_was_backed_up_that_day(string morning, bool runs)
    {
        var backup = Daily(_drive, _cloud);
        backup.SourcePaths = [@"C:\Documents"];
        var history = new List<RunRecord>();
        var named = !morning.StartsWith("saved by", StringComparison.Ordinal);
        void Ran(DateTime at, params (string Name, BackupRunStatus Status)[] cells) => history.Add(new RunRecord { BackupId = backup.Id, Kind = RunKind.Backup,
            StartedUtc = at, EndedUtc = at.AddMinutes(20), Status = cells.All(c => c.Status == BackupRunStatus.Success) ? BackupRunStatus.Success : BackupRunStatus.Warning,
            Cells = cells.Select(c => new CellOutcome { SourcePath = backup.SourcePaths[0], DestinationName = c.Name, Status = c.Status,
                DestinationId = !named || c.Status == BackupRunStatus.Skipped ? null : c.Name == "Cloud" ? _cloud.Id : _drive.Id, Summary = c.Status == BackupRunStatus.Skipped ? "No drive with that label is mounted" : "" }).ToList() });
        const BackupRunStatus ok = BackupRunStatus.Success;
        Ran(Local(4, 20, 1), ("Drive", ok), ("Cloud", ok));
        switch (morning)
        {
            case "cloud alone": Ran(Local(5, 9), ("Cloud", ok)); break;
            case "drive unplugged": Ran(Local(5, 9), ("Drive", BackupRunStatus.Skipped), ("Cloud", ok)); break;
            case "both": Ran(Local(5, 9), ("Drive", ok), ("Cloud", BackupRunStatus.Warning)); break;
            case "each on its own": Ran(Local(5, 9), ("Drive", ok)); Ran(Local(5, 10), ("Cloud", ok)); break;
            case "renamed since": Ran(Local(5, 9), ("USB drive", ok), ("Cloud", ok)); break;
            case "saved by 1.28.5, both": Ran(Local(5, 9), ("Drive", ok), ("Cloud", ok)); break;
            case "saved by 1.28.5, cloud alone": Ran(Local(5, 9), ("Cloud", ok)); break;
            case "a source added since": Ran(Local(5, 9), ("Drive", ok), ("Cloud", ok)); backup.SourcePaths.Add(@"C:\Pictures"); break;
            case "a destination replaced since": Ran(Local(5, 9), ("Drive", ok), ("Cloud", ok)); history[^1].Cells[0].DestinationId = "the drive before"; break;
            case "one part done the evening before": Ran(Local(5, 9), ("Drive", ok), ("Cloud", ok)); history[^1].Cells[0].BackedUpUtc = Local(4, 20, 30); break;
            case "one part done that morning": Ran(Local(5, 10), ("Drive", ok), ("Cloud", ok)); history[^1].Cells[0].BackedUpUtc = Local(5, 9, 30); break;
            default: Ran(Local(5, 9)); break;
        }
        Assert.All(history, r => Assert.True(r.Complete));
        _now = Local(5, 12);
        var loop = new ScheduleLoop(new(_state,
            () => SchedulePlan.From(new AppConfig { Backups = [backup], Destinations = [_drive, _cloud] }),
            (plan, ct) => { _runs.Add(plan); return System.Threading.Tasks.Task.FromResult(true); },
            _ => null, () => false, () => _now, TimeSpan.FromDays(1), TimeSpan.FromMilliseconds(20), History: _ => history));
        await loop.TickAsync(default); // next: 20:00
        _now = Local(5, 20, 1);
        await loop.TickAsync(default);
        Assert.Equal(runs ? 1 : 0, _runs.Count(p => p.Kind == ScheduledTaskKind.Backup));
        Assert.All(_runs, p => Assert.Null(p.OnlyTargets));
    }

    [Fact]
    public async Task A_destination_that_could_not_be_reached_is_tried_again_after_a_network_change_or_a_day_never_in_a_loop()
    {
        var backup = Daily(_cloud);
        // Weekly on Wednesdays, so the regular run doesn't come first.
        backup.Schedule.Frequency = ScheduleFrequency.Weekly;
        backup.Schedule.WeeklyDaysBitmask = 1 << (int)DayOfWeek.Wednesday;
        var loop = Loop(backup);
        await loop.TickAsync(default);
        _work = plan => ScheduleLoop.ReportWaiting([Key(_cloud)], needsChange: true);
        _now = Local(4, 20, 1);
        await loop.TickAsync(default);
        Assert.Single(_runs);
        // The network seems fine but nothing changed: no retry, however often it looks.
        for (var i = 0; i < 5; i++) { _now = _now.AddMinutes(10); await loop.TickAsync(default); }
        Assert.Single(_runs);
        // Windows reports a network change: tried once.
        loop.NetworkChanged();
        await loop.TickAsync(default);
        Assert.Equal(2, _runs.Count);
        Assert.Equal(new[] { Key(_cloud) }, _runs[1].OnlyTargets);
        await loop.TickAsync(default);
        Assert.Equal(2, _runs.Count);
        // Not before a day without a change...
        _now = _now.AddHours(23);
        await loop.TickAsync(default);
        Assert.Equal(2, _runs.Count);
        // ...and a day later at most.
        _now = _now.AddHours(2);
        await loop.TickAsync(default);
        Assert.Equal(3, _runs.Count);
        Assert.Equal(new[] { Key(_cloud) }, _runs[2].OnlyTargets);
    }

    /// <summary>U463: the cloud part that waited runs in the morning and is
    /// cut short: it was forgotten until the evening. One that ends without a
    /// word was started again at once, for ever.</summary>
    [Theory]
    [InlineData("update", true)]
    [InlineData("quit", true)]
    [InlineData("shutdown", true)]
    [InlineData("stopped by you", false)]
    [InlineData("failed", false)]
    [InlineData("no word", false)]
    [InlineData("threw", false)]
    public async Task A_waiting_destination_whose_run_is_cut_short_still_waits(string end, bool again)
    {
        var backup = Daily(_drive, _cloud);
        var loop = Loop(backup);
        await loop.TickAsync(default);
        _metered = true;
        _work = _ => ScheduleLoop.ReportWaiting([Key(_cloud)], needsChange: false);
        _now = Local(4, 20, 1);
        await loop.TickAsync(default);
        Assert.Single(_runs);

        _metered = false;
        _now = Local(5, 8);
        using var stop = new CancellationTokenSource();
        _work = _ =>
        {
            if (end == "no word") return;
            if (end == "threw") throw new InvalidOperationException("the worker could not start");
            if (end == "update") ScheduleLoop.ReportInterrupted();
            if (end == "quit") ScheduleLoop.ReportQuit();
            if (end == "shutdown") stop.Cancel();
            ScheduleLoop.ReportWaiting([], needsChange: false);
        };
        try { await loop.TickAsync(stop.Token); } catch (OperationCanceledException) { }
        Assert.Equal(2, _runs.Count);
        // It completes the next time, and that is all.
        if (again) _work = _ => { ScheduleLoop.ReportCompleted(); ScheduleLoop.ReportWaiting([], needsChange: false); };
        loop = Loop(backup);
        for (var i = 0; i < 5; i++) { _now = _now.AddMinutes(1); await loop.TickAsync(default); }
        Assert.Equal(again ? 3 : 2, _runs.Count);
        // Without a word, a change of network is worth another try.
        loop.NetworkChanged();
        _work = _ => ScheduleLoop.ReportWaiting([], needsChange: false);
        await loop.TickAsync(default);
        Assert.Equal(end is "stopped by you" or "failed" ? 2 : 3, _runs.Count);
    }

    /// <summary>U463: cut short after one of two waiting destinations could
    /// not be reached, only that one was kept: the other, whose turn had not
    /// come, waited for the next regular time.</summary>
    [Fact]
    public async Task A_run_cut_short_after_one_destination_could_not_be_reached_keeps_the_others()
    {
        var other = new Destination { Name = "Second cloud", Kind = DestinationKind.GoogleDrive, PathOrSubpath = "backups" };
        var backup = Daily(_cloud, other);
        string[] both = [Key(_cloud), Key(other)];
        // Named by the run, as when one of them could not be reached.
        ScheduleLoop Again() => new(new(_state,
            () => SchedulePlan.From(new AppConfig { Backups = [backup], Destinations = [_cloud, other] }),
            (plan, ct) => { _runs.Add(plan); _work(plan); return System.Threading.Tasks.Task.FromResult(true); },
            _ => null, () => false, () => _now, TimeSpan.FromDays(1), TimeSpan.FromMilliseconds(20)));
        var loop = Again();
        await loop.TickAsync(default);
        _work = _ => ScheduleLoop.ReportWaiting(both, needsChange: false);
        _now = Local(4, 20, 1);
        await loop.TickAsync(default);
        _runs.Clear();
        _work = _ => { ScheduleLoop.ReportQuit(); ScheduleLoop.ReportWaiting([Key(_cloud)], needsChange: true); };
        _now = Local(5, 8);
        await loop.TickAsync(default);
        Assert.Equal(both, Assert.Single(_runs).OnlyTargets);
        _work = _ => { ScheduleLoop.ReportCompleted(); ScheduleLoop.ReportWaiting([], needsChange: false); };
        loop = Again();
        for (var i = 0; i < 3; i++) { _now = _now.AddMinutes(1); await loop.TickAsync(default); }
        Assert.Equal(2, _runs.Count);
        Assert.Equal(both, _runs[1].OnlyTargets);
    }

    /// <summary>U414 (owner, 18 December 2026: "build it this way"): a
    /// backup whose cleanup could not reach its destination ends well, and
    /// the cleanup waits. It runs on its own once the network is back (after
    /// a network change), or a day after it was last tried, never in a loop;
    /// one that ran no longer waits, and the next backup's own cleanup ends
    /// the wait too.</summary>
    [Fact]
    public async Task A_cleanup_that_waits_for_its_destination_runs_on_its_own_once_it_can_be_reached()
    {
        var backup = Daily(_drive, _cloud);
        backup.Schedule.Frequency = ScheduleFrequency.Weekly;
        backup.Schedule.WeeklyDaysBitmask = 1 << (int)DayOfWeek.Wednesday;
        var loop = Loop(backup);
        await loop.TickAsync(default);
        // The backup's cleanup ran on the drive; the cloud's waits.
        var reached = false;
        _work = plan => ScheduleLoop.ReportCleanup(reached ? [] : [Key(_cloud)], reached ? [Key(_cloud)] : plan.CleanupCatchUp ? [] : [Key(_drive)]);
        _now = Local(4, 20, 1);
        await loop.TickAsync(default);
        Assert.Single(_runs);
        // Nothing changed: not tried again, however often the schedule looks.
        for (var i = 0; i < 5; i++) { _now = _now.AddMinutes(10); await loop.TickAsync(default); }
        Assert.Single(_runs);
        // The network goes: the cleanup waits for it. No notification comes
        // (macOS and Linux send none): the schedule sees it go and come back.
        _offline = true;
        _now = _now.AddMinutes(1);
        await loop.TickAsync(default);
        Assert.Single(_runs);
        // It is back: the cloud's cleanup alone runs.
        _offline = false;
        _now = _now.AddMinutes(1);
        await loop.TickAsync(default);
        Assert.Equal(2, _runs.Count);
        Assert.Equal(ScheduledTaskKind.Prune, _runs[1].Kind);
        Assert.True(_runs[1].CleanupCatchUp);
        Assert.Equal(new[] { Key(_cloud) }, _runs[1].OnlyTargets);
        // Still unreachable: not again before a change or a day.
        _now = _now.AddHours(23);
        await loop.TickAsync(default);
        Assert.Equal(2, _runs.Count);
        _now = _now.AddHours(2);
        await loop.TickAsync(default);
        Assert.Equal(3, _runs.Count);
        Assert.True(_runs[2].CleanupCatchUp);
        // Reached: it ran, and nothing waits any more.
        reached = true;
        _now = _now.AddMinutes(5);
        loop.NetworkChanged();
        await loop.TickAsync(default);
        Assert.Equal(4, _runs.Count);
        loop.NetworkChanged();
        _now = _now.AddDays(2);
        await loop.TickAsync(default);
        Assert.Equal(4, _runs.Count);
        Assert.Null(ScheduleState.Load(_state).Entries[ScheduleState.BackupKey(backup.Id)].CleanupPending);

        // The next backup's cleanup ends a wait as well.
        reached = false;
        _now = Local(11, 20, 1);
        await loop.TickAsync(default);
        Assert.Equal(5, _runs.Count);
        Assert.False(_runs[4].CleanupCatchUp);
        Assert.Equal(new[] { Key(_cloud) }, ScheduleState.Load(_state).Entries[ScheduleState.BackupKey(backup.Id)].CleanupPending);
        reached = true;
        _now = Local(18, 20, 1);
        await loop.TickAsync(default);
        Assert.Equal(6, _runs.Count);
        Assert.False(_runs[5].CleanupCatchUp);
        Assert.Null(ScheduleState.Load(_state).Entries[ScheduleState.BackupKey(backup.Id)].CleanupPending);
    }

    [Fact]
    public void A_check_of_a_backup_with_a_local_destination_is_not_held_back_by_the_network()
    {
        var mixed = Daily(_drive, _cloud);
        mixed.Checks.Add(new BackupCheck { Kind = CheckKind.Structure, Schedule = new BackupSchedule { Frequency = ScheduleFrequency.Weekly } });
        var check = SchedulePlan.From(new AppConfig { Backups = [mixed], Destinations = [_drive, _cloud] }).Single(p => p.Kind == ScheduledTaskKind.Check);
        Assert.Null(ScheduleConditions.Blocked(check, [_drive, _cloud], () => false, () => false, () => true));
        var cloudOnly = Daily(_cloud);
        cloudOnly.Checks.Add(new BackupCheck { Kind = CheckKind.Structure, Schedule = new BackupSchedule { Frequency = ScheduleFrequency.Weekly } });
        var cloudCheck = SchedulePlan.From(new AppConfig { Backups = [cloudOnly], Destinations = [_drive, _cloud] }).Single(p => p.Kind == ScheduledTaskKind.Check);
        Assert.Equal("no network connection", ScheduleConditions.Blocked(cloudCheck, [_drive, _cloud], () => false, () => false, () => false));
    }

    [Fact]
    public async Task A_missed_run_always_runs_as_soon_as_possible()
    {
        var backup = Daily(_drive);
        backup.Schedule.CatchUpMissedRuns = false; // an older setting: no longer read
        var loop = Loop(backup);
        await loop.TickAsync(default);
        _now = Local(5, 8); // the computer was off at 20:00 yesterday
        await loop.TickAsync(default);
        Assert.Single(_runs);
    }

    [Fact]
    public void A_check_follows_its_backups_conditions_unless_it_has_its_own()
    {
        var backup = Daily(_cloud);
        backup.Schedule.SkipOnBattery = true;
        backup.WaitForUnmeteredNetwork = true;
        backup.Checks.Add(new BackupCheck { Kind = CheckKind.Structure, Schedule = new BackupSchedule { Frequency = ScheduleFrequency.Weekly, SkipOnBattery = false, UnmeteredOnly = false } });
        var check = SchedulePlan.From(new AppConfig { Backups = [backup], Destinations = [_cloud] }).Single(p => p.Kind == ScheduledTaskKind.Check);
        Assert.True(ScheduleConditions.OnlyOnAcPower(check));
        Assert.True(ScheduleConditions.UnmeteredOnly(check));
        Assert.True(ScheduleLoop.StopsOnBattery(check));
        Assert.Equal("the computer is on battery", ScheduleConditions.Blocked(check, [_cloud], () => true, () => true, () => false));
        // Its own: runs on battery and on a metered connection.
        backup.Checks[0].Schedule!.OwnConditions = true;
        Assert.False(ScheduleConditions.OnlyOnAcPower(check));
        Assert.False(ScheduleConditions.UnmeteredOnly(check));
        Assert.False(ScheduleLoop.StopsOnBattery(check));
        Assert.Null(ScheduleConditions.Blocked(check, [_cloud], () => true, () => true, () => true));
    }

    [Fact]
    public void Pending_destinations_survive_the_regular_time_moving_on()
    {
        var backup = Daily(_drive, _cloud);
        var plan = SchedulePlan.From(new AppConfig { Backups = [backup], Destinations = [_drive, _cloud] }).Single(p => p.Kind == ScheduledTaskKind.Backup);
        var state = ScheduleState.Load(_state);
        state.Set(plan.Key, new ScheduleState.Entry(Local(4, 20), plan.Timing, Pending: [Key(_cloud)], PendingSinceUtc: Local(4, 20)));
        SchedulePlanner.Advance(state, plan, Local(4, 21));
        Assert.Equal(new[] { Key(_cloud) }, state.Entries[plan.Key].Pending);
        Assert.Equal(Local(5, 20), state.Entries[plan.Key].NextUtc);
    }
}
