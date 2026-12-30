using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Backspace.Models;
using Backspace.Services;
using Backspace.Services.Platform;
using Backspace.Tests.TestHelpers;
using Xunit;
using Task = System.Threading.Tasks.Task;

namespace Backspace.Tests.Services;

/// <summary>U043 (31 October 2026): Backspace keeps the schedule itself, in
/// the tray app or the background service, instead of Windows tasks. These
/// drive the shared loop with a fake clock and runner.</summary>
public sealed class BackupSchedulerTests : IDisposable
{
    private readonly string _state = Path.Combine(Path.GetTempPath(), "backspace-schedule-" + Guid.NewGuid().ToString("N") + ".json");
    private DateTime _now = new DateTime(2026, 11, 4, 19, 0, 0, DateTimeKind.Local).ToUniversalTime(); // Wednesday 19:00
    private bool _battery, _offline, _metered, _admit = true;
    private string? _blocked;
    private readonly List<(string Name, ScheduledTaskKind Kind, DateTime At)> _runs = [];
    private Func<CancellationToken, Task> _work = _ => Task.CompletedTask;

    public void Dispose() { try { File.Delete(_state); } catch { } }

    private static Backup Daily(string name = "Documents", int hour = 20) => new()
    {
        Name = name,
        Schedule = new BackupSchedule { Frequency = ScheduleFrequency.Daily, TimeOfDay = TimeSpan.FromHours(hour), RequireNetwork = false },
    };

    private ScheduleLoop Loop(params Backup[] backups) => new(new(_state,
        () => SchedulePlan.From(new AppConfig { Backups = [.. backups] }),
        async (plan, ct) =>
        {
            if (!_admit) return false;
            _runs.Add((plan.Backup.Name, plan.Kind, _now));
            await _work(ct);
            return true;
        },
        plan => _blocked ?? ScheduleConditions.Blocked(plan, [], () => _battery, () => !_offline),
        () => _battery, () => _now, TimeSpan.FromMinutes(1), TimeSpan.FromMilliseconds(20), Metered: () => _metered,
        BatteryGrace: TimeSpan.FromMilliseconds(100)));

    private static DateTime Local(int day, int hour, int minute = 0, int second = 0)
        => new DateTime(2026, 11, day, hour, minute, second, DateTimeKind.Local).ToUniversalTime();

    [Fact]
    public async Task A_run_refused_because_the_backup_is_busy_says_so_not_Quit()
    {
        // Owner's log, 27 November 2026: a check refused because its backup's
        // previous check was still running read "paused (Quit)".
        var lines = new System.Collections.Concurrent.ConcurrentQueue<string>();
        using var capture = AppLogger.CaptureForTests(lines.Enqueue);
        var calls = 0;
        var busy = Daily("local_c");
        var loop = new ScheduleLoop(new(_state, () => SchedulePlan.From(new AppConfig { Backups = [busy] }),
            (_, _) => { calls++; ScheduleLoop.ReportNotStarted("another run of this backup is still going"); return Task.FromResult(false); },
            _ => null, () => false, () => _now, TimeSpan.FromMinutes(1), TimeSpan.FromMilliseconds(20)));
        await loop.TickAsync(default);
        _now = Local(4, 20, 0);
        await loop.TickAsync(default);
        await loop.TickAsync(default); // tried again quietly
        var waits = lines.Where(l => l.Contains("local_c") && l.Contains("is due and waits")).ToList();
        Assert.Equal(2, calls);
        Assert.Single(waits);
        Assert.Contains("another run of this backup is still going", waits[0]);
        Assert.DoesNotContain("Quit", waits[0]);

        // A refusal that gives no reason is still the Quit pause.
        lines.Clear();
        var quit = Daily("local_d");
        var paused = new ScheduleLoop(new(_state + ".2", () => SchedulePlan.From(new AppConfig { Backups = [quit] }),
            (_, _) => Task.FromResult(false), _ => null, () => false, () => _now, TimeSpan.FromMinutes(1), TimeSpan.FromMilliseconds(20)));
        _now = Local(4, 19, 0);
        await paused.TickAsync(default);
        _now = Local(4, 20, 0);
        await paused.TickAsync(default);
        Assert.Contains(lines, l => l.Contains("local_d") && l.Contains("automatic backups are paused (Quit)"));
        try { File.Delete(_state + ".2"); } catch { }
    }

    [Fact]
    public async Task A_backup_runs_once_at_its_time_and_not_before()
    {
        var loop = Loop(Daily());
        Assert.Equal(TimeSpan.FromMinutes(1), await loop.TickAsync(default)); // first sight: next is 20:00
        _now = Local(4, 19, 59);
        await loop.TickAsync(default);
        Assert.Empty(_runs);
        _now = Local(4, 20, 0);
        Assert.Equal(TimeSpan.Zero, await loop.TickAsync(default));
        _now = Local(4, 20, 1);
        await loop.TickAsync(default);
        Assert.Single(_runs);
        Assert.Equal(Local(4, 20), _runs[0].At);
    }

    /// <summary>U463: the update that made "every N hours" run day and night
    /// works the next time out again, and forgot the backup it had stopped:
    /// "a backup resumes by itself once Backspace has restarted". The same
    /// when a schedule is edited while its backup runs.</summary>
    [Theory]
    [InlineData("every 12 hours, saved by 1.28.5", true, 1)]
    [InlineData("every 12 hours, saved by 1.28.5", false, 0)]
    [InlineData("daily, its time edited during the run", true, 1)]
    [InlineData("daily, its time edited during the run", false, 0)]
    public async Task A_backup_cut_short_is_resumed_although_its_schedule_reads_differently_now(string schedule, bool running, int runs)
    {
        var backup = Daily();
        string saved;
        if (schedule.StartsWith("every"))
        {
            backup.Schedule = new BackupSchedule { Frequency = ScheduleFrequency.Hourly, HourlyInterval = 12, TimeOfDay = TimeSpan.FromHours(8), RequireNetwork = false };
            saved = FormattableString.Invariant($"Hourly|{TimeSpan.FromHours(8).Ticks}|{backup.Schedule.WeeklyDaysBitmask}|12");
        }
        else
        {
            saved = SchedulePlan.From(new AppConfig { Backups = [backup] }).Single(p => p.Kind == ScheduledTaskKind.Backup).Timing;
            backup.Schedule.TimeOfDay = TimeSpan.FromHours(6);
        }
        var plan = SchedulePlan.From(new AppConfig { Backups = [backup] }).Single(p => p.Kind == ScheduledTaskKind.Backup);
        Assert.NotEqual(saved, plan.Timing);
        var state = ScheduleState.Load(_state);
        state.Set(plan.Key, new(Local(5, 8), saved, RunningSlotUtc: running ? Local(4, 20) : null));
        state.Save();

        _now = Local(4, 21);
        var loop = Loop(backup);
        loop.ResumeInterruptedRuns();
        await loop.TickAsync(default);
        await loop.TickAsync(default); // once only
        Assert.Equal(runs, _runs.Count);
        var entry = ScheduleState.Load(_state).Entries[plan.Key];
        Assert.Equal(ScheduleSlot.Idle, ScheduleSlots.Of(entry));
        Assert.Equal(plan.Timing, entry.Timing);
        Assert.Equal(schedule.StartsWith("every") ? Local(5, 8) : Local(5, 6), entry.NextUtc);
    }

