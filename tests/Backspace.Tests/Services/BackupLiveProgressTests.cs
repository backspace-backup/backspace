using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using Backspace.Services;
using Xunit;
using Backspace.Tests.TestHelpers;

namespace Backspace.Tests.Services;

/// <summary>U112 (3 November 2026): a backup showed no progress while it
/// uploaded, because only the operation's state was read. restic's own
/// progress (its status messages) now becomes a line.</summary>
public sealed class BackupLiveProgressTests
{
    // restic's status message for a running backup (backup --json).
    private static BackupLiveProgress.Sample? Operation(double fraction, long bytesDone, long totalBytes, long filesDone, long totalFiles)
        => BackupLiveProgress.FromResticStatus(JsonSerializer.SerializeToElement(new
        {
            message_type = "status", percent_done = fraction, total_files = totalFiles, total_bytes = totalBytes,
            files_done = filesDone, bytes_done = bytesDone, current_files = new[] { @"C:\Users\me\a.txt" },
        }));

    [Fact]
    public void Once_the_count_is_done_a_backup_reports_percent_bytes_files_and_time_left()
    {
        var live = new BackupLiveProgress() { EmitEvery = TimeSpan.FromSeconds(5), Smoothing = TimeSpan.Zero };
        var start = new DateTime(2026, 11, 3, 7, 30, 0, DateTimeKind.Utc);
        // Totals just found: restic may still be counting, so no percentage yet.
        Assert.Equal("[progress] 0.0% · Backing up · 1,000 of 10,000+ files checked (4.7 GB)",
            live.NextStatus(Operation(0.1, 5_000_000_000, 50_000_000_000, 1_000, 10_000), start));
        // Too soon for another line.
        Assert.Null(live.NextStatus(Operation(0.11, 5_500_000_000, 50_000_000_000, 1_100, 10_000), start.AddSeconds(2)));
        // The totals stayed the same for 30 s: they are final. 150 MB in 30 s,
        // 44.85 GB to go: about 2 h 29 min.
        Assert.Equal("[progress] 10.3% · Backing up · 1,200 of 10,000 files checked (4.8 of 47 GB) · 2h 29m left",
            live.NextStatus(Operation(0.103, 5_150_000_000, 50_000_000_000, 1_200, 10_000), start.AddSeconds(30)));
    }

    [Fact]
    public void Before_anything_is_done_it_says_scanning_and_unchanged_progress_is_not_repeated()
    {
        var live = new BackupLiveProgress() { EmitEvery = TimeSpan.FromSeconds(5), Smoothing = TimeSpan.Zero };
        var start = DateTime.UtcNow;
        Assert.Equal("[progress] 0.0% · Scanning · 0 of 18,000+ files checked (0 B)",
            live.NextStatus(Operation(0, 0, 12_000_000_000, 0, 18_000), start));
        Assert.Null(live.NextStatus(Operation(0, 0, 12_000_000_000, 0, 18_000), start.AddMinutes(1)));
        Assert.Null(live.NextStatus(null, start.AddMinutes(2)));
        Assert.Null(live.NextStatus(BackupLiveProgress.FromResticStatus(JsonDocument.Parse("[]").RootElement.Clone()), start.AddMinutes(3)));
    }

    // ---- U124 (4 November 2026): the card showed 91% and "under a minute
    // left" on a first backup of C:\ while restic was still counting the
    // drive, at "622 MB/s" to Google Drive. These are the numbers it logged. ----

    [Fact]
    public void While_restic_is_still_counting_the_percentage_is_never_of_what_was_found_so_far()
    {
        var live = new BackupLiveProgress() { EmitEvery = TimeSpan.FromSeconds(5), Smoothing = TimeSpan.Zero };
        var start = new DateTime(2026, 11, 4, 8, 9, 50, DateTimeKind.Utc);
        // Restic said 90.7% of the first 97 MB it had found.
        var first = live.NextStatus(Operation(0.907, 88_000_000, 97_000_000, 614, 683), start)!;
        Assert.StartsWith("[progress] 0.0% · Backing up · 614 of 683+ files checked (84 MB)", first);
        // Totals growing at every poll: still no percentage and no time left.
        var t = start;
        foreach (var (pct, done, total, files, found) in new[] { (0.678, 19_000_000_000L, 28_000_000_000L, 37_113L, 62_564L),
                     (0.853, 25_000_000_000, 29_000_000_000, 40_432, 68_493), (0.407, 36_000_000_000, 89_000_000_000, 140_495, 264_466) })
        {
            t = t.AddSeconds(5);
            var line = live.NextStatus(Operation(pct, done, total, files, found), t)!;
            Assert.StartsWith("[progress] 0.0% · Backing up · ", line);
            Assert.Contains("+ files checked (", line);
            Assert.DoesNotContain("left", line);
            Assert.DoesNotContain("/s", line); // no speed made of files that needed nothing sent
        }
    }

    [Fact]
    public void While_counting_the_percentage_is_of_the_size_expected_when_one_is_known()
    {
        // The last backup read 150 GB (or the estimate says so).
        var live = new BackupLiveProgress(expectedBytes: 150_000_000_000) { EmitEvery = TimeSpan.FromSeconds(5), Smoothing = TimeSpan.Zero };
        var line = live.NextStatus(Operation(0.678, 19_000_000_000, 28_000_000_000, 37_113, 62_564), DateTime.UtcNow)!;
        Assert.Equal("[progress] 12.7% · Backing up · 37,113 of 62,564+ files checked (18 of ~140 GB)", line);
        // Found more than expected: the share of what was found, never more.
        var bigger = new BackupLiveProgress(expectedBytes: 20_000_000_000) { EmitEvery = TimeSpan.FromSeconds(5), Smoothing = TimeSpan.Zero };
        Assert.StartsWith("[progress] 67.9% · Backing up · 37,113 of 62,564+ files checked (18 of ~26 GB)", bigger.NextStatus(Operation(0.678, 19_000_000_000, 28_000_000_000, 37_113, 62_564), DateTime.UtcNow));
    }

