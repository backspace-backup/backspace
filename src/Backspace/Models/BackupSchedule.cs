using System;

namespace Backspace.Models;

public enum ScheduleFrequency
{
    Daily,
    Weekly,
    Hourly,
    /// <summary>Once a month at <see cref="BackupSchedule.TimeOfDay"/>
    /// on the first day of the month. Added for the "monthly
    /// integrity-check" maintenance policy; the existing
    /// Daily/Weekly/Hourly cadences are kept for actual backups.
    /// Windows Task Scheduler maps this to a MonthlyTrigger with
    /// every-month + day-1 + WhichWeek-irrelevant.</summary>
    Monthly,
    /// <summary>Once a year, on 1 January at <see cref="BackupSchedule.TimeOfDay"/>.
    /// Offered for checks only (U179).</summary>
    Yearly,
    /// <summary>Every <see cref="BackupSchedule.CustomEvery"/> hours, days or
    /// weeks (<see cref="BackupSchedule.CustomUnit"/>), counted from
    /// <see cref="BackupSchedule.StartDate"/> at
    /// <see cref="BackupSchedule.TimeOfDay"/> (U305, owner 4 December 2026:
    /// "running a backup every 2 or 3 days"). A fixed calendar, like Daily
    /// and Weekly: a late or caught-up run does not move the next ones.</summary>
    Custom,
}

/// <summary>The unit of a custom schedule (U305).</summary>
public enum ScheduleUnit
{
    Hours,
    Days,
    Weeks,
}

/// <summary>
/// Translated into a Windows scheduled task trigger by TaskSchedulerService.
/// Deliberately smaller than cron — the UX is about beginners.
/// </summary>
public sealed class BackupSchedule
{
    public ScheduleFrequency Frequency { get; set; } = ScheduleFrequency.Daily;

    /// <summary>Time of day for daily/weekly triggers. TimeSpan since midnight.</summary>
    public TimeSpan TimeOfDay { get; set; } = TimeSpan.FromHours(20); // 8 PM default — matches original

    /// <summary>For weekly. Bitmask: Sunday=1, Monday=2, ..., Saturday=64.</summary>
    public int WeeklyDaysBitmask { get; set; } = 0b0111_1111; // every day

    /// <summary>A weekly schedule with no day picked (every day, the model's
    /// default, or none) runs on <paramref name="nowLocal"/>'s weekday. The
    /// editors offer Weekly without a day picker, and such a backup ran
    /// every day, described as "Daily" (review, 30 November 2026).</summary>
    public void PinWeeklyDay(DateTime nowLocal)
    {
        if (Frequency == ScheduleFrequency.Weekly && WeeklyDaysBitmask is 0 or 0b0111_1111)
            WeeklyDaysBitmask = 1 << (int)nowLocal.DayOfWeek;
    }

    /// <summary>For hourly. E.g. 4 = "every 4 hours", day and night (U464,
    /// owner, 29 December 2026: "A"): one of the times is
    /// <see cref="TimeOfDay"/>. It used to start again each day at that time
    /// and never ran earlier in the day: every 4 hours from 20:00 ran at 20:00
    /// and 00:00, then waited 20 hours.</summary>
    public int HourlyInterval { get; set; } = 4;

    /// <summary>An interval that doesn't fit a whole number of times in a day
    /// (5 hours, 48 hours) has other times each day: the day it counts from.</summary>
    private DateTime HoursFrom => 24 % Math.Max(1, HourlyInterval) == 0 ? new DateTime(2000, 1, 1) : StartDate?.Date ?? new DateTime(2000, 1, 1);

    /// <summary>What an hourly schedule's times follow besides its fields (<c>SchedulePlan.Timing</c>).</summary>
    internal long HoursCountedFrom => HoursFrom.Ticks;

    /// <summary>An editor sets the schedule's kind, time and hours: when one of
    /// them changed, an interval such as 5 hours counts from the time chosen
    /// on <paramref name="nowLocal"/>'s day (U464).</summary>
    public void SetTimes(ScheduleFrequency frequency, TimeSpan timeOfDay, int hours, DateTime nowLocal)
    {
        hours = Math.Max(1, hours);
        if (frequency == ScheduleFrequency.Hourly && 24 % hours != 0
            && (StartDate is null || Frequency != frequency || TimeOfDay != timeOfDay || HourlyInterval != hours))
            StartDate = nowLocal.Date;
        (Frequency, TimeOfDay, HourlyInterval) = (frequency, timeOfDay, hours);
    }

