using System;
using System.IO;
using System.Linq;
using System.Text;
using Backspace.Models;
using Backspace.Services;
using Xunit;

namespace Backspace.Tests.Services;

/// <summary>
/// U419 (owner, 18 December 2026): "The completed with warnings email doesn't
/// contain any info about the warnings ... limited so the email can't be huge
/// if there are 1000000 files affected ... not by default, this could be a
/// checkbox in Email setup ... if user ticked box to get details he should
/// get enough details so he doesn't need to open backspace to check if the
/// error can be ignored."
/// </summary>
public sealed class EmailDetailsTests
{
    private const string Unsupported = "it isn't a file or folder restic can save (unsupported file type irregular)";

    /// <summary>Sam's backup of 17 December: 3,972 files in Windows'
    /// container images restic can't save, 26,977 online-only files there
    /// too, and a few files in use.</summary>
    private static RunRecord SamsBackup(string logPath)
    {
        var progress = new ProblemDigest();
        for (var i = 0; i < 3972; i++)
            progress.Add($@"C:\ProgramData\Microsoft\Windows\Containers\BaseImages\{i % 7}\Files\Windows\System32\file{i}.dll", Unsupported);
        for (var i = 0; i < 26977; i++)
            progress.Add($@"C:\ProgramData\Microsoft\Windows\Containers\Layers\{i % 3}\Files\Program Files\app{i}.exe", CloudFileBehavior.SkippedReason);
        progress.Add(@"C:\Users\Sam\AppData\Local\Packages\app\LocalState\db.sqlite", "another program has it open");
        progress.Add(@"C:\Users\Sam\NTUSER.DAT", "another program has it open");
        return new RunRecord { BackupName = "Sam - C", Status = BackupRunStatus.Warning, StartedUtc = DateTime.UtcNow.AddHours(-1), EndedUtc = DateTime.UtcNow,
            Summary = "Backup result: Warning.", Problems = progress.ToGroups(), LogPath = logPath };
    }