    [Fact]
    public void The_size_expected_can_arrive_while_the_backup_runs()
    {
        // U129: the background service counts the source itself at the start.
        long expected = 0;
        var live = new BackupLiveProgress(() => expected, null) { EmitEvery = TimeSpan.FromSeconds(5), Smoothing = TimeSpan.Zero };
        var start = new DateTime(2026, 11, 4, 12, 0, 0, DateTimeKind.Utc);
        Assert.StartsWith("[progress] 0.0% · Backing up · 37,113 of 62,564+ files checked (18 GB)", live.NextStatus(Operation(0.9, 19_000_000_000, 21_000_000_000, 37_113, 62_564), start));
        expected = 190_800_000_000; // 177.7 GB, as the card shows
        Assert.StartsWith("[progress] 47.3% · Backing up · 269,809 of 390,263+ files checked (84 of ~178 GB)",
            live.NextStatus(Operation(0.95, 90_200_000_000, 95_000_000_000, 269_809, 390_263), start.AddSeconds(5)));
    }

    [Fact]
    public void The_speed_is_of_the_data_sent_to_the_storage()
    {
        long sent = 0;
        var live = new BackupLiveProgress(sentBytes: () => sent) { EmitEvery = TimeSpan.FromSeconds(5), Smoothing = TimeSpan.Zero };
        var start = new DateTime(2026, 11, 4, 9, 0, 0, DateTimeKind.Utc);
        Assert.EndsWith(" · 0 B of new data uploaded", live.NextStatus(Operation(0.1, 5_000_000_000, 50_000_000_000, 1_000, 10_000), start));
        // 3 GB read in 5 s, mostly unchanged files; 60 million bytes actually sent: 11 MB/s.
        sent = 60_000_000;
        Assert.EndsWith(" · 57 MB of new data uploaded, 11 MB/s", live.NextStatus(Operation(0.16, 8_000_000_000, 50_000_000_000, 4_000, 10_000), start.AddSeconds(5)));
        // When Windows can't tell (two backups at once), no speed rather than a wrong one.
        var unknown = new BackupLiveProgress(sentBytes: () => null) { EmitEvery = TimeSpan.FromSeconds(5), Smoothing = TimeSpan.Zero };
        Assert.DoesNotContain("uploaded", unknown.NextStatus(Operation(0.1, 5_000_000_000, 50_000_000_000, 1_000, 10_000), start));
    }

    /// <summary>U133 (4 November 2026): the line ran past the card
    /// ("Backing up · 30 GB of about 178 GB · 88,211 files done, 109,320 found
    /// so far (still counting) · already stored, nothing new to send (880 KB s…"),
    /// and its speed jumped between bytes and megabytes per second.</summary>
    [Fact]
    public void The_line_is_compact_and_its_speed_steady()
    {
        long sent = 900_000;
        var live = new BackupLiveProgress(() => 190_800_000_000, () => sent) { EmitEvery = TimeSpan.FromSeconds(5), Smoothing = TimeSpan.Zero };
        var start = new DateTime(2026, 11, 4, 21, 20, 0, DateTimeKind.Utc);
        Assert.Equal("[progress] 16.9% · Backing up · 88,211 of 109,320+ files checked (30 of ~178 GB) · 879 KB of new data uploaded",
            live.NextStatus(Operation(0.25, 32_200_000_000, 120_000_000_000, 88_211, 109_320), start));
        // Files already stored: restic's listings (here 20 KB/s, as on local_c) are no upload, so no speed.
        sent += 600_000;
        Assert.Equal("[progress] 17.5% · Backing up · 90,000 of 111,000+ files checked (31 of ~178 GB) · 1.4 MB of new data uploaded",
            live.NextStatus(Operation(0.26, 33_400_000_000, 121_000_000_000, 90_000, 111_000), start.AddSeconds(30)));
        // New data: 150 MB in the next 30 s, and a quiet 5 s right after keeps the speed.
        sent += 150_000_000;
        Assert.EndsWith(" · 144 MB of new data uploaded, 4.8 MB/s", live.NextStatus(Operation(0.27, 33_600_000_000, 122_000_000_000, 90_100, 112_000), start.AddSeconds(60)));
        Assert.EndsWith(" uploaded, 4.1 MB/s", live.NextStatus(Operation(0.27, 33_610_000_000, 122_000_000_000, 90_110, 112_000), start.AddSeconds(65)));
        // Once restic has counted everything: its own totals, no "~" and no "+".
        Assert.StartsWith("[progress] 53.3% · Backing up · 385,715 of 586,925 files checked (94 of 177 GB)",
            BackupLiveProgress.Format(new(53.3, 190_100_000_000, 101_000_000_000, 586_925, 385_715), false, 190_800_000_000, null, null));
        Assert.Equal("880 MB of ~178 GB", BackupLiveProgress.Of(922_746_880, 190_800_000_000, estimated: true));
    }

