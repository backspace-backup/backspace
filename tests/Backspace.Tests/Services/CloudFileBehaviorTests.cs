using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Backspace.Models;
using Backspace.Services;
using Backspace.Tests.TestHelpers;
using Backspace.ViewModels;
using Xunit;

namespace Backspace.Tests.Services;

/// <summary>
/// Online-only files (U168, 9 November 2026). A real placeholder needs a
/// cloud provider's filter driver, so these tests use the attribute values
/// providers set, and a local file marked offline with SetFileAttributes,
/// which is exactly what the detection reads. The same table is in restic
/// patch 0003's tests (engine/restic/patches).
/// </summary>
public class CloudFileBehaviorTests
{
    private const FileAttributes Pinned = (FileAttributes)0x00080000;

    public static IEnumerable<object[]> Attributes() => new[]
    {
        // Dropbox online-only as an ordinary process sees it (measured on the
        // owner's PC): ARCHIVE | SPARSE_FILE | REPARSE_POINT | OFFLINE.
        new object[] { (FileAttributes)0x1620, true },
        new object[] { FileAttributes.Offline | FileAttributes.ReparsePoint, true },
        new object[] { CloudFileBehavior.RecallOnOpen, true },
        new object[] { FileAttributes.Archive | FileAttributes.ReparsePoint | CloudFileBehavior.RecallOnDataAccess, true },
        new object[] { FileAttributes.Directory | CloudFileBehavior.RecallOnDataAccess, true },
        // Not online-only: the data is on this computer.
        new object[] { FileAttributes.Archive, false },
        new object[] { FileAttributes.Archive | FileAttributes.SparseFile, false },
        new object[] { FileAttributes.Archive | FileAttributes.ReparsePoint, false }, // downloaded placeholder, link
        new object[] { FileAttributes.Archive | Pinned, false },
        // OFFLINE set by a program on an ordinary file: its data is here (U279).
        new object[] { FileAttributes.Offline, false },
        // local_c's 28-byte file in AppData\Roaming: READONLY | HIDDEN | SYSTEM |
        // ARCHIVE | OFFLINE | NOT_CONTENT_INDEXED | NO_SCRUB_DATA | PINNED | UNPINNED.
        new object[] { (FileAttributes)0x1A3027, false },
        new object[] { FileAttributes.Directory | FileAttributes.Offline, false },
        new object[] { FileAttributes.Directory | CloudFileBehavior.RecallOnOpen, false },
    };

    [Theory]
    [MemberData(nameof(Attributes))]
    public void Online_only_is_decided_by_the_same_rule_as_the_engine(FileAttributes attributes, bool cloud)
    {
        Assert.Equal(cloud, CloudFileBehavior.IsCloudOnly(attributes));
        Assert.Equal(cloud, TreeWalk.IsCloudOnly(attributes));
    }

