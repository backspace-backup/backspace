using System;
using Backspace.Services;
using Xunit;

namespace Backspace.Tests.Services;

/// <summary>
/// Pin the Engine stdout → progress percentage parser. The format
/// changes occasionally across CLI versions; if a future release shifts
/// "Uploaded chunk N size M, V MB/s HH:MM:SS X.X%" to something
/// incompatible, these tests will catch it before the live progress
/// bar in the BackupCard goes silently dead.
/// </summary>
public class BackupProgressServiceTests
{
    [Fact]
    public void ReportLine_ParsesUploadedChunkPercent()
    {
        var svc = new BackupProgressService();
        svc.ReportCellStarted("b1", "C:\\src", "Dropbox");
        svc.ReportLine("b1", "C:\\src",
            "Uploaded chunk 1 size 4194304, 2.84MB/s 00:00:00 12.5%");

        var snap = svc.Snapshot("b1");
        Assert.NotNull(snap);
        Assert.Single(snap!.Sources);
        Assert.Equal(12.5, snap.Sources["C:\\src"].PercentComplete, 1);
        Assert.True(snap.Sources["C:\\src"].IsRunning);
    }

    [Fact]
    public void ReportLine_PercentIsMonotonic()
    {
        // A late-arriving line out of order MUST NOT walk progress
        // backward — the UI would visibly stutter and confuse the user.
        var svc = new BackupProgressService();
        svc.ReportCellStarted("b1", "C:\\src", "Dropbox");
        svc.ReportLine("b1", "C:\\src", "Uploaded chunk 1 size 4194304, 1MB/s 00:00:00 25.0%");
        svc.ReportLine("b1", "C:\\src", "Uploaded chunk 2 size 4194304, 1MB/s 00:00:00 5.0%");

        var snap = svc.Snapshot("b1")!;
        Assert.Equal(25.0, snap.Sources["C:\\src"].PercentComplete, 1);
    }

    [Fact]
    public void ReportLine_NonProgressLines_AreIgnored()
    {
        var svc = new BackupProgressService();
        svc.ReportCellStarted("b1", "C:\\src", "Dropbox");
        svc.ReportLine("b1", "C:\\src", "Backup for /repo at revision 12 started");
        svc.ReportLine("b1", "C:\\src", "");

        var snap = svc.Snapshot("b1")!;
        // No percentage parsed — but the cell-start kept it at 0.
        Assert.Equal(0.0, snap.Sources["C:\\src"].PercentComplete);
    }