    /// <summary>U133 (4 November 2026, owner's reply): any speed proves the
    /// backup is doing something, but only for data actually backed up. A slow
    /// real upload shows its speed; restic's bookkeeping while it reads files
    /// already stored never does, however long it lasts.</summary>
    [Fact]
    public void Any_real_upload_shows_its_speed_and_bookkeeping_none()
    {
        var start = new DateTime(2026, 11, 4, 21, 20, 0, DateTimeKind.Utc);
        long sent = 0;
        var live = new BackupLiveProgress(() => 190_800_000_000, () => sent) { EmitEvery = TimeSpan.FromSeconds(5), Smoothing = TimeSpan.Zero };
        var t = 0;
        string Step(long added)
        {
            sent += added;
            t += 5;
            return live.NextStatus(Operation(0.1 + t / 10_000.0, 1_000_000_000L * t, 120_000_000_000, 100 * t, 110_000), start.AddSeconds(t))!;
        }
        // local_c's resumed run while restic read files already stored (4 November,
        // KB added per five-second step, as its log showed): never a speed.
        int[] bookkeeping = [2, 2, 6, 1, 1, 2, 1, 1, 71, 62, 875, 0, 0, 0, 102, 102, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0,
            0, 0, 0, 0, 0, 0, 0, 102, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 102,
            0, 0, 0, 0, 0, 102, 0, 0, 0, 0, 0, 0, 0, 0];
        var lines = bookkeeping.Select(kb => Step(kb * 1024L)).ToList();
        Assert.All(lines, l => Assert.DoesNotContain("/s", l));

        // A very slow real upload, 2 KB/s: its speed shows within a minute.
        var slow = Enumerable.Range(0, 24).Select(_ => Step(10_240)).ToList();
        Assert.InRange(slow.FindIndex(l => l.Contains("/s")), 0, 12);
        Assert.EndsWith(" of new data uploaded, 2.0 KB/s", slow[^1]);

        // It stops, then bookkeeping again: the speed goes.
        var after = Enumerable.Range(0, 30).Select(i => Step(i % 12 == 0 ? 102_400 : 0)).ToList();
        Assert.DoesNotContain("/s", after[^1]);

        // A fast destination, where data goes out in bursts of a pack: shown too.
        var fast = Enumerable.Range(0, 12).Select(i => Step(i % 3 == 0 ? 16L << 20 : 0)).ToList();
        Assert.Contains(" of new data uploaded, ", fast[^1]);
    }

    /// <summary>U141: the source shows the size this run counted, once counted.</summary>
    [Fact]
    public void The_counted_total_is_read_only_once_the_count_is_complete()
    {
        Assert.Equal("190 GB", BackupLiveProgress.CountedTotal("[progress] 91.6% · Backing up · 504,701 of 601,922 files checked (172 of 190 GB) · 881 MB of new data uploaded, 3.8 MB/s · 2m left"));
        Assert.Equal("1.2 GB", BackupLiveProgress.CountedTotal("Backing up · 12 of 40 files checked (880 MB of 1.2 GB)"));
        Assert.Null(BackupLiveProgress.CountedTotal("[progress] 13.0% · Backing up · 41,135 of 56,281+ files checked (23 of ~177 GB) · 1.6 MB of new data uploaded"));
        Assert.Null(BackupLiveProgress.CountedTotal("[progress] 0.0% · Backing up · 1,000 of 10,000+ files checked (4.7 GB)"));
        Assert.Null(BackupLiveProgress.CountedTotal("Pruning…"));
    }

    /// <summary>U155: a backup an older version started still writes the
    /// earlier wording; its counted total is still read.</summary>
    [Fact]
    public void Lines_in_the_wording_before_U155_are_still_read()
    {
        Assert.Equal("190 GB", BackupLiveProgress.CountedTotal("[progress] 91.6% · Backing up · 172 / 190 GB · 504,701 / 601,922 files · 881 MB sent at 3.8 MB/s · 2m left"));
        Assert.Equal("1.2 GB", BackupLiveProgress.CountedTotal("Backing up · 880 MB / 1.2 GB · 12 / 40 files"));
        Assert.Equal("47 GB", BackupLiveProgress.CountedTotal("[progress] 30.0% · Backing up · changes 3.1 / ~9.0 GB · 2,000 / ~20,000 files, ~47 GB · 5m left"));
        Assert.Null(BackupLiveProgress.CountedTotal("[progress] 13.0% · Backing up · 23 / ~177 GB · 41,135 / 56,281+ files · 1.6 MB sent"));
        Assert.Null(BackupLiveProgress.CountedTotal("[progress] 0.0% · Backing up · 4.7 GB · 1,000 / 10,000+ files"));
    }

    // ---- U145 (5 November 2026): restic runs with --no-scan, so it reports
    // no totals at all; Backspace's own listing of the source gives them. ----

    [Fact]
    public void Backups_skip_restics_counting_walk()
    {
        Assert.Equal("--no-scan", ResticEngine.BuildBackupFlags(new Backspace.Models.Backup())[0]);
        Assert.Single(ResticEngine.BuildBackupFlags(new Backspace.Models.Backup()), "--no-scan");
    }

