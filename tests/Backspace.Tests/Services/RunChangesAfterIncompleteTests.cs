using System;
using System.IO;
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
