using System;
using Backspace.Models;
using Xunit;

namespace Backspace.Tests.Models;

/// <summary>
/// Pin the grace-period clock math and the 1-per-day notification cap.
/// These are pure functions of model state — orchestrator integration
/// is exercised separately by the E2E scenarios.
/// </summary>
public class BackupGraceTests
{
    private static readonly DateTime AnchorUtc = new(2026, 06, 10, 12, 00, 00, DateTimeKind.Utc);

    [Fact]
    public void SkipGraceReferenceUtc_NeverRun_FallsBackToCreatedUtc()
    {
        // A brand-new backup has no LastSuccess and no manual reset.
        // The grace window has to start counting from somewhere, and
        // CreatedUtc is the only honest reference — otherwise a
        // never-worked backup would surface as Failed on its very
        // first Skip, giving the user no time to investigate before
        // their first notification.
        var b = new Backup { CreatedUtc = AnchorUtc.AddDays(-2) };
        Assert.Equal(b.CreatedUtc, b.SkipGraceReferenceUtc);
    }

    [Fact]
    public void SkipGraceReferenceUtc_PicksLatestOfSuccess_Reset_Created()
    {
        // Three timestamps in scope; the helper always picks the newest.
        var b = new Backup
        {
            CreatedUtc = AnchorUtc.AddDays(-30),
            LastSuccessUtc = AnchorUtc.AddDays(-10),
            SkipNotificationGraceResetUtc = AnchorUtc.AddDays(-3),
        };
        Assert.Equal(AnchorUtc.AddDays(-3), b.SkipGraceReferenceUtc);
    }

    [Theory]
    [InlineData(7, -5, true)]   // 5 days into a 7-day window → grace active
    [InlineData(7, -7, false)]  // exactly at the boundary → grace EXHAUSTED (strict <)
    [InlineData(7, -8, false)]  // past the window → grace exhausted
    [InlineData(0, -1, false)]  // grace=0 disables the window entirely
    [InlineData(30, -29, true)] // long-window backup still inside on day 29
    public void IsWithinSkipGrace_ReturnsExpected(int graceDays, int lastSuccessDeltaDays, bool expected)
    {
        var b = new Backup
        {
            CreatedUtc = AnchorUtc.AddYears(-1),
            Schedule = new BackupSchedule { Frequency = ScheduleFrequency.Hourly, HourlyInterval = 1 },
            LastSuccessUtc = AnchorUtc.AddDays(lastSuccessDeltaDays),
            SkipNotificationGraceDays = graceDays,
        };
        Assert.Equal(expected, b.IsWithinSkipGrace(AnchorUtc));
    }

    [Fact]
    public void IsWithinSkipGrace_HonoursManualResetEvenWhenSuccessIsOlder()
    {
        // Going-away scenario: backup last succeeded 14 days ago.
        // Grace is 7 days. Without the manual reset, the next Skip
        // would already be Failed. After clicking "Reset grace
        // period" today, the next Skip should stay orange for
        // another 7 days.
        var b = new Backup
        {
            CreatedUtc = AnchorUtc.AddYears(-1),
            Schedule = new BackupSchedule { Frequency = ScheduleFrequency.Hourly, HourlyInterval = 1 },
            LastSuccessUtc = AnchorUtc.AddDays(-14),
            SkipNotificationGraceResetUtc = AnchorUtc.AddHours(-1),
            SkipNotificationGraceDays = 7,
        };
        Assert.True(b.IsWithinSkipGrace(AnchorUtc));
    }

