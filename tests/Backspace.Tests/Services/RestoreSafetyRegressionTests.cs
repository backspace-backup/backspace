using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Backspace.Models;
using Backspace.Services;
using Backspace.Tests.TestHelpers;
using Xunit;

namespace Backspace.Tests.Services;

public sealed class RestoreSafetyRegressionTests
{
    [Fact]
    public async Task StagingCleanup_RetriesARealTemporaryWindowsFileLock()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var workspace = new TempWorkspace("restore-cleanup-retry");
        var stage = workspace.Sub(".backspace-restore-test");
        var item = Path.Combine(stage, "temporary.txt");
        File.WriteAllText(item, "temporary download");
        var sibling = Path.Combine(workspace.Root, "keep.txt");
        File.WriteAllText(sibling, "unrelated original");
        using var held = new FileStream(item, FileMode.Open, FileAccess.Read, FileShare.Read);
        var cleanup = Task.Run(() => ResticEngine.DeleteRestoreStaging(stage), TestContext.Current.CancellationToken);
        await Task.Delay(250, TestContext.Current.CancellationToken);
        Assert.False(cleanup.IsCompleted);
        held.Dispose();
        await cleanup.WaitAsync(TimeSpan.FromSeconds(8), TestContext.Current.CancellationToken);
        Assert.False(Directory.Exists(stage));
        Assert.Equal("unrelated original", File.ReadAllText(sibling));
    }

    [Fact]
    public void StagingCleanup_CancellationOfAWindowsLockPreservesTheFile()
    {
        if (!OperatingSystem.IsWindows()) return;
        using var workspace = new TempWorkspace("restore-cleanup-locked");
        var stage = workspace.Sub(".backspace-restore-test");
        var item = Path.Combine(stage, "temporary.txt");
        File.WriteAllText(item, "still locked");
        using var held = new FileStream(item, FileMode.Open, FileAccess.Read, FileShare.Read);
        using var stop = new CancellationTokenSource(TimeSpan.FromMilliseconds(500));
        Assert.ThrowsAny<OperationCanceledException>(() => ResticEngine.DeleteRestoreStaging(stage, stop.Token));
        Assert.True(File.Exists(item));
        Assert.Equal("still locked", File.ReadAllText(item));
    }

    /// <summary>A junction chosen as the target, or above it, is refused
    /// before restic is even asked for the snapshot (this engine has no
    /// restic, so any start would show).</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LinkedTargetOrAncestor_IsRejectedBeforeEngineSubmission(bool nestedTarget)
    {
        if (!OperatingSystem.IsWindows()) return;
        using var workspace = new TempWorkspace("restore-junction-target");
        var outside = workspace.Sub("outside");
        File.WriteAllText(Path.Combine(outside, "keep.txt"), "UNTOUCHED");
        var junction = Path.Combine(workspace.Root, "redirect");
        using (var process = Process.Start(new ProcessStartInfo("cmd.exe") {
            Arguments = $"/c mklink /J \"{junction}\" \"{outside}\"",
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true })!)
        {
            await process.WaitForExitAsync(TestContext.Current.CancellationToken);
            Assert.Equal(0, process.ExitCode);
        }
        try
        {
            var engine = new ResticEngine(new SecretsStore(), Path.Combine(workspace.Root, "no-restic.exe"));
            var commands = 0;
            engine.ResticCommandFinished += (_, _) => commands++;
            var target = nestedTarget ? Path.Combine(junction, "new-child") : junction;
            await Assert.ThrowsAsync<IOException>(() => engine.RestoreFilesAsync(new Backup(), Path.Combine(workspace.Root, "source"),
                new Destination { Id = "restore-probe" }, "default", 1, new[] { "keep.txt" }, target, null,
                TestContext.Current.CancellationToken, new[] { "keep.txt" }));
            Assert.Equal(0, commands);
            Assert.Equal("UNTOUCHED", File.ReadAllText(Path.Combine(outside, "keep.txt")));
            Assert.False(Directory.Exists(Path.Combine(outside, "new-child")));
            Assert.Empty(Directory.GetDirectories(outside, ".backspace-restore-*"));
            ResticEngine.ValidateRestoreTarget(Path.Combine(workspace.Root, "ordinary", "new-child"));
        }
        finally { Directory.Delete(junction); }
    }

    [Theory]
    [InlineData("../outside.txt")]
    [InlineData("folder/../../outside.txt")]
    [InlineData("C:/outside.txt")]
    [InlineData("file.txt\n/other.txt")]
    public void UnsafeSnapshotPaths_AreRejected(string relative)
    {
        // Elsewhere "C:" is an ordinary folder name, inside the restore.
        if (relative.StartsWith("C:", StringComparison.Ordinal)) PlatformTest.WindowsOnly("drive letters");
        // Elsewhere a line break is part of a name; the list of what to
        // restore never holds one (ResticIncludeLine).
        if (relative.Contains('\n')) PlatformTest.WindowsOnly("a name can't have a line break");
        Assert.Throws<InvalidOperationException>(() => ResticEngine.NormalizeRestoreRelativePath(relative));
    }

    [Theory]
    [InlineData("a/./b", true)] [InlineData("../a", true)] [InlineData("a/..", true)] [InlineData(".", true)]
    [InlineData("a/b", false)] [InlineData("", false)] [InlineData(".hidden/..data/...", false)] [InlineData("a//b/", false)]
    public void A_listing_entry_that_climbs_out_is_recognised(string path, bool climbs) => Assert.Equal(climbs, ResticEngine.HasDotSegment(path));

    /// <summary>U438: on Linux the temporary folder is shared, and this file
    /// names the files being restored.</summary>
    [Fact]
    public async System.Threading.Tasks.Task The_list_of_files_to_restore_is_readable_by_this_account_only()
    {
        var file = Path.Combine(Path.GetTempPath(), "backspace-private-" + Guid.NewGuid().ToString("N") + ".txt");
        try
        {
            await ResticEngine.WritePrivateLinesAsync(file, ["/tax/2026.pdf", "/été.txt"], TestContext.Current.CancellationToken);
            Assert.Equal(["/tax/2026.pdf", "/été.txt"], File.ReadAllLines(file));
            if (!OperatingSystem.IsWindows()) Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(file));
        }
        finally { File.Delete(file); }
    }

    [Fact]
    public void LiveProgress_UsesBytesAndSkippedCounts()
    {
        Assert.True(ResticEngine.TryParseRestoreProgress(
            "{\"message_type\":\"status\",\"total_files\":8,\"files_restored\":2,\"files_skipped\":1,\"total_bytes\":100,\"bytes_restored\":40,\"percent_done\":0.4}", out var progress));
        Assert.Equal(8, progress.TotalFiles);
        Assert.Equal(3, progress.FilesRestored);
        Assert.Equal(40, progress.BytesRestored);
        Assert.False(ResticEngine.TryParseRestoreProgress("not a progress line", out _));
    }

    [Fact]
    public void RestoreCompletion_RejectsErroredLeaf()
    {
        var complete = ResticEngine.ParseCompletedRestoreLeaves(
            "{\"message_type\":\"verbose_status\",\"action\":\"restored\",\"item\":\"/good.txt\"}\n" +
            "{\"message_type\":\"verbose_status\",\"action\":\"restored\",\"item\":\"/bad.txt\"}\n" +
            "{\"message_type\":\"error\",\"item\":\"/bad.txt\",\"error\":{\"message\":\"write failed\"}}\n");
        Assert.Contains("good.txt", complete);
        Assert.DoesNotContain("bad.txt", complete);
    }

    /// <summary>A restore whose only errors are links restic could not make
    /// (a Windows server's Documents holds the junctions My Music, My
    /// Pictures and My Videos, owner, 16 December 2026) names them; any other
    /// error keeps the general message.</summary>
    [Fact]
    public void Links_that_could_not_be_made_are_named()
    {
        const string link = "{\"message_type\":\"error\",\"error\":{\"message\":\"symlink C:\\\\Users\\\\u\\\\Music C:\\\\t\\\\My Music: A required privilege is not held by the client.\"},\"during\":\"restore\",\"item\":\"/My Music\"}\n";
        const string other = "{\"message_type\":\"error\",\"error\":{\"message\":\"write failed\"},\"during\":\"restore\",\"item\":\"/bad.txt\"}\n";
        const string exit = "{\"message_type\":\"exit_error\",\"code\":1,\"message\":\"Fatal: There were 1 errors\"}\n";
        Assert.Equal(new[] { "My Music" }, ResticEngine.LinksNotMade(link + exit));
        // As restic on Windows writes it; elsewhere a backslash is part of a name.
        Assert.Equal(new[] { OperatingSystem.IsWindows() ? "My Music" : "\\My Music" }, ResticEngine.LinksNotMade(link.Replace("/My Music", "\\\\My Music") + exit));
        Assert.Empty(ResticEngine.LinksNotMade(link + other + exit));
        Assert.Empty(ResticEngine.LinksNotMade(exit));
        Assert.Contains("My Music", ResticEngine.LinksNotMadeMessage(new[] { "My Music" }));
    }
}