    /// <summary>For custom. Verbatim cron-like string (optional future use).</summary>
    public string CustomExpression { get; set; } = "";

    /// <summary>For <see cref="ScheduleFrequency.Custom"/>: every this many
    /// <see cref="CustomUnit"/>s (U305).</summary>
    public int CustomEvery { get; set; } = 2;

    /// <summary>For <see cref="ScheduleFrequency.Custom"/>.</summary>
    public ScheduleUnit CustomUnit { get; set; } = ScheduleUnit.Days;

    /// <summary>For <see cref="ScheduleFrequency.Custom"/>: the day the
    /// count starts from (local date; its time is ignored). The first run is
    /// on this day at <see cref="TimeOfDay"/>, then every
    /// <see cref="CustomEvery"/> units. Null counts from today.
    /// For daily, weekly, monthly and yearly schedules: the first day they may
    /// run, set when a first backup stood for that day's run (U350). A day
    /// already past changes nothing. For hourly: see <see cref="SetTimes"/>.</summary>
    public DateTime? StartDate { get; set; }

    /// <summary>The longest custom interval offered: a year, in any unit.</summary>
    public static int CustomMaximum(ScheduleUnit unit) => unit switch
    {
        ScheduleUnit.Hours => 24 * 366,
        ScheduleUnit.Days => 366,
        _ => 52,
    };

    private int CustomEveryClamped => Math.Clamp(CustomEvery, 1, CustomMaximum(CustomUnit));

    private TimeSpan CustomStep => CustomUnit switch
    {
        ScheduleUnit.Hours => TimeSpan.FromHours(CustomEveryClamped),
        ScheduleUnit.Days => TimeSpan.FromDays(CustomEveryClamped),
        _ => TimeSpan.FromDays(7 * CustomEveryClamped),
    };

    // ---- preconditions ----

    /// <summary>Don't run on battery (matches original scheduled-task.xml).</summary>
    public bool SkipOnBattery { get; set; } = true;

    /// <summary>Stop if going on battery mid-run.</summary>
    public bool StopOnBattery { get; set; } = true;

    /// <summary>Only run if network is available. Applies only to backups
    /// with a destination that needs the network (see
    /// <see cref="Backup.NeedsNetwork"/>): a backup to a local folder or
    /// external drive runs offline too (U044).</summary>
    public bool RequireNetwork { get; set; } = true;

    /// <summary>
    /// If the scheduled run was missed (PC off/asleep), run it as soon as the PC wakes.
    /// Always on since U226 (owner: "Who would not want that?"); kept for
    /// older settings files, no longer read.
    /// </summary>
    public bool CatchUpMissedRuns { get; set; } = true;

    /// <summary>A check's own conditions instead of its backup's (U226: "By
    /// default inherit from backup but allow overrides"). Then
    /// <see cref="SkipOnBattery"/> and <see cref="UnmeteredOnly"/> are this
    /// check's.</summary>
    public bool OwnConditions { get; set; }

    /// <summary>A check's own "Run only while on an unmetered connection",
    /// with <see cref="OwnConditions"/>.</summary>
    public bool UnmeteredOnly { get; set; } = true;

    /// <summary>
    /// Pause all runs until this UTC time (user-initiated "snooze"). Task remains
    /// registered but the entry point no-ops until we're past this time.
    /// </summary>
    public DateTime? PausedUntilUtc { get; set; }

    /// <summary>Max execution time before the task is killed. 72h matches original.</summary>
    public TimeSpan ExecutionTimeLimit { get; set; } = TimeSpan.FromHours(72);

