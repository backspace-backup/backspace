using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using Backspace.Models;
using Backspace.Services;
using Backspace.Tests.TestHelpers;
using Backspace.ViewModels;
using Xunit;

namespace Backspace.Tests.Services;

/// <summary>U297-U299 (owner, 2 December 2026): "What this backup added"
/// listed files backed up for weeks (the previous backup had missed them);
/// its sizes didn't say what was uploaded; a backup with no changed file
/// said "293 B added".</summary>
public sealed class RunChangesAfterIncompleteTests
{
    private static readonly DateTime When = new(2026, 11, 1, 0, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void A_file_the_previous_backup_missed_is_not_new()
    {
        var older = new[] { new RevisionFile("Videos/talk.mp4", 230_000_000, When), new RevisionFile("notes.txt", 10, When) };
        var before = new[] { new RevisionFile("notes.txt", 10, When) }; // the shadow copy went before Videos was read
        var after = new[] { new RevisionFile("Videos/talk.mp4", 230_000_000, When), new RevisionFile("notes.txt", 10, When),
            new RevisionFile("new.docx", 5, When), new RevisionFile("Videos/edited.mp4", 7, When.AddDays(1)) };
        // Compared with the incomplete backup only: the video is "new".
        Assert.Contains(RunChanges.Compare(before, after), f => f.Path == "Videos/talk.mp4" && f.IsNew);
        // With the one before it: only what really is new.
        var changes = RunChanges.Compare(before, after, older);
        Assert.DoesNotContain(changes, f => f.Path == "Videos/talk.mp4");
        Assert.Contains(changes, f => f.Path == "new.docx" && f.IsNew);
        Assert.Contains(changes, f => f.Path == "Videos/edited.mp4" && f.IsNew);
        Assert.Equal(2, changes.Count);
    }

    /// <summary>A plan's revisions, newest first, and their files; counts the lists read.</summary>
    public class ListsEngine : DispatchProxy
    {
        internal List<(RevisionSummary Revision, string[] Files)> Revisions = [];
        internal List<int> Read = [];
        protected override object? Invoke(MethodInfo? method, object?[]? args)
        {
            if (method!.Name == nameof(IBackupEngine.ListSnapshotsAsync))
                return Task.FromResult<IReadOnlyList<RevisionSummary>>(Revisions.Select(r => r.Revision).ToList());
            if (method.Name != nameof(IBackupEngine.ListSnapshotFilesAsync)) throw new InvalidOperationException(method.Name);
            var number = (int)args![4]!;
            Read.Add(number);
            return Task.FromResult<IReadOnlyList<RevisionFile>>(Revisions.Single(r => r.Revision.Number == number).Files.Select(f => new RevisionFile(f, 10, When)).ToList());
        }
    }

    /// <summary>U463: a backup that never can read one folder, so that every
    /// one is incomplete, had every earlier file list read and kept.</summary>
    [Fact]
    public async Task Earlier_lists_are_read_only_while_a_file_may_have_been_missed()
    {
        RevisionSummary Revision(int number, bool names, params string[] notRead) => new(number, When.AddDays(number), 0, 0)
            { SnapshotId = new string((char)('a' + number), 64), NotRead = notRead.Length, NotReadItems = notRead, NamesNotRead = names };
        async Task<(string[] New, int[] Read)> Added(bool names, params (string[] NotRead, string[] Files)[] oldestFirst)
        {
            var engine = DispatchProxy.Create<IBackupEngine, ListsEngine>();
            var lists = (ListsEngine)engine;
            lists.Revisions = oldestFirst.Select((r, i) => (Revision(i + 1, names, r.NotRead), r.Files)).Reverse().ToList();
            var backup = new Backup { Name = "Changes", SourcePaths = { "/data" } };
            var latest = lists.Revisions[0].Revision;
            var result = await RunChanges.LoadAsync(engine, backup, "/data", new Destination(), "default", latest.SnapshotId!, null, TestContext.Current.CancellationToken,
                lists.Revisions.Select(r => r.Revision.SnapshotId!).ToArray());
            return (result!.Files.Where(f => f.IsNew).Select(f => f.Path).ToArray(), lists.Read.ToArray());
        }
        string[] locked = ["/Private"];
        // One folder never readable, one file really new: two lists, whatever the number of backups.
        var (added, read) = await Added(true, (locked, ["a.txt"]), (locked, ["a.txt"]), (locked, ["a.txt"]), (locked, ["a.txt", "new.txt"]));
        Assert.Equal(new[] { "new.txt" }, added);
        Assert.Equal(new[] { 4, 3 }, read);
        // Missed twice, inside a folder that couldn't be read: found where it was, and no further back.
        (added, read) = await Added(true, (locked, ["a.txt"]), (locked, ["a.txt", "Docs/b.txt"]), (["/Docs"], ["a.txt"]), (["/Docs/b.txt"], ["a.txt"]), (locked, ["a.txt", "Docs/b.txt", "Docs2/c.txt"]));
        Assert.Equal(new[] { "Docs2/c.txt" }, added);
        Assert.Equal(new[] { 5, 4, 3, 2 }, read);
        // Revisions that don't name what they lack: looked for as before.
        (added, read) = await Added(false, ([], ["a.txt", "b.txt"]), (locked, ["a.txt"]), (locked, ["a.txt"]), (locked, ["a.txt", "b.txt"]));
        Assert.Empty(added);
        Assert.Equal(new[] { 4, 3, 2, 1 }, read);
        // The whole source out of reach.
        (added, _) = await Added(true, ([], ["a.txt"]), (["/"], []), ([], ["a.txt"]));
        Assert.Empty(added);
    }

    [Theory]
    [InlineData("restic 0.19.1-backspace.22", 22)]
    [InlineData("restic 0.19.1-backspace.5 (dirty)", 5)]
    [InlineData("restic 0.19.1", 0)]
    [InlineData(null, 0)]
    public void The_build_that_wrote_a_revision_is_read_from_its_version(string? version, int build)
        => Assert.Equal(build, ResticEngine.BackspaceBuild(version));

    [Fact]
    public void Each_file_named_in_the_log_says_what_it_uploaded()
    {
        using var workspace = new TempWorkspace();
        var log = Path.Combine(workspace.Root, "run.log");
        // The names as each system writes them.
        string Named(string path) => OperatingSystem.IsWindows() ? path.Replace('/', '\\') : path;
        File.WriteAllLines(log, new[]
        {
            "2026-12-02T19:31:00.000Z [file] New · " + Named("C:/Users/me/Videos/talk.mp4") + " · 0 B uploaded",
            "2026-12-02T19:31:01.000Z [file] Changed · " + Named("C:/Users/me/mail.sqlite") + " · 12 MB uploaded",
            @"2026-12-02T19:31:02.000Z [file] New · C:\old-format.txt · 1 KB", // before U298: not an uploaded size
        });
        var uploaded = RunChanges.UploadedByFile(log);
        Assert.Equal("0 B", uploaded["C:/Users/me/Videos/talk.mp4"]);
        // Windows and macOS don't tell capitals apart in names; Linux does.
        Assert.Equal("12 MB", uploaded[OperatingSystem.IsLinux() ? "C:/Users/me/mail.sqlite" : "c:/users/me/mail.sqlite"]);
        Assert.Equal(OperatingSystem.IsLinux(), !uploaded.ContainsKey("c:/users/me/mail.sqlite"));
        Assert.Equal(2, uploaded.Count);
    }

    [Fact]
    public void A_backup_with_no_file_changed_says_so()
    {
        var run = new RunRecord { Kind = RunKind.Backup, Status = BackupRunStatus.Success, FilesNew = 0, FilesModified = 0, BytesUploaded = 293 };
        Assert.Equal("No file changed", BackupHistoryViewModel.Added(run));
        run.FilesNew = 2;
        Assert.Equal("2 new · 0 changed · 293 B added", BackupHistoryViewModel.Added(run));
    }
}

/// <summary>U297: after a backup that could not read every file, the next
/// compares with the latest complete one, with no threshold (owner, 2
/// December 2026: "Don't include any brittle threshold").</summary>
public sealed class ParentAfterIncompleteTests
{
    [Fact]
    public void A_backup_that_missed_files_is_passed_over_until_one_is_complete()
    {
        using var workspace = new TempWorkspace();
        var complete = new string('a', 64); var partial = new string('b', 64); var next = new string('c', 64);
        var t = new DateTime(2026, 12, 1, 6, 0, 0, DateTimeKind.Utc);
        MaintenanceRecords.BackupFinished("plan", t, complete);
        MaintenanceRecords.CompleteBackup("plan", t, complete);
        Assert.Null(MaintenanceRecords.ParentInsteadOfIncomplete("plan")); // the latest is the complete one
        // The owner's 1 December 20:00 backup: the shadow copy gone, files missed.
        MaintenanceRecords.BackupFinished("plan", t.AddHours(14), partial, incomplete: true);
        Assert.Equal(complete, MaintenanceRecords.ParentInsteadOfIncomplete("plan"));
        // The next one is complete: it is the parent again, as usual.
        MaintenanceRecords.BackupFinished("plan", t.AddHours(38), next);
        MaintenanceRecords.CompleteBackup("plan", t.AddHours(38), next);
        Assert.Null(MaintenanceRecords.ParentInsteadOfIncomplete("plan"));
    }
}
