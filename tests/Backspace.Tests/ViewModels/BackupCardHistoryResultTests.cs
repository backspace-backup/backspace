using System;
using System.Linq;
using Avalonia.Headless.XUnit;
using Backspace.Models;
using Backspace.Tests.TestHelpers;
using Backspace.ViewModels;
using Xunit;

namespace Backspace.Tests.ViewModels;

public sealed class BackupCardHistoryResultTests
{
    /// <summary>U265: with the window left open, the tile turns orange once a
    /// scheduled time is more than an hour past without a run, and the banner
    /// hears of it; a run starting brings it back.</summary>
    [AvaloniaFact]
    public async System.Threading.Tasks.Task A_scheduled_time_passing_turns_the_open_card_orange()
    {
        var now = DateTime.UtcNow;
        var backup = new Backup { LastRunStatus = BackupRunStatus.Success, Schedule = TestSchedules.DueInAnHour(), Enabled = true,
            LastRunStartUtc = now.AddHours(-14), LastRunEndUtc = now.AddHours(-13), LastSuccessUtc = now.AddHours(-13), LastRunSummary = "Backup completed", SkipNotificationGraceDays = 0 };
        using var card = new BackupCardViewModel(backup, false, false);
        Assert.Equal("ok", card.StatusClass);
        await card.CheckHistoryRead.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal("ok", card.StatusClass);
        var changes = new System.Collections.Generic.List<string?>();
        card.PropertyChanged += (_, e) => changes.Add(e.PropertyName);
        card.UtcNow = () => now.AddHours(1).AddMinutes(30);
        card.RefreshTimes();
        Assert.False(card.MissedSchedule, "Half an hour after its time it may still be starting.");
        card.UtcNow = () => now.AddHours(2).AddMinutes(30);
        card.RefreshTimes();
        Assert.True(card.MissedSchedule);
        Assert.Equal("warn", card.StatusClass);
        Assert.Contains(nameof(BackupCardViewModel.MissedSchedule), changes);
        Assert.Contains("did not happen", card.LastRunDetail);
        // A check leaves the Last backup tile orange, so the banner keeps
        // saying so (U436: it said "All 3 backups are healthy").
        card.SetRunning(operation: "check");
        Assert.True(card.MissedSchedule);
        Assert.Equal("warn", card.StatusClass);
        card.SetRunning();
        Assert.False(card.MissedSchedule);
    }

    /// <summary>U436 (owner, 20 December 2026: "Obviously i have the grace
    /// period so I don't expect a warning"): within the grace period after the
    /// last backup, a run missed while Backspace was closed stays quiet: green,
    /// with the missed run on hover. Past it, the open card turns orange.</summary>
    [AvaloniaFact]
    public async System.Threading.Tasks.Task A_missed_run_stays_quiet_within_the_grace_period_and_warns_after_it()
    {
        var now = DateTime.UtcNow;
        var backup = new Backup { Name = "local_c", Targets = { new BackupTarget { DestinationId = "d", StorageName = "default" } }, LastRunStatus = BackupRunStatus.Success, Schedule = TestSchedules.DueInAnHour(), Enabled = true, SkipNotificationGraceDays = 7,
            CreatedUtc = now, LastRunStartUtc = now.AddDays(-2).AddMinutes(-12), LastRunEndUtc = now.AddDays(-2).AddMinutes(-10), LastSuccessUtc = now.AddDays(-2).AddMinutes(-10), LastRunSummary = "Backup completed" };
        using var card = new BackupCardViewModel(backup, false, false) { UtcNow = () => now };
        await card.CheckHistoryRead.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal("ok", card.StatusClass);
        Assert.False(card.MissedSchedule);
        Assert.StartsWith("The scheduled backup of ", card.LastRunDetail);
        Assert.Contains("stay quiet for 7 days after the last backup", card.LastRunDetail);
        var banner = BackupHealthSummary.Compute([backup], _ => card.Health, now);
        Assert.Empty(banner.Affected);

        card.UtcNow = () => now.AddDays(5).AddMinutes(1);
        card.RefreshTimes();
        Assert.Equal("warn", card.StatusClass);
        Assert.True(card.MissedSchedule);
        Assert.Contains("did not happen", card.LastRunDetail);
        Assert.Equal("local_c", Assert.Single(BackupHealthSummary.Compute([backup], _ => card.Health, card.UtcNow()).Affected).Backup.Name);
    }

