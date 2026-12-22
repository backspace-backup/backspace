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
        // The cap applies to the others: the newest check and cleanup stay too (U423).
        var capped = LogStore.Retained(history, days: 90, maximum: 10, Now);
        Assert.Equal(10, capped.Count(r => r.Kind == RunKind.Backup));
        Assert.Equal(12, capped.Count);
        // A setting below one day counts as one.
        Assert.Contains(LogStore.Retained(history, days: 0, maximum: 500, Now), r => r.EndedUtc == Now.AddDays(-0));
    }

    [Fact]
    public void Appending_a_run_removes_the_logs_of_runs_older_than_the_setting_and_keeps_their_timeline()
    {
        using var workspace = new TempWorkspace();
        var directory = AppPaths.LogDirNamed("backup-id");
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
        Assert.Equal(3, store.LoadHistory("backup-id").Count);
        // What each run did stays in the timeline after its log goes (U142).
        Assert.Equal(5, store.LoadTimelineByBackupId("backup-id").Count);

        // The same runs with "Keep logs for" at 60 days: nothing expires.
        var longer = new LogStore { RetentionDays = 60, UtcNow = () => Now };
        foreach (var daysAgo in new[] { 40, 31, 29, 1, 0 })
        {
            var run = Run(daysAgo); run.BackupId = "longer-id"; run.BackupName = "longer";
            longer.AppendRun(run);
        }
        Assert.Equal(5, longer.LoadHistory("longer-id").Count);
    }

    [Fact]
    public void A_log_no_run_names_goes_once_older_than_the_setting_and_a_week()
    {
        // The owner's folder kept 17 logs from November that no record named
        // (left by older versions), so nothing ever removed them.
        using var workspace = new TempWorkspace();
        var directory = AppPaths.LogDirNamed("backup-id");
        Directory.CreateDirectory(directory);
        string Write(string name, int daysOld)
        {
            var path = Path.Combine(directory, name);
            File.WriteAllText(path, "transcript");
            File.SetLastWriteTimeUtc(path, Now.AddDays(-daysOld));
            return path;
        }
        var named = Write("named-old.log", 40);          // the newest backup's own log, however old
        var leftover = Write("leftover.log", 40);        // nobody names it: goes
        var recent = Write("recent-unnamed.log", 3);     // a run in another process may still write it
        var notALog = Write("notes.txt", 40);            // not a transcript

        var store = new LogStore { RetentionDays = 1, UtcNow = () => Now };
        var run = Run(40, log: named); run.BackupName = "leftovers";
        store.AppendRun(run);

        Assert.True(File.Exists(named));
        Assert.False(File.Exists(leftover));
        Assert.True(File.Exists(recent));                // within the week every unnamed log keeps
        Assert.True(File.Exists(notALog));

        // Ten days unnamed is past both the setting (1 day) and the week.
        File.SetLastWriteTimeUtc(recent, Now.AddDays(-10));
        var next = Run(0, RunKind.Check); next.BackupName = "leftovers";
        store.AppendRun(next);
        Assert.False(File.Exists(recent));
        Assert.True(File.Exists(named));                 // still the newest backup's log
    }
    /// <summary>U423 (owner, 19 December 2026): a backup's History kept every
    /// run for ever. "Keep run history for" (1 year by default) now bounds it,
    /// and both settings always keep the newest run of each kind, the newest
    /// complete backup and each check's newest pass ("confirmed").</summary>
    [Fact]
    public void Run_history_keeps_a_year_and_always_what_the_schedule_needs()
    {
        // Hourly backups a year and a half long; the last complete one 400
        // days ago, every later one cut short. A data check passed 500 days
        // ago and failed since; a structure check passed 10 days ago.
        RunRecord At(int daysAgo, RunKind kind, BackupRunStatus status, CheckKind? check = null, bool cutShort = false)
        {
            var run = Run(daysAgo, kind); run.Status = status; run.CheckKind = check; run.CutShort = cutShort; return run;
        }
        var history = new List<RunRecord> { At(400, RunKind.Backup, BackupRunStatus.Success) };
        history.AddRange(Enumerable.Range(0, 399).Select(d => At(d, RunKind.Backup, BackupRunStatus.Warning, cutShort: true)));
        history.AddRange(Enumerable.Range(401, 150).Select(d => At(d, RunKind.Backup, BackupRunStatus.Success)));
        var dataPass = At(500, RunKind.Check, BackupRunStatus.Success, CheckKind.DataSample);
        var dataFail = At(450, RunKind.Check, BackupRunStatus.Failed, CheckKind.DataSample);
        var structure = At(10, RunKind.Check, BackupRunStatus.Success, CheckKind.Structure);
        history.AddRange(new[] { dataPass, dataFail, structure });
        history = history.OrderByDescending(r => r.StartedUtc).ToList();

        var kept = LogStore.HistoryRetained(history, 365, Now);

        Assert.All(kept.Where(r => r.EndedUtc < Now.AddDays(-365)), r => Assert.True(
            r.Id == history.Single(h => h.Kind == RunKind.Backup && h.EndedUtc == Now.AddDays(-400)).Id || r.Id == dataPass.Id || r.Id == dataFail.Id,
            $"{r.Summary} was kept"));
        Assert.Contains(kept, r => r.Kind == RunKind.Backup && r.EndedUtc == Now.AddDays(-400)); // the newest complete backup
        Assert.Contains(kept, r => r.Id == dataPass.Id);   // the data check's newest pass
        Assert.Contains(kept, r => r.Id == dataFail.Id);   // the data check's newest run
        Assert.Contains(kept, r => r.Id == structure.Id);
        Assert.DoesNotContain(kept, r => r.Kind == RunKind.Backup && r.EndedUtc == Now.AddDays(-401)); // an older complete one goes
        Assert.Equal(366 + 1 + 3, kept.Count); // the year's backups (0 to 365 days ago), the complete one, the three checks

        // Longer in Settings keeps more; the setting is held between 30 days and 10 years.
        Assert.Contains(LogStore.HistoryRetained(history, 3650, Now), r => r.EndedUtc == Now.AddDays(-550));
        Assert.DoesNotContain(LogStore.HistoryRetained(history, 1, Now), r => r.Kind == RunKind.Backup && r.EndedUtc == Now.AddDays(-31) && r.CutShort);
        Assert.Contains(LogStore.HistoryRetained(history, 1, Now), r => r.Kind == RunKind.Backup && r.EndedUtc == Now.AddDays(-29));
    }

    [Fact]
    public void Appending_a_run_trims_the_run_history_to_the_setting()
    {
        using var workspace = new TempWorkspace();
        var store = new LogStore { RetentionDays = 30, HistoryDays = 90, UtcNow = () => Now };
        foreach (var daysAgo in new[] { 200, 120, 91, 89, 30, 1 }) store.AppendRun(Run(daysAgo));
        store.AppendRun(Run(0, RunKind.Check));
        var timeline = store.LoadTimelineByBackupId("backup-id");
        Assert.Equal(new[] { 0, 1, 30, 89 }, timeline.Select(r => (int)Math.Round((Now - r.EndedUtc!.Value).TotalDays)));
        // Without a setting of its own, Settings' value: 1 year by default.
        Assert.Equal(365, new LoggingSettings().HistoryRetentionDays);
    }

    /// <summary>U423: each backup's runs and logs were in a folder named after
    /// it, so a renamed backup's runs were in several folders and reading one
    /// backup read them all. They are moved, logs included, into the folder of
    /// the backup's ID; renaming it later moves nothing.</summary>
    [Fact]
    public async System.Threading.Tasks.Task Runs_kept_by_name_move_into_the_folder_of_their_backups_id()
    {
        using var workspace = new TempWorkspace();
        var root = AppPaths.EngineLogsRoot;
        var json = new System.Text.Json.JsonSerializerOptions { PropertyNamingPolicy = System.Text.Json.JsonNamingPolicy.CamelCase,
            Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() } };
        RunRecord Old(string id, string name, int daysAgo)
        {
            var dir = Path.Combine(root, AppPaths.Sanitize(name));
            Directory.CreateDirectory(dir);
            var run = Run(daysAgo); run.BackupId = id; run.BackupName = name;
            run.LogPath = Path.Combine(dir, $"{id}-{daysAgo}.log");
            File.WriteAllText(run.LogPath, "transcript " + daysAgo);
            return run;
        }
        // "a" ran as Docs, then was renamed Documents; "b" reused the name Docs;
        // the destinations' folder holds runs of no backup.
        var runs = new[] { Old("a", "Docs", 3), Old("a", "Documents", 2), Old("b", "Docs", 1) };
        foreach (var folder in runs.GroupBy(r => r.BackupName))
        {
            File.WriteAllText(Path.Combine(root, folder.Key, "history.json"), System.Text.Json.JsonSerializer.Serialize(folder.ToList(), json));
            File.WriteAllText(Path.Combine(root, folder.Key, "timeline.json"), System.Text.Json.JsonSerializer.Serialize(folder.ToList(), json));
        }
        var destinations = AppPaths.LogDirNamed(StorageCleaner.DestinationsBucketName);
        Directory.CreateDirectory(destinations);
        var erase = new RunRecord { BackupName = StorageCleaner.DestinationsBucketName, Kind = RunKind.Erase, StartedUtc = Now, EndedUtc = Now, Status = BackupRunStatus.Success };
        File.WriteAllText(Path.Combine(destinations, "history.json"), System.Text.Json.JsonSerializer.Serialize(new[] { erase }, json));

        var store = new LogStore { UtcNow = () => Now };
        // The first read has them all at once, without waiting for the move (U433).
        Assert.Equal(2, store.LoadTimelineByBackupId("a").Count);
        Assert.Single(store.LoadHistoryByBackupId("b"));
        for (var i = 0; i < 300 && (Directory.Exists(Path.Combine(root, "Docs")) || Directory.Exists(Path.Combine(root, "Documents"))); i++)
        {
            // None goes missing while they move.
            Assert.Equal(2, store.LoadTimelineByBackupId("a").Count);
            await System.Threading.Tasks.Task.Delay(50);
        }
        var a = store.LoadTimelineByBackupId("a");

        Assert.Equal(2, a.Count);
        Assert.All(a, r => Assert.Equal(Path.Combine(root, "a"), Path.GetDirectoryName(r.LogPath)));
        Assert.All(a, r => Assert.True(File.Exists(r.LogPath)));
        Assert.Equal("transcript 3", File.ReadAllText(a.Single(r => r.BackupName == "Docs").LogPath));
        var b = Assert.Single(store.LoadHistoryByBackupId("b"));
        Assert.Equal(Path.Combine(root, "b"), Path.GetDirectoryName(b.LogPath));
        // The folders named after a backup are gone; the destinations' stays.
        Assert.False(Directory.Exists(Path.Combine(root, "Docs")));
        Assert.False(Directory.Exists(Path.Combine(root, "Documents")));
        Assert.Single(store.LoadHistory(StorageCleaner.DestinationsBucketName));
        // A new run of "a" under yet another name goes to the same folder.
        var renamed = Run(0); renamed.BackupId = "a"; renamed.BackupName = "Papers";
        store.AppendRun(renamed);
        Assert.Equal(3, store.LoadTimelineByBackupId("a").Count);
        Assert.False(Directory.Exists(Path.Combine(root, "Papers")));
    }
}
