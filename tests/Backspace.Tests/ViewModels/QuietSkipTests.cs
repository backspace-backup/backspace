using System;
using System.Linq;
using Avalonia.Headless.XUnit;
using Backspace.Models;
using Backspace.Services;
using Backspace.Services.Platform;
using Backspace.Tests.TestHelpers;
using Backspace.ViewModels;
using Xunit;

namespace Backspace.Tests.ViewModels;

/// <summary>
/// U269 (owner, 27 November 2026: "The goal was to not annoy user with
/// warnings if an external drive is not plugged in (up until the grace
/// period)"; B027's original notes: "a grace period number of days selector
/// setting to ignore skipped backups"). Within the quiet period a skipped run
/// warns nowhere: not the card, the banner, the tray, nor a check falling due.
/// Once the period ends, it is orange as a skip, never red.
/// </summary>
public sealed class QuietSkipTests
{
    private static (Backup Backup, RunRecord Good, RunRecord Skipped) Setup(DateTime now, int graceDays = 7)
    {
        var backup = new Backup
        {
            Name = "usb_photos", Enabled = true, Schedule = TestSchedules.DueInAnHour(), SkipNotificationGraceDays = graceDays,
            CreatedUtc = now.AddDays(-30), LastSuccessUtc = now.AddDays(-2), SourcePaths = { @"D:\Photos" }, Targets = { new BackupTarget { DestinationId = "usb" } },
            LastRunStatus = BackupRunStatus.Skipped, LastRunStartUtc = now.AddHours(-23).AddMinutes(-1), LastRunEndUtc = now.AddHours(-23),
            LastRunSummary = "Skipped: the drive «Photos» (E:) is not plugged in",
        };
        var good = new RunRecord { BackupId = backup.Id, Kind = RunKind.Backup, StartedUtc = now.AddDays(-2).AddMinutes(-5), EndedUtc = now.AddDays(-2),
            Status = BackupRunStatus.Success, Summary = "27.42 MB uploaded · 150 new / 195 mod / 0 rem · in 1m 29s" };
        var skipped = new RunRecord { BackupId = backup.Id, Kind = RunKind.Backup, StartedUtc = backup.LastRunStartUtc!.Value, EndedUtc = backup.LastRunEndUtc,
            Status = BackupRunStatus.Skipped, Summary = backup.LastRunSummary };
        return (backup, good, skipped);
    }

    [AvaloniaFact]
    public async System.Threading.Tasks.Task Within_the_quiet_period_an_unplugged_drive_keeps_the_card_green_with_the_skip_on_hover()
    {
        var now = DateTime.UtcNow;
        var (backup, good, skipped) = Setup(now);
        using var card = new BackupCardViewModel(backup, false, false) { UtcNow = () => now };
        card.Apply(good); card.Apply(skipped);
        Assert.Equal("ok", card.StatusClass);
        Assert.Equal(BackupRunStatus.Success, card.DisplayedRunStatus);
        Assert.True(card.QuietSkip);
        Assert.False(card.MissedSchedule, "The skip ran at its time: no scheduled run was missed.");
        Assert.StartsWith("2d ago", card.LastRunLabel);
        Assert.StartsWith("Skipped ", card.LastRunDetail);
        Assert.Contains("is not plugged in. Not flagged until", card.LastRunDetail);
        Assert.Contains("skipped runs stay quiet for 7 days", card.LastRunDetail);

        await card.CheckHistoryRead.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal("ok", card.StatusClass);
        // Once the quiet period ends, the open card turns orange as a skip.
        card.UtcNow = () => now.AddDays(5).AddMinutes(1);
        card.RefreshTimes();
        Assert.Equal("skipped", card.StatusClass);
        Assert.Equal(BackupRunStatus.Skipped, card.DisplayedRunStatus);
        Assert.False(card.QuietSkip);
    }