    [Fact]
    public void Before_restics_first_progress_the_bar_moves_and_the_card_says_what_it_waits_for()
    {
        // U252: a run sat at a silent 0% for three minutes. The first 2% of the
        // bar fills over the time the last backup needed; the card says what
        // happens, how long so far and how long it usually takes; restic's own
        // progress fills the rest.
        var now = new DateTime(2026, 11, 14, 12, 0, 0, DateTimeKind.Utc);
        var announced = new System.Collections.Generic.List<string>();
        using var prep = new BackupPreparation("plan", announced.Add, lastSeconds: 40, now: () => now);
        var svc = new BackupProgressService();
        svc.ReportCellStarted("b1", "C:\\", "Dropbox");
        BackupProgressService.CellProgress Detail() => svc.Snapshot("b1")!.Sources["C:\\"].Cells["Dropbox"];

        prep.Step("Looking for the previous backup");
        svc.ReportLine("b1", "C:\\", "Dropbox", announced[^1]);
        // One plain wording for the whole preparation (owner, 15 November 2026);
        // each step goes to the run's log as it starts.
        Assert.Equal("Preparing the backup · 0s", Detail().Detail);
        Assert.Contains("Looking for the previous backup…", announced);
        Assert.Equal(0, Detail().PercentComplete, 1);

        now = now.AddSeconds(20);
        prep.Step(ResticEngine.PreparingText(new Backspace.Models.Backup { UseVss = true }, "C:\\"));
        svc.ReportLine("b1", "C:\\", "Dropbox", announced[^1]);
        Assert.Equal("Preparing the backup · 20s", Detail().Detail);
        Assert.Contains(announced, l => l.StartsWith("Reading the backup's index", StringComparison.Ordinal) && l.EndsWith('…'));
        Assert.Equal(0.9, Detail().PercentComplete, 1); // half the usual time: 45% of the 2%

        // Longer than usual: still moving, never reaching 2%.
        now = now.AddSeconds(160);
        Assert.StartsWith("[progress] 1.9", prep.Line());
        Assert.EndsWith("Preparing the backup · 3m", prep.Line());
        Assert.DoesNotContain("usually", prep.Line());

        // Restic reports 0.4%: the bar continues from 2%, and the waiting text is gone.
        svc.ReportLine("b1", "C:\\", "Dropbox", BackupPreparation.Rescale("[progress] 0.4% · Backing up · 2,338 of ~534,749 files checked (~172 GB)"));
        Assert.Equal(2.4, Detail().PercentComplete, 1);
        Assert.StartsWith("Backing up", Detail().Detail);
        Assert.Equal("[progress] 100.0% · Done", BackupPreparation.Rescale("[progress] 100.0% · Done"));

        // Never measured: no "usually", the default pace.
        using var first = new BackupPreparation("other", _ => { }, lastSeconds: null, now: () => now);
        first.Step("Reading the backup's index");
        Assert.DoesNotContain("usually", first.Line());
    }

    [Fact]
    public void ReportCellEnded_ClampsTo100OnSuccess()
    {
        var svc = new BackupProgressService();
        svc.ReportCellStarted("b1", "C:\\src", "Dropbox");
        svc.ReportLine("b1", "C:\\src", "Uploaded chunk 1 size 4194304, 1MB/s 00:00:00 87.5%");
        svc.ReportCellEnded("b1", "C:\\src", success: true);

        var snap = svc.Snapshot("b1")!;
        Assert.Equal(100.0, snap.Sources["C:\\src"].PercentComplete, 1);
        Assert.False(snap.Sources["C:\\src"].IsRunning);
    }

    [Fact]
    public void Overall_AveragesPerSourcePercents()
    {
        var svc = new BackupProgressService();
        svc.ReportCellStarted("b1", "A", "X");
        svc.ReportCellStarted("b1", "B", "X");
        svc.ReportLine("b1", "A", "Uploaded chunk 1 0.0%");
        svc.ReportLine("b1", "A", "Uploaded chunk 2 50.0%");
        svc.ReportLine("b1", "B", "Uploaded chunk 1 100.0%");

        var snap = svc.Snapshot("b1")!;
        // Plain average — A=50, B=100 → 75
        Assert.Equal(75.0, snap.OverallPercent, 1);
    }

    [Fact]
    public void Updated_FiresOnEachReport()
    {
        var svc = new BackupProgressService();
        var fired = 0;
        svc.Updated += _ => fired++;
        svc.ReportCellStarted("b1", "src", "dst");
        svc.ReportLine("b1", "src", "Uploaded chunk 1 50%");
        svc.ReportCellEnded("b1", "src", true);
        Assert.True(fired >= 3);
    }

