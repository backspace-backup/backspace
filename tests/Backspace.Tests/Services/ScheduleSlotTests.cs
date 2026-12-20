using System;
using System.Collections.Generic;
using System.Linq;
using Backspace.Services;
using Xunit;

namespace Backspace.Tests.Services;

/// <summary>U431: a scheduled backup's slot (waiting, running, a resume due,
/// a resume running) is one state with explicit moves, saved as the three
/// fields every version writes.</summary>
public sealed class ScheduleSlotTests
{
    private static readonly DateTime Next = new(2026, 12, 20, 2, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime Now = new(2026, 12, 20, 9, 30, 0, DateTimeKind.Utc);
    private static readonly ScheduleSlot[] All = Enum.GetValues<ScheduleSlot>();

    private static ScheduleState.Entry Entry(ScheduleSlot slot) => ScheduleSlots.In(new ScheduleState.Entry(Next, "daily 02:00",
        Pending: ["dest/a"], PendingSinceUtc: Now.AddHours(-1), CleanupPending: ["dest/b"]), slot);

    /// <summary>Every combination of the three saved fields, as any version
    /// may have left them.</summary>
    private static IEnumerable<ScheduleState.Entry> EverySaved()
    {
        foreach (var slot in new DateTime?[] { null, Next.AddDays(-1) })
            foreach (var due in new[] { false, true })
                foreach (var resuming in new[] { false, true })
                    yield return new ScheduleState.Entry(Next, "daily 02:00", slot, due, resuming);
    }

    private static void Consistent(ScheduleState.Entry entry)
    {
        var set = (entry.RunningSlotUtc is not null ? 1 : 0) + (entry.ResumeDue ? 1 : 0) + (entry.Resuming ? 1 : 0);
        Assert.True(set <= 1, $"more than one of running, resume due and resuming: {entry}");
        // The rest of the entry is never touched by a move.
        if (entry.Timing == "daily 02:00" && entry.Pending is not null)
        {
            Assert.Equal(["dest/a"], entry.Pending);
            Assert.Equal(["dest/b"], entry.CleanupPending);
        }
    }

    [Fact]
    public void Each_slot_saves_one_field_and_reads_back_as_itself()
    {
        foreach (var slot in All)
        {
            var entry = Entry(slot);
            Consistent(entry);
            Assert.Equal(slot, ScheduleSlots.Of(entry));
        }
        Assert.Equal(Next, Entry(ScheduleSlot.Running).RunningSlotUtc);
    }

    [Fact]
    public void A_mixed_entry_an_older_version_saved_reads_as_the_strongest_field()
    {
        foreach (var saved in EverySaved())
        {
            var expected = saved.RunningSlotUtc is not null ? ScheduleSlot.Running
                : saved.Resuming ? ScheduleSlot.Resuming : saved.ResumeDue ? ScheduleSlot.ResumeDue : ScheduleSlot.Idle;
            Assert.Equal(expected, ScheduleSlots.Of(saved));
            // Whatever it was, every move leaves it consistent.
            Consistent(ScheduleSlots.In(saved, ScheduleSlots.Of(saved)));
            Consistent(ScheduleSlots.Ended(ScheduleSlots.In(saved, ScheduleSlots.Of(saved))));
            if (ScheduleSlots.CutShort(saved, stopped: true) is { } cut) Consistent(ScheduleSlots.In(cut, ScheduleSlots.Of(cut)));
        }
    }

    [Fact]
    public void A_run_starts_as_the_slot_that_runs_and_a_resume_as_the_resume_running()
    {
        var advanced = new ScheduleState.Entry(Next.AddDays(1), "daily 02:00");
        var started = ScheduleSlots.Started(advanced, Entry(ScheduleSlot.Idle));
        Assert.Equal(ScheduleSlot.Running, ScheduleSlots.Of(started));
        Assert.Equal(Next, started.RunningSlotUtc);
        Assert.Equal(Next.AddDays(1), started.NextUtc);
        Assert.Equal(ScheduleSlot.Resuming, ScheduleSlots.Of(ScheduleSlots.Started(advanced, Entry(ScheduleSlot.ResumeDue))));
    }

    [Fact]
    public void A_run_cut_short_is_resumed_once_unless_it_was_stopped_cleanly()
    {
        // Running, cut short: stays the slot that runs, resumed at the next start.
        var running = Entry(ScheduleSlot.Running);
        Assert.Same(running, ScheduleSlots.CutShort(running, stopped: false));
        var due = ScheduleSlots.AtStart(running, Now)!;
        Assert.Equal((ScheduleSlot.ResumeDue, Now), (ScheduleSlots.Of(due), due.NextUtc));
        Consistent(due);

        // The resume runs and is cut short by a crash: not resumed again; at
        // the next start it waits for its next time.
        var resuming = Entry(ScheduleSlot.Resuming);
        Assert.Null(ScheduleSlots.CutShort(resuming, stopped: false));
        var waits = ScheduleSlots.AtStart(resuming, Now)!;
        Assert.Equal((ScheduleSlot.Idle, Next), (ScheduleSlots.Of(waits), waits.NextUtc));

        // Stopped cleanly (Quit, an update, a restart): resumed again.
        Assert.Equal(ScheduleSlot.Running, ScheduleSlots.Of(ScheduleSlots.CutShort(resuming, stopped: true)!));

        // A run the service started outside the schedule (Backspace --run).
        Assert.Equal(ScheduleSlot.Running, ScheduleSlots.Of(ScheduleSlots.CutShort(Entry(ScheduleSlot.Idle), stopped: false)!));

        // Nothing running: nothing to do at the start.
        Assert.Null(ScheduleSlots.AtStart(Entry(ScheduleSlot.Idle), Now));
        Assert.Null(ScheduleSlots.AtStart(Entry(ScheduleSlot.ResumeDue), Now));
    }

    [Fact]
    public void An_ended_run_waits_again_but_keeps_a_resume_asked_for_meanwhile()
    {
        Assert.Equal(ScheduleSlot.Idle, ScheduleSlots.Of(ScheduleSlots.Ended(Entry(ScheduleSlot.Running))));
        Assert.Equal(ScheduleSlot.Idle, ScheduleSlots.Of(ScheduleSlots.Ended(Entry(ScheduleSlot.Resuming))));
        // A backup started from the window was cut short while this ran (U312).
        Assert.Equal(ScheduleSlot.ResumeDue, ScheduleSlots.Of(ScheduleSlots.Ended(Entry(ScheduleSlot.ResumeDue))));
    }

    [Fact]
    public void Stopped_by_its_conditions_or_cut_short_from_the_window_it_is_due_at_once_once()
    {
        Assert.Equal(ScheduleSlot.ResumeDue, ScheduleSlots.Of(ScheduleSlots.StoppedByConditions(Entry(ScheduleSlot.Idle))));
        var resumed = ScheduleSlots.ResumeNow(Entry(ScheduleSlot.Running), Now)!;
        Assert.Equal((ScheduleSlot.ResumeDue, Now), (ScheduleSlots.Of(resumed), resumed.NextUtc));
        Consistent(resumed);
        Assert.Null(ScheduleSlots.ResumeNow(resumed, Now.AddMinutes(5)));
    }

    [Fact]
    public void No_slot_is_stuck_every_one_returns_to_waiting()
    {
        // From each slot, some sequence of the moves leads back to Idle.
        foreach (var slot in All)
        {
            var entry = Entry(slot);
            var path = ScheduleSlots.Of(entry) switch
            {
                ScheduleSlot.Running or ScheduleSlot.Resuming => ScheduleSlots.Ended(entry),
                ScheduleSlot.ResumeDue => ScheduleSlots.Ended(ScheduleSlots.Started(entry with { NextUtc = Next.AddDays(1) }, entry)),
                _ => entry,
            };
            Assert.Equal(ScheduleSlot.Idle, ScheduleSlots.Of(path));
        }
    }
}
