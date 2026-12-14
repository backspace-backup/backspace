using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Backspace.Models;
using Backspace.Services;
using Backspace.Tests.TestHelpers;
using Xunit;

namespace Backspace.Tests.Services;

/// <summary>U390 (owner, 14 December 2026: "We already have a retention logic
/// in settings for logs, why do you ask me? It's set to 30 days for me"): each
/// backup's run logs follow Settings' "Keep logs for", not a fixed 30 runs. The
/// newest run of each kind keeps its log however old it is, and at most
/// <see cref="LogStore.RetainLastNRuns"/> runs are kept.</summary>
public sealed class RunLogRetentionTests
{
    private static readonly DateTime Now = new(2026, 12, 14, 12, 0, 0, DateTimeKind.Utc);

    private static RunRecord Run(int daysAgo, RunKind kind = RunKind.Backup, string? log = null) => new()
    {
        BackupId = "backup-id", BackupName = "retention", Kind = kind,
        StartedUtc = Now.AddDays(-daysAgo).AddMinutes(-5), EndedUtc = Now.AddDays(-daysAgo),
        Status = BackupRunStatus.Success, Summary = $"{kind} {daysAgo} days ago", LogPath = log ?? "",
    };

    [Fact]
    public void Runs_within_the_setting_stay_older_ones_go_and_the_newest_of_each_kind_always_stays()
    {
        // A daily backup for 60 days, a monthly check 45 days ago, a cleanup 70 days ago.
        var history = Enumerable.Range(0, 60).Select(d => Run(d))
            .Append(Run(45, RunKind.Check)).Append(Run(70, RunKind.Prune))
            .OrderByDescending(r => r.StartedUtc).ToList();

        var kept = LogStore.Retained(history, days: 30, maximum: 500, Now);

        Assert.Equal(31, kept.Count(r => r.Kind == RunKind.Backup)); // today and the 30 days before, the 30th included
        Assert.All(kept.Where(r => r.Kind == RunKind.Backup), r => Assert.True(r.EndedUtc >= Now.AddDays(-30)));
        Assert.Contains(kept, r => r.Kind == RunKind.Check);  // its only run, 45 days ago
        Assert.Contains(kept, r => r.Kind == RunKind.Prune);  // its only run, 70 days ago
        Assert.DoesNotContain(kept, r => r.Kind == RunKind.Backup && r.EndedUtc < Now.AddDays(-30));

        // Longer in Settings keeps more; the cap still holds.
        Assert.Equal(60, LogStore.Retained(history, days: 90, maximum: 500, Now).Count(r => r.Kind == RunKind.Backup));
        Assert.Equal(10, LogStore.Retained(history, days: 90, maximum: 10, Now).Count);
        // A setting below one day counts as one.
        Assert.Contains(LogStore.Retained(history, days: 0, maximum: 500, Now), r => r.EndedUtc == Now.AddDays(-0));
    }

    [Fact]
    public void Appending_a_run_removes_the_logs_of_runs_older_than_the_setting_and_keeps_their_timeline()
    {
        using var workspace = new TempWorkspace();
        var directory = AppPaths.LogDirForBackup("retention");
        Directory.CreateDirectory(directory);
        var store = new LogStore { RetentionDays = 30, UtcNow = () => Now };
        var logs = new Dictionary<int, string>();
        foreach (var daysAgo in new[] { 40, 31, 29, 1 })
        {
            logs[daysAgo] = Path.Combine(directory, $"run-{daysAgo}.log");
            File.WriteAllText(logs[daysAgo], "transcript");
            store.AppendRun(Run(daysAgo, log: logs[daysAgo]));
        }
        store.AppendRun(Run(0, log: ""));

        Assert.False(File.Exists(logs[40]));
        Assert.False(File.Exists(logs[31]));
        Assert.True(File.Exists(logs[29]));
        Assert.True(File.Exists(logs[1]));
        Assert.Equal(3, store.LoadHistory("retention").Count);
        // What each run did stays in the timeline after its log goes (U142).
        Assert.Equal(5, store.LoadTimelineByBackupId("backup-id").Count);

        // The same runs with "Keep logs for" at 60 days: nothing expires.
        var longer = new LogStore { RetentionDays = 60, UtcNow = () => Now };
        foreach (var daysAgo in new[] { 40, 31, 29, 1, 0 })
        {
            var run = Run(daysAgo); run.BackupId = "longer-id"; run.BackupName = "longer";
            longer.AppendRun(run);
        }
        Assert.Equal(5, longer.LoadHistory("longer").Count);
    }
}