    /// <summary>U279 (owner, 29 November 2026: "see how we could ensure it
    /// gets backed up if it is local and not really online only ... A true
    /// online only file has 0 bytes on disk"). A placeholder is online-only;
    /// a local file some program marked offline is not.</summary>
    [Fact]
    public void A_placeholder_is_online_only_and_a_local_file_marked_offline_is_not()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var workspace = new TempWorkspace("cloud-offline");
        var placeholder = Path.Combine(workspace.Root, "online-only.txt");
        CloudPlaceholder.Make(placeholder, 7);
        var marked = Path.Combine(workspace.Root, "c54da0d4db72e7476d261013371d583ed5cee3ac.sys");
        File.WriteAllText(marked, "AAE1MG7wsyC/xlQwFRbn91NLxw==");
        File.SetAttributes(marked, (FileAttributes)0x1A3027);
        try
        {
            var before = File.GetAttributes(placeholder);
            Assert.True(CloudFileBehavior.IsCloudOnly(placeholder));
            // Only the attributes were read.
            Assert.Equal(before, File.GetAttributes(placeholder));
            Assert.False(CloudFileBehavior.IsCloudOnly(marked));
        }
        finally { File.SetAttributes(placeholder, FileAttributes.Normal); File.SetAttributes(marked, FileAttributes.Normal); }
    }

    [Fact]
    public void IsCloudOnly_OnRegularFile_ReturnsFalse()
    {
        using var workspace = new TempWorkspace("cloud-regular");
        var tmp = Path.Combine(workspace.Root, "local.txt");
        File.WriteAllText(tmp, "ordinary local content");
        Assert.False(CloudFileBehavior.IsCloudOnly(tmp));
        Assert.False(CloudFileBehavior.IsCloudOnly(workspace.Root));
    }

    [Fact]
    public void IsCloudOnly_OnMissingFile_ReturnsFalse()
    {
        // Caller may walk a directory while the user moves files in
        // and out — a transient FileNotFoundException would surface as
        // a stuck enumeration. Predicate swallows the error.
        var nonexistent = Path.Combine(Path.GetTempPath(), "no-such-file-" + Guid.NewGuid().ToString("N"));
        Assert.False(CloudFileBehavior.IsCloudOnly(nonexistent));
    }

    [Fact]
    public void IsCloudOnly_OnEmptyOrNullPath_ReturnsFalse()
    {
        Assert.False(CloudFileBehavior.IsCloudOnly(""));
        Assert.False(CloudFileBehavior.IsCloudOnly((string)null!));
    }

    [Fact]
    public void ExplainBackupBehavior_DistinctMessagesPerFlag()
    {
        var on  = CloudFileBehavior.ExplainBackupBehavior(excludeCloudFiles: true);
        var off = CloudFileBehavior.ExplainBackupBehavior(excludeCloudFiles: false);

        Assert.NotEqual(on, off);
        Assert.Contains("skipped", on, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("download", off, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void The_skipped_phrase_counts_files()
    {
        Assert.Null(CloudFileBehavior.SkippedPhrase(0));
        Assert.Equal("1 online-only file skipped", CloudFileBehavior.SkippedPhrase(1));
        Assert.Equal(8_335.ToString("N0") + " online-only files skipped", CloudFileBehavior.SkippedPhrase(8_335));
    }

    /// <summary>A source with two local files and two online-only ones, one
    /// of them in a folder the rules exclude.</summary>
    private static string Source(TempWorkspace workspace, out string[] offline)
    {
        var root = workspace.Sub("source");
        Directory.CreateDirectory(Path.Combine(root, "cache"));
        File.WriteAllBytes(Path.Combine(root, "here.docx"), new byte[300]);
        File.WriteAllBytes(Path.Combine(root, "there.docx"), new byte[200]);
        offline = new[] { Path.Combine(root, "online-only.mp4"), Path.Combine(root, "cache", "online-only.bin") };
        foreach (var f in offline) CloudPlaceholder.Make(f, 9_000);
        return root;
    }

    private static void Restore(string[] offline)
    {
        foreach (var f in offline) File.SetAttributes(f, FileAttributes.Normal);
    }

    [Fact]
    public void A_run_counts_the_online_only_files_its_backup_skips()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var workspace = new TempWorkspace("cloud-run");
        var root = Source(workspace, out var offline);
        try
        {
            var rules = TreeWalk.Root(root).Replace('\\', '/') + "/cache/";
            var skipping = ChangePlan.List(root, new SourceSizeRules(rules, true), TimeSpan.FromMinutes(1), CancellationToken.None, out var skipped, out var named);
            Assert.Equal(1, skipped); // the excluded folder's file is not counted
            // Named, so the log can say which (owner, 28 November 2026).
            Assert.Equal(new[] { offline[0] }, named);
            Assert.Equal(new[] { "here.docx", "there.docx" }, skipping!.Select(f => f.Path).OrderBy(p => p));

            var reading = ChangePlan.List(root, new SourceSizeRules(rules, false), TimeSpan.FromMinutes(1), CancellationToken.None, out var none);
            Assert.Equal(0, none);
            // A placeholder is a reparse point, never listed as a file (U279).
            Assert.DoesNotContain(reading!, f => f.Path == "online-only.mp4");
        }
        finally { Restore(offline); }
    }

    /// <summary>Owner, 28 November 2026: "1 online-only file skipped, which
    /// one is it? The logs don't provide this info even in verbose."</summary>
    [Fact]
    public void The_run_log_names_the_online_only_files_it_skipped()
    {
        var one = CloudFileBehavior.SkippedLines(1, [@"C:\Users\Erwin\OneDrive\Report.docx"]);
        Assert.Equal(@"[backspace] 1 online-only file skipped, kept only in the cloud, not downloaded and not in this backup: C:\Users\Erwin\OneDrive\Report.docx", one[0]);
        Assert.Equal(@"[file] Online-only, skipped · C:\Users\Erwin\OneDrive\Report.docx", one[1]);
        Assert.Equal(2, one.Count);
        // The normal view keeps the count line; each file shows with Verbose.
        Assert.False(VerboseLogFilter.IsDetailLine(one[0]));
        Assert.True(VerboseLogFilter.IsDetailLine(one[1]));

        var many = CloudFileBehavior.SkippedLines(7, Enumerable.Range(1, 7).Select(i => $@"D:\Cloud\{i}.mp4").ToList());
        Assert.Equal("[backspace] 7 online-only files skipped, kept only in the cloud, not downloaded and not in this backup. Verbose lists them.", many[0]);
        Assert.Equal(8, many.Count);

        // A count beyond the paths kept says how many are not named.
        var capped = CloudFileBehavior.SkippedLines(12_000, Enumerable.Range(1, 3).Select(i => $@"D:\Cloud\{i}.mp4").ToList());
        Assert.Equal("[file] … and 11,997 more online-only files, not named", capped[^1]);
        Assert.Empty(CloudFileBehavior.SkippedLines(0, []));
    }

    [Fact]
    public void Left_out_counts_online_only_files_apart()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var workspace = new TempWorkspace("cloud-left-out");
        var root = Source(workspace, out var offline);
        try
        {
            LeftOutResult Run(string rules, bool skip) => LeftOutAnalyzer.Analyze(
                new LeftOutRequest(new[] { root }, rules, null, skip), new LeftOutCounters(), CancellationToken.None);
            // Kept by the rules but skipped as online-only: counted apart, not rows.
            var r = Run("", skip: true);
            Assert.Empty(r.Items);
            Assert.Equal(2, r.CloudOnlySkipped);
            // A folder left out says how many of its files are online-only.
            r = Run("cache/", skip: true);
            var cache = Assert.Single(r.Items);
            Assert.Equal((1L, 1L), (cache.Files, cache.CloudOnly));
            Assert.Equal(1, r.CloudOnlySkipped);
            // With the setting off the backup reads them: nothing skipped.
            Assert.Equal(0, Run("", skip: false).CloudOnlySkipped);
        }
        finally { Restore(offline); }
    }

    [Fact]
    public void The_run_summary_and_the_card_hover_say_how_many_were_skipped()
    {
        var started = new DateTime(2026, 11, 9, 8, 0, 0, DateTimeKind.Utc);
        var run = new RunRecord
        {
            StartedUtc = started, EndedUtc = started.AddSeconds(90), Status = BackupRunStatus.Success,
            BytesUploaded = 1_000_000, FilesNew = 3, CloudOnlySkipped = 8_335,
        };
        var summary = BackupOrchestrator.BuildSummary(run);
        var phrase = 8_335.ToString("N0") + " online-only files skipped";
        Assert.EndsWith(" · " + phrase, summary);
        Assert.DoesNotContain("warning", summary);

        var (label, hover) = LastRunLine.For(summary, BackupRunStatus.Success, started.AddSeconds(90), started.AddMinutes(5));
        Assert.Contains(phrase + ", kept only in the cloud", hover);
        Assert.Contains("took 1m 30s", hover);
        Assert.DoesNotContain("online-only", label);

        // Nothing skipped: nothing said.
        run.CloudOnlySkipped = 0;
        Assert.DoesNotContain("online-only", BackupOrchestrator.BuildSummary(run));
        Assert.DoesNotContain("online-only", LastRunLine.For("1 MB uploaded · in 4s", BackupRunStatus.Success, started, started).Hover);
        // A run that did nothing else still reads "Completed in".
        var noop = new RunRecord { StartedUtc = started, EndedUtc = started.AddSeconds(6), Status = BackupRunStatus.Success, CloudOnlySkipped = 1 };
        Assert.Equal("Completed in 6s · 1 online-only file skipped", BackupOrchestrator.BuildSummary(noop));
        Assert.Contains("1 online-only file skipped, kept only in the cloud", LastRunLine.For(BackupOrchestrator.BuildSummary(noop), BackupRunStatus.Success, started, started).Hover);
    }
}