    [Fact]
    public void Without_restics_totals_the_listing_of_the_source_gives_them()
    {
        (long Files, long Bytes)? listed = null;
        var live = new BackupLiveProgress(() => 40_000_000_000, null, null, null, () => listed) { EmitEvery = TimeSpan.FromSeconds(5), Smoothing = TimeSpan.Zero };
        var start = new DateTime(2026, 11, 5, 21, 0, 0, DateTimeKind.Utc);
        // Before the listing is done: the size expected, the files done, never "/ 0".
        var first = live.NextStatus(Operation(0, 4_000_000_000, 0, 1_000, 0), start)!;
        Assert.Equal("[progress] 10.0% · Backing up · 1,000 files checked (3.7 of ~37 GB)", first);
        Assert.Null(BackupLiveProgress.CountedTotal(first));
        // Listed: 50 GB in 20,000 files. The percentage is of that, at once
        // (no 30 s wait for restic's count to settle), marked "~".
        listed = (20_000, 50_000_000_000);
        var second = live.NextStatus(Operation(0, 5_000_000_000, 0, 2_000, 0), start.AddSeconds(5))!;
        Assert.Equal("[progress] 10.0% · Backing up · 2,000 of ~20,000 files checked (4.7 of ~47 GB)", second);
        Assert.Equal("47 GB", BackupLiveProgress.CountedTotal(second));
        // The changes' total is never taken for the source's.
        Assert.Equal("47 GB", BackupLiveProgress.CountedTotal("[progress] 30.0% · Backing up · 2,000 of ~20,000 files checked (~47 GB) · 3.1 of ~9.0 GB changed files backed up · 5m left"));
        // Time left from the pace, as with restic's totals.
        var t = start.AddSeconds(5);
        string? line = null;
        for (var i = 1; i <= 6; i++) line = live.NextStatus(Operation(0, 5_000_000_000 + i * 50_000_000L, 0, 2_000 + i, 0), t.AddSeconds(5 * i)) ?? line;
        Assert.DoesNotContain("about ", line);
        Assert.Contains(" left", line);
        // More read than listed (files grew meanwhile): never past 100%, and
        // while restic still runs, "Finishing" (owner, 16 November 2026).
        var over = live.NextStatus(Operation(0, 60_000_000_000, 0, 25_000, 0), t.AddMinutes(10))!;
        Assert.StartsWith("[progress] 99.9% · Finishing: sending the last data · 25,000 of ~25,000 files checked (56 of ~56 GB)", over);
    }

    [Fact]
    public void Restics_own_totals_still_win_when_it_reports_them()
    {
        var live = new BackupLiveProgress(() => 0, null, null, null, () => (1, 1)) { EmitEvery = TimeSpan.FromSeconds(5), Smoothing = TimeSpan.Zero };
        var start = new DateTime(2026, 11, 5, 21, 0, 0, DateTimeKind.Utc);
        Assert.Equal("[progress] 0.0% · Backing up · 1,000 of 10,000+ files checked (4.7 GB)",
            live.NextStatus(Operation(0.1, 5_000_000_000, 50_000_000_000, 1_000, 10_000), start));
    }

    [Fact]
    public void The_size_a_finished_backup_read_is_taken_from_its_recap()
    {
        Assert.Equal(195L << 30, BackupLiveProgress.CheckedBytes(
            "[recap] Backup complete: 717,930 files (195 GB) checked · 891 new, 12,236 changed, 704,803 unchanged · 388 MB added to the storage · took 14m 4s"));
        Assert.Equal((long)(5.5 * (1L << 30)), Checked("5.5 GB"));
        Assert.Equal(812, Checked("812 B"));
        Assert.Null(BackupLiveProgress.CheckedBytes("[progress] 10.0% · Backing up · 5.0 GB of 50 GB"));
        Assert.Null(BackupLiveProgress.CheckedBytes("Backup complete: 1 files (5 GB) checked"));
        // The card's size then comes from the backup, not from the estimate.
        Assert.Equal(195L << 30, BackupProgressService.TryParseSourceSizeBytes(
            "[recap] Backup complete: 717,930 files (195 GB) checked · 1 new, 0 changed, 0 unchanged · 1 B added to the storage · took 0m 01s"));
    }

    private static long? Checked(string size)
        => BackupLiveProgress.CheckedBytes($"[recap] Backup complete: 6 files ({size}) checked · took 0m 01s");

    [Fact]
    public void The_backup_card_receives_the_percentage_and_the_details()
    {
        var progress = new BackupProgressService();
        progress.RegisterRunCells("b1", ["C:\\"], ["Google Drive"]);
        progress.ReportCellStarted("b1", "C:\\", "Google Drive");
        progress.ReportLine("b1", "C:\\", "Google Drive", "[progress] 42.5% · Backing up · 21 GB of 50 GB · 4,200 of 10,000 files · 31 MB/s");
        var snapshot = progress.Snapshot("b1")!;
        var source = snapshot.Sources["C:\\"];
        Assert.Equal(42.5, source.PercentComplete, 1);
        Assert.Equal("Backing up · 21 GB of 50 GB · 4,200 of 10,000 files · 31 MB/s", source.Detail);
    }

    [Fact]
    public void A_finished_backup_ends_with_a_recap_and_a_failed_one_has_none()
    {
        var finished = BackupLiveProgress.FromResticSummary(JsonSerializer.SerializeToElement(new
        {
            message_type = "summary", files_new = 891, files_changed = 12236, files_unmodified = 704803, data_added = 387529000,
            total_files_processed = 717930, total_bytes_processed = 194637000000, total_duration = 844.2, snapshot_id = "abc",
        }))!;
        Assert.Equal("[recap] Backup complete: 717,930 files (181 GB) checked · 891 new, 12,236 changed, 704,803 unchanged · 370 MB added to the storage · took 14m 4s",
            BackupLiveProgress.RecapOf(finished));
        // A failed or stopped run has no summary message, so no recap.
        Assert.Null(BackupLiveProgress.FromResticSummary(JsonDocument.Parse("[]").RootElement.Clone()));
    }

    // ---- U115 (4 November 2026): what a backup's log shows ----