    [Theory]
    // SAME status repeats are capped within 24h.
    [InlineData(0, BackupRunStatus.Failed, BackupRunStatus.Failed, false)] // never notified → cap doesn't apply
    [InlineData(1, BackupRunStatus.Failed, BackupRunStatus.Failed, true)]  // notified 1h ago, same status → cap
    [InlineData(11, BackupRunStatus.Failed, BackupRunStatus.Failed, true)] // earlier the same day, same status → still cap
    [InlineData(23, BackupRunStatus.Failed, BackupRunStatus.Failed, false)]// 23h ago but yesterday → a new day, a new notification
    [InlineData(24, BackupRunStatus.Failed, BackupRunStatus.Failed, false)]// exactly 24h → cap released
    [InlineData(48, BackupRunStatus.Failed, BackupRunStatus.Failed, false)]// long past → cap released
    // STATUS TRANSITIONS always break through the cap, even within
    // the 24h window — this was the silent-failure footgun code-review
    // caught: Success at 09:00 must not silence Failed at 17:00.
    [InlineData(1, BackupRunStatus.Success, BackupRunStatus.Failed, false)]
    [InlineData(23, BackupRunStatus.Success, BackupRunStatus.Failed, false)]
    [InlineData(1, BackupRunStatus.Failed, BackupRunStatus.Success, false)]  // recovery breaks through too
    [InlineData(1, BackupRunStatus.Skipped, BackupRunStatus.Failed, false)]  // escalation breaks through
    [InlineData(1, BackupRunStatus.Failed, BackupRunStatus.Skipped, false)]
    public void IsWithinNotificationDailyCap_ReturnsExpected(
        int hoursSinceLastFire,
        BackupRunStatus lastStatus,
        BackupRunStatus newStatus,
        bool expected)
    {
        var b = new Backup
        {
            CreatedUtc = AnchorUtc.AddYears(-1),
            Schedule = new BackupSchedule { Frequency = ScheduleFrequency.Hourly, HourlyInterval = 1 },
            LastNotificationFiredUtc = hoursSinceLastFire == 0
                ? null
                : AnchorUtc.AddHours(-hoursSinceLastFire),
            LastNotifiedStatus = hoursSinceLastFire == 0 ? null : lastStatus,
        };
        Assert.Equal(expected, b.IsWithinNotificationDailyCap(AnchorUtc, newStatus, TimeZoneInfo.Utc));
    }

    [Fact]
    public void IsWithinNotificationDailyCap_PreUpgradeRow_BreaksThroughOnAnyStatus()
    {
        // Upgrade scenario: a pre-LastNotifiedStatus build leaves
        // LastNotificationFiredUtc populated and LastNotifiedStatus
        // null. Round-4 (THIS commit) rolls back round-3's "treat null
        // as cap-active by 24h" — that variant reintroduced the
        // exact silent-failed-after-success footgun the per-status
        // cap was added to fix. The new behaviour: when the prior
        // notified status is unknown (null), assume the worst and
        // break through. One duplicate toast on the first post-
        // upgrade run is strictly better than swallowing a real
        // Failed transition for up to 24 hours.
        var b = new Backup
        {
            CreatedUtc = AnchorUtc.AddYears(-1),
            Schedule = new BackupSchedule { Frequency = ScheduleFrequency.Hourly, HourlyInterval = 1 },
            LastNotificationFiredUtc = AnchorUtc.AddHours(-2), // 2h ago
            LastNotifiedStatus = null,                        // upgrade scenario
        };
        Assert.False(b.IsWithinNotificationDailyCap(AnchorUtc, BackupRunStatus.Failed, TimeZoneInfo.Utc));
        Assert.False(b.IsWithinNotificationDailyCap(AnchorUtc, BackupRunStatus.Success, TimeZoneInfo.Utc));
        Assert.False(b.IsWithinNotificationDailyCap(AnchorUtc, BackupRunStatus.Skipped, TimeZoneInfo.Utc));
    }

