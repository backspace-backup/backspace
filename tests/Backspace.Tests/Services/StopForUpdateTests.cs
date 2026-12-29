using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Backspace.Models;
using Backspace.Services;
using Backspace.Services.Platform;
using Backspace.Tests.TestHelpers;
using Xunit;

namespace Backspace.Tests.Services;

/// <summary>U320–U322 (owner, 5 December 2026, updating Christine's copy):
/// "Stop it and restart now" stopped her first backup after its first source,
/// a data check started at once, and the update waited for it. "When
/// restarting after an update (and interrupting an ongoing backup) it should
/// not show any warning, just resume the ongoing backup. And definitely not do
/// any check in the middle, and definitely not do a check if the first backup
/// didn't even succeed!"</summary>
[Collection(nameof(StopForUpdateTests))]
public sealed class StopForUpdateTests : IDisposable
{
    public void Dispose() => ScheduleLoop.HeldForUpdate = false;

    private static (ConfigStore Config, LogStore Logs, Backup Backup, BackupCheck Check, string C, string D, ResumeSkipsFinishedSourcesTests.SourceEngine Sources, BackupOrchestrator Orchestrator)
        TwoSources(TempWorkspace workspace)
    {
        var config = new ConfigStore(); config.Load();
        var secrets = new SecretsStore(); var logs = new LogStore();
        var destination = new Destination { Name = "Google Drive", Kind = DestinationKind.LocalFolder, PathOrSubpath = workspace.Sub("repository") };
        var c = workspace.Sub("c"); var d = workspace.Sub("d");
        var check = new BackupCheck
        {
            Kind = CheckKind.DataSample,
            Schedule = new BackupSchedule { Frequency = ScheduleFrequency.Weekly, WeeklyDaysBitmask = 1 << (int)DayOfWeek.Sunday, TimeOfDay = TimeSpan.FromHours(21) },
        };
        var backup = new Backup { Name = "Christine", AbortOnMeteredNetwork = false, UseVss = false, VssDisabledAcknowledged = true,
            SourcePaths = { c, d }, Targets = { new() { DestinationId = destination.Id } }, Checks = [check] };
        config.Update(cfg => { cfg.Backups.Add(backup); cfg.Destinations.Add(destination);
            cfg.Notifications.OnSuccess = new(); cfg.Notifications.OnSkipped = new(); cfg.Notifications.OnFailure = new(); });
        var engine = DispatchProxy.Create<IBackupEngine, ResumeSkipsFinishedSourcesTests.SourceEngine>();
        using var http = new HttpClient();
        var orchestrator = new BackupOrchestrator(config, secrets, engine, logs, new HealthcheckService(config, secrets, new HttpClient()),
            new MailService(config, secrets), new NotificationService(config), new BackupProgressService());
        return (config, logs, backup, check, c, d, (ResumeSkipsFinishedSourcesTests.SourceEngine)(object)engine, orchestrator);
    }

    [Fact]
    public async Task A_first_backup_stopped_for_an_update_after_its_first_source_is_resumed_without_a_warning_or_a_check()
    {
        using var workspace = new TempWorkspace();
        var (config, logs, backup, check, c, d, sources, orchestrator) = TwoSources(workspace);

        // C:\ is backed up, then Backspace stops for the update.
        sources.After = source => { if (source == c) orchestrator.CancelRun(backup.Id, RunRecord.InterruptedForUpdateReason); };
        var cut = await orchestrator.RunBackupAsync(config.Current.Backups.Single(), CancellationToken.None);
        Assert.Equal(new[] { c }, sources.Called);
        Assert.Equal(BackupRunStatus.Warning, cut.Status); // C:\ stored, D:\ not
        Assert.True(cut.CutShort);
        Assert.True(cut.Interrupted);
        Assert.False(cut.StoppedByYou);
        Assert.False(cut.Complete);
        Assert.StartsWith("Interrupted; it resumes by itself", cut.Summary);

        // No warning: the backup's status is not this run's.
        var saved = config.Current.Backups.Single();
        Assert.NotEqual(BackupRunStatus.Warning, saved.LastRunStatus);
        Assert.Null(saved.LastSuccessUtc);

        // No data check: neither after it, nor at its scheduled time.
        var history = logs.LoadHistoryByBackupId(backup.Id);
        Assert.Null(CheckTiming.FollowUp(saved, check, history, DateTime.UtcNow));
        Assert.DoesNotContain(history, r => r.Kind == RunKind.Check);
        Assert.False(RestorableRuns.FirstBackupDone(saved, history));
        var waited = await orchestrator.RunCheckAsync(saved, check, CancellationToken.None);
        Assert.Equal(BackupRunStatus.Skipped, waited.Status);
        Assert.True(waited.NotRecorded);
        Assert.Contains("first backup has finished", waited.Summary);

        // Resumed: it goes on with D:\ and the first backup is done.
        sources.Called.Clear(); sources.After = null;
        var resumed = await orchestrator.RunBackupAsync(config.Current.Backups.Single(), CancellationToken.None);
        Assert.Equal(new[] { d }, sources.Called);
        Assert.True(resumed.Complete);
        history = logs.LoadHistoryByBackupId(backup.Id);
        Assert.True(RestorableRuns.FirstBackupDone(config.Current.Backups.Single(), history));
        // Its data check now follows the first backup (U283), in the
        // backup's own turn.
        Assert.Contains(history, r => r.Kind == RunKind.Check && r.CheckId == check.Id && r.StartedUtc >= resumed.EndedUtc);
    }