    [Fact]
    public void Time_left_appears_once_data_has_moved_for_a_while()
    {
        var live = new BackupLiveProgress() { EmitEvery = TimeSpan.FromSeconds(5), Smoothing = TimeSpan.Zero };
        var start = new DateTime(2026, 11, 4, 7, 0, 0, DateTimeKind.Utc);
        Assert.DoesNotContain("left", live.NextStatus(Operation(0.1, 5_000_000_000, 50_000_000_000, 1_000, 10_000), start));
        // 40 s later, totals unchanged, 1.2 GB more: 30 MB/s on average, 43.8 GB to go, about 25 min.
        var line = live.NextStatus(Operation(0.124, 6_200_000_000, 50_000_000_000, 1_100, 10_000), start.AddSeconds(40))!;
        Assert.EndsWith(" · 25m left", line);
        Assert.Equal("under a minute left", BackupLiveProgress.TimeLeft(TimeSpan.FromSeconds(40)));
        Assert.Equal("2h 5m left", BackupLiveProgress.TimeLeft(TimeSpan.FromMinutes(125)));
    }

    [Fact]
    public void Time_left_follows_the_recent_pace_not_the_average_since_the_start()
    {
        // local_c, 4 November 2026: the first 88 GB were already stored and
        // went by at hundreds of MB/s; then new data went at about 4.5 MB/s.
        // The average since the start said "23m left".
        var live = new BackupLiveProgress() { EmitEvery = TimeSpan.FromSeconds(5), Smoothing = TimeSpan.Zero };
        var start = new DateTime(2026, 11, 4, 12, 40, 0, DateTimeKind.Utc);
        const long total = 190_000_000_000;
        string? line = null;
        for (var t = 0; t <= 660; t += 30)
        {
            long done = t <= 300 ? 1_000_000_000 + (long)(t / 300.0 * 87_000_000_000) : 88_000_000_000 + (long)((t - 300) * 4_500_000.0);
            line = live.NextStatus(Operation(done / (double)total, done, total, t, 586_638), start.AddSeconds(t)) ?? line;
        }
        // 100.4 GB to go at 4.5 MB/s: about 6 hours, not minutes.
        Assert.Contains(" · 6h ", line);
    }

    /// <summary>U140 (5 November 2026): after minutes of unchanged files, local_c
    /// reached a large changed file and said "2m left" while sending
    /// it at 3.8 MB/s with 18 GB to go. The last minute's slower pace now counts.</summary>
    [Fact]
    public void A_slowdown_lengthens_the_time_left_at_once_and_a_steady_pace_is_unchanged()
    {
        var live = new BackupLiveProgress() { EmitEvery = TimeSpan.FromSeconds(5), Smoothing = TimeSpan.Zero };
        var start = new DateTime(2026, 11, 5, 10, 34, 0, DateTimeKind.Utc);
        const long total = 190_000_000_000;
        string? fast = null, slow = null;
        for (var t = 0; t <= 480; t += 5)
        {
            // 6 minutes of unchanged files at 400 MB/s up to 172 GB, then 3.8 MB/s.
            long done = t <= 360 ? 28_000_000_000 + t * 400_000_000L : 172_000_000_000 + (t - 360) * 3_800_000L;
            var line = live.NextStatus(Operation(done / (double)total, done, total, 300_000 + t, 601_922), start.AddSeconds(t));
            if (t == 330) fast = line;
            if (t == 440) slow = line;
        }
        // Steady fast pace: the minute and the five minutes agree, 30 GB at 400 MB/s.
        Assert.EndsWith(" · 2m left", fast);
        // 80 s into the slow part, 17.7 GB to go at 3.8 MB/s: over an hour, not 2 min.
        Assert.Contains(" · 1h ", slow);
    }

    /// <summary>U463: the bytes stood still while restic went from one
    /// unreadable file to the next: the time left was more than a TimeSpan
    /// holds, and that ended the backup.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void While_the_bytes_stand_still_the_progress_goes_on_without_a_time_left(bool first)
    {
        var live = new BackupLiveProgress() { EmitEvery = TimeSpan.FromSeconds(5), FirstBackup = first };
        var start = new DateTime(2026, 12, 30, 10, 0, 0, DateTimeKind.Utc);
        const long total = 900_000_000_000;
        string? line = null, moving = null;
        for (var t = 0; t <= 7_200; t += 5)
        {
            var done = t <= 400 ? 1_000_000_000 + t * 50_000_000L : 21_000_000_000;
            line = live.NextStatus(Operation(done / (double)total, done, total, 100 + t, 601_922), start.AddSeconds(t));
            Assert.NotNull(line);
            if (t == 400) moving = line;
        }
        Assert.EndsWith(" left", moving);
        if (!first) Assert.DoesNotContain("left", line);
        Assert.Null(BackupLiveProgress.Left(double.PositiveInfinity));
        Assert.Null(BackupLiveProgress.Left(double.NaN));
    }

    /// <summary>U463: the computer's clock set back an hour during a backup
    /// gave a negative time, whose error ended it.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_clock_set_back_does_not_stop_the_progress(bool first)
    {
        var live = new BackupLiveProgress() { EmitEvery = TimeSpan.Zero, FirstBackup = first };
        var start = new DateTime(2026, 12, 30, 10, 0, 0, DateTimeKind.Utc);
        const long total = 900_000_000_000;
        for (var t = 0; t <= 600; t += 5)
        {
            var done = 1_000_000_000 + t * 50_000_000L;
            var at = start.AddSeconds(t >= 150 ? t - 3_600 : t);
            var line = live.NextStatus(Operation(done / (double)total, done, total, 100 + t, 601_922), at);
            if (t < 150) Assert.NotNull(line);
        }
        var (a, b) = (SteadyClock.UtcNow, SteadyClock.UtcNow);
        Assert.True(b >= a);
        Assert.InRange((a - DateTime.UtcNow).Duration(), TimeSpan.Zero, TimeSpan.FromMinutes(5));
    }

