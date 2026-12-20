using System;
using System.IO;
using System.Linq;
using Backspace.Models;
using Backspace.Services;
using Backspace.Tests.TestHelpers;
using Backspace.ViewModels;
using Xunit;

namespace Backspace.Tests.Services;

public sealed class BackupCheckHistoryTests
{
    private static readonly DateTime Now = new(2026, 10, 16, 20, 0, 0, DateTimeKind.Utc);
    private static Backup Backup() => new() { Id = "history", Enabled = false, Targets = { new() { DestinationId = "a" } } };
    private static RunRecord Check(Backup b, CheckDepth depth, BackupRunStatus status, int minutes = 1) => new()
    {
        BackupId = b.Id, BackupName = b.Name, Kind = depth is CheckDepth.RestoreAllFiles or CheckDepth.RestoreSample ? RunKind.TestRestore : RunKind.Check,
        StartedUtc = Now.AddMinutes(-minutes - 1), EndedUtc = Now.AddMinutes(-minutes), Status = status,
        Checks = { new() { Depth = depth, Status = status, EndedUtc = Now.AddMinutes(-minutes), TargetKey = "a/default", Summary = "Recorded result" } },
    };

    [Fact] public void Structure_success_is_green_without_manual_test_and_does_not_claim_data_was_read()
    {
        var b = Backup(); var entries = BackupCheckHistory.Entries(b, new[] { Check(b, CheckDepth.RepositoryStructure, BackupRunStatus.Success) });
        var state = BackupCheckHistory.State(b, entries, Now);
        Assert.Equal("ok", state.Tone); Assert.Contains("1m ago", state.Label);
        Assert.Contains("stored data not read", state.Scope); Assert.Null(b.LastVerifyUtc);
    }
    [Fact] public void New_structure_success_cannot_hide_old_restore_or_saved_data_failure()
    {
        var b = Backup();
        foreach (var failedDepth in new[] { CheckDepth.RestoreAllFiles, CheckDepth.SavedDataSample })
        {
            var entries = BackupCheckHistory.Entries(b, new[] { Check(b, CheckDepth.RepositoryStructure, BackupRunStatus.Success), Check(b, failedDepth, BackupRunStatus.Failed, 10) });
            Assert.Equal("fail", BackupCheckHistory.State(b, entries, Now).Tone);
        }
    }
    [Fact] public void Sample_success_does_not_clear_full_restore_failure_but_full_success_can_clear_sample_failure()
    {
        var b = Backup();
        var fullFailure = BackupCheckHistory.Entries(b, new[] { Check(b, CheckDepth.RestoreSample, BackupRunStatus.Success), Check(b, CheckDepth.RestoreAllFiles, BackupRunStatus.Failed, 5) });
        Assert.Equal("fail", BackupCheckHistory.State(b, fullFailure, Now).Tone);
        var fullSuccess = BackupCheckHistory.Entries(b, new[] { Check(b, CheckDepth.RestoreAllFiles, BackupRunStatus.Success), Check(b, CheckDepth.RestoreSample, BackupRunStatus.Failed, 5) });
        Assert.Equal("ok", BackupCheckHistory.State(b, fullSuccess, Now).Tone);
    }
    /// <summary>U381: a restore check of every file run once by hand failed; the
    /// scheduled checks (structure, data sample, 1% restore) all passed since.
    /// Green, with the failure in the hover; red while any of them has not.</summary>
    [Fact] public void Scheduled_checks_passing_since_clear_a_deeper_check_that_failed_once()
    {
        var b = Backup();
        var daily = new BackupSchedule { Frequency = ScheduleFrequency.Daily, TimeOfDay = TimeSpan.Zero };
        b.Checks = [new BackupCheck { Kind = CheckKind.Structure, Schedule = daily }, new BackupCheck { Kind = CheckKind.DataSample, Schedule = daily },
            new BackupCheck { Kind = CheckKind.TestRestore, Schedule = daily }];
        var manualFull = Check(b, CheckDepth.RestoreAllFiles, BackupRunStatus.Failed, 60);
        var structure = Check(b, CheckDepth.RepositoryStructure, BackupRunStatus.Success, 30);
        var data = Check(b, CheckDepth.SavedDataSample, BackupRunStatus.Success, 20);
        var sample = Check(b, CheckDepth.RestoreSample, BackupRunStatus.Success, 10);

        // Only the 1% restore check has run since (the owner's server): still red.
        var partly = BackupCheckHistory.State(b, BackupCheckHistory.Entries(b, new[] { manualFull, sample }), Now);
        Assert.Equal("fail", partly.Tone);
        Assert.NotNull(partly.Failed);

        var all = BackupCheckHistory.State(b, BackupCheckHistory.Entries(b, new[] { manualFull, structure, data, sample }), Now);
        Assert.Equal("ok", all.Tone);
        Assert.Null(all.Failed);
        Assert.Contains("Earlier, the restore check (all files) failed 1h ago", all.Details);
        Assert.Contains("Every check this backup runs on its schedule has passed since", all.Details);

        // Passes from before the failure don't count.
        var before = BackupCheckHistory.State(b, BackupCheckHistory.Entries(b, new[] {
            Check(b, CheckDepth.RestoreAllFiles, BackupRunStatus.Failed, 5), structure, data, sample }), Now);
        Assert.Equal("fail", before.Tone);

        // A scheduled check that failed clears only once it passes again itself.
        var scheduledFailed = BackupCheckHistory.State(b, BackupCheckHistory.Entries(b, new[] {
            Check(b, CheckDepth.SavedDataSample, BackupRunStatus.Failed, 40), structure, sample }), Now);
        Assert.Equal("fail", scheduledFailed.Tone);

        // No scheduled checks: nothing to stand in for it, the failure stays.
        var none = Backup();
        Assert.Equal("fail", BackupCheckHistory.State(none, BackupCheckHistory.Entries(none, new[] { manualFull, sample }), Now).Tone);
    }
    [Fact] public void Missed_scheduled_check_and_unchecked_destination_are_not_green()
    {
        var b = Backup(); b.Enabled = true; b.Checks = [new BackupCheck { Kind = CheckKind.Structure, Schedule = new() { Frequency = ScheduleFrequency.Hourly, HourlyInterval = 1, TimeOfDay = TimeSpan.Zero } }];
        var old = BackupCheckHistory.Entries(b, new[] { Check(b, CheckDepth.RepositoryStructure, BackupRunStatus.Success, 180) });
        Assert.Equal("stale", BackupCheckHistory.State(b, old, Now).Tone);
        b.Targets.Add(new() { DestinationId = "b" });
        var run = Check(b, CheckDepth.RepositoryStructure, BackupRunStatus.Success); run.Kind = RunKind.Backup;
        var incomplete = BackupCheckHistory.Entries(b, new[] { run });
        Assert.NotEqual(BackupRunStatus.Success, incomplete[0].Status);
    }
    [Fact] public void Timeline_survives_log_retention_and_rename_without_mixing_backup_ids()
    {
        using var ws = new TempWorkspace();
        var logs = new LogStore { RetainLastNRuns = 1 }; var b = Backup(); b.Name = "Before rename";
        var failed = Check(b, CheckDepth.RestoreAllFiles, BackupRunStatus.Failed, 10); logs.AppendRun(failed);
        var recent = Check(b, CheckDepth.RepositoryStructure, BackupRunStatus.Success); logs.AppendRun(recent);
        // Each kind's newest keeps its log, whatever the limit (U423).
        Assert.Equal(2, logs.LoadHistory(b.Id).Count);
        b.Name = "After rename"; logs.AppendRun(Check(b, CheckDepth.RepositoryStructure, BackupRunStatus.Success, 0));
        logs.AppendRun(new() { BackupId = "unrelated", BackupName = b.Name, EndedUtc = Now, Status = BackupRunStatus.Success });
        var timeline = new LogStore().LoadTimelineByBackupId(b.Id);
        Assert.Equal(3, timeline.Count); Assert.Contains(timeline, r => r.Id == failed.Id);
        Assert.All(timeline, r => Assert.Equal(b.Id, r.BackupId));
        Assert.Equal("fail", BackupCheckHistory.State(b, BackupCheckHistory.Entries(b, timeline), Now).Tone);
    }
    [Fact] public void History_filters_are_independent_and_newest_first()
    {
        var b = Backup(); var check = Check(b, CheckDepth.RepositoryStructure, BackupRunStatus.Success);
        var run = new RunRecord { BackupId = b.Id, Kind = RunKind.Backup, StartedUtc = Now.AddHours(-2), EndedUtc = Now.AddHours(-1), Status = BackupRunStatus.Skipped };
        var vm = new BackupHistoryViewModel(b, new[] { run, check }, false);
        Assert.Equal(run.Id, Assert.Single(vm.Rows).RunId);
        vm.SelectedFilter = "Checks"; Assert.Equal(check.Id, Assert.Single(vm.Rows).RunId);
        vm.SelectedFilter = "All activity"; Assert.Equal(new[] { check.Id, run.Id }, vm.Rows.Select(r => r.RunId));
    }
    [Fact] public void Reading_the_same_history_again_keeps_the_rows_and_a_new_run_replaces_them()
    {
        // The window reads the history again whenever it may have changed; a
        // row being clicked must not be replaced when nothing did (E53 on
        // GitHub, 12 December 2026).
        var b = Backup();
        var run = new RunRecord { BackupId = b.Id, Kind = RunKind.Backup, StartedUtc = Now.AddHours(-2), EndedUtc = Now.AddHours(-1), Status = BackupRunStatus.Success };
        var vm = new BackupHistoryViewModel(b, new[] { run }, false);
        var row = Assert.Single(vm.Rows);
        var changes = 0;
        vm.Rows.CollectionChanged += (_, _) => changes++;
        vm.UpdateRuns(new[] { new RunRecord { Id = run.Id, BackupId = b.Id, Kind = RunKind.Backup, StartedUtc = run.StartedUtc, EndedUtc = run.EndedUtc, Status = BackupRunStatus.Success } });
        Assert.Equal(0, changes);
        Assert.Same(row, Assert.Single(vm.Rows));
        var later = new RunRecord { BackupId = b.Id, Kind = RunKind.Backup, StartedUtc = Now.AddMinutes(-30), EndedUtc = Now.AddMinutes(-20), Status = BackupRunStatus.Success };
        vm.UpdateRuns(new[] { run, later });
        Assert.Equal(new[] { later.Id, run.Id }, vm.Rows.Select(r => r.RunId));
    }
    [Fact] public void Cancelled_retry_does_not_clear_failure_and_legacy_scope_is_not_invented()
    {
        var b = Backup();
        var entries = BackupCheckHistory.Entries(b, new[] { Check(b, CheckDepth.RestoreAllFiles, BackupRunStatus.Skipped), Check(b, CheckDepth.RestoreAllFiles, BackupRunStatus.Failed, 10) });
        Assert.Equal("fail", BackupCheckHistory.State(b, entries, Now).Tone);
        var legacy = new RunRecord { BackupId = b.Id, Kind = RunKind.TestRestore, EndedUtc = Now, Status = BackupRunStatus.Success };
        Assert.Equal(CheckDepth.RestoreUnspecified, Assert.Single(BackupCheckHistory.Entries(b, new[] { legacy })).Depth);
    }
    [Fact] public void Updating_a_run_keeps_one_result_and_corrupt_timeline_is_preserved()
    {
        using var ws = new TempWorkspace(); var logs = new LogStore(); var b = Backup();
        // Saved while it runs, then at its end: one result (U413: the end replaces the running record).
        var run = Check(b, CheckDepth.RestoreAllFiles, BackupRunStatus.Running); var ended = run.EndedUtc; run.EndedUtc = null; logs.AppendRun(run);
        run.Status = BackupRunStatus.Skipped; run.EndedUtc = ended; Assert.True(logs.AppendRun(run));
        Assert.Equal(BackupRunStatus.Skipped, Assert.Single(logs.LoadHistoryByBackupId(b.Id)).Status);
        // A second, different end is not saved: the first stands.
        run.Status = BackupRunStatus.Success; Assert.False(logs.AppendRun(run));
        Assert.Equal(BackupRunStatus.Skipped, Assert.Single(logs.LoadHistoryByBackupId(b.Id)).Status);
        Assert.Single(logs.LoadTimelineByBackupId(b.Id));
        var timeline = Path.Combine(Path.GetDirectoryName(logs.GetHistoryFile(b.Id))!, "timeline.json");
        File.WriteAllText(timeline, "broken history");
        // Review, 30 November 2026: a damaged timeline used to fail every
        // later append, so no run was recorded any more. It is kept as a
        // copy and started afresh; the detailed history still reads.
        Assert.Single(logs.LoadTimelineByBackupId(b.Id));
        logs.AppendRun(Check(b, CheckDepth.RepositoryStructure, BackupRunStatus.Success));
        var preserved = Assert.Single(Directory.GetFiles(Path.GetDirectoryName(timeline)!, "timeline.json.broken.*"));
        Assert.Equal("broken history", File.ReadAllText(preserved));
        Assert.Equal(2, logs.LoadHistoryByBackupId(b.Id).Count);
        Assert.Equal(2, logs.LoadTimelineByBackupId(b.Id).Count);
    }
    [Theory] [InlineData(-1)] [InlineData(1)]
    public void Changed_original_date_skips_comparison_in_either_direction(int days)
    {
        using var ws = new TempWorkspace(); var source = ws.Sub("source"); var recovered = ws.Sub("recovered");
        File.WriteAllText(Path.Combine(source, "f"), "live"); File.WriteAllText(Path.Combine(recovered, "f"), "saved");
        File.SetLastWriteTimeUtc(Path.Combine(source, "f"), Now.AddDays(days));
        var result = BackupVerifier.VerifyOneFile(new("f", 5, Now), source, recovered, new());
        Assert.Equal(FileVerifyStatus.OkNoCompare, result.Status);
    }
    /// <summary>U135: a timeline held by another program (Dropbox, a virus
    /// scanner) is waited for, as long as it takes; no result is lost.</summary>
    [Fact] public void Locked_timeline_is_waited_out_without_losing_results()
    {
        PlatformTest.WindowsOnly("a file another program holds open (Linux and macOS have no such sharing locks)");
        using var ws = new TempWorkspace(); var logs = new LogStore { RetainLastNRuns = 1 }; var b = Backup();
        var first = Check(b, CheckDepth.RestoreAllFiles, BackupRunStatus.Failed, 20); logs.AppendRun(first);
        var timeline = Path.Combine(Path.GetDirectoryName(logs.GetHistoryFile(b.Id))!, "timeline.json");
        var held = new FileStream(timeline, FileMode.Open, FileAccess.Read, FileShare.None);
        var appending = System.Threading.Tasks.Task.Run(() => logs.AppendRun(Check(b, CheckDepth.RepositoryStructure, BackupRunStatus.Success, 10)));
        System.Threading.Thread.Sleep(1500);
        Assert.False(appending.IsCompleted);
        held.Dispose();
        appending.GetAwaiter().GetResult();
        logs.AppendRun(Check(b, CheckDepth.RepositoryStructure, BackupRunStatus.Success, 1));
        // The restore check's and the structure check's newest (U423).
        Assert.Equal(2, logs.LoadHistoryByBackupId(b.Id).Count);
        Assert.Equal(3, logs.LoadTimelineByBackupId(b.Id).Count);
        Assert.Equal("fail", BackupCheckHistory.State(b, BackupCheckHistory.Entries(b, logs.LoadTimelineByBackupId(b.Id)), Now).Tone);
    }
}

