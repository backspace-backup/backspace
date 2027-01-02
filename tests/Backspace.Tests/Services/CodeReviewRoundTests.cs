using System;
using System.IO;
using System.Linq;
using System.Threading;
using Backspace.Models;
using Backspace.Services;
using Backspace.Tests.TestHelpers;
using Xunit;

namespace Backspace.Tests.Services;

/// <summary>Defects found by the whole-code review of 30 November 2026
/// (owner: "do a thorough review of all the code to ensure it is bug free").
/// Each test reproduces the failure, and its negative case.</summary>
public sealed class CodeReviewRoundTests
{
    private static RunRecord Run(string backupId, string name, DateTime started, RunKind kind = RunKind.Backup,
        BackupRunStatus status = BackupRunStatus.Success)
        => new() { BackupId = backupId, BackupName = name, Kind = kind, Status = status, StartedUtc = started, EndedUtc = started.AddMinutes(5) };

    /// <summary>A damaged settings file restored every setting from the
    /// previous save's copy instead of starting empty and overwriting that copy.</summary>
    [Fact]
    public void A_damaged_settings_file_is_restored_from_the_previous_save()
    {
        using var workspace = new TempWorkspace();
        var store = new ConfigStore(); store.Load();
        store.Update(c => c.Logging.RetentionDays = 41);
        store.Update(c => c.Logging.RetentionDays = 42); // .bak now holds 41
        File.WriteAllText(AppPaths.ConfigFile, "{ this is not json");
        var reopened = new ConfigStore(); reopened.Load();
        Assert.True(reopened.IsLoaded);
        Assert.Equal(41, reopened.Current.Logging.RetentionDays);
        Assert.Single(Directory.GetFiles(AppPaths.ConfigRoot, "config.json.broken.*"));
        // Negative: with no readable copy either, it starts empty (as before).
        File.WriteAllText(AppPaths.ConfigFile, "{ broken again");
        File.WriteAllText(AppPaths.ConfigFile + ".bak", "{ broken too");
        var fresh = new ConfigStore(); fresh.Load();
        Assert.True(fresh.IsLoaded);
        Assert.NotEqual(41, fresh.Current.Logging.RetentionDays);
    }

    /// <summary>A damaged timeline made every later run fail to be recorded.</summary>
    [Fact]
    public void A_damaged_timeline_no_longer_stops_runs_being_recorded()
    {
        using var workspace = new TempWorkspace();
        var store = new LogStore();
        var now = DateTime.UtcNow;
        store.AppendRun(Run("b", "shared", now.AddHours(-2)));
        var timeline = Path.Combine(Path.GetDirectoryName(store.GetHistoryFile("b"))!, "timeline.json");
        Assert.True(File.Exists(timeline));
        File.WriteAllText(timeline, "[ { broken");
        store.AppendRun(Run("b", "shared", now.AddHours(-1)));
        Assert.Equal(2, store.LoadHistory("b").Count);
        Assert.Equal(2, store.LoadTimelineByBackupId("b").Count);
        Assert.Single(Directory.GetFiles(Path.GetDirectoryName(timeline)!, "timeline.json.broken.*"));
    }

    /// <summary>One folder's damaged history hid every other folder's runs.
    /// Since U423 a backup's runs are in one folder; a damaged folder of an
    /// earlier version's layout, which can't be sorted, still hides nothing.</summary>
    [Fact]
    public void One_damaged_history_folder_does_not_hide_the_others()
    {
        using var workspace = new TempWorkspace();
        var old = AppPaths.LogDirNamed("first-name");
        Directory.CreateDirectory(old);
        File.WriteAllText(Path.Combine(old, "history.json"), "{ broken");
        var store = new LogStore();
        var now = DateTime.UtcNow;
        store.AppendRun(Run("b", "second-name", now.AddHours(-1)));
        var runs = store.LoadTimelineByBackupId("b");
        Assert.Contains(runs, r => r.BackupName == "second-name");
        Assert.Equal("{ broken", File.ReadAllText(Path.Combine(old, "history.json")));
    }