    [Fact]
    public void Overall_PartialWeights_FallsBackToEqualWeighting_NotCollapse()
    {
        // The user reported a card showing source 1 at 13%, source 2
        // at 0%, and Overall stuck at 0% — the math 13×1 + 0×huge ÷
        // (1 + huge) collapsed because we mixed a "1" fallback weight
        // for the unweighted source with a real-bytes weight for the
        // other. Pin that the partial-weights state DOES NOT happen:
        // when ANY source is missing a weight, every source is
        // weighted equally so a 13%/0% split shows ~6.5%, not ~0%.
        var svc = new BackupProgressService();
        // Two sources, two destinations → 4 cells.
        svc.RegisterRunCells("b1",
            sourcePaths: new[] { "A", "B" },
            destinationNames: new[] { "X", "Y" },
            // PARTIAL: only B has a weight. A is missing — exactly
            // the bug scenario from the SizeProbe cache.
            sourceSizeBytes: new System.Collections.Generic.Dictionary<string, long> { ["B"] = 50_000_000 });
        // ReportLine routes by (backupId, sourcePath); we need to
        // also pass the destination so it lands on a specific cell.
        // Use the explicit-destination overload.
        svc.ReportLine("b1", "A", "X", "Uploaded chunk 1 size 4194304, 2.84MB/s 00:00:00 26.0%");
        // Other cells stay at 0%.

        var snap = svc.Snapshot("b1")!;
        // Source A: avg of cells [26%, 0%] = 13%.
        Assert.Equal(13.0, snap.Sources["A"].PercentComplete, 1);
        // Source B: 0%.
        Assert.Equal(0.0, snap.Sources["B"].PercentComplete, 1);
        // Overall: equal weighting (because A has no weight) →
        // (13 + 0) / 2 = 6.5%. NOT 0% (the bug shape).
        Assert.True(snap.OverallPercent > 5.0,
            $"Overall collapsed to {snap.OverallPercent}% — partial-weights bug is back; should be ~6.5%.");
        Assert.True(snap.OverallPercent < 8.0,
            $"Overall = {snap.OverallPercent}% is higher than the equal-weight max; weighting math is off.");
    }

    [Fact]
    public void ReportCellStarted_ClearsStalePhase_FromPriorRun()
    {
        // The user reported the BackupCard's phase chip showed
        // "Pruning…" the moment they started a backup — long
        // before any prune phase actually ran. Root cause was
        // CellProgress instances being reused across runs (keyed
        // by destination name) with their Phase string sticking
        // to whatever the last marker was — typically "Checking"
        // or "Pruning" because the backup pipeline ends with
        // backup→prune→check. ReportCellStarted now wipes Phase
        // back to empty so the chip stays blank until restic
        // emits the first marker of the NEW run.
        var svc = new BackupProgressService();

        // Simulate a previous run that ended on the Check phase.
        svc.ReportCellStarted("b1", "src", "dest");
        svc.ReportLine("b1", "src", "dest", "10:00:00 --- Backup ---");
        svc.ReportLine("b1", "src", "dest", "Uploaded chunk 1 size 4194304, 2.84MB/s 00:00:00 100.0%");
        svc.ReportLine("b1", "src", "dest", "10:00:30 --- Prune ---");
        svc.ReportLine("b1", "src", "dest", "10:01:00 --- Check ---");
        svc.ReportCellEnded("b1", "src", "dest", success: true);

        var midSnap = svc.Snapshot("b1")!;
        // Sanity: the cell DID record a "Checking" phase from
        // the prior run.
        Assert.Equal("Checking", midSnap.Sources["src"].Cells["dest"].Phase);

        // Now start a NEW run on the same (source, destination) pair.
        svc.ReportCellStarted("b1", "src", "dest");

        var freshSnap = svc.Snapshot("b1")!;
        // Phase MUST be wiped — the new run hasn't emitted any
        // phase marker yet, so the UI chip should stay blank.
        Assert.Equal("", freshSnap.Sources["src"].Cells["dest"].Phase);
    }