    /// <summary>U463: a schedule edited while its backup runs, seen before
    /// the computer loses power, keeps the run it has to resume.</summary>
    [Fact]
    public void A_running_backup_whose_schedule_is_edited_stays_the_one_running()
    {
        var backup = Daily();
        var before = SchedulePlan.From(new AppConfig { Backups = [backup] }).Single(p => p.Kind == ScheduledTaskKind.Backup).Timing;
        backup.Schedule.TimeOfDay = TimeSpan.FromHours(6);
        var plan = SchedulePlan.From(new AppConfig { Backups = [backup] }).Single(p => p.Kind == ScheduledTaskKind.Backup);
        var state = ScheduleState.Load(_state);
        state.Set(plan.Key, new(Local(5, 20), before, RunningSlotUtc: Local(4, 20)));
        Assert.Empty(SchedulePlanner.Due([plan], state, Local(4, 21)));
        Assert.Equal(Local(4, 20), state.Entries[plan.Key].RunningSlotUtc);
        Assert.Equal(Local(5, 6), state.Entries[plan.Key].NextUtc);
    }

    /// <summary>U463: a time that came while Backspace was closed for the
    /// update runs; one passed by an edited schedule does not.</summary>
    [Fact]
    public void A_time_missed_during_the_update_of_every_few_hours_runs_at_once()
    {
        var backup = Daily();
        backup.Schedule = new BackupSchedule { Frequency = ScheduleFrequency.Hourly, HourlyInterval = 12, TimeOfDay = TimeSpan.FromHours(8), RequireNetwork = false };
        var plan = SchedulePlan.From(new AppConfig { Backups = [backup] }).Single(p => p.Kind == ScheduledTaskKind.Backup);
        var state = ScheduleState.Load(_state);
        state.Set(plan.Key, new(Local(4, 20), FormattableString.Invariant($"Hourly|{TimeSpan.FromHours(8).Ticks}|{backup.Schedule.WeeklyDaysBitmask}|12")));
        Assert.Single(SchedulePlanner.Due([plan], state, Local(4, 20, 1)));

        state.Set(plan.Key, new(Local(4, 20), FormattableString.Invariant($"Hourly|{TimeSpan.FromHours(8).Ticks}|{backup.Schedule.WeeklyDaysBitmask}|6")));
        Assert.Empty(SchedulePlanner.Due([plan], state, Local(4, 20, 1)));
        Assert.Equal(Local(5, 8), state.Entries[plan.Key].NextUtc);
    }

    /// <summary>U464: a backup every 4 hours from 20:00 was next due at 20:00
    /// after midnight's run. An updated Backspace works its next time out
    /// again (04:00) instead of waiting for the one saved.</summary>
    [Fact]
    public void A_backup_every_few_hours_goes_on_at_night_after_the_update()
    {
        var backup = new Backup { Name = "Papers", Schedule = new BackupSchedule { Frequency = ScheduleFrequency.Hourly, HourlyInterval = 4, TimeOfDay = TimeSpan.FromHours(20) } };
        var plan = SchedulePlan.From(new AppConfig { Backups = [backup] }).Single(p => p.Kind == ScheduledTaskKind.Backup);
        var state = ScheduleState.Load(_state);
        state.Set(plan.Key, new(Local(5, 20), FormattableString.Invariant($"Hourly|{TimeSpan.FromHours(20).Ticks}|127|4")));
        Assert.Empty(SchedulePlanner.Due([plan], state, Local(5, 1)));
        Assert.Equal(Local(5, 4), state.Entries[plan.Key].NextUtc);
        // And then every 4 hours, never recomputed again.
        Assert.Single(SchedulePlanner.Due([plan], state, Local(5, 4, 1)));
        SchedulePlanner.Advance(state, plan, Local(5, 4, 1));
        Assert.Equal(Local(5, 8), state.Entries[plan.Key].NextUtc);
    }

    [Fact]
    public async Task A_run_stopped_by_a_metered_connection_or_battery_runs_again_once_the_condition_ends()
    {
        // U185 (owner, 11 November 2026): stop a check mid-run on battery or a
        // metered connection, then relaunch it once the conditions are met.
        var backup = Daily();
        var loop = Loop(backup);
        await loop.TickAsync(default);
        _now = Local(4, 20, 0);
        _work = _ => { _metered = true; _blocked = "the connection is metered"; return Task.CompletedTask; };
        await loop.TickAsync(default);
        Assert.Single(_runs);
        _work = _ => Task.CompletedTask;
        _now = Local(4, 20, 30);
        await loop.TickAsync(default); // still metered: waits
        Assert.Single(_runs);
        _metered = false; _blocked = null;
        _now = Local(4, 21, 0);
        await loop.TickAsync(default); // unmetered: the same slot runs again
        Assert.Equal(2, _runs.Count);
        await loop.TickAsync(default); // finished normally: not again
        Assert.Equal(2, _runs.Count);

        // Battery the same way, with "stop if the computer switches to battery".
        _now = Local(5, 20, 0);
        _work = _ => { _battery = true; return Task.CompletedTask; };
        await loop.TickAsync(default);
        Assert.Equal(3, _runs.Count);
        _work = _ => Task.CompletedTask;
        _now = Local(5, 20, 10);
        await loop.TickAsync(default);
        Assert.Equal(3, _runs.Count); // on battery: waits
        _battery = false;
        await loop.TickAsync(default);
        Assert.Equal(4, _runs.Count);

        // A run that completed, and the connection became metered just
        // after: it is not run again (owner, 11 November 2026: "Yes do it").
        _now = Local(6, 20, 0);
        _work = _ => { ScheduleLoop.ReportCompleted(); _metered = true; _blocked = "the connection is metered"; return Task.CompletedTask; };
        await loop.TickAsync(default);
        Assert.Equal(5, _runs.Count);
        _work = _ => Task.CompletedTask;
        _metered = false; _blocked = null;
        _now = Local(6, 20, 30);
        await loop.TickAsync(default);
        Assert.Equal(5, _runs.Count);
    }