    [Fact]
    public void While_nothing_has_moved_no_time_left_is_guessed()
    {
        var live = new BackupLiveProgress() { EmitEvery = TimeSpan.FromSeconds(5), Smoothing = TimeSpan.Zero };
        var start = DateTime.UtcNow;
        live.NextStatus(Operation(0, 0, 12_000_000_000, 0, 18_000), start);
        Assert.DoesNotContain("left", live.NextStatus(Operation(0, 0, 13_000_000_000, 0, 19_000), start.AddMinutes(5)));
    }

    [Fact]
    public void The_recap_names_the_snapshot_it_made()
    {
        var finished = BackupLiveProgress.FromResticSummary(JsonSerializer.SerializeToElement(new
        {
            message_type = "summary", files_new = 1, files_changed = 2, files_unmodified = 3, data_added = 1000,
            total_files_processed = 6, total_bytes_processed = 5000, total_duration = 61.0,
            snapshot_id = "1a2b3c4d5e6f708192a3b4c5d6e7f8091a2b3c4d5e6f708192a3b4c5d6e7f809",
        }))!;
        Assert.EndsWith(" · took 1m 1s · snapshot 1a2b3c4d", BackupLiveProgress.RecapOf(finished));
    }

    [Fact]
    public void Each_changed_file_becomes_a_line_but_folders_and_totals_do_not()
    {
        PlatformTest.WindowsOnly("restic's /C/… paths become drive paths only on Windows");
        Assert.Equal("[file] added: C:\\Users\\me\\new.txt", BackupLiveProgress.FileLine("+    /C/Users/me/new.txt"));
        Assert.Equal("[file] changed: C:\\Users\\me\\report.docx", BackupLiveProgress.FileLine("M    /C/Users/me/report.docx"));
        Assert.Equal("[file] removed: C:\\Users\\me\\old.txt", BackupLiveProgress.FileLine("-    /C/Users/me/old.txt"));
        Assert.Equal("[file] details changed: C:\\Users\\me\\a b.txt", BackupLiveProgress.FileLine("U    /C/Users/me/a b.txt"));
        Assert.Null(BackupLiveProgress.FileLine("+    /C/Users/me/new folder/"));
        Assert.Null(BackupLiveProgress.FileLine("comparing snapshot 1a2b3c4d to 5e6f7081:"));
        Assert.Null(BackupLiveProgress.FileLine("Files:           2 new,     1 removed,     3 changed"));
        Assert.Null(BackupLiveProgress.FileLine("  Added:   12.000 MiB"));
        Assert.Null(BackupLiveProgress.FileLine(""));
    }

    [Fact]
    public void A_first_backup_lists_every_file_from_the_snapshot_listing()
    {
        PlatformTest.WindowsOnly("Windows paths (drive letters, \\\\server shares)");
        Assert.Equal("[file] added: C:\\Users\\me\\Documents\\taxes 2026.pdf", BackupLiveProgress.ListedFileLine(
            "{\"name\":\"taxes 2026.pdf\",\"type\":\"file\",\"path\":\"/C/Users/me/Documents/taxes 2026.pdf\",\"size\":1024,\"struct_type\":\"node\"}"));
        Assert.Null(BackupLiveProgress.ListedFileLine("{\"name\":\"Documents\",\"type\":\"dir\",\"path\":\"/C/Users/me/Documents\",\"struct_type\":\"node\"}"));
        Assert.Null(BackupLiveProgress.ListedFileLine("{\"time\":\"2026-11-04T07:00:00Z\",\"paths\":[\"C:\\\\Users\\\\me\"],\"struct_type\":\"snapshot\"}"));
        Assert.Null(BackupLiveProgress.ListedFileLine("not json"));
        // A long path is kept whole, never shortened.
        var deep = "/C/" + string.Join("/", Enumerable.Repeat("a fairly long folder name", 20)) + "/file.txt";
        Assert.EndsWith("a fairly long folder name\\file.txt", BackupLiveProgress.FileLine("M    " + deep));
        Assert.DoesNotContain("…", BackupLiveProgress.FileLine("M    " + deep));
    }

