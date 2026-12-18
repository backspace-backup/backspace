using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using Backspace.Models;
using Backspace.Services;
using Xunit;

namespace Backspace.Tests.Models;

/// <summary>U413 (owner, 17 December 2026: "Proceed with everything to get
/// this done ... Do it extremely well"): a run's life is explicit. Every
/// record reads as one state; a record moves from running to one ended state,
/// once; a combination that can't happen is never saved; and every screen and
/// rule asks the same question of the same reading.</summary>
public sealed class RunLifecycleTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "backspace-lifecycle-" + Guid.NewGuid().ToString("N"));

    public void Dispose() { try { Directory.Delete(_root, recursive: true); } catch { } }

    private static readonly DateTime Start = new(2026, 12, 17, 9, 0, 0, DateTimeKind.Utc);

    private static RunRecord Record(BackupRunStatus status, bool ended = true, bool stoppedByYou = false, bool interrupted = false, string id = "run") => new()
    {
        Id = id, BackupId = "b", BackupName = "Documents", StartedUtc = Start,
        EndedUtc = ended ? Start.AddMinutes(5) : null, Status = status, StoppedByYou = stoppedByYou, Interrupted = interrupted,
    };

    public static IEnumerable<object[]> States() => Enum.GetValues<RunState>().Select(s => new object[] { s });

    /// <summary>One record of each state, as the app writes it.</summary>
    private static RunRecord Of(RunState state, string id = "run") => state switch
    {
        RunState.Running => Record(BackupRunStatus.Running, ended: false, id: id),
        RunState.Succeeded => Record(BackupRunStatus.Success, id: id),
        RunState.Warned => Record(BackupRunStatus.Warning, id: id),
        RunState.Failed => Record(BackupRunStatus.Failed, id: id),
        RunState.Waited => Record(BackupRunStatus.Skipped, id: id),
        RunState.StoppedByYou => Record(BackupRunStatus.Skipped, stoppedByYou: true, id: id),
        RunState.Interrupted => Record(BackupRunStatus.Skipped, interrupted: true, id: id),
        _ => throw new ArgumentOutOfRangeException(nameof(state)),
    };

    [Theory]
    // Ended, as each path writes it.
    [InlineData(BackupRunStatus.Success, true, false, false, RunState.Succeeded)]
    [InlineData(BackupRunStatus.Warning, true, false, false, RunState.Warned)]
    [InlineData(BackupRunStatus.Failed, true, false, false, RunState.Failed)]
    [InlineData(BackupRunStatus.Skipped, true, false, false, RunState.Waited)]
    // A Stop you pressed, also when a finished source made it a warning (U242, U321).
    [InlineData(BackupRunStatus.Skipped, true, true, false, RunState.StoppedByYou)]
    [InlineData(BackupRunStatus.Warning, true, true, false, RunState.StoppedByYou)]
    // Stopped for an update or the service (U322), and a worker that ended
    // before reporting, recovered as a failure (U282): neither finished.
    [InlineData(BackupRunStatus.Skipped, true, false, true, RunState.Interrupted)]
    [InlineData(BackupRunStatus.Warning, true, false, true, RunState.Interrupted)]
    [InlineData(BackupRunStatus.Failed, true, false, true, RunState.Interrupted)]
    // Running, and an end without a result.
    [InlineData(BackupRunStatus.Running, false, false, false, RunState.Running)]
    [InlineData(BackupRunStatus.Running, true, false, false, RunState.Failed)]
    [InlineData(BackupRunStatus.NeverRun, true, false, false, RunState.Failed)]
    // Written by older versions: both flags (resumes wins), a failure you stopped.
    [InlineData(BackupRunStatus.Skipped, true, true, true, RunState.Interrupted)]
    [InlineData(BackupRunStatus.Failed, true, true, false, RunState.StoppedByYou)]
    public void Every_record_reads_as_one_state(BackupRunStatus status, bool ended, bool stoppedByYou, bool interrupted, RunState expected)
        => Assert.Equal(expected, RunLifecycle.StateOf(Record(status, ended, stoppedByYou, interrupted)));

    [Fact]
    public void Each_state_says_once_what_it_means_for_the_backup()
    {
        // Only outcomes count for Backup health, the card and notifications.
        Assert.Equal(new[] { RunState.Succeeded, RunState.Warned, RunState.Failed, RunState.Waited },
            Enum.GetValues<RunState>().Where(RunLifecycle.IsOutcome));
        // Only these did their work: a complete backup, a check that passed.
        Assert.Equal(new[] { RunState.Succeeded, RunState.Warned }, Enum.GetValues<RunState>().Where(RunLifecycle.DidItsWork));
        Assert.Equal(new[] { RunState.Running }, Enum.GetValues<RunState>().Where(s => !RunLifecycle.HasEnded(s)));
    }

    /// <summary>Every move between two states: from nothing or running to
    /// anything; an ended run only to the same state (more details).</summary>
    [Fact]
    public void A_run_ends_once()
    {
        foreach (var next in Enum.GetValues<RunState>())
        {
            Assert.Null(RunLifecycle.Refusal(null, next));
            Assert.Null(RunLifecycle.Refusal(RunState.Running, next));
        }
        foreach (var saved in Enum.GetValues<RunState>().Where(RunLifecycle.HasEnded))
            foreach (var next in Enum.GetValues<RunState>())
            {
                var refusal = RunLifecycle.Refusal(saved, next);
                if (next == saved) Assert.Null(refusal);
                else Assert.NotNull(refusal);
            }
    }

    /// <summary>Every combination of status, flags and end, sealed, is a
    /// combination the lifecycle allows, and reads as before or as the
    /// state its seal names.</summary>
    [Fact]
    public void A_combination_that_cannot_happen_is_never_saved()
    {
        foreach (var status in Enum.GetValues<BackupRunStatus>())
            foreach (var ended in new[] { false, true })
                foreach (var stopped in new[] { false, true })
                    foreach (var interrupted in new[] { false, true })
                    {
                        var record = Record(status, ended, stopped, interrupted);
                        RunLifecycle.Seal(record);
                        var label = $"{status} ended={ended} stopped={stopped} interrupted={interrupted}";
                        if (!ended) continue;
                        Assert.False(record.Status is BackupRunStatus.Running or BackupRunStatus.NeverRun, label);
                        Assert.False(record.StoppedByYou && record.Interrupted, label);
                        Assert.False(record.StoppedByYou && record.Status == BackupRunStatus.Failed, label);
                        Assert.True(record.EndedUtc >= record.StartedUtc, label);
                    }
        var noResult = Record(BackupRunStatus.Running);
        Assert.NotNull(RunLifecycle.Seal(noResult));
        Assert.Equal(BackupRunStatus.Failed, noResult.Status);
        Assert.StartsWith(RunLifecycle.NoResult, noResult.Summary);
        // A record already consistent is left as it is.
        foreach (var state in Enum.GetValues<RunState>())
        {
            var record = Of(state);
            Assert.Null(RunLifecycle.Seal(record));
            Assert.Equal(state, RunLifecycle.StateOf(record));
        }
    }

    /// <summary>The one place a record changes state is where it is saved:
    /// the first end is kept, a second end is refused, and saving the same
    /// end again with more details is fine. This is the race a forced end
    /// and a natural one had (two ending paths, one run).</summary>
    [Theory]
    [MemberData(nameof(States))]
    public void The_history_keeps_the_first_end_of_a_run(RunState first)
    {
        var logs = new LogStore(_root);
        foreach (var second in Enum.GetValues<RunState>())
        {
            // A run of its own for each second save.
            var id = "run-" + second;
            Assert.True(logs.AppendRun(Of(RunState.Running, id)));
            Assert.True(logs.AppendRun(Of(first, id)));
            var saved = logs.AppendRun(Of(second, id));
            Assert.Equal(first == RunState.Running || second == first, saved);
            var kept = logs.LoadHistoryByBackupId("b").Single(r => r.Id == id);
            Assert.Equal(first == RunState.Running ? second : first, RunLifecycle.StateOf(kept));
        }
        // The same end with more details replaces it.
        if (first == RunState.Running) return;
        var detailed = Of(first, "run-" + first);
        detailed.Summary = "with its log";
        Assert.True(logs.AppendRun(detailed));
        Assert.Equal("with its log", logs.LoadHistoryByBackupId("b").Single(r => r.Id == "run-" + first).Summary);
    }

    [Fact]
    public void A_stop_you_pressed_is_not_overwritten_by_the_end_that_followed()
    {
        var logs = new LogStore(_root);
        Assert.True(logs.AppendRun(Of(RunState.StoppedByYou)));
        Assert.False(logs.AppendRun(Of(RunState.Succeeded)));
        var kept = Assert.Single(logs.LoadHistoryByBackupId("b"));
        Assert.Equal(RunState.StoppedByYou, RunLifecycle.StateOf(kept));
        Assert.False(kept.Complete);
    }

    [Fact]
    public void An_impossible_record_is_made_consistent_when_saved()
    {
        var logs = new LogStore(_root);
        var both = Record(BackupRunStatus.Warning, stoppedByYou: true, interrupted: true);
        Assert.True(logs.AppendRun(both));
        var saved = Assert.Single(logs.LoadHistoryByBackupId("b"));
        Assert.True(saved.Interrupted);
        Assert.False(saved.StoppedByYou);
        Assert.Equal(RunState.Interrupted, RunLifecycle.StateOf(saved));
    }

    /// <summary>Records saved by earlier versions keep reading as they were
    /// shown: a stop you pressed with a finished source, a run to be resumed,
    /// a complete backup.</summary>
    [Fact]
    public void Older_records_read_as_before()
    {
        static RunRecord Read(string json) => JsonSerializer.Deserialize<RunRecord>(json)!;
        var stopped = Read("""{"Id":"a","BackupId":"b","Kind":0,"StartedUtc":"2026-11-15T08:00:00Z","EndedUtc":"2026-11-15T08:05:00Z","Status":4,"StoppedByYou":true,"CutShort":true}""");
        Assert.Equal(RunState.StoppedByYou, RunLifecycle.StateOf(stopped));
        Assert.False(stopped.Complete);
        var resumed = Read("""{"Id":"c","BackupId":"b","Kind":0,"StartedUtc":"2026-12-05T08:00:00Z","EndedUtc":"2026-12-05T08:05:00Z","Status":3,"Interrupted":true}""");
        Assert.Equal(RunState.Interrupted, RunLifecycle.StateOf(resumed));
        var complete = Read("""{"Id":"d","BackupId":"b","Kind":0,"StartedUtc":"2026-12-05T08:00:00Z","EndedUtc":"2026-12-05T08:05:00Z","Status":2}""");
        Assert.Equal(RunState.Succeeded, RunLifecycle.StateOf(complete));
        Assert.True(complete.Complete);
        // Before 1.1.96 a stopped source said so in its summary only.
        var old = Read("""{"Id":"e","BackupId":"b","Kind":0,"StartedUtc":"2026-10-05T08:00:00Z","EndedUtc":"2026-10-05T08:05:00Z","Status":4,"Cells":[{"Status":3,"Summary":"Stopped manually"}]}""");
        Assert.Equal(RunState.Warned, RunLifecycle.StateOf(old));
        Assert.False(old.Complete);
    }
}