    [Fact]
    public void Wait_for_an_unmetered_connection_holds_the_start_and_is_its_own_setting()
    {
        var cloud = new Destination { Kind = DestinationKind.GoogleDrive, Name = "Drive" };
        var backup = Daily();
        backup.Targets.Add(new BackupTarget { DestinationId = cloud.Id });
        var plan = SchedulePlan.From(new AppConfig { Backups = [backup], Destinations = [cloud] }).Single(p => p.Kind == ScheduledTaskKind.Backup);
        Assert.Equal("the connection is metered", ScheduleConditions.Blocked(plan, [cloud], () => false, () => true, () => true));
        Assert.Null(ScheduleConditions.Blocked(plan, [cloud], () => false, () => true, () => false));
        // U220: "Stop mid-run if the connection becomes metered" is separate.
        backup.AbortOnMeteredNetwork = false;
        Assert.Equal("the connection is metered", ScheduleConditions.Blocked(plan, [cloud], () => false, () => true, () => true));
        backup.WaitForUnmeteredNetwork = false;
        Assert.Null(ScheduleConditions.Blocked(plan, [cloud], () => false, () => true, () => true));
    }

    /// <summary>U220: "Stop mid-run if the computer switches to battery" is the
    /// backup's, and its checks follow it, whatever the check's copy says.</summary>
    [Fact]
    public void A_check_stops_on_battery_as_its_backup_says()
    {
        // U226: "Run only while on AC power" is one setting, a wait and a stop,
        // the backup's for its checks unless a check has its own.
        var backup = Daily();
        backup.Checks.Add(new BackupCheck { Kind = CheckKind.Structure, Schedule = new BackupSchedule { Frequency = ScheduleFrequency.Weekly, SkipOnBattery = false, StopOnBattery = false } });
        var check = SchedulePlan.From(new AppConfig { Backups = [backup] }).First(p => p.Kind == ScheduledTaskKind.Check);
        backup.Schedule.SkipOnBattery = true;
        Assert.True(ScheduleLoop.StopsOnBattery(check));
        backup.Schedule.SkipOnBattery = false;
        backup.Checks[0].Schedule!.SkipOnBattery = true;
        Assert.False(ScheduleLoop.StopsOnBattery(check));
    }

    [Fact]
    public async Task Idle_sleep_lasts_until_the_next_run_but_at_most_a_minute()
    {
        var loop = Loop(Daily());
        await loop.TickAsync(default);
        _now = Local(4, 19, 59, 30);
        Assert.Equal(TimeSpan.FromSeconds(30), await loop.TickAsync(default));
    }

    [Fact]
    public async Task A_run_missed_while_off_runs_once_on_return_whatever_the_old_catch_up_setting()
    {
        var loop = Loop(Daily());
        await loop.TickAsync(default);
        _now = Local(7, 9); // three slots missed: off for the weekend
        await loop.TickAsync(default);
        await loop.TickAsync(default);
        Assert.Single(_runs); // once, not three times

        var noCatchUp = Daily("Photos");
        noCatchUp.Schedule.CatchUpMissedRuns = false;
        _runs.Clear();
        _now = Local(4, 19);
        File.Delete(_state);
        var strict = Loop(noCatchUp);
        await strict.TickAsync(default);
        _now = Local(4, 20, 9); // nine minutes late: still runs
        await strict.TickAsync(default);
        Assert.Single(_runs);
        _now = Local(5, 20, 11); // eleven minutes late: runs too (U226: always)
        await strict.TickAsync(default);
        await strict.TickAsync(default);
        Assert.Equal(2, _runs.Count);
    }

    [Fact]
    public async Task The_state_survives_a_restart_so_a_quit_run_is_not_repeated()
    {
        var backup = Daily(); // the same saved backup each time Backspace opens
        await Loop(backup).TickAsync(default);
        _now = Local(4, 20);
        await Loop(backup).TickAsync(default);
        Assert.Single(_runs);
        _now = Local(4, 21); // reopened later the same evening
        await Loop(backup).TickAsync(default);
        Assert.Single(_runs);
    }

    /// <summary>U131 (4 November 2026): the PC went down during the night in
    /// the middle of a backup. The slot was already marked done, so it would
    /// have waited until the next evening. A run cut short is resumed once.</summary>
    [Fact]
    public async Task A_run_cut_short_by_a_crash_is_resumed_once_on_the_next_start()
    {
        var backup = Daily();
        await Loop(backup).TickAsync(default);
        _now = Local(4, 20);
        _work = ct => Task.Delay(Timeout.Infinite, ct); // still running when the PC goes down
        using var crash = new CancellationTokenSource();
        var running = Loop(backup).TickAsync(crash.Token);
        Assert.True(SpinWait.SpinUntil(() => _runs.Count == 1, 5000));
        // The service ends without finishing the run (its process is gone).
        crash.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => running);

        // The PC is back at 09:52: the interrupted 20:00 run is due again.
        _now = Local(5, 9, 52);
        var afterCrash = Loop(backup);
        afterCrash.ResumeInterruptedRuns();
        await afterCrash.TickAsync(crash.Token).ContinueWith(_ => { }); // cut short again
        Assert.Equal(2, _runs.Count);
        Assert.Equal(Local(5, 9, 52), _runs[1].At);