    /// <summary>About how often it runs; null for an unknown kind.</summary>
    public TimeSpan? Period => Frequency switch
    {
        ScheduleFrequency.Hourly => TimeSpan.FromHours(Math.Max(1, HourlyInterval)),
        ScheduleFrequency.Daily => TimeSpan.FromDays(1),
        // The longest wait between two of its days, about.
        ScheduleFrequency.Weekly => TimeSpan.FromDays(Math.Ceiling(7.0 / Math.Max(1, System.Numerics.BitOperations.PopCount((uint)(WeeklyDaysBitmask & 0x7F))))),
        ScheduleFrequency.Monthly => TimeSpan.FromDays(31),
        ScheduleFrequency.Yearly => TimeSpan.FromDays(366),
        ScheduleFrequency.Custom => CustomStep,
        _ => null,
    };

    /// <summary>How long after a scheduled time its run may still start before
    /// the time counts as missed: a run queued behind another, or caught up
    /// as the computer wakes, starts well within it.</summary>
    public static readonly TimeSpan MissedAfter = TimeSpan.FromHours(1);

    /// <summary>The first scheduled time after the last completed backup, when
    /// it passed more than <see cref="MissedAfter"/> ago without a run (U265,
    /// owner 26 November 2026: a daily backup showed a green check 9 days
    /// after its last run; 27 November: "Why tolerate...?"). Null when no
    /// scheduled time was missed. Times inside a pause are not missed.</summary>
    /// <param name="ranUtc">When the last complete run started: a time the
    /// schedule passes over because of it (<see cref="PassedOver"/>) was not
    /// missed (U436: a run at 10:21 made the 20:00 one unnecessary, and the
    /// next day the tile was orange for it).</param>
    public DateTime? MissedSlotUtc(DateTime lastCompletedUtc, DateTime nowUtc, DateTime? ranUtc = null)
    {
        if (PausedUntilUtc is { } until && until > nowUtc) return null;
        var from = PausedUntilUtc is { } ended && ended > lastCompletedUtc ? ended : lastCompletedUtc;
        return NextDueUtc(from, ranUtc) is { } due && nowUtc - due > MissedAfter ? due : null;
    }

    /// <summary>A scheduled time passed without a run: <see cref="MissedSlotUtc"/>.</summary>
    public bool Missed(DateTime lastCompletedUtc, DateTime nowUtc, DateTime? ranUtc = null) => MissedSlotUtc(lastCompletedUtc, nowUtc, ranUtc) is not null;

    /// <summary>The scheduled time <paramref name="dueUtc"/> is passed over
    /// when the same work was done less than half its period before it: 12
    /// hours for a daily backup (U400), 3½ days for a weekly check (U268). The
    /// one rule for the schedule, the cards and "overdue" (U436).</summary>
    internal bool PassedOver(DateTime dueUtc, DateTime ranUtc)
        => ComputeNextFire(dueUtc.ToLocalTime())?.ToUniversalTime() is { } following && dueUtc - ranUtc < (following - dueUtc) / 2;

    /// <summary>The first scheduled time after <paramref name="fromUtc"/>
    /// that is not <see cref="PassedOver"/> for work done at <paramref name="ranUtc"/>.</summary>
    internal DateTime? NextDueUtc(DateTime fromUtc, DateTime? ranUtc)
    {
        var due = ComputeNextFire(fromUtc.ToLocalTime())?.ToUniversalTime();
        while (due is { } slot && ranUtc is { } ran && PassedOver(slot, ran))
            due = ComputeNextFire(slot.ToLocalTime())?.ToUniversalTime() is { } next && next > slot ? next : null;
        return due;
    }

    // ----------------------------------------------------------------
    // Human-friendly "next run" formatter
    // ----------------------------------------------------------------

    /// <summary>
    /// Returns a "Tonight 20:00 (Daily)"-style label for the next time
    /// this schedule will fire, computed in local time. Used by the
    /// Backups list and the Dashboard tile so the user can read off
    /// "when does this next happen" at a glance instead of decoding a
    /// cron-ish description.
    /// </summary>
    /// <param name="now">The "now" reference (local time). Caller passes
    /// <see cref="DateTime.Now"/>; an override exists for tests.</param>
    public string DescribeNextRun(DateTime now)
    {
        var next = ComputeNextFire(now);
        // The absolute portion ("Tonight 20:00") already carries the
        // time-of-day; keep the parenthetical period short by dropping
        // the "at HH:MM" suffix DescribePeriod includes. The user's
        // exact complaint: "If period is Tonight 20:00, only show
        // after (Daily), it is redundant to show Daily and the time
        // if the time is the same as the next time."
        var periodShort = DescribePeriodShort();
        // Shown on the card in the person's language (P011); English unchanged.
        if (next is null) return Backspace.Localization.Tr.Shown(DescribePeriod());
        return Backspace.Localization.Tr.Format("Code_BackupSchedule_NextRun", Backspace.Localization.Tr.Shown(HumaniseAbsolute(next.Value, now)), Backspace.Localization.Tr.Shown(periodShort));
    }