    [Fact]
    public void Overall_AllWeighted_UsesByteWeightedAverage()
    {
        // When every source has a real weight, byte-weighted mode
        // kicks in: a 100 GB source dominates a 100 MB source. Pin
        // that this path still works — the partial-weights guard
        // only falls back to equal-weight when at least one source
        // is unweighted.
        var svc = new BackupProgressService();
        svc.RegisterRunCells("b1",
            sourcePaths: new[] { "Big", "Tiny" },
            destinationNames: new[] { "X" },
            sourceSizeBytes: new System.Collections.Generic.Dictionary<string, long>
            {
                ["Big"]  = 100L * 1024 * 1024 * 1024,  // 100 GB
                ["Tiny"] = 100L * 1024 * 1024,          // 100 MB
            });
        svc.ReportLine("b1", "Big", "X", "Uploaded chunk 1 size 4194304, 2.84MB/s 00:00:00 50.0%");
        // Tiny stays at 0%.

        var snap = svc.Snapshot("b1")!;
        // Big: 50%, weight 100 GB. Tiny: 0%, weight 100 MB.
        // Weighted: ~50% (Big dominates).
        Assert.True(snap.OverallPercent > 49.0,
            $"Big-source-dominates expected ~50% but got {snap.OverallPercent}%.");
    }

    [Fact]
    public void RegisterRunCells_resetsMonotonicOverallFloor_acrossBackToBackRuns()
    {
        // Regression for the percent-floor bug: if a user kicks off a
        // backup, it completes, and they hit Run Again within 5s
        // (before the purge timer evicts the BackupProgress instance),
        // the second run starts on the SAME BackupProgress carrying
        // the prior run's terminal _overallFloor (often 100%).
        // RecomputeOverall's monotonic clamp would then silently pin
        // the new run's Overall at the stale floor, so the bar
        // appeared stuck at 100% even while cells were at 5%.
        // RegisterRunCells must reset the floor on every new run.
        var svc = new BackupProgressService();
        svc.RegisterRunCells("b1",
            sourcePaths: new[] { "S" },
            destinationNames: new[] { "D" });
        svc.ReportLine("b1", "S", "D", "Uploaded chunk 1 size 4194304, 2.84MB/s 00:00:00 100.0%");
        svc.ReportCellEnded("b1", "S", "D", success: true);
        var endOfFirstRun = svc.Snapshot("b1")!;
        Assert.True(endOfFirstRun.OverallPercent >= 99.0,
            $"First run should end near 100% but got {endOfFirstRun.OverallPercent}%.");

        // Fast re-run — the entry is still in _state. Without the
        // floor reset, the next ReportLine's 5% would be clamped to
        // the prior 100%.
        svc.RegisterRunCells("b1",
            sourcePaths: new[] { "S" },
            destinationNames: new[] { "D" });
        svc.ReportCellStarted("b1", "S", "D");
        svc.ReportLine("b1", "S", "D", "Uploaded chunk 1 size 4194304, 2.84MB/s 00:00:00 5.0%");

        var startOfSecondRun = svc.Snapshot("b1")!;
        Assert.True(startOfSecondRun.OverallPercent < 50.0,
            $"Second run's start should reflect ~5%, not the prior run's floor. Got {startOfSecondRun.OverallPercent}%.");
    }