        // Cut short a second time: no third attempt before the next slot.
        _work = _ => Task.CompletedTask;
        var again = Loop(backup);
        again.ResumeInterruptedRuns();
        _now = Local(5, 10);
        await again.TickAsync(default);
        Assert.Equal(2, _runs.Count);
        _now = Local(5, 20);
        await again.TickAsync(default);
        Assert.Equal(3, _runs.Count);

        // A run that ends normally is never resumed.
        _now = Local(5, 21);
        var reopened = Loop(backup);
        reopened.ResumeInterruptedRuns();
        await reopened.TickAsync(default);
        Assert.Equal(3, _runs.Count);
    }

    /// <summary>U131: when Windows shuts down or restarts, the service stops
    /// the run and the run returns normally; it is still resumed, even with
    /// "Catch up missed runs" off, since it wasn't missed.</summary>
    [Fact]
    public async Task A_run_stopped_by_Windows_shutting_down_is_resumed_even_without_catch_up()
    {
        var backup = Daily();
        backup.Schedule.CatchUpMissedRuns = false;
        await Loop(backup).TickAsync(default);
        _now = Local(4, 20);
        using var shutdown = new CancellationTokenSource();
        _work = async ct => { try { await Task.Delay(Timeout.Infinite, ct); } catch (OperationCanceledException) { } }; // ends cleanly when stopped
        var running = Loop(backup).TickAsync(shutdown.Token);
        Assert.True(SpinWait.SpinUntil(() => _runs.Count == 1, 5000));
        shutdown.Cancel();
        await running;

        _now = Local(5, 8); // 12 hours later: far past the 10-minute grace
        _work = _ => Task.CompletedTask;
        var restarted = Loop(backup);
        restarted.ResumeInterruptedRuns();
        await restarted.TickAsync(default);
        Assert.Equal(2, _runs.Count);
        Assert.Equal(Local(5, 8), _runs[1].At);
        // Then the normal schedule: 20:00, not again before.
        _now = Local(5, 19);
        await restarted.TickAsync(default);
        Assert.Equal(2, _runs.Count);
        _now = Local(5, 20);
        await restarted.TickAsync(default);
        Assert.Equal(3, _runs.Count);
    }

    /// <summary>U131: a backup the service started outside its schedule
    /// (Backspace --run), cut short (Windows
    /// restarting or the computer losing power), is resumed by the schedule;
    /// the resume cut short in turn is not.</summary>
    [Fact]
    public async Task A_backup_run_by_hand_and_cut_short_is_resumed_once()
    {
        var backup = Daily();
        await Loop(backup).TickAsync(default); // the schedule knows it: next 20:00
        Assert.False(ScheduleState.MarkCutShort(_state, "no-such-backup"));
        Assert.True(ScheduleState.MarkCutShort(_state, backup.Id)); // cut short at 19:00

        _now = Local(4, 19, 30);
        var restarted = Loop(backup);
        restarted.ResumeInterruptedRuns();
        _work = ct => Task.Delay(Timeout.Infinite, ct);
        using var powerLoss = new CancellationTokenSource();
        var resumed = restarted.TickAsync(powerLoss.Token);
        Assert.True(SpinWait.SpinUntil(() => _runs.Count == 1, 5000));
        Assert.Equal(Local(4, 19, 30), _runs[0].At);
        // The resume is cut short too: after a crash or power loss the service
        // is told it can't resume (no endless restarts), after a clean stop
        // (Windows shutting down, an update) it can.
        Assert.False(ScheduleState.MarkCutShort(_state, backup.Id));
        powerLoss.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => resumed);

        _now = Local(4, 19, 40);
        _work = _ => Task.CompletedTask;
        var again = Loop(backup);
        again.ResumeInterruptedRuns();
        await again.TickAsync(default);
        Assert.Single(_runs);
        _now = Local(4, 20);
        await again.TickAsync(default); // the normal slot still runs
        Assert.Equal(2, _runs.Count);
    }

    /// <summary>U131: on 4 November 2026 an update of Backspace stopped a
    /// resumed local_c run, which then waited until 20:00. A resume stopped
    /// cleanly resumes again; only a crash or power loss ends the retries.</summary>
    [Fact]
    public async Task A_resume_stopped_cleanly_resumes_again()
    {
        var backup = Daily();
        await Loop(backup).TickAsync(default);
        Assert.True(ScheduleState.MarkCutShort(_state, backup.Id));
        _now = Local(4, 19, 10);
        var first = Loop(backup);
        first.ResumeInterruptedRuns();
        using var update = new CancellationTokenSource();
        _work = async ct => { try { await Task.Delay(Timeout.Infinite, ct); } catch (OperationCanceledException) { } };
        var resumed = first.TickAsync(update.Token);
        Assert.True(SpinWait.SpinUntil(() => _runs.Count == 1, 5000));
        Assert.True(ScheduleState.MarkCutShort(_state, backup.Id, stopped: true)); // the service stops for an update
        update.Cancel();
        await resumed;

        _now = Local(4, 19, 20);
        _work = _ => Task.CompletedTask;
        var second = Loop(backup);
        second.ResumeInterruptedRuns();
        await second.TickAsync(default);
        Assert.Equal(2, _runs.Count);
        Assert.Equal(Local(4, 19, 20), _runs[1].At);
    }

    [Fact]
    public async Task A_due_run_waits_for_power_network_and_Quit_then_runs_once()
    {
        var cloud = Daily();
        cloud.Schedule.RequireNetwork = true;
        cloud.Targets.Add(new BackupTarget { DestinationId = "cloud" }); // not a local disk
        var loop = Loop(cloud);
        await loop.TickAsync(default);
        _now = Local(4, 20);
        _battery = true;
        Assert.Equal(TimeSpan.FromMinutes(1), await loop.TickAsync(default));
        _battery = false; _offline = true; _now = Local(4, 22);
        await loop.TickAsync(default);
        _offline = false; _admit = false; // Quit saved a pause: not admitted
        var due = ScheduleState.Load(_state).Entries.Values.Single().NextUtc;
        // Waits like a blocked run. Retrying at once spun a CPU core in the
        // VM while the service was paused (31 October 2026).
        Assert.Equal(TimeSpan.FromMinutes(1), await loop.TickAsync(default));
        Assert.Equal(TimeSpan.FromMinutes(1), await loop.TickAsync(default));
        Assert.Equal(due, ScheduleState.Load(_state).Entries.Values.Single().NextUtc);
        Assert.Empty(_runs);
        _admit = true; _now = Local(5, 21); // past the next slot too: still one run
        await loop.TickAsync(default);
        await loop.TickAsync(default);
        Assert.Single(_runs);
    }

    [Fact]
    public async Task Disabled_and_snoozed_backups_pass_over_their_slot()
    {
        var disabled = Daily("Off"); disabled.Enabled = false;
        var snoozed = Daily("Snoozed"); snoozed.Schedule.PausedUntilUtc = Local(5, 12);
        var loop = Loop(disabled, snoozed);
        await loop.TickAsync(default);
        _now = Local(4, 20, 30);
        await loop.TickAsync(default);
        Assert.Empty(_runs);
        _now = Local(5, 13); // snooze over, but the missed slot was passed over
        await loop.TickAsync(default);
        Assert.Empty(_runs);
        _now = Local(5, 20);
        await loop.TickAsync(default);
        Assert.Equal("Snoozed", Assert.Single(_runs).Name);
    }

    [Fact]
    public async Task Changing_the_time_takes_effect_without_running_early()
    {
        var backup = Daily();
        var loop = Loop(backup);
        await loop.TickAsync(default);
        backup.Schedule.TimeOfDay = TimeSpan.FromHours(22);
        _now = Local(4, 20, 30);
        await loop.TickAsync(default);
        Assert.Empty(_runs);
        _now = Local(4, 22);
        await loop.TickAsync(default);
        Assert.Single(_runs);
    }

    [Fact]
    public async Task Runs_never_overlap_and_slots_passed_during_a_long_run_are_skipped()
    {
        var hourly = new Backup { Name = "Hourly", Schedule = new BackupSchedule { Frequency = ScheduleFrequency.Hourly, HourlyInterval = 1, TimeOfDay = TimeSpan.Zero, RequireNetwork = false } };
        var loop = Loop(hourly);
        await loop.TickAsync(default);
        _now = Local(4, 20);
        _work = _ => { _now = Local(4, 22, 30); return Task.CompletedTask; }; // ran 2.5 hours
        await loop.TickAsync(default);
        _work = _ => Task.CompletedTask;
        await loop.TickAsync(default);
        Assert.Single(_runs);
        _now = Local(4, 23);
        await loop.TickAsync(default);
        Assert.Equal(2, _runs.Count);
    }

    [Fact]
    public async Task Check_and_prune_follow_their_own_schedules()
    {
        var backup = Daily();
        backup.PruneSchedule = new BackupSchedule { Frequency = ScheduleFrequency.Weekly, WeeklyDaysBitmask = 1 << 0, TimeOfDay = TimeSpan.FromHours(3), RequireNetwork = false };
        backup.CheckSchedule = new BackupSchedule { Frequency = ScheduleFrequency.Monthly, TimeOfDay = TimeSpan.FromHours(4), RequireNetwork = false };
        var loop = Loop(backup);
        await loop.TickAsync(default);
        _now = Local(8, 3, 30); // Sunday
        for (var i = 0; i < 12; i++) await loop.TickAsync(default);
        Assert.Contains(_runs, r => r.Kind == ScheduledTaskKind.Prune);
        Assert.DoesNotContain(_runs, r => r.Kind == ScheduledTaskKind.Check);
        Assert.Equal(2, _runs.Count); // one catch-up backup for the missed evenings, and the prune
    }

    [Fact]
    public async Task Time_limit_and_going_on_battery_stop_a_running_backup()
    {
        var backup = Daily();
        backup.Schedule.ExecutionTimeLimit = TimeSpan.FromMilliseconds(100);
        var loop = Loop(backup);
        await loop.TickAsync(default);
        _now = Local(4, 20);
        var stopped = false;
        _work = async ct => { try { await Task.Delay(TimeSpan.FromSeconds(10), ct); } catch (OperationCanceledException) { stopped = true; } };
        await loop.TickAsync(default).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(stopped);

        backup.Schedule.ExecutionTimeLimit = TimeSpan.FromHours(72);
        stopped = false;
        _now = Local(5, 20);
        _work = async ct =>
        {
            _battery = true;
            try { await Task.Delay(TimeSpan.FromSeconds(10), ct); } catch (OperationCanceledException) { stopped = true; }
        };
        await loop.TickAsync(default).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(stopped);

        // StopOnBattery off: the run finishes.
        backup.Schedule.StopOnBattery = false; backup.Schedule.SkipOnBattery = false;
        stopped = false;
        _now = Local(6, 20);
        _work = async ct => { try { await Task.Delay(200, ct); } catch (OperationCanceledException) { stopped = true; } };
        await loop.TickAsync(default).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(stopped);
    }

    /// <summary>U185 (owner, 12 November 2026): "Windows does expose power
    /// switch events". A run is stopped by the power notification, not by
    /// looking every 30 seconds: with a day between looks, the switch to
    /// battery and the wake-up it raises stop the run at once.</summary>
    [Fact]
    public async Task Going_on_battery_stops_a_run_through_the_power_notification()
    {
        var backup = Daily();
        var loop = new ScheduleLoop(new(_state,
            () => SchedulePlan.From(new AppConfig { Backups = [backup] }),
            async (plan, ct) => { _runs.Add((plan.Backup.Name, plan.Kind, _now)); await _work(ct); return true; },
            plan => ScheduleConditions.Blocked(plan, [], () => _battery, () => true),
            () => _battery, () => _now, TimeSpan.FromMinutes(1), PowerCheck: TimeSpan.FromDays(1), BatteryGrace: TimeSpan.FromMilliseconds(100)));
        await loop.TickAsync(default);
        _now = Local(4, 20);
        var started = new TaskCompletionSource();
        var stopped = new TaskCompletionSource();
        _work = async ct => { started.SetResult(); try { await Task.Delay(TimeSpan.FromSeconds(30), ct); } catch (OperationCanceledException) { stopped.SetResult(); } };
        var run = loop.TickAsync(default);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        // Without a notification nothing looks: the run goes on.
        _battery = true;
        await Task.Delay(300);
        Assert.False(stopped.Task.IsCompleted);
        // The notification arrives: stopped at once.
        loop.Wake();
        await stopped.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await run.WaitAsync(TimeSpan.FromSeconds(5));
    }

    private ScheduleLoop LoopWith(Backup[] backups, TimeSpan grace, Func<bool> battery,
        Func<IReadOnlyList<string>>? abandoned = null, Action<string>? claimed = null) => new(new(_state,
        () => SchedulePlan.From(new AppConfig { Backups = [.. backups] }),
        async (plan, ct) => { _runs.Add((plan.Backup.Name, plan.Kind, _now)); await _work(ct); return true; },
        plan => ScheduleConditions.Blocked(plan, [], battery, () => true),
        battery, () => _now, TimeSpan.FromMinutes(1), TimeSpan.FromMilliseconds(20),
        BatteryGrace: grace, AbandonedRuns: abandoned, Claimed: claimed));

    /// <summary>U312 (5 December 2026): on a tester's laptop a 9-second switch
    /// to battery stopped a first backup 2h 46m in, and the next attempt read
    /// everything again. A switch shorter than the grace is seen and the run
    /// carries on; staying on battery for all of it still stops the run.</summary>
    [Fact]
    public async Task A_brief_switch_to_battery_does_not_stop_a_running_backup_but_staying_on_battery_does()
    {
        var backup = Daily();
        var looksOnBattery = 0;
        var loop = LoopWith([backup], TimeSpan.FromSeconds(1), () => { if (_battery) Interlocked.Increment(ref looksOnBattery); return _battery; });
        await loop.TickAsync(default);
        _now = Local(4, 20);
        var stopped = false;
        _work = async ct =>
        {
            await Task.Delay(100, CancellationToken.None);
            _battery = true; // unplugged for a moment
            await Task.Delay(200, CancellationToken.None);
            _battery = false;
            try { await Task.Delay(1500, ct); } catch (OperationCanceledException) { stopped = true; }
        };
        await loop.TickAsync(default).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.True(looksOnBattery > 0, "The watch never saw the switch to battery, so the test proves nothing.");
        Assert.False(stopped);

        // Unplugged for good: stopped once the grace is over, not before.
        _now = Local(5, 20);
        var clock = new System.Diagnostics.Stopwatch();
        _work = async ct =>
        {
            _battery = true;
            clock.Start();
            try { await Task.Delay(TimeSpan.FromSeconds(30), ct); } catch (OperationCanceledException) { stopped = true; clock.Stop(); }
        };
        await loop.TickAsync(default).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.True(stopped);
        Assert.InRange(clock.Elapsed, TimeSpan.FromMilliseconds(950), TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task StaysOnBattery_is_false_as_soon_as_power_returns()
    {
        var battery = true;
        var watch = ScheduleConditions.StaysOnBatteryAsync(() => battery, TimeSpan.FromSeconds(5), default);
        await Task.Delay(100);
        battery = false;
        Assert.False(await watch.WaitAsync(TimeSpan.FromSeconds(2)));
        battery = true;
        Assert.True(await ScheduleConditions.StaysOnBatteryAsync(() => battery, TimeSpan.FromMilliseconds(200), default).WaitAsync(TimeSpan.FromSeconds(2)));
    }

    /// <summary>U312: a tester's first backup, started from the window, was cut
    /// short at 59% by Windows restarting at 2:42 AM and waited until its 8 PM
    /// slot. Left behind by a process that is gone, it is due at once, resumed
    /// once, and only by the schedule that runs that backup.</summary>
    [Fact]
    public async Task A_backup_started_from_the_window_and_cut_short_is_resumed_at_once()
    {
        var backup = Daily();
        var photos = Daily("Photos");
        var off = Daily("Off"); off.Enabled = false;
        await Loop(backup, photos, off).TickAsync(default); // next at 20:00
        // Automatic backups off: the window resumes it (U316), not the schedule.
        var abandoned = new List<string> { backup.Id, "run-by-the-other-schedule", off.Id };
        var claimed = new List<string>();
        _now = Local(4, 19, 30);
        var loop = LoopWith([backup, photos, off], TimeSpan.Zero, () => false, () => abandoned.ToList(), id => { claimed.Add(id); abandoned.Remove(id); });
        await loop.TickAsync(default);
        var resumed = Assert.Single(_runs);
        Assert.Equal(("Documents", ScheduledTaskKind.Backup, Local(4, 19, 30)), resumed);
        Assert.Equal(new[] { backup.Id }, claimed);
        // Not this schedule's: left for the one that runs it.
        Assert.Equal(new[] { "run-by-the-other-schedule", off.Id }, abandoned);
        await loop.TickAsync(default);
        Assert.Single(_runs); // once
        _now = Local(4, 20);
        await loop.TickAsync(default); // the normal slot still runs
        await loop.TickAsync(default); // one backup at a time
        Assert.Equal(3, _runs.Count);
        Assert.Contains(("Photos", ScheduledTaskKind.Backup, Local(4, 20)), _runs);
    }

    [Fact]
    public async Task An_unreadable_state_file_starts_from_the_next_times_without_running()
    {
        File.WriteAllText(_state, "not json");
        var loop = Loop(Daily());
        _now = Local(4, 21);
        await loop.TickAsync(default);
        Assert.Empty(_runs);
        _now = Local(5, 20);
        await loop.TickAsync(default);
        Assert.Single(_runs);
    }

    [Fact]
    public async Task Wake_ends_the_idle_wait_after_a_settings_change()
    {
        var loop = Loop(Daily());
        using var stop = new CancellationTokenSource();
        var running = loop.RunAsync(stop.Token);
        await Task.Delay(100);
        _blocked = "settings changed";
        _now = Local(4, 20);
        loop.Wake();
        await Task.Delay(300);
        Assert.Empty(_runs); // woke, saw the block, did not run
        _blocked = null;
        loop.Wake();
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (_runs.Count == 0 && DateTime.UtcNow < deadline) await Task.Delay(20);
        Assert.Single(_runs);
        stop.Cancel();
        await running.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public void Start_at_sign_in_is_added_kept_for_another_copy_and_taken_over_only_when_asked()
    {
        var entry = new RecordingSignInStart();
        var exe = Path.Combine(Path.GetTempPath(), "Portable", "Backspace.exe");
        var other = typeof(BackupSchedulerTests).Assembly.Location; // an existing file: another copy

        SignInStart.Apply(entry, wanted: true, exe, takeOver: false, mayAdd: false);
        Assert.Null(entry.Executable); // development builds never add it on their own
        SignInStart.Apply(entry, wanted: true, exe, takeOver: false);
        Assert.Equal(exe, entry.Executable);

        entry.Executable = other;
        SignInStart.Apply(entry, wanted: true, exe, takeOver: false);
        Assert.Equal(other, entry.Executable); // another existing copy keeps it
        SignInStart.Apply(entry, wanted: false, exe, takeOver: false);
        Assert.Equal(other, entry.Executable); // turning it off here never removes another copy's
        SignInStart.Apply(entry, wanted: true, exe, takeOver: true);
        Assert.Equal(exe, entry.Executable); // turned on in this copy

        entry.Executable = Path.Combine(Path.GetTempPath(), "Moved away", "Backspace.exe");
        SignInStart.Apply(entry, wanted: true, exe, takeOver: false);
        Assert.Equal(exe, entry.Executable); // the copy it named is gone

        SignInStart.Apply(entry, wanted: false, exe, takeOver: false);
        Assert.Null(entry.Executable);
        Assert.True(SignInStart.StartsThisCopy(new RecordingSignInStart { Executable = exe }, exe));
    }

    /// <summary>U071, U171: the service reaches a share only by its network
    /// path with a saved user name and password. It runs every backup, so a
    /// share without them is no longer left to the tray app: Settings names it,
    /// and Run now opens the destination to enter them.</summary>
    [Theory]
    [InlineData(@"\\nas\backups\pc", "backup", "dest:x:netpw", true)]
    [InlineData(@"\\nas\backups", "backup", "dest:x:netpw", true)]
    [InlineData(@"\\nas\backups\pc", null, "dest:x:netpw", false)]
    [InlineData(@"\\nas\backups\pc", "backup", null, false)]
    [InlineData(@"Z:\pc", "backup", "dest:x:netpw", false)]
    [InlineData(@"\\nas", "backup", "dest:x:netpw", false)]
    public void A_network_share_the_service_cannot_sign_in_to_is_named_up_front(string path, string? user, string? passwordRef, bool reachable)
    {
        var share = new Destination { Name = "NAS", Kind = DestinationKind.NetworkShare, PathOrSubpath = path, NetworkUsername = user, NetworkPasswordRef = passwordRef };
        Assert.Equal(reachable, NetworkSharePath.ServiceCanReach(share));
        var backup = new Backup { Name = "b" };
        backup.Targets.Add(new BackupTarget { DestinationId = share.Id });
        var config = new AppConfig { Backups = [backup], Destinations = [share] };
        var notice = NetworkSharePath.ServiceSignInNotice(config);
        if (reachable) Assert.Equal("", notice);
        else Assert.Equal("The background service runs every backup and signs in to network shares with their own user name and password. Edit «NAS» in Destinations and enter them, or backups to it fail.", notice);
        // A share no backup uses is not mentioned.
        backup.Targets.Clear();
        Assert.Equal("", NetworkSharePath.ServiceSignInNotice(config));
    }

    /// <summary>U185 (owner, 12 November 2026: "make it event based"): with a
    /// day as its longest sleep, the schedule sleeps exactly until its next
    /// due time, a day while a plan waits for its conditions, and a wake-up
    /// (power, network, settings) makes it look again at once.</summary>
    [Fact]
    public async Task The_schedule_sleeps_until_it_is_due_or_woken()
    {
        var backup = Daily();
        var loop = new ScheduleLoop(new(_state,
            () => SchedulePlan.From(new AppConfig { Backups = [backup] }),
            async (plan, ct) => { _runs.Add((plan.Backup.Name, plan.Kind, _now)); await _work(ct); return true; },
            plan => _blocked ?? ScheduleConditions.Blocked(plan, [], () => _battery, () => !_offline),
            () => _battery, () => _now, TimeSpan.FromDays(1), TimeSpan.FromMilliseconds(20)));
        // 19:00, due at 20:00: it sleeps one hour, not a minute.
        Assert.Equal(TimeSpan.FromHours(1), await loop.TickAsync(default));
        // Due but waiting for its conditions: it sleeps until woken (or a day).
        _now = Local(4, 20, 0);
        _blocked = "the computer is on battery";
        Assert.Equal(TimeSpan.FromDays(1), await loop.TickAsync(default));
        Assert.Empty(_runs);

        // The loop itself: a wake-up makes it look again at once.
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var running = loop.RunAsync(stop.Token);
        await Task.Delay(200, TestContext.Current.CancellationToken);
        Assert.Empty(_runs);
        _blocked = null; // on AC power again
        loop.Wake();
        for (var i = 0; i < 100 && _runs.Count == 0; i++) await Task.Delay(20, TestContext.Current.CancellationToken);
        Assert.Single(_runs);
        stop.Cancel();
        await running;
    }

    /// <summary>U463: one backup due and waiting (its network, a battery) made
    /// the loop sleep up to a day, and every backup due meanwhile waited too.</summary>
    [Theory]
    [InlineData(1)]
    [InlineData(4)]
    public async Task One_waiting_backup_never_holds_up_the_next_ones(int parallel)
    {
        var (waits, next) = (Daily("Waits"), Daily("Next", hour: 21));
        var loop = new ScheduleLoop(new(_state,
            () => SchedulePlan.From(new AppConfig { Backups = [waits, next] }),
            (plan, _) => { lock (_runs) _runs.Add((plan.Backup.Name, plan.Kind, _now)); return Task.FromResult(true); },
            plan => plan.Backup.Name == "Waits" ? "no network" : null,
            () => _battery, () => _now, TimeSpan.FromDays(1), TimeSpan.FromMilliseconds(20), MaxParallel: () => parallel));
        Assert.Equal(TimeSpan.FromHours(1), await loop.TickAsync(default));
        _now = Local(4, 20, 0);
        Assert.Equal(TimeSpan.FromHours(1), await loop.TickAsync(default)); // until 21:00, not a day
        Assert.Empty(_runs);
        _now = Local(4, 21, 0);
        var sleep = await loop.TickAsync(default);
        for (var i = 0; i < 200; i++) { lock (_runs) if (_runs.Count > 0) break; await Task.Delay(20, TestContext.Current.CancellationToken); }
        Assert.Equal("Next", Assert.Single(_runs).Name);
        // The one that waits is not looked at again and again meanwhile.
        if (parallel == 1) sleep = await loop.TickAsync(default);
        Assert.InRange(sleep, TimeSpan.FromHours(20), TimeSpan.FromDays(1));
    }

    /// <summary>U463: the clock two years ahead for a moment, one backup made
    /// then; once corrected, no backup ran for two years.</summary>
    [Fact]
    public async Task A_clock_put_back_does_not_stop_the_schedule()
    {
        var backup = Daily();
        var history = new List<RunRecord>();
        var loop = new ScheduleLoop(new(_state, () => SchedulePlan.From(new AppConfig { Backups = [backup] }),
            (plan, _) =>
            {
                _runs.Add((plan.Backup.Name, plan.Kind, _now));
                history.Add(new() { BackupId = backup.Id, BackupName = backup.Name, Kind = RunKind.Backup, StartedUtc = _now, EndedUtc = _now.AddMinutes(1), Status = BackupRunStatus.Success });
                return Task.FromResult(true);
            },
            _ => null, () => false, () => _now, TimeSpan.FromDays(1), TimeSpan.FromMilliseconds(20), History: _ => history));
        await loop.TickAsync(default);
        var right = _now;
        _now = right.AddYears(2);
        await loop.TickAsync(default);
        Assert.Single(_runs);
        _now = right.AddMinutes(10);
        await loop.TickAsync(default);
        Assert.Single(_runs); // its time is the next one, not at once
        _now = Local(4, 20, 0);
        await loop.TickAsync(default);
        await loop.TickAsync(default);
        Assert.Equal(new[] { right.AddYears(2), Local(4, 20, 0) }, _runs.Select(r => r.At));
        // The day after, it runs again: only runs dated later than now are left out.
        _now = Local(5, 20, 0);
        await loop.TickAsync(default);
        Assert.Equal(3, _runs.Count);
    }

    /// <summary>U463: a computer taken to another time zone ran "daily at
    /// 20:00" at the old zone's 20:00 until Backspace was restarted.</summary>
    [Fact]
    public async Task Another_time_zone_moves_the_next_times_and_what_is_due_still_runs()
    {
        var (later, due) = (Daily("Later"), Daily("Due"));
        var zone = "Honolulu";
        var loop = new ScheduleLoop(new(_state, () => SchedulePlan.From(new AppConfig { Backups = [later, due] }),
            (plan, _) => { _runs.Add((plan.Backup.Name, plan.Kind, _now)); return Task.FromResult(true); },
            _ => null, () => false, () => _now, TimeSpan.FromDays(1), TimeSpan.FromMilliseconds(20), Zone: () => zone));
        await loop.TickAsync(default);
        var next = ScheduleState.Load(_state).Entries[ScheduleState.BackupKey(later.Id)].NextUtc;
        // As planned in the zone left behind: half an hour earlier than here, and one that has come.
        var state = ScheduleState.Load(_state);
        void Plan(Backup backup, DateTime at) => state.Set(ScheduleState.BackupKey(backup.Id), state.Entries[ScheduleState.BackupKey(backup.Id)] with { NextUtc = at });
        Plan(later, next.AddMinutes(-30)); Plan(due, _now.AddMinutes(-1));
        state.Save();
        zone = "Paris";
        await loop.TickAsync(default);
        await loop.TickAsync(default);
        Assert.Equal(new[] { "Due" }, _runs.Select(r => r.Name));
        Assert.Equal(next, ScheduleState.Load(_state).Entries[ScheduleState.BackupKey(later.Id)].NextUtc);
        Assert.Contains("(UTC", LocalZone.Current());
    }

    /// <summary>U463: a cleanup waiting for its destination longer than a day,
    /// of a snoozed backup, woke the loop every second.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task What_is_past_its_time_and_may_not_run_wakes_nothing(bool cleanup)
    {
        var backup = Daily();
        var plan = SchedulePlan.From(new AppConfig { Backups = [backup] }).Single();
        var state = ScheduleState.Load(_state);
        var tried = _now.AddDays(-2);
        state.Set(plan.Key, cleanup
            ? new(Local(4, 20, 0), plan.Timing, CleanupPending: ["cloud/default"], CleanupTriedUtc: tried)
            : new(Local(4, 20, 0), plan.Timing, Pending: ["cloud/default"], PendingNeedsChange: true, PendingSinceUtc: tried));
        state.Save();
        backup.Schedule.PausedUntilUtc = _now.AddDays(1);
        var sleep = await Loop(backup).TickAsync(default);
        Assert.Equal(TimeSpan.FromMinutes(1), sleep);
        Assert.Empty(_runs);
    }

#if WINDOWS
    /// <summary>U185: the background service reads the window's settings
    /// file, so a change there (or to the Quit state) wakes its schedule.</summary>
    [Fact]
    public async Task A_settings_change_wakes_the_schedule()
    {
        using var ws = new TempWorkspace("schedule-signals");
        var folder = ws.Sub("Backspace.config");
        var woken = 0;
        using var watch = Backspace.Services.Platform.Windows.ScheduleSignals.WatchSettings(folder, () => Interlocked.Increment(ref woken))!;
        File.WriteAllText(Path.Combine(folder, "unrelated.txt"), "x");
        await Task.Delay(300, TestContext.Current.CancellationToken);
        Assert.Equal(0, Volatile.Read(ref woken));
        File.WriteAllText(Path.Combine(folder, "config.json"), "{}");
        for (var i = 0; i < 100 && Volatile.Read(ref woken) == 0; i++) await Task.Delay(20, TestContext.Current.CancellationToken);
        Assert.True(Volatile.Read(ref woken) > 0);
        var before = Volatile.Read(ref woken);
        File.WriteAllText(Path.Combine(folder, "task-pause-ABC.json"), "{}");
        for (var i = 0; i < 100 && Volatile.Read(ref woken) == before; i++) await Task.Delay(20, TestContext.Current.CancellationToken);
        Assert.True(Volatile.Read(ref woken) > before);

        // Windows accepts the power notifications (AC/battery and waking
        // from sleep), with callbacks that need no window.
        Backspace.Services.Platform.Windows.ScheduleSignals.Start(folder);
        Assert.Equal(((uint)0, (uint)0), Backspace.Services.Platform.Windows.ScheduleSignals.PowerRegistration);
    }
#endif
}