    [Fact]
    public async Task A_backup_you_stop_after_a_source_is_no_warning_and_no_complete_backup()
    {
        using var workspace = new TempWorkspace();
        var (config, logs, backup, check, c, _, sources, orchestrator) = TwoSources(workspace);
        sources.After = source => { if (source == c) orchestrator.CancelRun(backup.Id, RunRecord.StoppedByYouReason); };
        var stopped = await orchestrator.RunBackupAsync(config.Current.Backups.Single(), CancellationToken.None);
        Assert.Equal(BackupRunStatus.Warning, stopped.Status);
        Assert.True(stopped.StoppedByYou); // before: false, as C:\ made it a warning
        Assert.True(stopped.CutShort);
        Assert.False(stopped.Interrupted);
        Assert.NotEqual(BackupRunStatus.Warning, config.Current.Backups.Single().LastRunStatus);
        Assert.Null(CheckTiming.FollowUp(config.Current.Backups.Single(), check, logs.LoadHistoryByBackupId(backup.Id), DateTime.UtcNow));
    }

    [Fact]
    public void A_run_recorded_before_1_1_96_that_was_stopped_after_a_source_is_no_complete_backup()
    {
        // Christine's history: C:\ done, D:\ skipped by the stop, no CutShort.
        var old = new RunRecord
        {
            Kind = RunKind.Backup, StartedUtc = DateTime.UtcNow.AddHours(-2), EndedUtc = DateTime.UtcNow.AddHours(-1), Status = BackupRunStatus.Warning,
            Cells =
            {
                new CellOutcome { SourcePath = @"C:\", Status = BackupRunStatus.Success },
                new CellOutcome { SourcePath = @"D:\", Status = BackupRunStatus.Skipped, Summary = "Stopped for an update" },
            },
        };
        Assert.False(old.Complete);
        old.Cells[1].Summary = RunRecord.StoppedByYouReason;
        Assert.False(old.Complete);
        old.Cells[1].Summary = "User quit Backspace";
        Assert.False(old.Complete);
        // A destination waiting for the network is no stop: the run is complete.
        old.Cells[1].Summary = "Stopped: the connection became metered. It runs again once it isn't.";
        old.Cells[1].WaitingFor = "unmetered";
        Assert.True(old.Complete);
        // Nor is a destination whose drive was not plugged in.
        old.Cells[1].WaitingFor = null;
        old.Cells[1].Summary = "Skipped — drive not connected";
        Assert.True(old.Complete);
    }

    [Fact]
    public async Task While_held_for_an_update_the_schedule_starts_nothing_and_an_interrupted_run_keeps_its_slot()
    {
        using var workspace = new TempWorkspace();
        var state = Path.Combine(workspace.Root, "schedule-state.json");
        var backup = new Backup { Name = "Christine", Schedule = new BackupSchedule { Frequency = ScheduleFrequency.Daily, TimeOfDay = TimeSpan.FromHours(20), RequireNetwork = false } };
        var plan = new SchedulePlan(backup, ScheduledTaskKind.Backup, backup.Schedule);
        var now = new DateTime(2026, 12, 5, 21, 0, 0, DateTimeKind.Utc);
        var ran = 0;
        var loop = new ScheduleLoop(new(state, () => [plan], async (_, _) =>
        {
            ran++;
            // Stopped for the update: the runner says so, as DesktopSchedule does.
            ScheduleLoop.ReportInterrupted();
            await Task.CompletedTask;
            return true;
        }, _ => null, () => false, UtcNow: () => now));
        var first = ScheduleState.Load(state);
        first.Set(plan.Key, new ScheduleState.Entry(now.AddMinutes(-1), plan.Timing));
        first.Save();

        ScheduleLoop.HeldForUpdate = true;
        await loop.TickAsync(CancellationToken.None);
        Assert.Equal(0, ran); // nothing starts while the update stops work

        ScheduleLoop.HeldForUpdate = false;
        await loop.TickAsync(CancellationToken.None);
        Assert.Equal(1, ran);
        // The slot stays marked: the next start resumes it at once.
        Assert.NotNull(ScheduleState.Load(state).Entries[plan.Key].RunningSlotUtc);
        loop.ResumeInterruptedRuns();
        var entry = ScheduleState.Load(state).Entries[plan.Key];
        Assert.True(entry.ResumeDue);
        Assert.Equal(now, entry.NextUtc);
    }

    /// <summary>U463: Cancel, or a restart that failed, left a backup stopped
    /// for the update marked "it resumes by itself" until its next scheduled
    /// time, a day later.</summary>
    [Fact]
    public async Task An_update_called_off_resumes_the_scheduled_backup_it_stopped()
    {
        using var workspace = new TempWorkspace();
        var state = Path.Combine(workspace.Root, "schedule-state.json");
        var backup = new Backup { Name = "Daily", Schedule = new BackupSchedule { Frequency = ScheduleFrequency.Daily, TimeOfDay = TimeSpan.FromHours(20), RequireNetwork = false } };
        var plan = new SchedulePlan(backup, ScheduledTaskKind.Backup, backup.Schedule);
        var now = DateTime.UtcNow;
        var first = ScheduleState.Load(state);
        first.Set(plan.Key, new ScheduleState.Entry(now.AddMinutes(-1), plan.Timing));
        first.Save();
        var ran = 0;
        TaskCompletionSource started = new(TaskCreationOptions.RunContinuationsAsynchronously), stopped = new(TaskCreationOptions.RunContinuationsAsynchronously), again = new(TaskCreationOptions.RunContinuationsAsynchronously);
        using var stop = new CancellationTokenSource();
        var loop = new ScheduleLoop(new(state, () => [plan], async (_, _) =>
        {
            if (Interlocked.Increment(ref ran) > 1) { again.TrySetResult(); return true; }
            started.SetResult();
            await stopped.Task;
            ScheduleLoop.ReportInterrupted();
            return true;
        }, _ => null, () => false, MaxParallel: () => 3));
        var running = loop.RunAsync(stop.Token);
        try
        {
            await started.Task.WaitAsync(TimeSpan.FromSeconds(30));
            // Called off while the backup is still stopping: it resumes once it ended.
            ScheduleLoop.HeldForUpdate = true;
            ScheduleLoop.HeldForUpdate = false;
            loop.ResumeStoppedForUpdate();
            await Task.Delay(300);
            Assert.Equal(1, ran);
            stopped.SetResult();
            await again.Task.WaitAsync(TimeSpan.FromSeconds(30));
            // It ends, and is not run over and over.
            for (var i = 0; i < 300 && ScheduleSlots.Of(ScheduleState.Load(state).Entries[plan.Key]) != ScheduleSlot.Idle; i++) await Task.Delay(50);
            await Task.Delay(300);
        }
        finally { stop.Cancel(); await running; }
        Assert.Equal(2, ran);
        Assert.Equal(ScheduleSlot.Idle, ScheduleSlots.Of(ScheduleState.Load(state).Entries[plan.Key]));
    }

    /// <summary>U463: the macOS and Linux background service lives on after
    /// Quit; a backup Quit stopped there waited for its next scheduled time.</summary>
    [Fact]
    public async Task A_backup_stopped_by_Quit_is_due_again_once_its_pause_ends()
    {
        using var workspace = new TempWorkspace();
        var state = Path.Combine(workspace.Root, "schedule-state.json");
        var backup = new Backup { Name = "Daily", Schedule = new BackupSchedule { Frequency = ScheduleFrequency.Daily, TimeOfDay = TimeSpan.FromHours(20), RequireNetwork = false } };
        var plan = new SchedulePlan(backup, ScheduledTaskKind.Backup, backup.Schedule);
        var now = new DateTime(2026, 12, 5, 21, 0, 0, DateTimeKind.Utc);
        var first = ScheduleState.Load(state);
        first.Set(plan.Key, new ScheduleState.Entry(now.AddMinutes(-1), plan.Timing));
        first.Save();
        var ran = 0; var paused = false;
        var loop = new ScheduleLoop(new(state, () => [plan], (_, _) =>
        {
            if (paused) return Task.FromResult(false); // Refused while Quit's pause lasts.
            if (++ran == 1) { paused = true; ScheduleLoop.ReportQuit(); }
            return Task.FromResult(true);
        }, _ => null, () => false, UtcNow: () => now));
        await loop.TickAsync(CancellationToken.None);
        await loop.TickAsync(CancellationToken.None);
        Assert.Equal(1, ran);
        paused = false; // Backspace is opened again.
        now = now.AddMinutes(5);
        await loop.TickAsync(CancellationToken.None);
        Assert.Equal(2, ran);
        await loop.TickAsync(CancellationToken.None);
        Assert.Equal(2, ran);
    }

    [Fact]
    public void Only_a_backup_that_Quit_cut_short_counts_as_stopped_by_Quit()
    {
        using var quit = new CancellationTokenSource(); using var ending = new CancellationTokenSource();
        var began = DateTime.UtcNow;
        RunRecord Ended(BackupRunStatus status, bool cut = false) => new() { Kind = RunKind.Backup, Status = status, StartedUtc = began, EndedUtc = began.AddMinutes(1), CutShort = cut };
        var id = "quit-" + Guid.NewGuid().ToString("N");
        Assert.False(DesktopSchedule.CutByQuit(Ended(BackupRunStatus.Failed), quit.Token, ending.Token, id, began));
        quit.Cancel();
        Assert.True(DesktopSchedule.CutByQuit(Ended(BackupRunStatus.Skipped), quit.Token, ending.Token, id, began));
        Assert.True(DesktopSchedule.CutByQuit(Ended(BackupRunStatus.Warning, cut: true), quit.Token, ending.Token, id, began));
        Assert.False(DesktopSchedule.CutByQuit(Ended(BackupRunStatus.Success), quit.Token, ending.Token, id, began)); // It had finished.
        StopsByYou.Mark(id);
        Assert.False(DesktopSchedule.CutByQuit(Ended(BackupRunStatus.Skipped), quit.Token, ending.Token, id, began));
        ending.Cancel();
        Assert.False(DesktopSchedule.CutByQuit(Ended(BackupRunStatus.Skipped), quit.Token, ending.Token, "another", began));
    }

    [Theory]
    [InlineData(true)]  // It had ended when the update was called off.
    [InlineData(false)] // It was still stopping.
    public void An_update_called_off_releases_a_backup_you_started(bool endedFirst)
    {
        using var workspace = new TempWorkspace();
        var root = workspace.Root;
        var released = 0;
        void Count() => released++;
        DesktopRunMarker.Released += Count;
        try
        {
            var run = DesktopRunMarker.Begin(root, "b1", keep: () => ScheduleLoop.HeldForUpdate);
            ScheduleLoop.HeldForUpdate = true;
            DesktopRunMarker.StoppingForUpdate();
            if (endedFirst) run.Dispose();
            Assert.Empty(DesktopRunMarker.Abandoned(root)); // The update goes on: nothing resumes here.
            ScheduleLoop.HeldForUpdate = false;
            DesktopRunMarker.UpdateCalledOff(root);
            if (!endedFirst) { Assert.Equal(0, released); run.Dispose(); }
            Assert.Equal(["b1"], DesktopRunMarker.Abandoned(root));
            Assert.Equal(1, released);

            // The next run of it ends as any other.
            DesktopRunMarker.Claim(root, "b1");
            DesktopRunMarker.Begin(root, "b1", keep: () => ScheduleLoop.HeldForUpdate).Dispose();
            Assert.Empty(DesktopRunMarker.Abandoned(root));
            Assert.False(File.Exists(Path.Combine(DesktopRunMarker.Directory(root), "b1.json")));
            Assert.Equal(1, released);
        }
        finally { DesktopRunMarker.Released -= Count; }
    }
}

/// <summary><see cref="ScheduleLoop.HeldForUpdate"/> is process-wide: no
/// other test runs while it is set.</summary>
[CollectionDefinition(nameof(StopForUpdateTests), DisableParallelization = true)]
public sealed class StopForUpdateCollection;
