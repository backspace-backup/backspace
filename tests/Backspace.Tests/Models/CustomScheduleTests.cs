using System;
using Backspace.Models;
using Backspace.Services;
using Backspace.Services.Platform;
using Xunit;

namespace Backspace.Tests.Models;

/// <summary>
/// U305 (owner, 4 December 2026): "running a backup every 2 or 3 days … a
/// Custom element in the dropdown, … Every {X} {Days/Hours/Weeks}". Owner's
/// choice A: a fixed calendar from a start day, like Daily and Weekly, so a
/// late or caught-up run never moves the next ones.
/// </summary>
public sealed class CustomScheduleTests
{
    private static BackupSchedule Every(int n, ScheduleUnit unit, DateTime start, int hour = 20)
        => new() { Frequency = ScheduleFrequency.Custom, CustomEvery = n, CustomUnit = unit, StartDate = start, TimeOfDay = TimeSpan.FromHours(hour) };

    private static DateTime At(int day, int hour, int minute = 0) => new(2026, 12, day, hour, minute, 0, DateTimeKind.Local);

    [Fact]
    public void Every_three_days_runs_on_the_start_day_then_every_third_day_at_its_time()
    {
        var s = Every(3, ScheduleUnit.Days, At(1, 0));
        Assert.Equal(At(1, 20), s.ComputeNextFire(At(1, 9)));   // The start day itself.
        Assert.Equal(At(4, 20), s.ComputeNextFire(At(1, 20)));  // Exactly at a run: the next one.
        Assert.Equal(At(4, 20), s.ComputeNextFire(At(3, 23)));
        Assert.Equal(At(7, 20), s.ComputeNextFire(At(4, 20, 1)));
        // Not 2 or 4 days: the 5th and 6th have no run.
        Assert.Equal(At(7, 20), s.ComputeNextFire(At(5, 12)));
        Assert.Equal(At(7, 20), s.ComputeNextFire(At(6, 21)));
    }

    [Fact]
    public void A_late_or_caught_up_run_does_not_move_the_next_ones()
    {
        var s = Every(3, ScheduleUnit.Days, At(1, 0));
        // The 4 December run started late (computer asleep), at 23:40: the next
        // is still the 7th at 20:00, not three days after the late run.
        Assert.Equal(At(7, 20), s.ComputeNextFire(At(4, 23, 40)));
        Assert.Equal(At(7, 20), SchedulePlanner.NextAfter(s, At(4, 23, 40).ToUniversalTime())!.Value.ToLocalTime());
    }

    [Fact]
    public void A_start_day_ahead_waits_for_it()
    {
        var s = Every(2, ScheduleUnit.Days, At(10, 0), hour: 8);
        Assert.Equal(At(10, 8), s.ComputeNextFire(At(4, 12)));
    }

    [Fact]
    public void Every_two_weeks_keeps_the_start_days_weekday()
    {
        var saturday = At(5, 0);
        Assert.Equal(DayOfWeek.Saturday, saturday.DayOfWeek);
        var s = Every(2, ScheduleUnit.Weeks, saturday);
        Assert.Equal(At(5, 20), s.ComputeNextFire(At(5, 10)));
        Assert.Equal(At(19, 20), s.ComputeNextFire(At(5, 21)));
        Assert.Equal(At(19, 20), s.ComputeNextFire(At(12, 21))); // Not the Saturday in between.
    }

    [Fact]
    public void Every_five_hours_counts_on_across_midnight()
    {
        // Unlike Hourly, which starts again from its time each day.
        var s = Every(5, ScheduleUnit.Hours, At(4, 0));
        Assert.Equal(At(5, 1), s.ComputeNextFire(At(4, 22)));  // 20:00, then 01:00.
        Assert.Equal(At(5, 6), s.ComputeNextFire(At(5, 1)));
    }

    [Fact]
    public void Days_keep_their_clock_time_across_a_daylight_saving_change()
    {
        // 25 October 2026: clocks go back in most of Europe. Day arithmetic is
        // on the local clock, so the run stays at 20:00.
        var s = new BackupSchedule { Frequency = ScheduleFrequency.Custom, CustomEvery = 7, CustomUnit = ScheduleUnit.Days,
            StartDate = new DateTime(2026, 10, 20), TimeOfDay = TimeSpan.FromHours(20) };
        var next = s.ComputeNextFire(new DateTime(2026, 10, 21, 9, 0, 0, DateTimeKind.Local))!.Value;
        Assert.Equal(new DateTime(2026, 10, 27, 20, 0, 0), next);
    }

    [Fact]
    public void It_reads_as_people_say_it()
    {
        var saturday = At(5, 0);
        Assert.Equal("Every 3 days at 20:00", Every(3, ScheduleUnit.Days, saturday).DescribePeriod().Replace("8:00 PM", "20:00"));
        Assert.Equal("Every 2 weeks (Sat) at 20:00", Every(2, ScheduleUnit.Weeks, saturday).DescribePeriod().Replace("8:00 PM", "20:00"));
        Assert.Equal("Every 5 hours", Every(5, ScheduleUnit.Hours, saturday).DescribePeriod());
        Assert.Equal("Every day at 20:00", Every(1, ScheduleUnit.Days, saturday).DescribePeriod().Replace("8:00 PM", "20:00"));
        Assert.EndsWith("(Every 3 days)", Every(3, ScheduleUnit.Days, saturday).DescribeNextRun(At(4, 9)));
        Assert.Equal(TimeSpan.FromDays(3), Every(3, ScheduleUnit.Days, saturday).Period);
        Assert.Equal(TimeSpan.FromDays(14), Every(2, ScheduleUnit.Weeks, saturday).Period);
    }