    [Fact]
    public void A_daily_backup_ending_a_little_earlier_than_yesterday_still_notifies()
    {
        // Owner, 8 December 2026: success emailed after the 20:55 run
        // on the 7th; the run on the 8th ended at 20:31, 23.6 hours later, and
        // its email was suppressed. One per day, not one per 24 hours.
        var tenHoursBehind = TimeZoneInfo.CreateCustomTimeZone("UTC-10", TimeSpan.FromHours(-10), "UTC-10", "UTC-10");
        var b = new Backup
        {
            LastNotificationFiredUtc = new DateTime(2026, 12, 8, 6, 55, 32, DateTimeKind.Utc),
            LastNotifiedStatus = BackupRunStatus.Success,
        };
        Assert.Equal(ScheduleFrequency.Daily, b.Schedule.Frequency);
        Assert.False(b.IsWithinNotificationDailyCap(new DateTime(2026, 12, 9, 6, 31, 50, DateTimeKind.Utc), BackupRunStatus.Success, tenHoursBehind));
        // Owner, 9 December 2026: yesterday's run ended after midnight (00:20
        // on the 9th), today's at 20:31 on the 9th: the same calendar day,
        // and it still notifies.
        b.LastNotificationFiredUtc = new DateTime(2026, 12, 9, 10, 20, 0, DateTimeKind.Utc);
        Assert.False(b.IsWithinNotificationDailyCap(new DateTime(2026, 12, 10, 6, 31, 0, DateTimeKind.Utc), BackupRunStatus.Success, tenHoursBehind));
        // Weekly and every-2-days backups too.
        b.Schedule = new BackupSchedule { Frequency = ScheduleFrequency.Custom, CustomUnit = ScheduleUnit.Days, CustomEvery = 2 };
        Assert.False(b.IsWithinNotificationDailyCap(new DateTime(2026, 12, 9, 10, 30, 0, DateTimeKind.Utc), BackupRunStatus.Success, tenHoursBehind));
    }

    [Theory]
    [InlineData(ScheduleFrequency.Hourly, ScheduleUnit.Days, 1)]
    [InlineData(ScheduleFrequency.Hourly, ScheduleUnit.Days, 4)]
    [InlineData(ScheduleFrequency.Custom, ScheduleUnit.Hours, 6)]
    public void A_backup_running_every_few_hours_tells_the_same_result_once_a_day(ScheduleFrequency frequency, ScheduleUnit unit, int every)
    {
        var b = new Backup
        {
            Schedule = new BackupSchedule { Frequency = frequency, HourlyInterval = every, CustomUnit = unit, CustomEvery = every },
            LastNotificationFiredUtc = new DateTime(2026, 12, 9, 1, 0, 0, DateTimeKind.Utc),
            LastNotifiedStatus = BackupRunStatus.Failed,
        };
        Assert.True(b.RunsSeveralTimesADay);
        Assert.True(b.IsWithinNotificationDailyCap(new DateTime(2026, 12, 9, 13, 0, 0, DateTimeKind.Utc), BackupRunStatus.Failed, TimeZoneInfo.Utc));
        // The next calendar day, or a different result, is told.
        Assert.False(b.IsWithinNotificationDailyCap(new DateTime(2026, 12, 10, 0, 30, 0, DateTimeKind.Utc), BackupRunStatus.Failed, TimeZoneInfo.Utc));
        Assert.False(b.IsWithinNotificationDailyCap(new DateTime(2026, 12, 9, 13, 0, 0, DateTimeKind.Utc), BackupRunStatus.Success, TimeZoneInfo.Utc));
    }

    [Theory]
    [InlineData(ScheduleFrequency.Daily, ScheduleUnit.Days, 1)]
    [InlineData(ScheduleFrequency.Weekly, ScheduleUnit.Days, 1)]
    [InlineData(ScheduleFrequency.Monthly, ScheduleUnit.Days, 1)]
    [InlineData(ScheduleFrequency.Hourly, ScheduleUnit.Days, 24)]
    [InlineData(ScheduleFrequency.Custom, ScheduleUnit.Hours, 24)]
    [InlineData(ScheduleFrequency.Custom, ScheduleUnit.Weeks, 1)]
    public void A_backup_running_daily_or_less_tells_every_run(ScheduleFrequency frequency, ScheduleUnit unit, int every)
    {
        var b = new Backup { Schedule = new BackupSchedule { Frequency = frequency, HourlyInterval = every, CustomUnit = unit, CustomEvery = every } };
        Assert.False(b.RunsSeveralTimesADay);
    }
}