/// <summary>U242 (owner, 15 November 2026: "complete everything so it works
/// consistently"): a check you stop is not a result.</summary>
public sealed class CheckStoppedByYouTests
{
    private static readonly DateTime Now = DateTime.UtcNow;
    private static Backup Backup() => new() { Id = "stopped", Enabled = false, Targets = { new() { DestinationId = "a" } },
        Checks = { new BackupCheck { Kind = CheckKind.Structure } } };
    private static RunRecord Passed(Backup b, int minutes) => new()
    {
        BackupId = b.Id, Kind = RunKind.Check, CheckKind = CheckKind.Structure, StartedUtc = Now.AddMinutes(-minutes - 1),
        EndedUtc = Now.AddMinutes(-minutes), Status = BackupRunStatus.Success,
        Checks = { new() { Depth = CheckDepth.RepositoryStructure, Status = BackupRunStatus.Success, EndedUtc = Now.AddMinutes(-minutes), TargetKey = "a/default", Summary = "No errors" } },
    };
    private static RunRecord Stopped(Backup b, bool byYou, BackupRunStatus status = BackupRunStatus.Skipped) => new()
    {
        BackupId = b.Id, Kind = RunKind.Check, CheckKind = CheckKind.DataSample, StartedUtc = Now.AddMinutes(-2), EndedUtc = Now.AddMinutes(-1),
        Status = status, StoppedByYou = byYou, Summary = byYou ? "Stopped by you · Data check did not finish. Earlier results are kept." : "Data check: cancelled before completion.",
        Cells = { new() { DestinationName = "a", Status = status, Summary = "Cancelled before completion." } },
    };
    private static BackupCheckState Shown(Backup b, params RunRecord[] runs)
        => BackupCheckHistory.WithStopByYou(BackupCheckHistory.State(b, BackupCheckHistory.Entries(b, runs), Now), b.Id, runs);