    /// <summary>U436, the owner's case: a daily backup resumed at 10:21 made
    /// the 20:00 one unnecessary, and the schedule passed it over. The next
    /// afternoon nothing was missed: no orange, grace period or not. Not run
    /// the next evening either, it was missed.</summary>
    [AvaloniaFact]
    public async System.Threading.Tasks.Task A_scheduled_run_passed_over_after_a_recent_backup_was_not_missed()
    {
        var day = DateTime.Today.AddDays(-3);
        DateTime At(int days, double hour) => day.AddDays(days).AddHours(hour).ToUniversalTime();
        var backup = new Backup { Name = "local_c", Enabled = true, SkipNotificationGraceDays = 0, CreatedUtc = At(-30, 0),
            Schedule = new BackupSchedule { Frequency = ScheduleFrequency.Daily, TimeOfDay = TimeSpan.FromHours(20) },
            LastRunStatus = BackupRunStatus.Success, LastRunStartUtc = At(0, 10.35), LastRunEndUtc = At(0, 10.93), LastRunSummary = "Backup completed" };
        using var card = new BackupCardViewModel(backup, false, false) { UtcNow = () => At(1, 16) };
        await card.CheckHistoryRead.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal("ok", card.StatusClass);
        Assert.False(card.MissedSchedule);
        Assert.DoesNotContain("did not", card.LastRunDetail);

        card.UtcNow = () => At(1, 21.5);
        card.RefreshTimes();
        Assert.True(card.MissedSchedule);
        // Run at 7:00, 13 hours before 20:00, it does not stand in for it.
        Assert.False(backup.Schedule.Missed(At(0, 10.93), At(1, 16), At(0, 10.35)));
        Assert.True(backup.Schedule.Missed(At(0, 7.5), At(1, 16), At(0, 7)));
    }

    /// <summary>U433: a history that can't be read never reads as "Never
    /// run". The card says so, flags nothing, and reads it again by itself.</summary>
    [AvaloniaFact]
    public async System.Threading.Tasks.Task An_unreadable_history_is_said_and_read_again_never_shown_as_never_run()
    {
        using var workspace = new TempWorkspace();
        var retry = BackupCardViewModel.HistoryRetry;
        BackupCardViewModel.HistoryRetry = TimeSpan.FromMilliseconds(200);
        try
        {
            var now = DateTime.UtcNow;
            var backup = new Backup { Name = "local_c", Targets = { new BackupTarget { DestinationId = "d", StorageName = "default" } }, Enabled = true, CreatedUtc = now.AddDays(-30), Schedule = TestSchedules.DueInAnHour() };
            var logs = new Backspace.Services.LogStore();
            logs.AppendRun(new RunRecord { BackupId = backup.Id, BackupName = backup.Name, Kind = RunKind.Backup, StartedUtc = now.AddHours(-3), EndedUtc = now.AddHours(-2),
                Status = BackupRunStatus.Success, Summary = "Backup completed" });
            var folder = System.IO.Path.GetDirectoryName(logs.GetHistoryFile(backup.Id))!;
            var good = new[] { "history.json", "timeline.json" }.ToDictionary(f => f, f => System.IO.File.ReadAllText(System.IO.Path.Combine(folder, f)));
            foreach (var file in good.Keys) System.IO.File.WriteAllText(System.IO.Path.Combine(folder, file), "{ damaged");

            using var card = new BackupCardViewModel(backup, false, false, logs: new Backspace.Services.LogStore());
            Assert.Equal("Reading its history…", card.LastRunLabel);
            await card.CheckHistoryRead.WaitAsync(TimeSpan.FromSeconds(10));
            // One failure is a moment's: it still reads, and nothing is flagged.
            Assert.Equal("Reading its history…", card.LastRunLabel);
            Assert.Empty(BackupHealthSummary.Compute([backup], _ => card.Health, now).Affected);
            for (var i = 0; i < 100 && card.LastRunLabel == "Reading its history…"; i++) await System.Threading.Tasks.Task.Delay(100);
            Assert.StartsWith("Its history could not be read", card.LastRunLabel);
            Assert.Equal("idle", card.StatusClass);
            Assert.False(card.Health.NeverBackedUp);
            Assert.True(card.HasRestorableRun, "Not knowing its runs must not turn restoring off.");
            var banner = BackupHealthSummary.Compute([backup], _ => card.Health, now);
            Assert.StartsWith("Its history could not be read", Assert.Single(banner.Affected).Reason);

            foreach (var (file, text) in good) System.IO.File.WriteAllText(System.IO.Path.Combine(folder, file), text);
            for (var i = 0; i < 100 && card.HistoryUnread; i++) await System.Threading.Tasks.Task.Delay(100);
            Assert.Equal("ok", card.StatusClass);
            Assert.StartsWith("2h ago", card.LastRunLabel);
        }
        finally { BackupCardViewModel.HistoryRetry = retry; }
    }