    /// <summary>After erasing a backup's storage ("like when it was never
    /// run"), its earlier runs and checks no longer make it green.</summary>
    [Fact]
    public void Runs_before_an_erase_no_longer_count()
    {
        var backup = new Backup { Name = "erased", Targets = { new BackupTarget { DestinationId = "d1" } } };
        var now = DateTime.UtcNow;
        var before = Run(backup.Id, backup.Name, now.AddDays(-2));
        RunRecord Erase(string destination, BackupRunStatus status = BackupRunStatus.Success)
        {
            var run = Run(backup.Id, backup.Name, now.AddDays(-1), RunKind.Erase, status);
            run.ErasedDestinationId = destination;
            return run;
        }
        var erase = Erase("d1");
        Assert.True(RestorableRuns.Any(backup, new[] { before }));
        Assert.False(RestorableRuns.Any(backup, new[] { before, erase }));
        // A failed erase changed nothing; a backup after the erase counts.
        Assert.True(RestorableRuns.Any(backup, new[] { before, Erase("d1", BackupRunStatus.Warning) }));
        Assert.True(RestorableRuns.Any(backup, new[] { before, erase, Run(backup.Id, backup.Name, now) }));
        // Erasing one of two destinations leaves the other's runs standing;
        // erasing both clears them.
        backup.Targets.Add(new BackupTarget { DestinationId = "d2" });
        Assert.True(RestorableRuns.Any(backup, new[] { before, erase }));
        Assert.False(RestorableRuns.Any(backup, new[] { before, erase, Erase("d2") }));
        // The erased destination removed and another added (U438): the runs
        // stored on the first stand for no copy any more; one that also
        // reached the second does.
        CellOutcome Cell(string destination, BackupRunStatus status = BackupRunStatus.Success) => new() { DestinationId = destination, Status = status };
        backup.Targets.Clear();
        backup.Targets.Add(new BackupTarget { DestinationId = "d3" });
        before.Cells.Add(Cell("d1"));
        Assert.True(RestorableRuns.Any(backup, new[] { before }));
        Assert.False(RestorableRuns.Any(backup, new[] { before, erase }));
        before.Cells.Add(Cell("d3", BackupRunStatus.Failed));
        Assert.False(RestorableRuns.Any(backup, new[] { before, erase }));
        before.Cells.Add(Cell("d3"));
        Assert.True(RestorableRuns.Any(backup, new[] { before, erase }));
        // Another backup's runs are untouched by this one's erase.
        var other = new Backup { Name = "other" };
        Assert.True(RestorableRuns.Any(other, new[] { Run(other.Id, other.Name, now.AddDays(-2)), erase }));
    }

    /// <summary>The completeness scan reported every file in a cache folder
    /// (CACHEDIR.TAG) as missing, although the backup leaves them out.</summary>
    [Fact]
    public void The_completeness_scan_leaves_out_tagged_cache_folders()
    {
        using var workspace = new TempWorkspace("verify-cache");
        var source = workspace.Sub("source");
        var cache = Directory.CreateDirectory(Path.Combine(source, "models")).FullName; // a name no rule leaves out
        File.WriteAllText(Path.Combine(cache, "CACHEDIR.TAG"), "Signature: 8a477f597d28d172789f06886806bc55\n# a cache");
        File.WriteAllText(Path.Combine(cache, "model.bin"), "cached");
        var fake = Directory.CreateDirectory(Path.Combine(source, "not-a-cache")).FullName;
        File.WriteAllText(Path.Combine(fake, "CACHEDIR.TAG"), "Signature: wrong");
        File.WriteAllText(Path.Combine(fake, "kept.txt"), "kept");
        var captured = DateTime.UtcNow.AddMinutes(1);
        var missing = BackupVerifier.FindMissingSnapshotFiles(new Backup { FiltersText = MarkedCachesTests.Ticked(source) }, source, Array.Empty<RevisionFile>(), captured, CancellationToken.None)
            .Select(m => m.Path).ToHashSet();
        Assert.DoesNotContain("models/model.bin", missing);
        Assert.Contains("models/CACHEDIR.TAG", missing); // restic keeps the tag file itself
        Assert.Contains("not-a-cache/kept.txt", missing);
    }