    [AvaloniaFact]
    public void Without_a_quiet_period_or_for_a_failure_the_card_warns_at_once()
    {
        var now = DateTime.UtcNow;
        var (backup, good, skipped) = Setup(now, graceDays: 0);
        using (var card = new BackupCardViewModel(backup, false, false) { UtcNow = () => now })
        {
            card.Apply(good); card.Apply(skipped);
            Assert.Equal("skipped", card.StatusClass);
        }
        var (other, good2, failed) = Setup(now);
        failed.Status = BackupRunStatus.Failed; failed.Summary = "The drive could not be written";
        using (var card = new BackupCardViewModel(other, false, false) { UtcNow = () => now })
        {
            card.Apply(good2); card.Apply(failed);
            Assert.Equal("fail", card.StatusClass);
            Assert.False(card.QuietSkip);
        }
    }

    [AvaloniaFact]
    public async System.Threading.Tasks.Task A_backup_never_backed_up_whose_drive_is_unplugged_stays_neutral_for_its_first_day_only()
    {
        var now = DateTime.UtcNow;
        var (backup, _, skipped) = Setup(now);
        backup.LastSuccessUtc = null; backup.CreatedUtc = now.AddHours(-2);
        using (var card = new BackupCardViewModel(backup, false, false) { UtcNow = () => now })
        {
            card.Apply(skipped);
            // Until its history is read it says so, never that it wasn't backed up (U433).
            Assert.Equal("Reading its history…", card.LastRunLabel);
            Assert.True(card.Health.HistoryUnread);
            await card.CheckHistoryRead.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal("idle", card.StatusClass);
            Assert.Equal("Not backed up yet", card.LastRunLabel);
            Assert.Contains("is not plugged in", card.LastRunDetail);
            Assert.False(card.Health.NeverBackedUp);
        }
        // U257 (owner, 28 November 2026): "shouldn't Last backup show a warning
        // right away if the backup never ran (regardless of the grace period),
        // or maybe 24h later? As zero backup means zero security." A day after
        // it was made, it is orange whatever its grace period, and the banner
        // and tray say so.
        backup.CreatedUtc = now.AddDays(-2);
        using (var late = new BackupCardViewModel(backup, false, false) { UtcNow = () => now })
        {
            late.Apply(skipped);
            Assert.NotEqual("warn", late.StatusClass);
            Assert.False(late.Health.NeverBackedUp);
            await late.CheckHistoryRead.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal("warn", late.StatusClass);
            Assert.Equal("Not backed up yet", late.LastRunLabel);
            Assert.StartsWith("Not backed up yet: this backup was made", late.LastRunDetail);
            Assert.Contains("is not plugged in", late.LastRunDetail);
            Assert.False(late.ShowRunWarnLogs, "No log explains a backup that never ran.");
            var banner = BackupHealthSummary.Compute([backup], _ => late.Health, now);
            Assert.Equal("warn", banner.Class);
            Assert.Equal("1 backup needs attention", banner.Headline);
            Assert.Equal("It has not been backed up yet", Assert.Single(banner.Affected).Reason);
        }
        // Automatic backups off: nothing is expected of it.
        backup.Enabled = false;
        using (var off = new BackupCardViewModel(backup, false, false) { UtcNow = () => now })
        {
            off.Apply(skipped);
            Assert.NotEqual("warn", off.StatusClass);
        }
        backup.Enabled = true;
    }

    [AvaloniaFact]
    public async System.Threading.Tasks.Task The_tray_says_everything_looks_good_within_the_quiet_period_and_needs_attention_after()
    {
        var now = DateTime.UtcNow;
        var (backup, good, skipped) = Setup(now);
        // The menu reads the card, as the tray builds it (U258).
        async System.Threading.Tasks.Task<TrayScheduleStatus> At(DateTime when)
        {
            using var card = new BackupCardViewModel(backup, false, false) { UtcNow = () => when };
            await card.CheckHistoryRead.WaitAsync(TimeSpan.FromSeconds(10));
            card.Apply(good); card.Apply(skipped);
            return TrayScheduleStatus.Compose([backup], _ => TrayScheduleStatus.Read(card), when);
        }
        var quiet = await At(now);
        Assert.True(quiet.State == ScheduleReadiness.Ready, quiet.Title + " | " + string.Join(" | ", quiet.Lines.Select(l => l.Text + " " + l.Tone)));
        var line = Assert.Single(quiet.Lines);
        Assert.Equal("ok", line.Tone);
        Assert.StartsWith("2d ago", line.Text); // the card's Last backup line, as on the Backups tab
        var after = await At(now.AddDays(5).AddMinutes(1));
        Assert.Equal(ScheduleReadiness.Attention, after.State);
        Assert.Equal("skipped", Assert.Single(after.Lines).Tone);
    }

