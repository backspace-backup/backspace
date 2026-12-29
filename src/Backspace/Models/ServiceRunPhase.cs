using System;

namespace Backspace.Models;

/// <summary>Where one run of the background service is, as the service
/// tells the window (U431, the service's hand-over of runs; follows U413's
/// <see cref="RunState"/>). The Windows service and the macOS and Linux
/// service host each keep one per run; the window, the command line and the
/// schedule read it. Its names on the wire and in the service's saved
/// replies are unchanged, so a window and a service of different versions
/// (during an update) still understand each other.</summary>
public enum ServiceRunPhase
{
    /// <summary>No run yet.</summary>
    Idle,
    /// <summary>Its slot is taken: its records are written and its worker is starting.</summary>
    Starting,
    /// <summary>Its worker runs.</summary>
    Running,
    /// <summary>You pressed Stop; its worker is ending.</summary>
    Stopping,
    /// <summary>Its worker started but could not be confirmed or stopped:
    /// it keeps its slot until it ends, so the backup never runs twice.</summary>
    Unknown,
    /// <summary>Its worker ended having saved its result (whatever that
    /// result says: it may have warnings, or have waited for its destination).</summary>
    Completed,
    /// <summary>Its worker ended with a failure.</summary>
    Failed,
    /// <summary>Its worker never started.</summary>
    FailedToStart,
    /// <summary>Found unfinished when the service started again (a crash, a
    /// power loss, Windows shutting down), or its worker ended without a record.</summary>
    Interrupted,
}

/// <summary>The one reading of <see cref="ServiceRunPhase"/>: its wire names,
/// what each phase means, and the moves allowed between them (U431). Every
/// writer moves a run with <see cref="Refusal"/>, so a run can't end twice
/// or start again after it ended; every reader asks <see cref="IsGoing(string?)"/>
/// and its siblings instead of listing names.</summary>
public static class ServiceRunPhases
{
    public static string Name(ServiceRunPhase phase) => phase switch
    {
        ServiceRunPhase.Idle => "idle",
        ServiceRunPhase.Starting => "starting",
        ServiceRunPhase.Running => "running",
        ServiceRunPhase.Stopping => "stopping",
        ServiceRunPhase.Unknown => "unknown",
        ServiceRunPhase.Completed => "completed",
        ServiceRunPhase.Failed => "failed",
        ServiceRunPhase.FailedToStart => "failed-to-start",
        ServiceRunPhase.Interrupted => "interrupted",
        _ => throw new ArgumentOutOfRangeException(nameof(phase), phase, null),
    };

    /// <summary>The phase a wire name stands for, or null for a name no
    /// version of Backspace writes.</summary>
    public static ServiceRunPhase? Parse(string? name) => name switch
    {
        "idle" => ServiceRunPhase.Idle,
        "starting" => ServiceRunPhase.Starting,
        "running" => ServiceRunPhase.Running,
        "stopping" => ServiceRunPhase.Stopping,
        "unknown" => ServiceRunPhase.Unknown,
        "completed" => ServiceRunPhase.Completed,
        "failed" => ServiceRunPhase.Failed,
        "failed-to-start" => ServiceRunPhase.FailedToStart,
        "interrupted" => ServiceRunPhase.Interrupted,
        _ => null,
    };

    /// <summary>Its worker is starting, running or stopping.</summary>
    public static bool IsGoing(ServiceRunPhase phase) =>
        phase is ServiceRunPhase.Starting or ServiceRunPhase.Running or ServiceRunPhase.Stopping;

    /// <summary>Going, or not known to have ended: what holds a backup's slot
    /// and keeps its card showing a run.</summary>
    public static bool MayBeGoing(ServiceRunPhase phase) => IsGoing(phase) || phase == ServiceRunPhase.Unknown;

    /// <summary>Ended, one way or another: nothing moves it any more.</summary>
    public static bool HasEnded(ServiceRunPhase phase) =>
        phase is ServiceRunPhase.Completed or ServiceRunPhase.Failed or ServiceRunPhase.FailedToStart or ServiceRunPhase.Interrupted;

    /// <summary>Ended without saving a result of its own.</summary>
    public static bool EndedWithoutResult(ServiceRunPhase phase) =>
        phase is ServiceRunPhase.Failed or ServiceRunPhase.FailedToStart or ServiceRunPhase.Interrupted;

    public static bool IsGoing(string? name) => Parse(name) is { } phase && IsGoing(phase);
    public static bool MayBeGoing(string? name) => Parse(name) is { } phase && MayBeGoing(phase);
    public static bool HasEnded(string? name) => Parse(name) is { } phase && HasEnded(phase);
    public static bool EndedWithoutResult(string? name) => Parse(name) is { } phase && EndedWithoutResult(phase);

    /// <summary>How a worker's exit ends its run.</summary>
    public static ServiceRunPhase EndOf(int exitCode) => exitCode == 0 ? ServiceRunPhase.Completed : ServiceRunPhase.Failed;

    /// <summary>What the command line returns for a run that ended, in the
    /// service or not: 0 done, with warnings or with nothing to do too; 1 it
    /// failed or was stopped (as Backspace --help lists them, U463).</summary>
    public static int CommandLineCode(RunRecord record) =>
        record.Status == BackupRunStatus.Failed || record.StoppedByYou ? 1 : 0;

    /// <summary>How a run's saved record ends it: failed only when the record
    /// says the run failed.</summary>
    public static ServiceRunPhase EndOf(RunRecord record) =>
        record.Status == BackupRunStatus.Failed ? ServiceRunPhase.Failed : ServiceRunPhase.Completed;

    /// <summary>Why a run in <paramref name="from"/> may not move to
    /// <paramref name="to"/>, or null when it may. Moving to the phase it is
    /// already in is allowed (nothing changes).
    /// <list type="bullet">
    /// <item>A run is reserved (Starting), then its worker runs, never started,
    /// or could not be confirmed (Unknown).</item>
    /// <item>A running or unconfirmed worker may be stopped, and ends
    /// completed or failed; a stopping one ends the same ways.</item>
    /// <item>The macOS and Linux host learns of a run once it runs, and a run
    /// found unfinished at the service's start is recorded straight away: an
    /// idle record may begin running, or end completed or interrupted.</item>
    /// <item>A run that ended never moves again.</item>
    /// </list></summary>
    public static string? Refusal(ServiceRunPhase from, ServiceRunPhase to)
    {
        if (from == to) return null;
        var allowed = from switch
        {
            ServiceRunPhase.Idle => to is ServiceRunPhase.Starting or ServiceRunPhase.Running
                or ServiceRunPhase.Completed or ServiceRunPhase.Interrupted,
            ServiceRunPhase.Starting => to is ServiceRunPhase.Running or ServiceRunPhase.FailedToStart or ServiceRunPhase.Unknown,
            ServiceRunPhase.Running => to is ServiceRunPhase.Stopping or ServiceRunPhase.Unknown
                or ServiceRunPhase.Completed or ServiceRunPhase.Failed or ServiceRunPhase.Interrupted,
            ServiceRunPhase.Stopping => to is ServiceRunPhase.Completed or ServiceRunPhase.Failed or ServiceRunPhase.Interrupted,
            ServiceRunPhase.Unknown => to is ServiceRunPhase.Stopping or ServiceRunPhase.Completed or ServiceRunPhase.Failed,
            _ => false,
        };
        return allowed ? null : HasEnded(from)
            ? $"it already ended ({Name(from)}); {Name(to)} is not saved"
            : $"a run {Name(from)} cannot become {Name(to)}";
    }
}