    [Fact]
    public void A_warning_email_with_details_names_where_the_files_are_and_why()
    {
        var run = SamsBackup("");
        var backup = new Backup { Name = "Sam - C", SourcePaths = { @"C:\" } };
        var body = BackupOrchestrator.BuildEmailBody(backup, run, details: true);
        // The email itself, for a reviewer to read.
        if (Environment.GetEnvironmentVariable("BACKSPACE_EMAIL_SAMPLE") is { Length: > 0 } sample) File.WriteAllText(sample, body);
        Assert.Contains("30,951 files or folders aren't in this backup:", body);
        Assert.Contains(@"- 26,977 in C:\ProgramData\Microsoft\Windows\Containers\Layers", body);
        Assert.Contains("online-only", body);
        Assert.Contains(@"- 3,972 in C:\ProgramData\Microsoft\Windows\Containers\BaseImages", body);
        Assert.Contains("unsupported file type", body);
        Assert.Contains("another program has it open", body);
        Assert.Contains(@"C:\Users\Sam\NTUSER.DAT", body);
        Assert.Contains("more", body);

        // The negative case: without the box ticked, no file is named.
        var plain = BackupOrchestrator.BuildEmailBody(backup, run, details: false);
        Assert.DoesNotContain("in this backup:", plain);
        Assert.DoesNotContain("Containers", plain);
        // Nor for a backup that went well.
        run.Status = BackupRunStatus.Success;
        Assert.DoesNotContain("in this backup:", BackupOrchestrator.BuildEmailBody(backup, run, details: true));
    }

    [Fact]
    public void A_million_files_in_a_thousand_folders_still_make_a_short_email()
    {
        var digest = new ProblemDigest();
        var reasons = new[] { "access denied", "another program has it open", Unsupported, "The system cannot find the path specified", "reason 5",
            "reason 6", "reason 7", "reason 8", "reason 9", "reason 10", "reason 11", "reason 12" };
        for (var i = 0; i < 1_000_000; i++)
            digest.Add($@"D:\Data\Project{i % 1000}\Sub{i % 37}\Deep{i % 11}\file{i}.bin", reasons[i % reasons.Length]);
        Assert.Equal(1_000_000, digest.Total);
        var groups = digest.ToGroups()!;
        Assert.InRange(groups.Count, 1, ProblemGroup.MaxGroups);
        Assert.Equal(1_000_000, groups.Sum(g => (long)g.Count)); // nothing lost, only grouped
        Assert.All(groups, g => Assert.InRange(g.Examples.Count, 1, ProblemGroup.MaxExamples));
        // Reasons past the tenth are counted together.
        Assert.InRange(groups.Select(g => g.Reason).Distinct().Count(), 1, ProblemDigest.MaxReasons);
        Assert.Contains(groups, g => g.Reason == ProblemDigest.OtherReasons);

        var text = EmailDetails.Text(new RunRecord { Status = BackupRunStatus.Warning, Problems = groups })!;
        Assert.InRange(text.Split('\n').Length, 3, EmailDetails.MaxLines + 1);
        Assert.InRange(Encoding.UTF8.GetByteCount(text), 100, EmailDetails.MaxBytes);
        Assert.Contains("1,000,000 files or folders aren't in this backup", text);
    }

    [Fact]
    public void A_failure_email_with_details_has_the_log_s_errors_once_each()
    {
        var log = Path.Combine(Path.GetTempPath(), "u419-" + Guid.NewGuid().ToString("N") + ".log");
        try
        {
            File.WriteAllLines(log, [
                "[setup] Backing up C:\\ to «Google Drive»",
                "[orchestrator] attempt 1 failed: Fatal: unable to open repository: 500 Internal Server Error",
                "[orchestrator] attempt 2 failed: Fatal: unable to open repository: 500 Internal Server Error",
                "[orchestrator] attempt 3 failed: Fatal: unable to open repository: 500 Internal Server Error",
                "[orchestrator] non-retriable failure: Fatal: unable to open repository: 500 Internal Server Error",
                "[progress] 10% done",
            ]);
            var run = new RunRecord { Status = BackupRunStatus.Failed, LogPath = log, Errors = { "Fatal: unable to open repository" } };
            var text = EmailDetails.Text(run)!;
            Assert.Contains("From the log:", text);
            Assert.Contains("500 Internal Server Error", text);
            Assert.DoesNotContain("10% done", text); // not an error
            Assert.Single(text.Split('\n'), l => l.Contains("non-retriable failure"));
        }
        finally { File.Delete(log); }
        // A log that's gone leaves the details out, nothing more.
        Assert.Null(EmailDetails.Text(new RunRecord { Status = BackupRunStatus.Failed, LogPath = log }));
    }

    [Theory]
    [InlineData(@"C:\Users\me\a\b\c.txt", 3, @"C:\Users\me")]
    [InlineData(@"C:\c.txt", 3, @"C:\")]
    [InlineData("/home/me/a/b/c.txt", 2, "/home")]
    [InlineData("/c.txt", 4, "/")]
    [InlineData(@"/home/me/a\b.txt", 3, "/home/me")] // a backslash is part of a name there (U438)
    [InlineData(@"\\nas\share\photos\2026\x.jpg", 2, @"\\nas\share\photos")]
    public void Files_are_counted_in_their_folder_on_every_system(string path, int depth, string folder)
        => Assert.Equal(folder, ProblemDigest.Folder(path, depth));

    [Fact]
    public void Folders_of_several_destinations_of_one_source_are_counted_once()
    {
        var groups = new ProblemDigest();
        groups.Add(@"C:\Users\me\locked.db", "another program has it open");
        var once = groups.ToGroups();
        // Two destinations of C:\ miss the same file: the run says 1.
        var run = new RunRecord();
        run.Cells.Add(new CellOutcome { SourcePath = @"C:\", Problems = once });
        run.Cells.Add(new CellOutcome { SourcePath = @"C:\", Problems = once });
        var merged = ProblemDigest.Merge(run.Cells.GroupBy(c => c.SourcePath).Select(g => g.MaxBy(c => c.Problems?.Sum(p => (long)p.Count) ?? 0)?.Problems));
        Assert.Equal(1, merged!.Sum(g => g.Count));
    }
}