    /// <summary>The same in two parts for a row of the list of backups
    /// (U445), when and how often: "Today 20:00" and "Daily". Any time
    /// today is "Today" there: "This afternoon" has no room, and one word
    /// down the column is quicker to read.</summary>
    internal (string When, string Period, DateTime? At) NextRunParts(DateTime now)
    {
        var next = ComputeNextFire(now);
        if (next is not { } at) return (Backspace.Localization.Tr.Shown(DescribePeriod()), "", null);
        var when = at.Date == now.Date ? Backspace.Localization.Tr.Format("Code_BackupList_Today", FormatLocalTime(at.TimeOfDay)) : Backspace.Localization.Tr.Shown(HumaniseAbsolute(at, now));
        return (when, OneDayAWeek ? Backspace.Localization.Tr.Get("Code_BackupList_Weekly") : Backspace.Localization.Tr.Shown(DescribePeriodShort()), at);
    }

    // The day is in the time already: "Mon 01:36 · Weekly".
    private bool OneDayAWeek => Frequency == ScheduleFrequency.Weekly && System.Numerics.BitOperations.PopCount((uint)WeeklyDaysBitmask) == 1;

    /// <summary>
    /// Period description with the time-of-day stripped — used inside
    /// the parentheses of <see cref="DescribeNextRun"/> where the
    /// absolute prefix already shows the time. Daily → "Daily";
    /// Weekly with day list → "Weekly (Mon, Fri)"; Hourly variants
    /// have no time-of-day to strip so they stay unchanged.
    /// </summary>
    private string DescribePeriodShort()
    {
        return Frequency switch
        {
            ScheduleFrequency.Daily   => "Daily",
            ScheduleFrequency.Weekly  => DescribeWeeklyShort(),
            ScheduleFrequency.Hourly  => HourlyInterval == 1 ? "Hourly" : $"Every {HourlyInterval}h",
            ScheduleFrequency.Monthly => "Monthly",
            ScheduleFrequency.Yearly  => "Yearly",
            ScheduleFrequency.Custom  => DescribeCustomShort(),
            _                        => Frequency.ToString(),
        };
    }

    private string DescribeWeeklyShort()
    {
        if (WeeklyDaysBitmask == 0) return "Weekly";
        if (WeeklyDaysBitmask == 0b0111_1111) return "Daily";

        var days = new System.Collections.Generic.List<string>(7);
        var names = new[] { "Sun", "Mon", "Tue", "Wed", "Thu", "Fri", "Sat" };
        for (int i = 0; i < 7; i++)
            if ((WeeklyDaysBitmask & (1 << i)) != 0) days.Add(names[i]);
        return $"Weekly ({string.Join(", ", days)})";
    }

    /// <summary>
    /// "Daily at 20:00", "Weekly at 14:00 (Mon, Fri)", "Every 4h"
    /// — full-fat periodicity blurb used inside the parentheses next to
    /// the next-fire absolute. Was previously just "Daily" / "Weekly" /
    /// "Every 4h" which dropped the time-of-day info that the absolute
    /// already shows; user feedback was that the parens were redundant
    /// when the time wasn't explicit. Time format respects the user's
    /// Windows locale (12h vs 24h).
    /// </summary>
    public string DescribePeriod()
    {
        var time = FormatLocalTime(TimeOfDay);
        return Frequency switch
        {
            ScheduleFrequency.Daily   => $"Daily at {time}",
            ScheduleFrequency.Weekly  => DescribeWeekly(time),
            ScheduleFrequency.Hourly  => HourlyInterval == 1 ? "Hourly" : $"Every {HourlyInterval}h",
            ScheduleFrequency.Monthly => $"Monthly on the 1st at {time}",
            ScheduleFrequency.Yearly  => $"Yearly on 1 January at {time}",
            ScheduleFrequency.Custom  => CustomUnit == ScheduleUnit.Hours ? DescribeCustomShort() : $"{DescribeCustomShort()} at {time}",
            _                         => Frequency.ToString(),
        };
    }