    [Fact]
    public void The_opening_lines_say_what_the_backup_starts_from()
    {
        var backup = new Backspace.Models.Backup { FiltersText = "-*.tmp\n-*.log", UseVss = true };
        var destination = new Backspace.Models.Destination { Name = "Google Drive" };
        var first = ResticEngine.SetupLines(backup, @"C:\Users\me", destination, null).ToList();
        Assert.Equal("[setup] No completed backup of this folder in «Google Drive» yet: every file is read; what an interrupted attempt already stored isn't sent again.", first[0]);
        // The rules of the text, exactly as restic reads them (U151).
        Assert.StartsWith("[setup] 2 exclusion rules loaded", first[1]);
        // macOS and Linux (U338): the snapshot's line comes once it is taken.
        if (OperatingSystem.IsWindows())
            Assert.Equal("[setup] Shadow copy on: open and locked files are read from a snapshot of the drive.", first[2]);
        else Assert.Equal(2, first.Count);
        backup.UseVss = false;
        Assert.Equal(OperatingSystem.IsWindows() ? "[setup] Shadow copy off: files another program keeps locked may be skipped." : ResticEngine.SnapshotOffLine,
            ResticEngine.SetupLines(backup, @"C:\Users\me", destination, null).Last());
        backup.UseVss = true;
        var when = new DateTime(2026, 11, 3, 18, 40, 0, DateTimeKind.Utc);
        var next = ResticEngine.SetupLines(backup, @"C:\Users\me", destination, ("abcdef0123456789", when)).First();
        Assert.Equal($"[setup] Previous backup to «Google Drive»: {when.ToLocalTime():yyyy-MM-dd HH:mm}, snapshot abcdef01. Only changes are sent.", next);
    }
    /// <summary>U280 (owner, 29 November 2026: "on a first backup it'd make
    /// sense to say backed up"): with no earlier backup, every file read is
    /// backed up.</summary>
    [Fact]
    public void A_first_backup_says_files_backed_up_and_a_later_one_files_checked()
    {
        var sample = new BackupLiveProgress.Sample(19.4, 0, 56_000_000_000, 0, 120_000);
        var first = BackupLiveProgress.Format(sample with { TotalFiles = 472_084, TotalBytes = 317_000_000_000 }, false, 0, null, null, ownTotals: false, firstBackup: true);
        Assert.True(first.Contains("120,000 of 472,084 files backed up (", StringComparison.Ordinal), first);
        Assert.DoesNotContain("checked", first);
        Assert.Equal("295 GB", BackupLiveProgress.CountedTotal(first)); // 317,000,000,000 bytes
        var later = BackupLiveProgress.Format(sample with { TotalFiles = 472_084, TotalBytes = 317_000_000_000 }, false, 0, null, null);
        Assert.True(later.Contains("120,000 of 472,084 files checked (", StringComparison.Ordinal), later);
    }
    /// <summary>U285 (owner, 29 November 2026: "it shows a line every 5s, this
    /// is too much, 10s should be sufficient. And the time left varies way too
    /// much"). local_c's run swung from 6 hours to 1 day 18 hours and back
    /// within minutes while it uploaded at a steady 3 to 4 MB/s.</summary>
    [Fact]
    public void A_line_every_10_seconds_and_a_time_left_that_eases_instead_of_jumping()
    {
        var start = new DateTime(2026, 11, 29, 8, 0, 0, DateTimeKind.Utc);
        var live = new BackupLiveProgress();
        Assert.Equal(TimeSpan.FromSeconds(10), live.EmitEvery);
        Assert.NotNull(live.NextStatus(Operation(0.10, 10_000_000_000, 100_000_000_000, 1_000, 10_000), start));
        Assert.Null(live.NextStatus(Operation(0.11, 11_000_000_000, 100_000_000_000, 1_100, 10_000), start.AddSeconds(5)));
        Assert.NotNull(live.NextStatus(Operation(0.12, 12_000_000_000, 100_000_000_000, 1_200, 10_000), start.AddSeconds(10)));

        // The estimates of local_c's log, 10 s apart: 15h, 11h, 6h, 1d 18h, 16h.
        var smooth = new BackupLiveProgress();
        var shown = new System.Collections.Generic.List<double>();
        var estimates = new[] { 15.0, 11.1, 6.4, 42.0, 16.2, 14.9, 6.5, 17.5 };
        for (var i = 0; i < estimates.Length; i++)
            shown.Add(smooth.Smoothed(TimeSpan.FromHours(estimates[i]), start.AddSeconds(10 * i))!.Value.TotalHours);
        Assert.Equal(15.0, shown[0], 1);
        // Each step moves it by a small share of the jump: never below 13 h nor above 17 h.
        Assert.All(shown, h => Assert.InRange(h, 13, 17));
        // A lasting change still shows within minutes: 20 h for 10 minutes.
        double last = 0;
        for (var i = 8; i < 68; i++) last = smooth.Smoothed(TimeSpan.FromHours(20), start.AddSeconds(10 * i))!.Value.TotalHours;
        Assert.InRange(last, 19, 20);
        // The negative case: without smoothing, the swing shows as it comes.
        var raw = new BackupLiveProgress { Smoothing = TimeSpan.Zero };
        raw.Smoothed(TimeSpan.FromHours(15), start);
        Assert.Equal(42.0, raw.Smoothed(TimeSpan.FromHours(42), start.AddSeconds(10))!.Value.TotalHours, 1);
    }