    [Fact]
    public void A_check_falling_due_while_the_drive_is_away_is_not_flagged_within_the_quiet_period()
    {
        var now = DateTime.UtcNow;
        var (backup, _, _) = Setup(now);
        backup.Checks = [new BackupCheck { Kind = CheckKind.Structure, Schedule = new BackupSchedule { Frequency = ScheduleFrequency.Daily, TimeOfDay = TimeSpan.Zero } }];
        var passed = new BackupCheckEntry("c", now.AddDays(-3), BackupRunStatus.Success, CheckDepth.RepositoryStructure, "Structure check passed");
        Assert.Equal("ok", BackupCheckHistory.State(backup, [passed], now).Tone);
        // The negative case: after the quiet period, the overdue check is said.
        Assert.Equal("stale", BackupCheckHistory.State(backup, [passed], now.AddDays(6)).Tone);
        backup.LastRunStatus = BackupRunStatus.Success;
        Assert.Equal("stale", BackupCheckHistory.State(backup, [passed], now).Tone);
    }

    /// <summary>U465 (owner, 30 December 2026: "on the app it shows a warning for
    /// the Backup health. Even though I set 180 days grace period (drive is not
    /// connected)"). Once "Keep logs for" had passed, a check that had waited for
    /// the drive kept no parts, so nothing said it waited: it read as incomplete.</summary>
    [Fact]
    public void A_check_that_waited_for_the_drive_stays_quiet_once_its_details_have_expired()
    {
        var now = DateTime.UtcNow;
        var (backup, _, _) = Setup(now, graceDays: 180);
        backup.LastSuccessUtc = now.AddDays(-32); backup.CreatedUtc = now.AddDays(-60);
        backup.Checks = [new BackupCheck { Kind = CheckKind.DataSample, Schedule = new BackupSchedule { Frequency = ScheduleFrequency.Daily, TimeOfDay = TimeSpan.Zero } }];
        RunRecord Check(double daysAgo, BackupRunStatus status) => new()
        {
            BackupId = backup.Id, Kind = RunKind.Check, CheckKind = CheckKind.DataSample, CheckId = backup.Checks[0].Id,
            StartedUtc = now.AddDays(-daysAgo), EndedUtc = now.AddDays(-daysAgo).AddSeconds(1), Status = status, Summary = "Data check",
        };
        var passed = Check(32, BackupRunStatus.Success);
        // As timeline.json keeps it: no parts.
        var expired = Check(31, BackupRunStatus.Skipped);
        var recent = Check(3, BackupRunStatus.Skipped);
        recent.Cells.Add(new CellOutcome { Status = BackupRunStatus.Skipped, DestinationUnavailable = true });
        BackupCheckState At(DateTime when, params RunRecord[] runs) => BackupCheckHistory.State(backup, BackupCheckHistory.Entries(backup, runs), when);

        Assert.Equal("ok", At(now, passed, expired, recent).Tone);
        // The negative cases: a check that ran and did not finish still says so,
        // and so does one overdue once the quiet period ends.
        Assert.Equal("stale", At(now, passed, Check(31, BackupRunStatus.Warning), recent).Tone);
        var after = At(now.AddDays(149), passed, expired, recent);
        Assert.Equal("stale", after.Tone);
        Assert.Contains("overdue", after.Label);
    }

    private sealed class ReadyScheduler : IScheduler
    {
        public ScheduleCheck InspectBackup(Backup backup, string exePath) => new(ScheduleReadiness.Ready, "");
        public void UpsertTask(Backup backup, string exePath) { }
        public void DeleteTask(Backup backup) { }
        public string TaskNameFor(Backup backup) => backup.Name;
    }
}