    /// <summary>"Every 3 days", "Every 2 weeks (Sat)", "Every 5 hours";
    /// "Every day" for one.</summary>
    private string DescribeCustomShort()
    {
        var n = CustomEveryClamped;
        var unit = CustomUnit switch { ScheduleUnit.Hours => "hour", ScheduleUnit.Days => "day", _ => "week" };
        var every = n == 1 ? $"Every {unit}" : $"Every {n} {unit}s";
        return CustomUnit == ScheduleUnit.Weeks
            ? $"{every} ({(StartDate ?? DateTime.Today):ddd})"
            : every;
    }

    private string DescribeWeekly(string time)
    {
        // No bits set is a degenerate state, fall back gracefully.
        if (WeeklyDaysBitmask == 0) return $"Weekly at {time}";
        if (WeeklyDaysBitmask == 0b0111_1111) return $"Daily at {time}";

        var days = new System.Collections.Generic.List<string>(7);
        var names = new[] { "Sun", "Mon", "Tue", "Wed", "Thu", "Fri", "Sat" };
        for (int i = 0; i < 7; i++)
            if ((WeeklyDaysBitmask & (1 << i)) != 0) days.Add(names[i]);
        return $"Weekly at {time} ({string.Join(", ", days)})";
    }

    /// <summary>
    /// Format a TimeOfDay using the current Windows short-time pattern.
    /// Honors the user's 12h vs 24h preference (Region settings) — what
    /// the user sees in the time picker is what they see in the schedule
    /// description. Falls back to 24h on any culture-conversion error
    /// rather than failing the whole formatter.
    /// </summary>
    private static string FormatLocalTime(TimeSpan t)
    {
        try
        {
            var d = DateTime.Today.Add(t);
            var fmt = System.Globalization.CultureInfo.CurrentCulture.DateTimeFormat.ShortTimePattern;
            // Linux and macOS put a narrow no-break space before AM/PM: a plain one, as on Windows.
            return d.ToString(fmt, System.Globalization.CultureInfo.CurrentCulture).Replace('\u202F', ' ');
        }
        catch
        {
            return t.ToString(@"hh\:mm");
        }
    }

