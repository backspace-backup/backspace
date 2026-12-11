using System;
using Backspace.Services;
using Xunit;

namespace Backspace.Tests.Services;

/// <summary>U373: a restore check's time left is the whole check's, at the
/// pace measured since it started, never the restic run under way (one batch).</summary>
public class CheckTimeLeftTests
{
    private static ActiveRestoreSession Check(bool test = true) => new()
    {
        Id = "s", BackupId = "b", BackupName = "Documents", DestinationName = "OneDrive", TargetPath = "t",
        IsTestRestore = test, IsRunning = true, TotalFiles = 80_000, TotalBytes = 18_000_000_000,
    };

    [Fact]
    public void Is_unknown_for_the_first_minute_then_the_whole_check_at_its_pace()
    {
        var s = Check();
        s.RecordWork(0);
        Assert.Null(s.CheckTimeLeft);
        s.RestoredCount = 8_000; s.BytesRestored = 1_800_000_000; // 10% of both
        s.RecordWork(30_000);
        Assert.Null(s.CheckTimeLeft);
        // After 2 minutes: half the files, 30% of the bytes: 40% of the work.
        s.RestoredCount = 40_000; s.BytesRestored = 5_400_000_000;
        s.RecordWork(120_000);
        Assert.Equal(0.4, s.WorkDone, 3);
        Assert.InRange(s.CheckTimeLeft!.Value.TotalSeconds, 179, 181);
        Assert.EndsWith(" · about 3m left", s.CheckingLabel);
    }

    [Fact]
    public void Small_files_move_the_estimate_even_when_bytes_barely_move()
    {
        // The owner's log: 30% to 38% of the bytes in 50 minutes, while the
        // files went from 1,300 to 51,600 of 80,910.
        var s = Check();
        s.TotalFiles = 80_910;
        s.RestoredCount = 1_300; s.BytesRestored = 5_400_000_000;
        s.RecordWork(0);
        s.RestoredCount = 51_600; s.BytesRestored = 6_840_000_000;
        s.RecordWork(50 * 60_000);
        var left = s.CheckTimeLeft!.Value;
        // Work went from 16% to 51% in 50 minutes: about 70 minutes more.
        Assert.InRange(left.TotalMinutes, 60, 80);
    }

    [Fact]
    public void The_download_line_of_a_batch_never_gives_the_batch_s_time_as_the_check_s()
    {
        var s = Check();
        s.RecordDownload(0, 244_580_000, 0);
        s.RecordDownload(170_780_000, 244_580_000, 18_000); // 9.5 MB/s: the batch has about 8 s left
        Assert.DoesNotContain("left", s.DownloadingLabel);
        s.RestoredCount = 400; s.BytesRestored = 1_800_000_000;
        s.RecordWork(0);
        s.RestoredCount = 8_400; s.BytesRestored = 3_600_000_000;
        s.RecordWork(600_000);
        Assert.Contains("· about ", s.DownloadingLabel);
        Assert.EndsWith(" left for the whole check", s.DownloadingLabel);
    }

    [Fact]
    public void A_file_restore_keeps_its_own_download_time()
    {
        var s = Check(test: false);
        s.RecordDownload(0, 100_000_000, 0);
        s.RecordDownload(50_000_000, 100_000_000, 10_000);
        Assert.Contains("· about ", s.DownloadingLabel);
        Assert.Null(s.CheckTimeLeft);
    }
}
