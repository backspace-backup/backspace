using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Backspace.Models;
using Backspace.Services;
using Backspace.Tests.TestHelpers;
using Xunit;

namespace Backspace.Tests.Services;

public sealed class TestRestoreJournalTests
{
    /// <summary>U390: each finished restore check's record (with the list
    /// of files checked, up to a few MB) stayed for ever. Finished ones go
    /// after a week; one still running or paused, the sampling history and
    /// anything else stay.</summary>
    [Fact]
    public void Finished_check_records_go_after_a_week_and_nothing_else_does()
    {
        using var scratch = new TempWorkspace();
        var root = scratch.Sub("test-restores");
        string Write(string state, DateTime started, DateTime? ended)
        {
            var journal = new TestRestoreJournal { State = state, StartedUtc = started, EndedUtc = ended };
            var path = Path.Combine(root, journal.Id + ".json");
            File.WriteAllText(path, JsonSerializer.Serialize(journal));
            File.SetLastWriteTimeUtc(path, ended ?? started); // last saved when it ended, or stopped saving
            return path;
        }
        var now = DateTime.UtcNow; var kept = TestRestoreService.FinishedJournalKept;
        var oldDone = Write("completed", now - kept - TimeSpan.FromDays(1), now - kept - TimeSpan.FromHours(1));
        var oldFailed = Write("failed", now - kept - TimeSpan.FromDays(2), null);
        var recentDone = Write("completed", now - kept, now - kept + TimeSpan.FromHours(1));
        var oldRunning = Write("running", now.AddDays(-30), null);
        var oldPaused = Write("paused", now.AddDays(-30), null);
        var history = Path.Combine(root, "history-" + new string('a', 64) + ".json"); File.WriteAllText(history, "{}");
        var other = Path.Combine(root, "notes.json"); File.WriteAllText(other, "{}");
        var broken = Path.Combine(root, Guid.NewGuid().ToString("N") + ".json"); File.WriteAllText(broken, "{cut short");
        foreach (var file in new[] { history, other, broken }) File.SetLastWriteTimeUtc(file, now.AddYears(-1));

        TestRestoreService.PruneFinishedJournals(root);

        Assert.False(File.Exists(oldDone)); Assert.False(File.Exists(oldFailed));
        Assert.True(File.Exists(recentDone)); Assert.True(File.Exists(oldRunning)); Assert.True(File.Exists(oldPaused));
        Assert.True(File.Exists(history)); Assert.True(File.Exists(other)); Assert.True(File.Exists(broken));
    }

    /// <summary>U390: the owner's background service kept 25 MB of finished
    /// checks' records from November after its update: they went only at its
    /// next check. Each process now removes its own at start, dismissed ones too.</summary>
    [Fact]
    public async Task Old_finished_check_records_go_at_start_dismissed_ones_too()
    {
        using var scratch = new TempWorkspace();
        var root = TestRestoreService.RootFolder;
        Directory.CreateDirectory(root);
        string Write(TestRestoreJournal journal)
        {
            var path = Path.Combine(root, journal.Id + ".json");
            File.WriteAllText(path, JsonSerializer.Serialize(journal));
            File.SetLastWriteTimeUtc(path, journal.EndedUtc ?? journal.StartedUtc);
            return path;
        }
        var monthAgo = DateTime.UtcNow.AddDays(-30);
        var dismissed = Write(new TestRestoreJournal { State = "completed", StartedUtc = monthAgo, EndedUtc = monthAgo, Dismissed = true });
        var cancelled = Write(new TestRestoreJournal { State = "cancelled", StartedUtc = monthAgo, EndedUtc = monthAgo });
        var running = Write(new TestRestoreJournal { State = "running", StartedUtc = monthAgo });

        await TestRestoreService.PruneFinishedInBackground();

        Assert.False(File.Exists(dismissed));
        Assert.False(File.Exists(cancelled));
        Assert.True(File.Exists(running));
    }

