using System;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using Backspace.Services;
using Backspace.Tests.Scenarios;
using Xunit;

namespace Backspace.Tests.Services;

/// <summary>
/// U247: the window froze for about 40 s when a drive didn't answer (here an
/// SFTP mount of a phone out of reach): the backup editor, warmed up on the
/// window's thread at start, asked every drive whether it holds Google
/// Drive's "My Drive". Now a drive that doesn't answer in time is left out,
/// and the answer is kept, so the editor doesn't ask again.
/// </summary>
[Collection(ScenarioCollection.Name)]
public sealed class CloudFolderDetectionTests
{
    /// <summary>U438: OneDrive, Google Drive and Dropbox folders were only
    /// found on Windows, so their exclusions were never recommended on macOS
    /// and Linux.</summary>
    [Fact]
    public void Cloud_folders_are_found_on_macOS_and_Linux()
    {
        Assert.Equal(new RecommendedFilters.CloudSyncFolder(RecommendedFilters.CloudSyncProvider.OneDrive, "OneDrive", "/L/OneDrive-Personal"), RecommendedFilters.FromCloudStorage("/L/OneDrive-Personal"));
        Assert.Equal("OneDrive for Business", RecommendedFilters.FromCloudStorage("/L/OneDrive-Contoso")!.Label);
        Assert.Equal(RecommendedFilters.CloudSyncProvider.GoogleDrive, RecommendedFilters.FromCloudStorage("/L/GoogleDrive-me@example.com")!.Provider);
        Assert.Equal(RecommendedFilters.CloudSyncProvider.Dropbox, RecommendedFilters.FromCloudStorage("/L/Dropbox")!.Provider);
        Assert.Null(RecommendedFilters.FromCloudStorage("/L/Box-Box"));
        if (OperatingSystem.IsWindows()) return;

        using var workspace = new Backspace.Tests.TestHelpers.TempWorkspace("cloud-home");
        var home = workspace.Sub("home");
        var dropbox = workspace.Sub("home/Dropbox");
        var oneDrive = workspace.Sub("home/Library/CloudStorage/OneDrive-Personal");
        workspace.Sub("home/.dropbox");
        System.IO.File.WriteAllText(System.IO.Path.Combine(home, ".dropbox", "info.json"),
            System.Text.Json.JsonSerializer.Serialize(new { personal = new { path = dropbox, host = 1, is_team = false, subscription_type = "Basic" } }));
        try
        {
            RecommendedFilters.HomeOverride = home;
            RecommendedFilters.ForgetCloudSyncFolders();
            var found = RecommendedFilters.DetectCloudSyncFolders();
            Assert.Contains(found, f => f.Path == dropbox && f.Provider == RecommendedFilters.CloudSyncProvider.Dropbox);
            Assert.Contains(found, f => f.Path == oneDrive && f.Provider == RecommendedFilters.CloudSyncProvider.OneDrive);
        }
        finally { RecommendedFilters.HomeOverride = null; RecommendedFilters.ForgetCloudSyncFolders(); }
    }

    [Fact]
    public void A_drive_that_does_not_answer_is_left_out_without_waiting_for_it()
    {
        var probe = RecommendedFilters.HoldsMyDrive;
        var answerTime = RecommendedFilters.DriveAnswerTime;
        using var release = new ManualResetEventSlim();
        try
        {
            RecommendedFilters.DriveRootsOverride = () => ["X:\\", "Y:\\"];
            // Long enough for a slow machine (GitHub's macOS) to ask the drive that answers.
            RecommendedFilters.DriveAnswerTime = TimeSpan.FromSeconds(1.5);
            var asked = 0;
            RecommendedFilters.HoldsMyDrive = root =>
            {
                Interlocked.Increment(ref asked);
                if (root == "X:\\") { release.Wait(TimeSpan.FromSeconds(30)); return true; }
                return true;
            };
            RecommendedFilters.ForgetCloudSyncFolders();

            var watch = Stopwatch.StartNew();
            var found = RecommendedFilters.DetectCloudSyncFolders();
            Assert.True(watch.Elapsed < TimeSpan.FromSeconds(4), $"Waited {watch.Elapsed.TotalSeconds:0.0} s for a drive that doesn't answer.");
            // Joined as the app joins it, so the test holds on Linux and macOS too.
            Assert.Contains(found, f => f.Path == System.IO.Path.Combine("Y:\\", "My Drive"));
            Assert.DoesNotContain(found, f => f.Path == System.IO.Path.Combine("X:\\", "My Drive"));

            // Asked again (the editor opening): the kept answer, no drive asked.
            var before = asked;
            watch.Restart();
            Assert.Equal(found, RecommendedFilters.DetectCloudSyncFolders());
            Assert.True(watch.Elapsed < TimeSpan.FromMilliseconds(100));
            Assert.Equal(before, asked);
        }
        finally
        {
            release.Set();
            RecommendedFilters.HoldsMyDrive = probe;
            RecommendedFilters.DriveAnswerTime = answerTime;
            RecommendedFilters.DriveRootsOverride = null;
            RecommendedFilters.ForgetCloudSyncFolders();
        }
    }
}