    /// <summary>U242 (owner, 15 November 2026): the tile stays green; the first
    /// line has the stop icon, the completed check is under it with its own.</summary>
    [Fact] public void A_check_you_stopped_keeps_the_health_with_the_last_completed_check_under_it()
    {
        var b = Backup();
        var state = Shown(b, Passed(b, 30), Stopped(b, byYou: true));
        Assert.Equal("ok", state.Tone);
        Assert.True(state.StoppedByYou);
        Assert.StartsWith("Data check stopped by you · ", state.Label);
        Assert.EndsWith(" ago", state.Label);
        Assert.Equal("Structure check passed · 30m ago", state.Completed);
        Assert.Equal("ok", state.CompletedTone);
    }

    [Fact] public void A_check_you_stopped_before_any_completed_says_so()
    {
        var b = Backup();
        var state = Shown(b, Stopped(b, byYou: true));
        Assert.True(state.StoppedByYou);
        Assert.Equal("No check completed yet", state.Completed);
        Assert.NotEqual("ok", state.Tone);
    }

    [Fact] public void A_check_Backspace_stopped_still_reads_incomplete()
    {
        var b = Backup();
        var state = Shown(b, Passed(b, 30), Stopped(b, byYou: false));
        Assert.Equal("stale", state.Tone);
        Assert.Contains("incomplete", state.Label);
        Assert.Equal("", state.Completed);
        Assert.False(state.StoppedByYou);
    }