    [AvaloniaTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Starting_while_ownership_is_locked_waits_without_writing_and_can_be_stopped(bool cancel)
    {
        if (!OperatingSystem.IsWindows()) return;
        using var scratch = new TempWorkspace();
        if (!ServiceLocator.Initialized) ServiceLocator.InitializeCore();
        var config = new ConfigStore(); config.Load();
        var backup = new Backup { Name = "Ownership wait" };
        var root = TestRestoreService.RootFolder;
        Directory.CreateDirectory(root);
        var lockPath = Path.Combine(root, TestRestoreContext.Hash(backup.Id) + ".lock");
        using var held = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        var service = new TestRestoreService(config, ServiceLocator.Verifier);
        var session = service.Start(backup, new());
        try
        {
            Assert.Same(session, service.Start(backup, new()));
            await Task.Delay(6500, TestContext.Current.CancellationToken);
            Assert.False(session.Completion.IsCompleted);
            Assert.True(service.IsRunning(backup.Id));
            Assert.Empty(Directory.GetFiles(root, "*.json"));
            var notice = Assert.Single(FileAccessRetry.Snapshot(), n => n.Path == lockPath);
            Assert.Equal("Waiting to start the restore check", notice.Title);
            if (cancel) notice.StopCommand.Execute(null); else held.Dispose();
            await session.Completion.WaitAsync(TimeSpan.FromSeconds(15), TestContext.Current.CancellationToken);
            // Read at once, as a scheduled check does on its own thread: a
            // stop reads as stopped before the UI's queue has run.
            if (cancel) Assert.Equal(RestoreTerminalStatus.Cancelled, session.Status);
            Dispatcher.UIThread.RunJobs();
            Assert.False(service.IsRunning(backup.Id));
            Assert.DoesNotContain(FileAccessRetry.Snapshot(), n => n.Path == lockPath);
            if (cancel)
            {
                Assert.Equal(RestoreTerminalStatus.Cancelled, session.Status);
                Assert.Empty(Directory.GetFiles(root, "*.json"));
            }
            else Assert.NotEmpty(Directory.GetFiles(root, "*.json"));
        }
        finally
        {
            held.Dispose(); session.Cancel();
            await session.Completion.WaitAsync(TimeSpan.FromSeconds(15));
            await ServiceLocator.ActiveRestores.DismissAsync(session);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Atomic_progress_save_waits_for_unlock_or_cancellation_and_preserves_the_old_record(bool persistent)
    {
        if (!OperatingSystem.IsWindows()) return;
        using var scratch = new TempWorkspace();
        var path = Path.Combine(scratch.Root, "progress.json");
        TestRestoreContext.WriteAtomic(path, new { Summary = "Previous confirmed result" });
        var previous = File.ReadAllBytes(path);
        using var held = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        using var stop = new CancellationTokenSource();
        var save = Task.Run(() => TestRestoreContext.WriteAtomic(path, new { Summary = "New confirmed result" }, stop.Token));
        await Task.Delay(200, TestContext.Current.CancellationToken);
        Assert.False(save.IsCompleted, "A held replacement lock must not be treated as a completed save.");
        Assert.Equal(previous, File.ReadAllBytes(path));
        if (persistent)
        {
            stop.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => save.WaitAsync(TimeSpan.FromSeconds(6)));
            Assert.Equal(previous, File.ReadAllBytes(path));
            Assert.Empty(Directory.GetFiles(scratch.Root, "*.tmp"));
        }
        else
        {
            held.Dispose();
            await save.WaitAsync(TimeSpan.FromSeconds(6));
            Assert.Equal("New confirmed result", JsonDocument.Parse(File.ReadAllText(path)).RootElement.GetProperty("Summary").GetString());
            Assert.Empty(Directory.GetFiles(scratch.Root, "*.tmp"));
        }
    }

    [Fact]
    public void Sampling_prioritizes_never_checked_then_oldest_and_respects_byte_target()
    {
        var files = Enumerable.Range(0, 100).Select(i => new RevisionFile($"folder-{i % 7}/file-{i}", 100, DateTime.UnixEpoch)).ToArray();
        DateTime Checked(RevisionFile f) => f.Path.EndsWith("file-99") ? DateTime.MinValue : DateTime.UnixEpoch.AddDays(int.Parse(f.Path.Split('-').Last()));
        var picked = TestRestoreContext.SelectSample(files, 5, long.MaxValue, Checked);
        Assert.Equal(5, picked.Count);
        Assert.Equal(files[99], picked[0]);
        Assert.Equal(files.Take(4), picked.Skip(1));
        Assert.DoesNotContain(files[5], picked);
        Assert.Single(TestRestoreContext.SelectSample(files, 50, 150, Checked)); // A second 100-byte file would pass 150.
    }

    /// <summary>U179 (10 November 2026): local_d's test restore with a 1 GB
    /// limit picked a 1.85 GB file and took 11 minutes. The limit now holds:
    /// a file larger than what is left of it is passed over for a smaller one.</summary>
    [Fact]
    public void The_size_limit_is_never_exceeded_and_an_oversized_file_is_passed_over()
    {
        const long GiB = 1024L * 1024 * 1024;
        var big = new RevisionFile("video.mkv", 1_986_422_374, DateTime.UnixEpoch); // 1.85 GB, never tested
        var small = Enumerable.Range(0, 400).Select(i => new RevisionFile("doc-" + i, 10_000_000, DateTime.UnixEpoch)).ToArray();
        var files = small.Append(big).ToArray();
        DateTime Checked(RevisionFile f) => f == big ? DateTime.MinValue : DateTime.UnixEpoch; // The big file comes first in the rotation.
        var picked = TestRestoreContext.SelectSample(files, 50, GiB, Checked);
        Assert.DoesNotContain(big, picked);
        Assert.True(picked.Sum(f => f.SizeBytes) <= GiB);
        Assert.Equal(107, picked.Count); // 107 x 10 MB fills the limit; the 108th would pass it.
        // The same files without a limit: the big one comes first.
        Assert.Equal(big, TestRestoreContext.SelectSample(files, 50, long.MaxValue, Checked)[0]);
    }

    [Fact]
    public void When_every_file_is_larger_than_the_limit_none_is_picked_and_the_reason_says_so()
    {
        var huge = new RevisionFile("large", 5_000_000_000, DateTime.UnixEpoch);
        Assert.Empty(TestRestoreContext.SelectSample(new[] { huge }, 1, 100, _ => DateTime.MinValue));
        Assert.Contains("larger than the restore check's limit", TestRestoreContext.NothingFits(1024L * 1024 * 1024));
        Assert.Contains("1 GiB", TestRestoreContext.NothingFits(1024L * 1024 * 1024));
        var empty = Enumerable.Range(0, 100).Select(i => new RevisionFile("empty-" + i, 0, DateTime.UnixEpoch)).ToArray();
        Assert.Equal(5, TestRestoreContext.SelectSample(empty, 5, 100, _ => DateTime.MinValue).Count);
        Assert.Empty(TestRestoreContext.SelectSample(Array.Empty<RevisionFile>(), 1, 100, _ => DateTime.MinValue));
    }

    [Fact]
    public void The_rotation_skips_a_file_too_big_for_what_is_left_but_keeps_its_place()
    {
        // Never-tested first, then tested longest ago: a 60-byte file does not
        // fit after 50 of a 100-byte limit, so the next smaller one is taken.
        var a = new RevisionFile("a", 50, DateTime.UnixEpoch);
        var b = new RevisionFile("b", 60, DateTime.UnixEpoch);
        var c = new RevisionFile("c", 40, DateTime.UnixEpoch);
        var order = new System.Collections.Generic.Dictionary<RevisionFile, DateTime> { [a] = DateTime.MinValue, [b] = DateTime.UnixEpoch, [c] = DateTime.UnixEpoch.AddDays(1) };
        Assert.Equal(new[] { a, c }, TestRestoreContext.SelectSample(new[] { c, b, a }, 100, 100, f => order[f]));
    }

    [Fact]
    public void Changed_file_metadata_gets_a_new_sampling_identity()
    {
        var file = new RevisionFile("same-name", 100, DateTime.UnixEpoch);
        Assert.NotEqual(TestRestoreContext.FileKey("cell", file), TestRestoreContext.FileKey("cell", file with { SizeBytes = 101 }));
        Assert.NotEqual(TestRestoreContext.FileKey("cell", file), TestRestoreContext.FileKey("cell", file with { ModifiedUtc = DateTime.UnixEpoch.AddDays(1) }));
        Assert.NotEqual(TestRestoreContext.FileKey("cell", file), TestRestoreContext.FileKey("other-destination", file));
    }

    [Fact]
    public void Batches_limit_both_file_count_and_temporary_bytes()
    {
        var files = Enumerable.Range(0, 40_000).Select(i => new RevisionFile("file-" + i, 1, DateTime.UnixEpoch)).ToArray();
        Assert.Equal(new[] { 16384, 16384, 7232 }, BackupVerifier.VerificationBatches(files).Select(b => b.Length));
        // The server's check of 16 December 2026 (U408): 78,583 small files,
        // 7.2 GB, took 22 restic runs; now 5.
        var small = Enumerable.Range(0, 78_583).Select(i => new RevisionFile("small-" + i, 7_163L * 1048576 / 78_583, DateTime.UnixEpoch)).ToArray();
        Assert.InRange(BackupVerifier.VerificationBatches(small, 1L << 30).Count(), 7, 9);
        Assert.Equal(5, BackupVerifier.VerificationBatches(small).Count()); // 16,384 files each
        var large = new[] { new RevisionFile("a", 200_000_000, DateTime.UnixEpoch), new RevisionFile("b", 200_000_000, DateTime.UnixEpoch), new RevisionFile("c", 1_000_000_000, DateTime.UnixEpoch) };
        Assert.Equal(new[] { 3 }, BackupVerifier.VerificationBatches(large).Select(b => b.Length));
        Assert.Equal(new[] { 2, 1 }, BackupVerifier.VerificationBatches(large, 1L << 30).Select(b => b.Length));
        // Less free space, smaller batches (U373): each fits three copies with room to spare.
        Assert.Equal(new[] { 1, 1, 1 }, BackupVerifier.VerificationBatches(large, BackupVerifier.BatchBytesFor(2L << 30)).Select(b => b.Length));
        Assert.Equal(BackupVerifier.MaxBatchBytes, BackupVerifier.BatchBytesFor(100L << 30));
        Assert.Equal(64L << 20, BackupVerifier.BatchBytesFor(0));
        Assert.InRange(BackupVerifier.BatchBytesFor(2L << 30) * 3 + (64L << 20), 0, 2L << 30);
    }

    [Fact]
    public void Journal_round_trip_keeps_exact_snapshot_sample_and_completed_file_results()
    {
        using var scratch = new TempWorkspace("verify-journal");
        var path = Path.Combine(scratch.Sub("records"), "saved.json");
        var journal = new TestRestoreJournal { BackupId = "backup", Cells = { new TestRestoreCell { Key = "source-and-destination", Snapshot = new RevisionSummary(4, DateTime.UnixEpoch, 2, 12) { SnapshotId = "immutable-old-snapshot",
                NotReadSource = new NotReadItemsSource(_ => Task.FromResult<System.Collections.Generic.IReadOnlyList<string>>(["locked.db"])) },
            Files = { new RevisionFile("one", 6, DateTime.UnixEpoch), new RevisionFile("two", 6, DateTime.UnixEpoch) },
            Results = { new FileVerifyResult("one", 6, 6, FileVerifyStatus.OK, null) } } } };
        TestRestoreContext.WriteSides(path, journal);
        TestRestoreContext.WriteAtomic(path, journal);
        var saved = TestRestoreJournal.Load(path);
        Assert.Equal("running", saved.State);
        Assert.Equal("immutable-old-snapshot", saved.Cells.Single().Snapshot.SnapshotId);
        Assert.Equal(2, saved.Cells.Single().Files.Count);
        Assert.Equal("one", Assert.Single(saved.Cells.Single().Results).Path);
        Assert.False(saved.Cells.Single().Complete);
        // A revision whose unread items are read from a file when asked (U421):
        // the way to read them is not saved, and the record still reads (it
        // could not without this: E49 on GitHub's Windows).
        Assert.Null(saved.Cells.Single().Snapshot.NotReadSource);
        // U425: the record holds neither list; they are beside it.
        var text = File.ReadAllText(path);
        Assert.DoesNotContain("\"Files\"", text); Assert.DoesNotContain("\"Results\"", text);
        Assert.True(File.Exists(Path.Combine(Path.GetDirectoryName(path)!, TestRestoreJournal.FilesFileName(journal.Id, 0))));
    }

    /// <summary>U425: a check's record was rewritten whole, its file list and
    /// results included, after every batch, and kept in Backspace.config, which
    /// Dropbox syncs. The list is now written once beside it and each batch
    /// only adds its results; a record saved by an earlier version still reads.</summary>
    [Fact]
    public void A_record_saved_by_an_earlier_version_reads_and_moves_its_lists_beside_it()
    {
        using var scratch = new TempWorkspace("verify-journal");
        var root = scratch.Sub("records");
        var id = Guid.NewGuid().ToString("N");
        var path = Path.Combine(root, id + ".json");
        // As 1.23.0 saved it: the lists inside the record.
        File.WriteAllText(path, "{\"Id\":\"" + id + "\",\"BackupId\":\"b\",\"State\":\"running\",\"Cells\":[{\"Key\":\"k\"," +
            "\"Snapshot\":{\"Number\":4,\"CreatedUtc\":\"2026-12-01T00:00:00Z\",\"FileCount\":2,\"TotalBytes\":12,\"SnapshotId\":\"s\"}," +
            "\"Files\":[{\"Path\":\"one\",\"SizeBytes\":6,\"ModifiedUtc\":\"2026-12-01T00:00:00Z\"},{\"Path\":\"two\",\"SizeBytes\":6,\"ModifiedUtc\":\"2026-12-01T00:00:00Z\"}]," +
            "\"Results\":[{\"Path\":\"one\",\"ExpectedBytes\":6,\"ActualBytes\":6,\"Status\":0,\"Detail\":null}],\"Complete\":false}]}");
        var old = TestRestoreJournal.Load(path);
        var cell = old.Cells.Single();
        Assert.Equal(new[] { "one", "two" }, cell.Files.Select(f => f.Path));
        Assert.Equal("one", Assert.Single(cell.Results).Path);
        Assert.Null(cell.FilesFile);

        TestRestoreContext.WriteSides(path, old);
        TestRestoreContext.WriteAtomic(path, old);
        Assert.DoesNotContain("\"Files\"", File.ReadAllText(path));
        var again = TestRestoreJournal.Load(path).Cells.Single();
        Assert.Equal(new[] { "one", "two" }, again.Files.Select(f => f.Path));
        Assert.Equal("one", Assert.Single(again.Results).Path);

        // Results added a batch at a time: a later line for a file wins, and
        // a last line cut short (the computer went off mid-write) is left out.
        var results = Path.Combine(root, again.ResultsFile!);
        File.AppendAllText(results, JsonSerializer.Serialize(new FileVerifyResult("one", 6, 0, FileVerifyStatus.BytesMismatch, "changed")) + "\n"
            + JsonSerializer.Serialize(new FileVerifyResult("two", 6, 6, FileVerifyStatus.OK, null)) + "\n{\"Path\":\"thr");
        var read = TestRestoreJournal.Load(path).Cells.Single().Results;
        Assert.Equal(new[] { "one", "two" }, read.Select(r => r.Path));
        Assert.Equal(FileVerifyStatus.BytesMismatch, read[0].Status);

        TestRestoreJournal.Delete(path);
        Assert.Empty(Directory.GetFiles(root));
    }

    /// <summary>U425: the records and the sampling history move out of
    /// Backspace.config into this computer's working folder, once.</summary>
    [Fact]
    public void Records_kept_in_the_settings_folder_by_an_earlier_version_move_to_the_working_folder()
    {
        using var scratch = new TempWorkspace();
        var old = Path.Combine(scratch.ConfigRoot, "test-restores");
        Directory.CreateDirectory(old);
        var journal = new TestRestoreJournal { BackupId = "b" };
        File.WriteAllText(Path.Combine(old, journal.Id + ".json"), JsonSerializer.Serialize(journal));
        var history = "history-" + new string('b', 64) + ".json";
        File.WriteAllText(Path.Combine(old, history), "{}");
        File.WriteAllText(Path.Combine(old, new string('b', 64) + ".lock"), "");

        var root = TestRestoreService.RootFolder;

        Assert.StartsWith(EngineWorkPaths.Root, root);
        Assert.False(Directory.Exists(old));
        Assert.True(File.Exists(Path.Combine(root, journal.Id + ".json")));
        Assert.Equal("{}", File.ReadAllText(Path.Combine(root, history)));
        Assert.False(File.Exists(Path.Combine(root, new string('b', 64) + ".lock")));
    }

    [Fact]
    public void Lists_left_without_their_record_go_after_a_week()
    {
        using var scratch = new TempWorkspace();
        var root = scratch.Sub("test-restores");
        var kept = new TestRestoreJournal { State = "running" };
        File.WriteAllText(Path.Combine(root, kept.Id + ".json"), JsonSerializer.Serialize(kept));
        string Side(string name, int daysAgo)
        {
            var path = Path.Combine(root, name);
            File.WriteAllText(path, "[]");
            File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddDays(-daysAgo));
            return path;
        }
        var orphan = Guid.NewGuid().ToString("N");
        var oldOrphanFiles = Side(TestRestoreJournal.FilesFileName(orphan, 0), 30);
        var oldOrphanResults = Side(TestRestoreJournal.ResultsFileName(orphan, 0), 30);
        var recentOrphan = Side(TestRestoreJournal.FilesFileName(Guid.NewGuid().ToString("N"), 0), 1);
        var ownedOld = Side(TestRestoreJournal.FilesFileName(kept.Id, 0), 30);

        TestRestoreService.PruneFinishedJournals(root);

        Assert.False(File.Exists(oldOrphanFiles)); Assert.False(File.Exists(oldOrphanResults));
        Assert.True(File.Exists(recentOrphan)); Assert.True(File.Exists(ownedOld));
    }

    [Theory]
    [InlineData(0)] [InlineData(-1)] [InlineData(101)] [InlineData(double.NaN)]
    public void Invalid_sample_percentages_cannot_start(double percent) => Assert.Throws<ArgumentException>(() => new TestRestoreOptions(SamplePercent: percent).Validate());

    [Theory]
    [InlineData(RestoreCheckState.Cancelled, RestoreCheckState.Completed)]
    [InlineData(RestoreCheckState.Completed, RestoreCheckState.Cancelled)]
    [InlineData(RestoreCheckState.Completed, RestoreCheckState.Failed)]
    [InlineData(RestoreCheckState.Failed, RestoreCheckState.Completed)]
    [InlineData(RestoreCheckState.Cancelled, RestoreCheckState.Failed)]
    public void The_first_durable_terminal_result_wins(RestoreCheckState first, RestoreCheckState later)
    {
        using var scratch = new TempWorkspace();
        var path = Path.Combine(scratch.Root, "record.json");
        var journal = new TestRestoreJournal();
        var context = new TestRestoreContext(journal, path, Session(), Path.Combine(scratch.Root, "history.json"));
        context.Save();
        Assert.True(context.Finish(first, "First result"));
        Assert.False(context.Finish(later, "Must not replace the first result"));
        var saved = JsonSerializer.Deserialize<TestRestoreJournal>(File.ReadAllText(path))!;
        Assert.Equal(RestoreCheckStates.Name(first), saved.State);
        Assert.Equal("First result", saved.Summary);
    }

    /// <summary>U438: the history of what was checked when (60 MB for 600,000
    /// files) was written again with every batch. It is saved at intervals, at
    /// the end of a destination and when the check stops, never lost.</summary>
    [Fact]
    public void What_was_checked_when_is_saved_at_the_end_and_when_the_check_stops()
    {
        using var scratch = new TempWorkspace();
        var history = Path.Combine(scratch.Root, "history.json");
        RevisionFile File1(string name) => new(name, 5, new DateTime(2026, 12, 22, 8, 0, 0, DateTimeKind.Utc));
        FileVerifyResult Ok(string name) => new(name, 5, 5, FileVerifyStatus.OK, null);
        int Saved() => File.Exists(history) ? JsonSerializer.Deserialize<Dictionary<string, DateTime>>(File.ReadAllText(history))!.Count : 0;

        TestRestoreCell Cell() => new() { Key = "k", Files = new() { File1("a"), File1("b"), File1("c") } };
        var stopped = new TestRestoreJournal { Cells = { Cell() } };
        var context = new TestRestoreContext(stopped, Path.Combine(scratch.Root, stopped.Id + ".json"), Session(), history);
        context.Checkpoint(stopped.Cells[0], new() { Ok("a") });
        Assert.Equal(0, Saved());
        Assert.True(context.Finish(RestoreCheckState.Cancelled, "Stopped"));
        Assert.Equal(1, Saved());

        // Continued after a restart: what its first part confirmed counts too.
        File.Delete(history);
        var resumed = new TestRestoreJournal { Cells = { Cell() } };
        resumed.Cells[0].Results = new() { Ok("a") };
        context = new TestRestoreContext(resumed, Path.Combine(scratch.Root, resumed.Id + ".json"), Session(), history);
        context.Checkpoint(resumed.Cells[0], new() { Ok("a"), Ok("b") });
        Assert.Equal(0, Saved());
        context.Checkpoint(resumed.Cells[0], new() { Ok("a"), Ok("b"), new("c", 5, 4, FileVerifyStatus.SizeMismatch, null) }, complete: true);
        Assert.Equal(2, Saved()); // not c, which failed
    }

    /// <summary>U463: two batches of a check can each report a problem of
    /// their own, under one name: the check then stopped on its own record.</summary>
    [Fact]
    public void Two_batches_with_a_problem_of_their_own_are_both_recorded()
    {
        using var scratch = new TempWorkspace();
        var journal = new TestRestoreJournal { Cells = { new TestRestoreCell { Key = "k", Files = [] } } };
        var context = new TestRestoreContext(journal, Path.Combine(scratch.Root, journal.Id + ".json"), Session(), Path.Combine(scratch.Root, "history.json"));
        FileVerifyResult Problem(string detail) => new(BackupVerifier.OperationRow, 0, 0, FileVerifyStatus.RestoreFailed, detail);
        context.Checkpoint(journal.Cells[0], [Problem("first")]);
        context.Checkpoint(journal.Cells[0], [Problem("first"), Problem("second")]);
        context.Checkpoint(journal.Cells[0], [Problem("first"), Problem("second"), new("a", 1, 1, FileVerifyStatus.OK, null)], complete: true);
        Assert.Equal(3, journal.Cells[0].Results.Count);
    }

    /// <summary>U463: the list of which files were checked when only picks a
    /// sample; damaged, it made every restore check of that backup fail.</summary>
    [Theory]
    [InlineData("")]
    [InlineData("{ \"a\": ")]
    public void A_damaged_list_of_checked_files_is_started_afresh(string contents)
    {
        using var scratch = new TempWorkspace();
        var history = Path.Combine(scratch.Root, "history.json");
        File.WriteAllText(history, contents);
        var file = new RevisionFile("a", 5, new DateTime(2026, 12, 22, 8, 0, 0, DateTimeKind.Utc));
        var journal = new TestRestoreJournal { Cells = { new TestRestoreCell { Key = "k", Files = [file] } } };
        var context = new TestRestoreContext(journal, Path.Combine(scratch.Root, journal.Id + ".json"), Session(), history);
        context.Checkpoint(journal.Cells[0], [new("a", 5, 5, FileVerifyStatus.OK, null)], complete: true);
        Assert.Single(JsonSerializer.Deserialize<Dictionary<string, DateTime>>(File.ReadAllText(history))!);
    }

    /// <summary>U438: on macOS and Linux the free space asked for was that of /,
    /// whatever partition the folder is on.</summary>
    [Fact]
    public void Free_space_is_that_of_the_folder_s_own_partition()
    {
        using var scratch = new TempWorkspace();
        Assert.InRange(BackupVerifier.FreeBytes(scratch.Root), 1, new DriveInfo(Path.GetPathRoot(scratch.Root)!).TotalSize);
        if (OperatingSystem.IsLinux() && Directory.Exists("/dev/shm"))
        {
            var shared = new DriveInfo("/dev/shm");
            Assert.InRange(BackupVerifier.FreeBytes("/dev/shm"), 0, shared.TotalSize);
            Assert.NotEqual(new DriveInfo("/").TotalSize, shared.TotalSize); // another file system
        }
    }

    [Fact]
    public void Failed_persistence_does_not_claim_a_stop_or_dismissal_was_saved()
    {
        using var scratch = new TempWorkspace();
        var path = scratch.Sub("directory-instead-of-journal");
        var journal = new TestRestoreJournal();
        var context = new TestRestoreContext(journal, path, Session(), Path.Combine(scratch.Root, "history.json"));
        Assert.True(Record.Exception(() => context.Finish(RestoreCheckState.Cancelled, "Stopped")) is IOException or UnauthorizedAccessException);
        Assert.Equal("running", journal.State);
        Assert.Null(journal.EndedUtc);
        Assert.True(Record.Exception(() => context.Dismiss()) is IOException or UnauthorizedAccessException);
        Assert.False(journal.Dismissed);
    }

    [AvaloniaFact]
    public async Task Changed_destinations_and_corrupt_progress_are_preserved_and_reported_without_resume()
    {
        using var scratch = new TempWorkspace();
        if (!ServiceLocator.Initialized) ServiceLocator.InitializeCore();
        var config = new ConfigStore();
        config.Load();
        var destination = new Destination { PathOrSubpath = scratch.Sub("repository-one") };
        var backup = new Backup { Name = "Recovery protection", SourcePaths = { scratch.Sub("source") },
            Targets = { new BackupTarget { DestinationId = destination.Id } } };
        config.Update(c => { c.Destinations.Add(destination); c.Backups.Add(backup); });
        var journal = new TestRestoreJournal { BackupId = backup.Id, BackupName = backup.Name,
            RouteFingerprint = TestRestoreContext.Fingerprint(backup, config) };
        var root = TestRestoreService.RootFolder;
        var path = Path.Combine(root, journal.Id + ".json");
        TestRestoreContext.WriteAtomic(path, journal);
        var broken = Path.Combine(root, Guid.NewGuid().ToString("N") + ".json");
        File.WriteAllText(broken, "{unfinished progress");
        config.Update(c => c.Destinations.Single().PathOrSubpath = scratch.Sub("repository-two"));
        var before = ServiceLocator.ActiveRestores.Sessions.ToArray();
        try
        {
            var service = new TestRestoreService(config, ServiceLocator.Verifier);
            await service.ResumeInterruptedAsync(); Dispatcher.UIThread.RunJobs();
            // U205: test restores aren't listed in Restores; the backup's
            // Activity says why this one could not resume, once.
            Assert.Empty(ServiceLocator.ActiveRestores.Sessions.Except(before));
            var said = ServiceLocator.Logs.LoadHistoryByBackupId(backup.Id).Where(r => r.Id == journal.Id).ToArray();
            Assert.Single(said);
            Assert.Equal(BackupRunStatus.Failed, said[0].Status);
            Assert.Contains("settings changed", said[0].Summary);
            Assert.False(service.IsRunning(backup.Id));
            Assert.Equal("{unfinished progress", File.ReadAllText(broken));
            Assert.Equal("failed", JsonSerializer.Deserialize<TestRestoreJournal>(File.ReadAllText(path))!.State);
            await new TestRestoreService(config, ServiceLocator.Verifier).ResumeInterruptedAsync(); Dispatcher.UIThread.RunJobs();
            Assert.Single(ServiceLocator.Logs.LoadHistoryByBackupId(backup.Id), r => r.Id == journal.Id);
            Assert.Empty(ServiceLocator.ActiveRestores.Sessions.Except(before));
        }
        finally
        {
            foreach (var session in ServiceLocator.ActiveRestores.Sessions.Except(before).ToArray())
                await ServiceLocator.ActiveRestores.DismissAsync(session);
        }
    }

    /// <summary>U463: a check cut short by a power loss while a drive was away
    /// checked the other one only. It was refused as "settings changed", with
    /// the backup's health in red.</summary>
    [AvaloniaTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_check_of_one_destination_of_two_goes_on_after_a_power_loss(bool sameSettings)
    {
        using var scratch = new TempWorkspace();
        if (!ServiceLocator.Initialized) ServiceLocator.InitializeCore();
        var config = new ConfigStore();
        config.Load();
        Destination[] drives = [new() { PathOrSubpath = scratch.Sub("one") }, new() { PathOrSubpath = scratch.Sub("two") }];
        var backup = new Backup { Name = "One of two", SourcePaths = { scratch.Sub("source") },
            Targets = { new BackupTarget { DestinationId = drives[0].Id }, new BackupTarget { DestinationId = drives[1].Id } } };
        config.Update(c => { c.Destinations.AddRange(drives); c.Backups.Add(backup); });
        var keys = new[] { Backup.TargetKey(backup.Targets[0].DestinationId, backup.Targets[0].StorageName) };
        var journal = new TestRestoreJournal { BackupId = backup.Id, BackupName = backup.Name, TargetKeys = keys,
            RouteFingerprint = TestRestoreContext.Fingerprint(ScheduledRuns.ForTargets(backup, keys), config) };
        var path = Path.Combine(TestRestoreService.RootFolder, journal.Id + ".json");
        TestRestoreContext.WriteAtomic(path, journal);
        if (!sameSettings) config.Update(c => c.Destinations.Single(d => d.Id == drives[0].Id).PathOrSubpath = scratch.Sub("elsewhere"));
        var before = ServiceLocator.ActiveRestores.Sessions.ToArray();
        try
        {
            var service = new TestRestoreService(config, ServiceLocator.Verifier);
            await service.ResumeInterruptedAsync();
            for (var n = 0; n < 500 && service.IsRunning(backup.Id); n++) { Dispatcher.UIThread.RunJobs(); await Task.Delay(20); }
            Assert.False(service.IsRunning(backup.Id));
            Assert.Equal(!sameSettings, TestRestoreJournal.Load(path).Summary.Contains("settings changed"));
        }
        finally
        {
            foreach (var session in ServiceLocator.ActiveRestores.Sessions.Except(before).ToArray()) await ServiceLocator.ActiveRestores.DismissAsync(session);
            if (File.Exists(path)) File.Delete(path);
        }
    }

    /// <summary>U463: opened while the macOS or Linux background service runs
    /// a restore check, the window waited for hours to take it over.</summary>
    [AvaloniaFact]
    public async Task A_check_another_process_runs_is_left_to_it()
    {
        using var scratch = new TempWorkspace();
        if (!ServiceLocator.Initialized) ServiceLocator.InitializeCore();
        var config = new ConfigStore();
        config.Load();
        var destination = new Destination { PathOrSubpath = scratch.Sub("repository") };
        var backup = new Backup { Name = "Checked by the service", SourcePaths = { scratch.Sub("source") },
            Targets = { new BackupTarget { DestinationId = destination.Id } } };
        config.Update(c => { c.Destinations.Add(destination); c.Backups.Add(backup); });
        var journal = new TestRestoreJournal { BackupId = backup.Id, BackupName = backup.Name,
            RouteFingerprint = TestRestoreContext.Fingerprint(backup, config) };
        var path = Path.Combine(TestRestoreService.RootFolder, journal.Id + ".json");
        TestRestoreContext.WriteAtomic(path, journal);
        var saved = File.ReadAllText(path);
        var before = ServiceLocator.ActiveRestores.Sessions.ToArray();
        try
        {
            using (new FileStream(Path.Combine(TestRestoreService.RootFolder, TestRestoreContext.Hash(backup.Id) + ".lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
            {
                var service = new TestRestoreService(config, ServiceLocator.Verifier);
                await service.ResumeInterruptedAsync(); Dispatcher.UIThread.RunJobs();
                Assert.False(service.IsRunning(backup.Id));
                Assert.Empty(ServiceLocator.ActiveRestores.Sessions.Except(before));
                Assert.Equal(saved, File.ReadAllText(path));
            }
        }
        finally { File.Delete(path); }
    }

    private static ActiveRestoreSession Session() => new()
    {
        Id = "test", BackupId = "backup", BackupName = "Test", DestinationName = "Test", TargetPath = "temporary",
    };
}