    [AvaloniaFact]
    public void An_unfinished_record_cannot_end_the_live_card()
    {
        var backup = new Backup();
        using var card = new BackupCardViewModel(backup, false, false);
        card.SetRunning();
        card.Apply(new RunRecord { BackupId = backup.Id, Status = BackupRunStatus.Running });
        Assert.True(card.IsRunning);
        Assert.Equal(BackupRunStatus.Running, card.DisplayedRunStatus);
    }

    [AvaloniaTheory]
    [InlineData("older")]
    [InlineData("other-backup")]
    [InlineData("unfinished")]
    [InlineData("maintenance")]
    [InlineData("invalid-time")]
    public void Unrelated_or_invalid_history_does_not_replace_a_newer_saved_result(string variant)
    {
        var now = DateTime.UtcNow;
        var backup = new Backup { LastRunStatus = BackupRunStatus.Failed, LastRunStartUtc = now.AddMinutes(-2), LastRunEndUtc = now.AddMinutes(-1), LastRunSummary = "Current failure" };
        using var card = new BackupCardViewModel(backup, false, false);
        var record = new RunRecord { BackupId = backup.Id, StartedUtc = now, EndedUtc = now.AddSeconds(1), Status = BackupRunStatus.Success, Summary = "Must not replace failure" };
        switch (variant)
        {
            case "older": record.StartedUtc = now.AddDays(-1); record.EndedUtc = now.AddDays(-1).AddMinutes(1); break;
            case "other-backup": record.BackupId = "another-backup"; break;
            case "unfinished": record.EndedUtc = null; break;
            case "maintenance": record.Kind = RunKind.Prune; break;
            case "invalid-time": record.EndedUtc = now.AddMinutes(-1); break;
        }
        card.ApplyVerifyState(backup, record);
        Assert.Equal(BackupRunStatus.Failed, card.DisplayedRunStatus);
        Assert.Contains("Current failure", card.LastRunLabel);
        Assert.Equal(BackupRunStatus.Failed, backup.LastRunStatus);
    }
}