    /// <summary>Two equal files compare equal even when reads return less
    /// than asked; a difference past the first chunk is still found.</summary>
    [Fact]
    public void Byte_comparison_covers_the_whole_file()
    {
        using var workspace = new TempWorkspace("bytes-equal");
        var data = new byte[200_000];
        new Random(7).NextBytes(data);
        var a = Path.Combine(workspace.Root, "a.bin"); var b = Path.Combine(workspace.Root, "b.bin");
        File.WriteAllBytes(a, data); File.WriteAllBytes(b, data);
        Assert.True(BackupVerifier.BytesEqual(a, b));
        data[150_000] ^= 1;
        File.WriteAllBytes(b, data);
        Assert.False(BackupVerifier.BytesEqual(a, b));
    }

#if WINDOWS
    // The background service (and its run receipts) is Windows only.
    /// <summary>Run receipts piled up for ever in the portable folder.</summary>
    [Fact]
    public void Old_run_receipts_are_removed_and_recent_ones_kept()
    {
        using var workspace = new TempWorkspace("receipts");
        var directory = workspace.Sub("service-run-receipts");
        var old = Path.Combine(directory, Guid.NewGuid().ToString("N") + ".json");
        var recent = Path.Combine(directory, Guid.NewGuid().ToString("N") + ".json");
        var other = Path.Combine(directory, "notes.json");
        // A receipt's write cut short (U390): its temporary file, old and recent.
        var oldPart = Path.Combine(directory, Guid.NewGuid().ToString("N") + ".json." + Guid.NewGuid().ToString("N") + ".tmp");
        var recentPart = Path.Combine(directory, Guid.NewGuid().ToString("N") + ".json.tmp");
        var otherPart = Path.Combine(directory, "notes.tmp");
        foreach (var file in new[] { old, recent, other, oldPart, recentPart, otherPart }) File.WriteAllText(file, "{}");
        File.SetLastWriteTimeUtc(old, DateTime.UtcNow - Backspace.Services.Platform.Windows.ServiceRunJournal.ReceiptKept - TimeSpan.FromHours(1));
        File.SetLastWriteTimeUtc(oldPart, DateTime.UtcNow - Backspace.Services.Platform.Windows.ServiceRunJournal.ReceiptKept - TimeSpan.FromHours(1));
        File.SetLastWriteTimeUtc(other, DateTime.UtcNow.AddYears(-1));
        File.SetLastWriteTimeUtc(otherPart, DateTime.UtcNow.AddYears(-1));
        Backspace.Services.Platform.Windows.ServiceRunJournal.PruneOldReceipts(directory);
        Assert.False(File.Exists(old)); Assert.False(File.Exists(oldPart));
        Assert.True(File.Exists(recent)); Assert.True(File.Exists(recentPart));
        Assert.True(File.Exists(other)); Assert.True(File.Exists(otherPart)); // not a receipt: left alone
    }
#endif
    /// <summary>A weekly backup chosen in the editors (which have no day
    /// picker) ran every day, described as "Daily".</summary>
    [Fact]
    public void A_weekly_schedule_without_days_runs_once_a_week()
    {
        var monday = new DateTime(2026, 11, 30, 10, 0, 0, DateTimeKind.Local);
        var weekly = new BackupSchedule { Frequency = ScheduleFrequency.Weekly };
        weekly.PinWeeklyDay(monday);
        Assert.Equal(1 << (int)DayOfWeek.Monday, weekly.WeeklyDaysBitmask);
        // Days already picked stay; other frequencies are untouched.
        var picked = new BackupSchedule { Frequency = ScheduleFrequency.Weekly, WeeklyDaysBitmask = 0b0010_0001 };
        picked.PinWeeklyDay(monday);
        Assert.Equal(0b0010_0001, picked.WeeklyDaysBitmask);
        var daily = new BackupSchedule { Frequency = ScheduleFrequency.Daily };
        daily.PinWeeklyDay(monday);
        Assert.Equal(0b0111_1111, daily.WeeklyDaysBitmask);
    }

    /// <summary>A destination moved to another folder keeps its id; known by
    /// id alone, the new place was never set up and every backup failed.</summary>
    [Fact]
    public void A_repository_is_known_only_at_the_place_it_was_seen()
    {
        using var workspace = new TempWorkspace();
        var repoId = "review-" + Guid.NewGuid().ToString("N");
        KnownRepositories.Remember(repoId, new string('a', 64), "C:/old/place");
        Assert.True(KnownRepositories.Knows(repoId, "C:/old/place"));
        Assert.False(KnownRepositories.Knows(repoId, "C:/new/place"));
        Assert.False(KnownRepositories.Knows("other-" + repoId, "C:/old/place"));
    }

