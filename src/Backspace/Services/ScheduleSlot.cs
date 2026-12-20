using System;

namespace Backspace.Services;

/// <summary>Where a scheduled backup's slot is between its runs (U431,
/// scheduled waits; follows U413). Saved in schedule-state.json as three
/// fields older versions also write (the slot that runs, a resume due, a
/// resume running); this is the one reading of them, and
/// <see cref="ScheduleSlots"/> the only way they change, so no combination
/// that means nothing is ever saved.</summary>
internal enum ScheduleSlot
{
    /// <summary>Waits for its next time.</summary>
    Idle,
    /// <summary>Its scheduled run (or a run the service started outside the
    /// schedule) runs. Still so when the schedule starts again: it was cut
    /// short, and is resumed.</summary>
    Running,
    /// <summary>A run cut short is due again at once (U131).</summary>
    ResumeDue,
    /// <summary>That resume runs. Cut short by a crash or a power loss, it
    /// is not resumed again (a backup that brings the computer down must not
    /// restart at every start); stopped cleanly, it is.</summary>
    Resuming,
}

/// <summary>The moves of a <see cref="ScheduleSlot"/> (U431).</summary>
internal static class ScheduleSlots
{
    /// <summary>The slot an entry is in. An entry an older version saved with
    /// more than one field set reads as the strongest of them: a run that was
    /// running, then a resume running, then a resume due.</summary>
    internal static ScheduleSlot Of(ScheduleState.Entry entry)
        => entry.RunningSlotUtc is not null ? ScheduleSlot.Running
            : entry.Resuming ? ScheduleSlot.Resuming
            : entry.ResumeDue ? ScheduleSlot.ResumeDue
            : ScheduleSlot.Idle;

    /// <summary>The entry in <paramref name="slot"/>, its three fields
    /// consistent: only <see cref="ScheduleSlot.Running"/> keeps a running
    /// slot's time (<paramref name="slotUtc"/>, or the one it had, or its next time).</summary>
    internal static ScheduleState.Entry In(ScheduleState.Entry entry, ScheduleSlot slot, DateTime? slotUtc = null) => slot switch
    {
        ScheduleSlot.Idle => entry with { RunningSlotUtc = null, ResumeDue = false, Resuming = false },
        ScheduleSlot.Running => entry with { RunningSlotUtc = slotUtc ?? entry.RunningSlotUtc ?? entry.NextUtc, ResumeDue = false, Resuming = false },
        ScheduleSlot.ResumeDue => entry with { RunningSlotUtc = null, ResumeDue = true, Resuming = false },
        ScheduleSlot.Resuming => entry with { RunningSlotUtc = null, ResumeDue = false, Resuming = true },
        _ => throw new ArgumentOutOfRangeException(nameof(slot), slot, null),
    };

    /// <summary>The run starts. <paramref name="advanced"/> is the entry moved
    /// on to its next time; <paramref name="previous"/> the one that was due:
    /// a resume due becomes a resume running, any other the slot that runs.</summary>
    internal static ScheduleState.Entry Started(ScheduleState.Entry advanced, ScheduleState.Entry previous)
        => Of(previous) == ScheduleSlot.ResumeDue ? In(advanced, ScheduleSlot.Resuming)
            : In(advanced, ScheduleSlot.Running, previous.NextUtc);

    /// <summary>The run ended, whatever its outcome: the slot waits again. A
    /// resume asked for meanwhile (a run from the window cut short, U312) stays due.</summary>
    internal static ScheduleState.Entry Ended(ScheduleState.Entry entry)
        => Of(entry) is ScheduleSlot.Running or ScheduleSlot.Resuming ? In(entry, ScheduleSlot.Idle) : entry;

    /// <summary>The run was stopped by its conditions (battery, a metered
    /// network): it is due again at once, from the entry as it was before it started.</summary>
    internal static ScheduleState.Entry StoppedByConditions(ScheduleState.Entry previous) => In(previous, ScheduleSlot.ResumeDue);

    /// <summary>A run was cut short, so it is resumed when the schedule next
    /// starts: it stays (or becomes, for a run the service started outside
    /// the schedule, Backspace --run) the slot that runs. Null when it isn't
    /// resumed: a resume that crashed or lost power, not
    /// <paramref name="stopped"/> cleanly (Quit, an update, Windows shutting down).</summary>
    internal static ScheduleState.Entry? CutShort(ScheduleState.Entry entry, bool stopped) => Of(entry) switch
    {
        ScheduleSlot.Running => entry,
        ScheduleSlot.Resuming when !stopped => null,
        _ => In(entry, ScheduleSlot.Running),
    };

    /// <summary>The schedule starts (Backspace or its service starting): a run
    /// still running was cut short and is due at once; a resume still running
    /// was cut short again and waits for its next time. Null when nothing changes.</summary>
    internal static ScheduleState.Entry? AtStart(ScheduleState.Entry entry, DateTime nowUtc) => Of(entry) switch
    {
        ScheduleSlot.Running => In(entry with { NextUtc = nowUtc }, ScheduleSlot.ResumeDue),
        ScheduleSlot.Resuming => In(entry, ScheduleSlot.Idle),
        _ => null,
    };

    /// <summary>A backup started from the window was cut short (U312): due at
    /// once, unless a resume is already due. Null when nothing changes.</summary>
    internal static ScheduleState.Entry? ResumeNow(ScheduleState.Entry entry, DateTime nowUtc)
        => Of(entry) == ScheduleSlot.ResumeDue ? null : In(entry with { NextUtc = nowUtc }, ScheduleSlot.ResumeDue);
}