    /// <summary>U318 (5 December 2026): a tester's backup of C:\ reached the file
    /// "100%_Opaque.myb", which set C:\ to 100% with 13% of it still to go, and
    /// the backup of C:\ and D:\ sat at 50% for hours. Only a progress line
    /// moves the bar; a file's name, or restic's error record, never does.</summary>
    [Fact]
    public void A_file_named_with_a_percentage_does_not_move_the_bar()
    {
        var svc = new BackupProgressService();
        svc.RegisterRunCells("b1", [@"C:\", @"D:\"], ["Google Drive"]);
        svc.ReportCellStarted("b1", @"C:\", "Google Drive");
        svc.ReportLine("b1", @"C:\", "Google Drive", "[progress] 86.9% · Backing up · 436,022 of ~446,896 files backed up (122 of ~141 GB)");
        svc.ReportLine("b1", @"C:\", "Google Drive", @"[file] New · C:\Program Files\GIMP 2\brushes\ramon\100%_Opaque.myb · 0 B uploaded");
        svc.ReportLine("b1", @"C:\", "Google Drive", @"[restic] {""message_type"":""error"",""item"":""C:\\100% sure.txt""}");
        svc.ReportLine("b1", @"C:\", "Google Drive", @"[file] New · C:\Notes\Indexing ideas.txt · 2 KB uploaded");
        var snap = svc.Snapshot("b1")!;
        Assert.Equal(86.9, snap.Sources[@"C:\"].PercentComplete, 1);
        Assert.StartsWith("Backing up · 436,022", snap.Sources[@"C:\"].Cells["Google Drive"].Detail);
        // D:\'s size isn't known: both sources weigh the same.
        Assert.Equal(43.45, snap.OverallPercent, 1);
        // restic's own status lines still count.
        svc.ReportCellStarted("b1", @"D:\", "Google Drive");
        svc.ReportLine("b1", @"D:\", "Google Drive", "[0:01] 42.00%  42 files 42 B, total 100 files 100 B, 0 errors");
        Assert.Equal(42, svc.Snapshot("b1")!.Sources[@"D:\"].PercentComplete, 1);
    }

    [Fact]
    public void A_progress_line_s_size_and_time_left_are_read_back()
    {
        Assert.Equal(141L << 30, BackupLiveProgress.SourceBytes("Backing up · 355,372 of ~446,896 files backed up (92 of ~141 GB) · 2h 10m left"));
        Assert.Equal(190L << 30, BackupLiveProgress.SourceBytes("Backing up · 504,701 of 601,922 files checked (190 GB) · 1.0 of ~9.0 GB changed files backed up"));
        Assert.Null(BackupLiveProgress.SourceBytes("Backing up · 1,200 files checked (4.8 GB)"));
        Assert.Equal(new TimeSpan(2, 10, 0), BackupLiveProgress.LeftOf("x · 2h 10m left"));
        Assert.Equal(new TimeSpan(1, 4, 0, 0), BackupLiveProgress.LeftOf("x · 1d 4h left"));
        Assert.Equal(TimeSpan.FromMinutes(23), BackupLiveProgress.LeftOf("x · 23m left"));
        Assert.Equal(TimeSpan.FromSeconds(30), BackupLiveProgress.LeftOf("x · under a minute left"));
        Assert.Null(BackupLiveProgress.LeftOf("Backing up · 1,200 files checked"));
        foreach (var minutes in new[] { 0.5, 7, 125, 1500, 4000 })
        {
            var said = BackupLiveProgress.TimeLeft(TimeSpan.FromMinutes(minutes));
            Assert.Equal(said, BackupLiveProgress.TimeLeft(BackupLiveProgress.LeftOf(said)!.Value));
        }
    }

    /// <summary>U315: the whole backup's line adds the sources still to come at
    /// the pace of the last half hour to the running source's own time left.</summary>
    [Fact]
    public void The_whole_backup_s_time_left_adds_the_sources_to_come()
    {
        var clock = new DateTime(2026, 12, 5, 9, 0, 0, DateTimeKind.Utc);
        var real = BackupProgressService.UtcNow;
        BackupProgressService.UtcNow = () => clock;
        try
        {
            const long gb = 1L << 30;
            var svc = new BackupProgressService();
            svc.RegisterRunCells("b1", [@"C:\", @"D:\"], ["Drive"], new System.Collections.Generic.Dictionary<string, long> { [@"C:\"] = 100 * gb, [@"D:\"] = 300 * gb });
            svc.ReportCellStarted("b1", @"C:\", "Drive");
            svc.ReportLine("b1", @"C:\", "Drive", "[progress] 10.0% · Backing up · 1 of ~2 files backed up (10 of ~100 GB) · 1h 30m left");
            // Under a minute of pace: no time left for the whole yet.
            Assert.Equal("10 of ~400 GB", svc.Snapshot("b1")!.Whole);
            clock = clock.AddMinutes(30);
            // 30 GB in 30 minutes: 1 GB a minute; 300 GB of D:\ to come, 5 hours, plus C:\'s hour.
            svc.ReportLine("b1", @"C:\", "Drive", "[progress] 40.0% · Backing up · 1 of ~2 files backed up (40 of ~100 GB) · 1h left");
            Assert.Equal("40 of ~400 GB · 6h left", svc.Snapshot("b1")!.Whole);
            // One source: no whole line.
            svc.RegisterRunCells("b2", [@"C:\"], ["Drive"], new System.Collections.Generic.Dictionary<string, long> { [@"C:\"] = 100 * gb });
            svc.ReportCellStarted("b2", @"C:\", "Drive");
            svc.ReportLine("b2", @"C:\", "Drive", "[progress] 40.0% · Backing up · 1 of ~2 files backed up (40 of ~100 GB) · 1h left");
            Assert.Equal("", svc.Snapshot("b2")!.Whole);
        }
        finally { BackupProgressService.UtcNow = real; }
    }
    [Fact]
    public void A_size_counted_during_the_run_completes_the_whole_backup_s_line()
    {
        // U315 (owner, 5 December 2026): a first backup run by the background
        // service knew neither size; the card fell back to the running drive's own line.
        const long gb = 1L << 30;
        var svc = new BackupProgressService();
        svc.RegisterRunCells("b1", [@"C:\", @"D:\"], ["Drive"], new System.Collections.Generic.Dictionary<string, long>());
        svc.ReportCellStarted("b1", @"C:\", "Drive");
        svc.ReportLine("b1", @"C:\", "Drive", "[progress] 61.0% · Checking · 281,000 of ~458,000 files checked (86 of ~141 GB) · 8m left");
        Assert.Equal("", svc.Snapshot("b1")!.Whole); // the second drive's size unknown
        svc.LearnSourceWeight("b1", @"D:\", 622 * gb);
        Assert.StartsWith("86 of ~763 GB", svc.Snapshot("b1")!.Whole);
        // A known size is kept: the first drive's, from its progress line.
        svc.LearnSourceWeight("b1", @"C:\", 1 * gb);
        Assert.StartsWith("86 of ~763 GB", svc.Snapshot("b1")!.Whole);
    }

    [Fact]
    public void The_bar_follows_the_sizes_once_known_even_below_what_it_showed()
    {
        // U315 (owner, 5 December 2026): C:\ (146 GB) done, D:\ (622 GB) at 19%,
        // and the bar said 51%. Before D:\'s size was known both weighed the
        // same: C:\ done read 50%, and the bar never went below that again.
        const long gb = 1L << 30;
        var svc = new BackupProgressService();
        svc.RegisterRunCells("b1", [@"C:\", @"D:\"], ["Drive"], new System.Collections.Generic.Dictionary<string, long> { [@"C:\"] = 146 * gb });
        svc.ReportCellStarted("b1", @"C:\", "Drive");
        svc.ReportLine("b1", @"C:\", "Drive", "[progress] 99.0% · Backing up · 9 of ~10 files backed up (145 of ~146 GB) · 1m left");
        svc.ReportCellEnded("b1", @"C:\", "Drive", success: true);
        Assert.Equal(50, svc.Snapshot("b1")!.OverallPercent, 1); // sizes unknown: each source counts the same
        svc.ReportCellStarted("b1", @"D:\", "Drive");
        svc.ReportLine("b1", @"D:\", "Drive", "[progress] 19.0% · Backing up · 1,000 of ~5,000 files backed up (118 of ~622 GB) · 3h left");
        // (146 + 118) / 768: about 34%, as the line says.
        var snap = svc.Snapshot("b1")!;
        Assert.InRange(snap.OverallPercent, 34, 35);
        Assert.StartsWith("264 of ~768 GB", snap.Whole);
        // Within one weighting the bar still never goes back.
        svc.ReportLine("b1", @"D:\", "Drive", "[progress] 18.0% · Backing up · 1,000 of ~5,000 files backed up (112 of ~622 GB) · 3h left");
        Assert.InRange(svc.Snapshot("b1")!.OverallPercent, 34, 35);
    }
    [Fact]
    public void Data_read_again_is_no_pace_for_the_sources_to_come()
    {
        // U315 (owner, 5 December 2026): a resumed first backup reads again
        // what was stored at the disk's pace; the sources to come go at the
        // pace of new data, never that one.
        var clock = new DateTime(2026, 12, 5, 9, 0, 0, DateTimeKind.Utc);
        var real = BackupProgressService.UtcNow;
        BackupProgressService.UtcNow = () => clock;
        try
        {
            const long gb = 1L << 30;
            var svc = new BackupProgressService();
            svc.RegisterRunCells("b1", [@"C:\", @"D:\"], ["Drive"], new System.Collections.Generic.Dictionary<string, long> { [@"C:\"] = 100 * gb, [@"D:\"] = 300 * gb });
            svc.ReportCellStarted("b1", @"C:\", "Drive");
            // 60 GB read again in 10 minutes.
            for (var m = 1; m <= 10; m++)
            {
                clock = clock.AddMinutes(1);
                svc.ReportLine("b1", @"C:\", "Drive", $"[progress] {6 * m}.0% · Backing up · 1 of ~2 files backed up ({6 * m} of ~100 GB) · " + BackupLiveProgress.RereadingText + " · 8h left");
            }
            Assert.Equal("60 of ~400 GB", svc.Snapshot("b1")!.Whole); // no pace for D:\ yet
            // Then new data, 1 GB a minute for 30 minutes.
            for (var m = 1; m <= 30; m++)
            {
                clock = clock.AddMinutes(1);
                svc.ReportLine("b1", @"C:\", "Drive", $"[progress] {60 + m}.0% · Backing up · 1 of ~2 files backed up ({60 + m} of ~100 GB) · 1h left");
            }
            // C:\ says 1h; D:\ 300 GB at 1 GB a minute, 5h more: 6h (with the 60 GB read again in the pace, about 3h).
            var whole = svc.Snapshot("b1")!.Whole;
            var left = BackupLiveProgress.LeftOf(whole)!.Value;
            Assert.InRange(left.TotalHours, 5.8, 6.2);
            Assert.StartsWith("90 of ~400 GB", whole);
        }
        finally { BackupProgressService.UtcNow = real; }
    }

    [Fact]
    public void The_whole_line_says_the_files_the_size_the_speed_and_the_time_left()
    {
        // U324 (owner, 5 December 2026): "show total progress (files processed
        // vs total files, and size processed vs total size, speed if
        // meaningful so we can see if it has stalled or is abnormally slow,
        // time left)". 1.1.95 said only "265 of ~768 GB · 1d 14h left".
        var clock = new DateTime(2026, 12, 5, 9, 0, 0, DateTimeKind.Utc);
        var real = BackupProgressService.UtcNow;
        BackupProgressService.UtcNow = () => clock;
        try
        {
            const long gb = 1L << 30;
            var svc = new BackupProgressService();
            svc.RegisterRunCells("b1", [@"C:\", @"D:\"], ["Google Drive"], new System.Collections.Generic.Dictionary<string, long> { [@"C:\"] = 146 * gb, [@"D:\"] = 622 * gb });
            // C:'s files known from Backspace's count; D:'s from its own line.
            svc.LearnSourceFiles("b1", @"C:\", 281_000);
            svc.ReportCellStarted("b1", @"C:\", "Google Drive");
            svc.ReportCellEnded("b1", @"C:\", "Google Drive", success: true);
            svc.ReportCellStarted("b1", @"D:\", "Google Drive");
            clock = clock.AddMinutes(1);
            svc.ReportLine("b1", @"D:\", "Google Drive", "[progress] 19.0% · Backing up · 40,000 of 177,000 files backed up (118 of 622 GB) · 20 GB of new data uploaded, 5.1 MB/s · 1d 4h left");
            var whole = svc.Snapshot("b1")!.Whole;
            Assert.StartsWith("321,000 of ~458,000 files backed up · 264 of ~768 GB · 5.1 MB/s · 1d 4h left", whole);
            // Nothing sent (data read again): no speed, rather than a wrong one.
            clock = clock.AddMinutes(1);
            svc.ReportLine("b1", @"D:\", "Google Drive", "[progress] 19.5% · Backing up · 41,000 of 177,000 files backed up (121 of 622 GB) · " + BackupLiveProgress.RereadingText + " · 1d 4h left");
            Assert.DoesNotContain("/s", svc.Snapshot("b1")!.Whole);
            Assert.StartsWith("322,000 of ~458,000 files", svc.Snapshot("b1")!.Whole);
        }
        finally { BackupProgressService.UtcNow = real; }
    }

    /// <summary>U463: the clock set back an hour, with several sources, made
    /// every later line throw, and the backup ended.</summary>
    [Fact]
    public void A_clock_set_back_does_not_end_a_backup_of_several_sources()
    {
        var clock = new DateTime(2026, 12, 30, 9, 0, 0, DateTimeKind.Utc);
        var real = BackupProgressService.UtcNow;
        BackupProgressService.UtcNow = () => clock;
        try
        {
            const long gb = 1L << 30;
            var svc = new BackupProgressService();
            svc.RegisterRunCells("b1", [@"C:\", @"D:\"], ["Drive"], new System.Collections.Generic.Dictionary<string, long> { [@"C:\"] = 100 * gb, [@"D:\"] = 600 * gb });
            svc.ReportCellStarted("b1", @"C:\", "Drive");
            for (var i = 1; i <= 60; i++)
            {
                clock = i == 30 ? clock.AddHours(-1) : clock.AddSeconds(10);
                svc.ReportLine("b1", @"C:\", "Drive", $"[progress] {i}.0% · Backing up · {i} of 100 files backed up ({i} of 100 GB)");
            }
            Assert.Equal(60, svc.Snapshot("b1")!.Sources[@"C:\"].PercentComplete);
            svc.ReportCellEnded("b1", @"C:\", "Drive", success: true);
            svc.ReportCellStarted("b1", @"D:\", "Drive");
        }
        finally { BackupProgressService.UtcNow = real; }
    }

    [Fact]
    public void The_whole_time_left_is_the_last_source_s_own_once_only_it_is_left()
    {
        // U325 (owner, 5 December 2026): with only D: left, the whole said
        // 1d 14h and D: 1d 13h: the whole eased D:'s already eased estimate again.
        var clock = new DateTime(2026, 12, 5, 9, 0, 0, DateTimeKind.Utc);
        var real = BackupProgressService.UtcNow;
        BackupProgressService.UtcNow = () => clock;
        try
        {
            const long gb = 1L << 30;
            var svc = new BackupProgressService();
            svc.RegisterRunCells("b1", [@"C:\", @"D:\"], ["Drive"], new System.Collections.Generic.Dictionary<string, long> { [@"C:\"] = 146 * gb, [@"D:\"] = 622 * gb });
            svc.ReportCellStarted("b1", @"C:\", "Drive");
            svc.ReportCellEnded("b1", @"C:\", "Drive", success: true);
            svc.ReportCellStarted("b1", @"D:\", "Drive");
            foreach (var hours in new[] { 40, 38, 37 })
            {
                clock = clock.AddMinutes(1);
                svc.ReportLine("b1", @"D:\", "Drive", $"[progress] 20.0% · Backing up · 1 of ~2 files backed up (124 of ~622 GB) · 1d {hours - 24}h left");
                Assert.Equal(TimeSpan.FromHours(hours), BackupLiveProgress.LeftOf(svc.Snapshot("b1")!.Whole));
            }
        }
        finally { BackupProgressService.UtcNow = real; }
    }
}
