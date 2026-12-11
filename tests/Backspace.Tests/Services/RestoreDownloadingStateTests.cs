using Backspace.Services;
using Xunit;

namespace Backspace.Tests.Services;

/// <summary>U357: restic downloads whole parts of the backup before writing
/// any file and counts only what it wrote, so before its first bytes a
/// restore shows as downloading (a moving bar), never as 0%.</summary>
public sealed class RestoreDownloadingStateTests
{
    private static ActiveRestoreSession Session(bool test = false) => new()
    {
        Id = "s", BackupId = "b", BackupName = "Photos", DestinationName = "Google Drive", TargetPath = "/tmp/out",
        IsRunning = true, IsTestRestore = test, TotalFiles = 40,
    };

    [Fact]
    public void Before_restic_plans_the_restore_it_is_preparing()
    {
        var s = Session();
        Assert.False(s.IsDownloadingFirstData);
        Assert.True(s.IsProgressIndeterminate);
        Assert.Equal("Restoring…", s.StatusLabel);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Planned_with_nothing_written_is_downloading_with_a_moving_bar(bool test)
    {
        var s = Session(test);
        s.TotalBytes = 40L << 20;
        Assert.True(s.IsDownloadingFirstData);
        Assert.True(s.IsProgressIndeterminate);
        Assert.Equal(test ? "Downloading the files to check…" : "Downloading from Google Drive…", s.StatusLabel);
        Assert.DoesNotContain("0%", s.StatusLabel);
        if (!test) Assert.Equal("40 files to restore · they appear as each part of the backup arrives", s.ProgressLabel);
    }

    [Fact]
    public void Once_bytes_are_written_it_shows_their_percentage()
    {
        var s = Session();
        s.TotalBytes = 40L << 20;
        s.BytesRestored = 17L << 20;
        Assert.False(s.IsDownloadingFirstData);
        Assert.False(s.IsProgressIndeterminate);
        Assert.Equal("Restoring 42%", s.StatusLabel);
    }

    [Fact]
    public void Files_already_counted_mean_it_is_not_only_downloading()
    {
        var s = Session();
        s.TotalBytes = 40L << 20;
        s.RestoredCount = 3;
        Assert.False(s.IsDownloadingFirstData);
    }

    [Fact]
    public void Paused_finished_or_ended_is_never_downloading()
    {
        var finished = Session(); finished.TotalBytes = 1; finished.TransferFinished = true;
        Assert.False(finished.IsDownloadingFirstData);
        var ended = Session(); ended.TotalBytes = 1; ended.IsRunning = false;
        Assert.False(ended.IsDownloadingFirstData);
        Assert.False(ended.IsProgressIndeterminate);
    }

    // ---- With Backspace's restic (patch 0006): what has arrived, of how much ----

    [Fact]
    public void Restic_download_counts_are_read_from_its_status_lines()
    {
        Assert.True(ResticEngine.TryParseRestoreProgress(
            "{\"message_type\":\"status\",\"seconds_elapsed\":5,\"percent_done\":0,\"total_files\":11,\"total_bytes\":47,\"bytes_downloaded\":12,\"total_download_bytes\":30}", out var p));
        Assert.Equal((12L, 30L), (p.BytesDownloaded, p.DownloadTotal));
        // The official restic says nothing about downloads.
        Assert.True(ResticEngine.TryParseRestoreProgress("{\"message_type\":\"status\",\"percent_done\":0.5,\"total_files\":2,\"total_bytes\":10,\"bytes_restored\":5}", out var official));
        Assert.Equal((0L, 0L), (official.BytesDownloaded, official.DownloadTotal));
    }

    [Theory]
    [InlineData(false, "Downloading from Google Drive · 120 MB of 380 MB · 2 MB/s · about 3m left")]
    // A check: the batch's time left is not the check's, so none until the whole check's pace is known (U373).
    [InlineData(true, "Downloading the files to check · 120 MB of 380 MB · 2 MB/s")]
    public void Counted_download_shows_amounts_speed_and_time_left_with_a_real_bar(bool test, string label)
    {
        var s = Session(test);
        s.TotalBytes = 400L << 20;
        s.RecordDownload(100L << 20, 380L << 20, nowTick: 1_000);
        Assert.Equal(test ? "Downloading the files to check · 100 MB of 380 MB" : "Downloading from Google Drive · 100 MB of 380 MB", s.StatusLabel); // speed not known yet
        s.RecordDownload(120L << 20, 380L << 20, nowTick: 11_000);
        Assert.True(s.IsDownloading);
        Assert.False(s.IsProgressIndeterminate);
        Assert.Equal(label, s.StatusLabel);
    }

    [Fact]
    public void The_bar_counts_half_for_what_arrived_and_half_for_what_is_written()
    {
        Assert.Equal(25, RestoreProgressMath.Blend(written: 0, total: 100, downloaded: 50, downloadTotal: 100));
        Assert.Equal(75, RestoreProgressMath.Blend(written: 50, total: 100, downloaded: 100, downloadTotal: 100));
        Assert.Equal(100, RestoreProgressMath.Blend(written: 100, total: 100, downloaded: 120, downloadTotal: 100)); // a retried part read twice
        Assert.Equal(40, RestoreProgressMath.Blend(written: 40, total: 100, downloaded: 0, downloadTotal: 0)); // no counts: written only
    }

    [Fact]
    public void All_arrived_means_no_longer_downloading_and_the_written_percentage_follows()
    {
        var s = Session();
        s.TotalBytes = 100;
        s.RecordDownload(100, 100, nowTick: 0);
        s.ProgressBytes = RestoreProgressMath.Blend(0, 100, 100, 100);
        Assert.False(s.IsDownloading);
        Assert.Equal("Restoring 50%", s.StatusLabel);
    }

    [Fact]
    public void After_resume_restic_counts_from_zero_and_the_bar_does_not_go_back()
    {
        var registry = new ActiveRestoreRegistry();
        var s = Session();
        registry.UpdateProgress(s, 40, 0, 100, 0, downloaded: 80, downloadTotal: 100);
        var before = s.PercentComplete;
        Assert.Equal(0.4, before, 3);
        registry.UpdateProgress(s, 40, 0, 100, 0, downloaded: 0, downloadTotal: 30); // the rest, after Resume
        Assert.Equal(before, s.PercentComplete, 3);
        Assert.Equal(0, s.DownloadSpeed);
    }
}