    [Fact] public void A_failing_check_keeps_its_failure_after_a_check_you_stopped()
    {
        var b = Backup();
        var failed = Passed(b, 30);
        failed.Status = BackupRunStatus.Failed; failed.Checks[0] = failed.Checks[0] with { Status = BackupRunStatus.Failed };
        var state = Shown(b, failed, Stopped(b, byYou: true));
        Assert.Equal("fail", state.Tone);
        Assert.DoesNotContain("stopped by you", state.Label);
    }

    [Fact] public void A_completed_check_after_the_stop_is_shown_as_usual()
    {
        var b = Backup();
        var stopped = Stopped(b, byYou: true);
        stopped.StartedUtc = Now.AddMinutes(-50); stopped.EndedUtc = Now.AddMinutes(-40);
        var state = Shown(b, stopped, Passed(b, 5));
        Assert.Equal("ok", state.Tone);
        Assert.StartsWith("Structure check passed", state.Label);
    }

    [Fact] public void A_stop_counts_only_for_a_run_going_on_when_you_pressed_it()
    {
        StopsByYou.Mark("earlier-stop");
        Assert.True(StopsByYou.Marks("earlier-stop", DateTime.UtcNow.AddSeconds(-5)));
        Assert.False(StopsByYou.Marks("earlier-stop", DateTime.UtcNow.AddSeconds(5)));
        Assert.False(StopsByYou.Marks("never-stopped", DateTime.UtcNow.AddSeconds(-5)));
    }
}