    /// <summary>
    /// Compute the next concrete fire time after <paramref name="now"/>.
    /// Returns null for frequencies we can't predict (custom expressions
    /// — currently unused, but defensive).
    /// </summary>
    public DateTime? ComputeNextFire(DateTime now)
    {
        // A first backup stood for today's run (U350): nothing before that day.
        if (Frequency is not (ScheduleFrequency.Custom or ScheduleFrequency.Hourly)
            && StartDate is { } start && start.Date > now.Date)
            now = DateTime.SpecifyKind(start.Date, now.Kind);
        switch (Frequency)
        {
            case ScheduleFrequency.Daily:
            {
                var todayAt = now.Date.Add(TimeOfDay);
                return todayAt > now ? todayAt : todayAt.AddDays(1);
            }
            case ScheduleFrequency.Hourly:
            {
                var step = Math.Max(1, HourlyInterval);
                // Work in ticks so saved seconds/fractions remain aligned.
                // Walking whole hours can never align with a fractional-hour
                // start and can skip the first future start even without it.
                if (step > DateTime.MaxValue.Ticks / TimeSpan.TicksPerHour) return null;
                var intervalTicks = (long)step * TimeSpan.TicksPerHour;
                var elapsed = (now.Ticks - HoursFrom.Add(TimeOfDay).Ticks) % intervalTicks;
                var remaining = intervalTicks - (elapsed < 0 ? elapsed + intervalTicks : elapsed);
                return remaining > DateTime.MaxValue.Ticks - now.Ticks
                    ? null : now.AddTicks(remaining);
            }
            case ScheduleFrequency.Weekly:
            {
                // Walk forward up to 7 days to find the first day that's
                // ticked in the bitmask AND whose TimeOfDay is in the
                // future of `now`.
                for (int delta = 0; delta < 8; delta++)
                {
                    var candidate = now.Date.AddDays(delta).Add(TimeOfDay);
                    var dow = (int)candidate.DayOfWeek; // Sunday = 0
                    var dayBit = 1 << dow;
                    if ((WeeklyDaysBitmask & dayBit) == 0) continue;
                    if (candidate > now) return candidate;
                }
                return null;
            }
            case ScheduleFrequency.Monthly:
            {
                // First of THIS month at TimeOfDay, or first of NEXT
                // month if that's already in the past.
                var thisMonth = new DateTime(now.Year, now.Month, 1, 0, 0, 0, now.Kind).Add(TimeOfDay);
                if (thisMonth > now) return thisMonth;
                var nextMonth = new DateTime(now.Year, now.Month, 1, 0, 0, 0, now.Kind).AddMonths(1).Add(TimeOfDay);
                return nextMonth;
            }
            case ScheduleFrequency.Yearly:
            {
                var thisYear = new DateTime(now.Year, 1, 1, 0, 0, 0, now.Kind).Add(TimeOfDay);
                return thisYear > now ? thisYear : thisYear.AddYears(1);
            }
            case ScheduleFrequency.Custom:
            {
                // A fixed calendar from the start day (U305): the start, then
                // every step after it. Days and weeks keep the clock time
                // across daylight-saving changes (local wall-clock arithmetic).
                var first = (StartDate?.Date ?? now.Date).Add(TimeOfDay);
                first = DateTime.SpecifyKind(first, now.Kind);
                if (first > now) return first;
                var step = CustomStep.Ticks;
                var passed = (now.Ticks - first.Ticks) / step + 1;
                if (passed > (DateTime.MaxValue.Ticks - first.Ticks) / step) return null;
                return first.AddTicks(passed * step);
            }
            default:
                return null;
        }
    }

    /// <summary>
    /// U350 (owner, 8 December 2026: a backup every two days, created and
    /// run at 4 pm, still said "Next: tonight 20:00"; "it should run the
    /// first backup just like if it was the first scheduled one"; and the
    /// same for a daily backup). A first complete backup that started on the
    /// day of the schedule's next time, before that time, stands for it: a
    /// custom calendar then counts from that day, so the next run is a full
    /// step later; a daily, weekly, monthly or yearly schedule next runs on a
    /// later day. Hourly schedules are left alone. True when it moved
    /// <see cref="StartDate"/>.
    /// </summary>
    public bool TakeFirstSlot(DateTime runStartLocal)
    {
        if (Frequency == ScheduleFrequency.Hourly
            || (Frequency == ScheduleFrequency.Custom && CustomUnit == ScheduleUnit.Hours)) return false;
        if (ComputeNextFire(runStartLocal) is not { } slot || slot.Date != runStartLocal.Date) return false;
        StartDate = Frequency == ScheduleFrequency.Custom ? slot.Date.Add(CustomStep) : slot.Date.AddDays(1);
        return true;
    }

    private static string HumaniseAbsolute(DateTime when, DateTime now)
    {
        var date = when.Date;
        var today = now.Date;
        // Respect user's locale time format — Windows users on US locales
        // see "8:00 PM", on EU locales "20:00".
        var time = FormatLocalTime(when.TimeOfDay);

        if (date == today)
        {
            // "Tonight" reads better than "Today" once the user's mental
            // model is "evening". Below noon → "this morning", noon-18 →
            // "this afternoon", 18+ → "tonight".
            return when.Hour switch
            {
                <  6 => $"Early today {time}",
                < 12 => $"This morning {time}",
                < 18 => $"This afternoon {time}",
                _    => $"Tonight {time}",
            };
        }
        if (date == today.AddDays(1)) return $"Tomorrow {time}";
        if ((date - today).TotalDays < 7)
            return when.ToString("ddd", Backspace.Localization.Tr.DatesCulture) + " " + time;
        return when.ToString("ddd dd MMM", Backspace.Localization.Tr.DatesCulture) + " " + time;
    }
}