    [Fact]
    public void Out_of_range_counts_are_clamped_not_broken()
    {
        Assert.Equal(TimeSpan.FromDays(1), Every(0, ScheduleUnit.Days, At(1, 0)).Period);
        Assert.Equal(TimeSpan.FromDays(366), Every(5000, ScheduleUnit.Days, At(1, 0)).Period);
    }

    [Fact]
    public void Changing_a_custom_schedule_restarts_its_count_while_other_kinds_keep_their_timing()
    {
        var backup = new Backup { Name = "local_c" };
        backup.Schedule = Every(3, ScheduleUnit.Days, At(1, 0));
        var three = new SchedulePlan(backup, ScheduledTaskKind.Backup, backup.Schedule).Timing;
        backup.Schedule = Every(2, ScheduleUnit.Days, At(1, 0));
        Assert.NotEqual(three, new SchedulePlan(backup, ScheduledTaskKind.Backup, backup.Schedule).Timing);
        backup.Schedule = Every(2, ScheduleUnit.Days, At(2, 0));
        Assert.NotEqual(three, new SchedulePlan(backup, ScheduledTaskKind.Backup, backup.Schedule).Timing);

        // A daily schedule's timing is what it was before Custom existed, so
        // updating Backspace does not recompute anyone's next run.
        var daily = new BackupSchedule { Frequency = ScheduleFrequency.Daily, TimeOfDay = TimeSpan.FromHours(20) };
        Assert.Equal(FormattableString.Invariant($"Daily|{TimeSpan.FromHours(20).Ticks}|127|4"),
            new SchedulePlan(backup, ScheduledTaskKind.Backup, daily).Timing);
    }
    /// <summary>U350 (owner, 8 December 2026): every two days at 20:00, made
    /// and run at 16:00, still said "Next: tonight 20:00"; the first backup
    /// should stand for the first scheduled one.</summary>
    [Fact]
    public void A_first_backup_run_before_the_first_time_that_day_stands_for_it()
    {
        var s = Every(2, ScheduleUnit.Days, At(8, 0));
        Assert.Equal(At(8, 20), s.ComputeNextFire(At(8, 16, 5)));
        Assert.True(s.TakeFirstSlot(At(8, 16)));
        Assert.Equal(At(10, 0), s.StartDate);
        Assert.Equal(At(10, 20), s.ComputeNextFire(At(8, 16, 5)));
        Assert.Equal(At(12, 20), s.ComputeNextFire(At(10, 20, 1)));

        // Not when the first time is another day (a start day chosen later),
        // nor once that day's time has passed (the run was the catch-up),
        // nor for an hourly calendar.
        var later = Every(2, ScheduleUnit.Days, At(9, 0));
        Assert.False(later.TakeFirstSlot(At(8, 16)));
        Assert.Equal(At(9, 0), later.StartDate);
        var passed = Every(2, ScheduleUnit.Days, At(8, 0));
        Assert.False(passed.TakeFirstSlot(At(8, 21)));
        Assert.Equal(At(8, 0), passed.StartDate);
        Assert.False(Every(6, ScheduleUnit.Hours, At(8, 0)).TakeFirstSlot(At(8, 16)));
        // Weeks: the next one is a week (times the step) later.
        var weekly = Every(1, ScheduleUnit.Weeks, At(8, 0));
        Assert.True(weekly.TakeFirstSlot(At(8, 9)));
        Assert.Equal(At(15, 20), weekly.ComputeNextFire(At(8, 9, 30)));
    }

    /// <summary>U350 (owner, 8 December 2026): "daily backup should behave the
    /// same way": a daily backup made and run at 4 pm does not run again at
    /// 8 pm that day.</summary>
    [Fact]
    public void A_daily_or_weekly_first_backup_stands_for_that_days_run()
    {
        var daily = new BackupSchedule { Frequency = ScheduleFrequency.Daily, TimeOfDay = TimeSpan.FromHours(20) };
        Assert.Equal(At(8, 20), daily.ComputeNextFire(At(8, 16, 5)));
        Assert.True(daily.TakeFirstSlot(At(8, 16)));
        Assert.Equal(At(9, 20), daily.ComputeNextFire(At(8, 16, 5)));
        Assert.Equal(At(10, 20), daily.ComputeNextFire(At(9, 20, 1)));
        // Not after that day's time (the 8 pm run already happened or was missed).
        var late = new BackupSchedule { Frequency = ScheduleFrequency.Daily, TimeOfDay = TimeSpan.FromHours(20) };
        Assert.False(late.TakeFirstSlot(At(8, 21)));
        Assert.Equal(At(9, 20), late.ComputeNextFire(At(8, 21, 5)));
        Assert.Null(late.StartDate);

        // Weekly on that day and three days later: the next is the later day.
        var day = At(8, 0).DayOfWeek;
        var weekly = new BackupSchedule { Frequency = ScheduleFrequency.Weekly, TimeOfDay = TimeSpan.FromHours(20),
            WeeklyDaysBitmask = (1 << (int)day) | (1 << (((int)day + 3) % 7)) };
        Assert.True(weekly.TakeFirstSlot(At(8, 16)));
        Assert.Equal(At(11, 20), weekly.ComputeNextFire(At(8, 16, 5)));

        // Hourly schedules keep their times.
        var hourly = new BackupSchedule { Frequency = ScheduleFrequency.Hourly, HourlyInterval = 4, TimeOfDay = TimeSpan.Zero };
        Assert.False(hourly.TakeFirstSlot(At(8, 9)));
        Assert.Null(hourly.StartDate);
    }
}