public sealed class BackupCardClockLabelTests
{
    /// <summary>U136 (4 November 2026): the card kept "1h ago" for a backup
    /// that had finished three hours before, until another tab was opened,
    /// while its health line said "3h ago". The minute timer now redoes it.</summary>
    [AvaloniaFact]
    public void The_last_backup_age_follows_the_clock_but_leaves_a_running_label_alone()
    {
        var now = DateTime.UtcNow;
        var backup = new Backup { LastRunStatus = BackupRunStatus.Success, Schedule = TestSchedules.DueInAnHour(), LastRunStartUtc = now.AddHours(-3), LastRunEndUtc = now.AddMinutes(-90), LastRunSummary = "Backup result: STATUS_SUCCESS." };
        using var card = new BackupCardViewModel(backup, false, false);
        Assert.StartsWith("1h ago · ", card.LastRunLabel);

        // Ninety minutes later: same backup, older.
        var field = typeof(BackupCardViewModel).GetField("_lastRun", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
        var last = ((string Summary, DateTime When, BackupRunStatus Status)?)field.GetValue(card);
        field.SetValue(card, ((string, DateTime, BackupRunStatus)?)(last!.Value.Summary, now.AddMinutes(-180), last.Value.Status));
        card.RefreshTimes();
        Assert.StartsWith("3h ago · ", card.LastRunLabel);

        card.SetRunning();
        card.RefreshTimes();
        Assert.Equal("Running…", card.LastRunLabel);
    }
}

public sealed class BackupCardStoppedByYouTests
{
    /// <summary>U242 (owner, 13-14 November 2026): a run you stop yourself is
    /// not a warning. The card says "Stopped by you · time" in neutral, the last
    /// completed run under it, and the backup's status stays that run's.</summary>
    [AvaloniaFact]
    public void A_run_you_stopped_is_neutral_and_keeps_the_last_completed_status()
    {
        var now = DateTime.UtcNow;
        var backup = new Backup { LastRunStatus = BackupRunStatus.Success, Schedule = TestSchedules.DueInAnHour(), LastRunStartUtc = now.AddHours(-2), LastRunEndUtc = now.AddHours(-2).AddMinutes(10), LastRunSummary = "Backup result: STATUS_SUCCESS." };
        using var card = new BackupCardViewModel(backup, false, false);
        card.Apply(new RunRecord { BackupId = backup.Id, StartedUtc = now.AddMinutes(-5), EndedUtc = now.AddMinutes(-1),
            Status = BackupRunStatus.Skipped, StoppedByYou = true, Summary = "Stopped by you after 4m" });
        // U242 (15 November 2026): the tile keeps the completed run's green;
        // the first line has the stop icon, the completed run is under it.
        Assert.Equal("ok", card.StatusClass);
        Assert.Equal("stopped", card.RunIconClass);
        Assert.Equal("Stopped by you · 1m ago", card.LastRunLabel);
        Assert.StartsWith("1h ago", card.LastCompletedLabel); // ended 1 h 50m ago
        Assert.Equal("ok", card.LastCompletedClass);
        Assert.Equal(BackupRunStatus.Success, card.DisplayedRunStatus); // what the overall status and tray read

        // The next completed run replaces it.
        card.Apply(new RunRecord { BackupId = backup.Id, StartedUtc = now, EndedUtc = now.AddSeconds(30),
            Status = BackupRunStatus.Success, Summary = "Backup result: STATUS_SUCCESS." });
        Assert.Equal("ok", card.StatusClass);
        Assert.Equal("ok", card.RunIconClass);
        Assert.Equal("", card.LastCompletedLabel);
    }

    [AvaloniaFact]
    public void A_run_stopped_by_backspace_itself_is_still_a_skipped_run()
    {
        var now = DateTime.UtcNow;
        // Without a quiet period; within one it stays quiet (U269, QuietSkipTests).
        var backup = new Backup { LastRunStatus = BackupRunStatus.Success, Schedule = TestSchedules.DueInAnHour(), LastRunStartUtc = now.AddHours(-2), LastRunEndUtc = now.AddHours(-2).AddMinutes(10), LastRunSummary = "Backup result: STATUS_SUCCESS.",
            SkipNotificationGraceDays = 0 };
        using var card = new BackupCardViewModel(backup, false, false);
        card.Apply(new RunRecord { BackupId = backup.Id, StartedUtc = now.AddMinutes(-5), EndedUtc = now.AddMinutes(-1),
            Status = BackupRunStatus.Skipped, Summary = "Network became metered (mobile / tethered); backup paused per backup setting. after 4m" });
        Assert.Equal("skipped", card.StatusClass);
        Assert.Equal(BackupRunStatus.Skipped, card.DisplayedRunStatus);
        Assert.Equal("", card.LastCompletedLabel);
    }
}
