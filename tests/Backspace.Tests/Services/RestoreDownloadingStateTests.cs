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
}