    /// <summary>U315 (5 December 2026): on a tester's first backup the time
    /// left swung between about 4 hours and 4 days within the hour, as restic
    /// passed from folders of large files to folders of small ones, though the
    /// pace over half an hour hardly changed. Here the pace alternates every
    /// 6 minutes between 40 MB/s and 0.5 MB/s: once half an hour is measured,
    /// the time left stays within 40% of the real one. The same pattern on a
    /// later backup keeps following the slowdowns at once (U140), which is
    /// what made the first backup's estimate swing.</summary>
    [Fact]
    public void A_first_backup_s_time_left_holds_steady_when_its_pace_alternates()
    {
        const long total = 150L << 30;
        static double Rate(double second) => (int)(second / 360) % 2 == 0 ? 40e6 : 0.5e6;
        // Bytes done after each 10-second step, and when the backup really ends.
        var done = new System.Collections.Generic.List<long> { 0 };
        while (done[^1] < total) done.Add(Math.Min(total, done[^1] + (long)(Rate((done.Count - 1) * 10) * 10)));
        var end = (done.Count - 1) * 10;
        static TimeSpan? Left(string? line) => line?.Contains("under a minute left", StringComparison.Ordinal) == true ? null : BackupLiveProgress.LeftOf(line ?? "");
        double WorstRatio(bool firstBackup)
        {
            var live = new BackupLiveProgress { EmitEvery = TimeSpan.FromSeconds(10), FirstBackup = firstBackup };
            var start = new DateTime(2026, 12, 4, 20, 0, 0, DateTimeKind.Utc);
            var worst = 1.0;
            for (var step = 1; step < done.Count; step++)
            {
                var line = live.NextStatus(new BackupLiveProgress.Sample(100.0 * done[step] / total, total, done[step], 400_000, step * 50), start.AddSeconds(step * 10));
                if (step * 10 < 1800 || Left(line) is not { } shown) continue;
                var real = end - step * 10;
                if (real < 1800) continue; // the last half hour: a few minutes either way is a large share
                worst = Math.Max(worst, Math.Max(shown.TotalSeconds / real, real / Math.Max(60, shown.TotalSeconds)));
            }
            return worst;
        }
        var first = WorstRatio(firstBackup: true);
        Assert.True(first < 1.4, $"A first backup's time left was off by up to {first:0.0}x.");
        // The pattern does swing the five-minute pace: without the long pace the estimate is far off.
        var later = WorstRatio(firstBackup: false);
        Assert.True(later > 3, $"The test's pace doesn't vary enough to show anything ({later:0.00}x, first {first:0.00}x).");
    }
    /// <summary>U315 (owner, 5 December 2026): D:\ resumed after an interrupted
    /// first backup to Google Drive read its stored part again at the disk's
    /// pace and said "29m left" for 504 GB. Read again, stored data
    /// goes at the disk's pace; the rest at the pace of new data.</summary>
    [Fact]
    public void A_resumed_first_backup_counts_the_stored_part_apart_from_new_data()
    {
        const long gb = 1L << 30, mb = 1L << 20;
        long total = 622 * gb, sent = 0, done = 0;
        var live = new BackupLiveProgress(() => total, () => sent)
            { EmitEvery = TimeSpan.FromSeconds(10), Smoothing = TimeSpan.Zero, FirstBackup = true, StoredBefore = 100 * gb, NewDataPaceBefore = 5.0 * mb };
        var reached = new System.Collections.Generic.List<(long Bytes, double? Pace)>();
        live.Reached = (b, p) => reached.Add((b, p));
        var t = new DateTime(2026, 12, 5, 20, 0, 0, DateTimeKind.Utc);
        string? line = null;
        // Stored data read again at 300 MB/s, nothing sent: 60 GB in.
        for (var step = 0; done < 60 * gb; step++)
        {
            done += 3000 * mb; t = t.AddSeconds(10);
            line = live.NextStatus(new BackupLiveProgress.Sample(100.0 * done / total, total, done, 40_000, step), t) ?? line;
        }
        Assert.Contains(" · " + BackupLiveProgress.RereadingText + " · ", line);
        Assert.EndsWith(" left", line); // the time left comes last
        // 40 GB at 300 MB/s (2 min), then 522 GB at 5 MB/s: about 29h 40m, not minutes.
        var left = BackupLiveProgress.LeftOf(line!)!.Value;
        Assert.InRange(left.TotalHours, 29, 31);
        // New data from 100 GB on, read and sent at 5 MB/s for 20 minutes.
        done = 100 * gb;
        for (var step = 0; step < 120; step++)
        {
            done += 50 * mb; sent += 50 * mb; t = t.AddSeconds(10);
            line = live.NextStatus(new BackupLiveProgress.Sample(100.0 * done / total, total, done, 40_000, 1000 + step), t) ?? line;
        }
        Assert.DoesNotContain(BackupLiveProgress.RereadingText, line);
        Assert.InRange(BackupLiveProgress.LeftOf(line!)!.Value.TotalHours, 28, 30); // ~516 GB at 5 MB/s
        // How far it read and its pace are kept for the next attempt.
        Assert.True(reached.Last().Bytes >= 105 * gb);
        Assert.InRange(reached.Last().Pace ?? 0, 4.5 * mb, 5.5 * mb);
    }

    /// <summary>Christine's copy: an attempt before 1.1.95 recorded nothing.
    /// Stored data read again with nothing sent shows no time left (not the
    /// disk's pace); once new data is sent, its pace.</summary>
    [Fact]
    public void Data_read_again_without_upload_never_sets_the_pace()
    {
        const long gb = 1L << 30, mb = 1L << 20;
        long total = 622 * gb, sent = 0, done = 0;
        var live = new BackupLiveProgress(() => total, () => sent) { EmitEvery = TimeSpan.FromSeconds(10), Smoothing = TimeSpan.Zero, FirstBackup = true };
        var t = new DateTime(2026, 12, 5, 20, 0, 0, DateTimeKind.Utc);
        string? line = null;
        for (var step = 0; step < 60; step++) // 10 minutes at 300 MB/s, nothing sent
        {
            done += 3000 * mb; t = t.AddSeconds(10);
            line = live.NextStatus(new BackupLiveProgress.Sample(100.0 * done / total, total, done, 40_000, step), t) ?? line;
        }
        Assert.Contains(BackupLiveProgress.RereadingText, line);
        Assert.Null(BackupLiveProgress.LeftOf(line!));
        for (var step = 0; step < 120; step++) // then 20 minutes of new data at 5 MB/s
        {
            done += 50 * mb; sent += 50 * mb; t = t.AddSeconds(10);
            line = live.NextStatus(new BackupLiveProgress.Sample(100.0 * done / total, total, done, 40_000, 100 + step), t) ?? line;
        }
        var remaining = (total - done) / (5.0 * mb) / 3600;
        Assert.InRange(BackupLiveProgress.LeftOf(line!)!.Value.TotalHours, remaining * 0.9, remaining * 1.1);
    }
}