    /// <summary>A drive plugged in at another letter is the same place: a
    /// repository missing there must be reported, not created again. A folder
    /// chosen anew in the settings is another place.</summary>
    [Fact]
    public void A_drive_at_another_letter_is_the_same_place()
    {
        using var workspace = new TempWorkspace();
        var repoId = "review-" + Guid.NewGuid().ToString("N");
        var drive = new Destination { Kind = DestinationKind.ExternalDrive, PathOrSubpath = @"E:\Backup", ExpectedVolumeLabel = "My Passport" };
        Assert.True(ResticEngine.DriveFollowsName(drive));
        var setting = ResticEngine.RepositorySetting(drive);
        KnownRepositories.Remember(repoId, new string('b', 64), @"E:\Backup", setting: setting);
        // Now at F: (the settings unchanged): not known at F:, but the same folder.
        Assert.False(KnownRepositories.Knows(repoId, @"F:\Backup", setting));
        Assert.True(KnownRepositories.SameFolderOtherLetter(repoId, @"F:\Backup", driveFollowsName: true, setting));
        // Another folder chosen in the settings: a new repository may be made.
        var fresh = new Destination { Kind = DestinationKind.ExternalDrive, PathOrSubpath = @"F:\Fresh", ExpectedVolumeLabel = "My Passport" };
        Assert.False(KnownRepositories.SameFolderOtherLetter(repoId, @"F:\Fresh", driveFollowsName: true, ResticEngine.RepositorySetting(fresh)));
        // Another drive chosen (Locate, Start fresh), even with the same folder
        // name, or the same letter: a new place.
        var other = new Destination { Kind = DestinationKind.ExternalDrive, PathOrSubpath = @"F:\Backup", ExpectedVolumeLabel = "NEW" };
        Assert.False(KnownRepositories.SameFolderOtherLetter(repoId, @"F:\Backup", driveFollowsName: true, ResticEngine.RepositorySetting(other)));
        var sameLetter = new Destination { Kind = DestinationKind.ExternalDrive, PathOrSubpath = @"E:\Backup", ExpectedVolumeLabel = "NEW" };
        Assert.False(KnownRepositories.Knows(repoId, @"E:\Backup", ResticEngine.RepositorySetting(sameLetter)));
        Assert.True(KnownRepositories.Knows(repoId, @"E:\Backup", setting));
        // A fixed letter or a plain folder: a changed address is always new.
        Assert.False(KnownRepositories.SameFolderOtherLetter(repoId, @"F:\Backup", driveFollowsName: false, setting));
        Assert.False(ResticEngine.DriveFollowsName(new Destination { Kind = DestinationKind.LocalFolder, PathOrSubpath = @"E:\Backup" }));
        // Recorded before settings were kept: never treated as the same place.
        var legacy = "legacy-" + repoId;
        KnownRepositories.Remember(legacy, null, @"E:\Backup");
        Assert.False(KnownRepositories.SameFolderOtherLetter(legacy, @"F:\Backup", driveFollowsName: true, setting));
        Assert.True(KnownRepositories.Knows(legacy, @"E:\Backup", setting));
        // Never seen: free to set up.
        Assert.False(KnownRepositories.SameFolderOtherLetter("new-" + repoId, @"F:\Backup", driveFollowsName: true, setting));
        // "Start a new backup here": forgotten, so it is asked again.
        KnownRepositories.Forget(repoId);
        Assert.False(KnownRepositories.Knows(repoId, @"E:\Backup", setting));
        Assert.False(KnownRepositories.SameFolderOtherLetter(repoId, @"F:\Backup", driveFollowsName: true, setting));
        // Another cloud account signed in: another setting.
        var cloud = new Destination { Kind = DestinationKind.OneDrivePersonal, PathOrSubpath = "Backups", OneDriveDriveId = "a" };
        var otherAccount = new Destination { Kind = DestinationKind.OneDrivePersonal, PathOrSubpath = "Backups", OneDriveDriveId = "b" };
        Assert.NotEqual(ResticEngine.RepositorySetting(cloud), ResticEngine.RepositorySetting(otherAccount));
    }

    /// <summary>A queued "Run when ready" list held by another program was
    /// read as empty, and the next change wrote that empty list back.</summary>
    [Fact]
    public void A_held_queue_file_is_waited_for_instead_of_wiped()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var workspace = new TempWorkspace();
        QueuedManualRuns.Add(new("first", null, false, false, DateTime.UtcNow));
        var held = new FileStream(QueuedManualRuns.PathOf, FileMode.Open, FileAccess.Read, FileShare.None);
        var adding = System.Threading.Tasks.Task.Run(() => QueuedManualRuns.Add(new("second", null, false, false, DateTime.UtcNow)));
        Thread.Sleep(1500);
        Assert.False(adding.IsCompleted);
        held.Dispose();
        adding.GetAwaiter().GetResult();
        Assert.Equal(new[] { "first", "second" }, QueuedManualRuns.Load().Select(e => e.BackupId).OrderBy(x => x));
        QueuedManualRuns.Clear();
    }
}
