using System;

namespace Backspace.Models;

/// <summary>Where a restore check's saved record is (U431, restore-check
/// records; follows U413's <see cref="RunState"/>). The record keeps the
/// names older versions wrote, so a check saved by any version resumes or
/// reads as it did.</summary>
public enum RestoreCheckState
{
    /// <summary>Checking, or to be resumed at the next start.</summary>
    Running,
    /// <summary>Paused by an earlier version (Pause went with the Restores
    /// entry, U205): it continues as running.</summary>
    Paused,
    /// <summary>Ended, every file it checked matching.</summary>
    Completed,
    /// <summary>Ended with a mismatch or an error, or could not continue.</summary>
    Failed,
    /// <summary>Stopped; it will not resume.</summary>
    Cancelled,
}

/// <summary>The one reading of <see cref="RestoreCheckState"/>: its saved
/// names, whether a record is still underway, and the moves allowed (U431).
/// Every change of a record's state goes through <see cref="Refusal"/>, so an
/// ended check is never resumed, and never ended a second time differently.</summary>
public static class RestoreCheckStates
{
    public static string Name(RestoreCheckState state) => state switch
    {
        RestoreCheckState.Running => "running",
        RestoreCheckState.Paused => "paused",
        RestoreCheckState.Completed => "completed",
        RestoreCheckState.Failed => "failed",
        RestoreCheckState.Cancelled => "cancelled",
        _ => throw new ArgumentOutOfRangeException(nameof(state), state, null),
    };

    /// <summary>The state a saved name stands for, or null for one no
    /// version writes (such a record is treated as ended: never resumed).</summary>
    public static RestoreCheckState? Parse(string? name) => name switch
    {
        "running" => RestoreCheckState.Running,
        "paused" => RestoreCheckState.Paused,
        "completed" => RestoreCheckState.Completed,
        "failed" => RestoreCheckState.Failed,
        "cancelled" => RestoreCheckState.Cancelled,
        _ => null,
    };

    /// <summary>Not ended: it runs, or resumes at the next start.</summary>
    public static bool IsUnderway(string? name) => Parse(name) is RestoreCheckState.Running or RestoreCheckState.Paused;

    /// <summary>Why a record saved as <paramref name="from"/> may not become
    /// <paramref name="to"/>, or null when it may. A check runs (a record of
    /// an earlier version may say paused), then ends once: completed, failed
    /// or cancelled. Saving the same end again (with a fuller summary) is
    /// allowed; so is a cancellation whose clean-up then failed becoming a
    /// failure, which says more. A record whose state no version wrote is
    /// ended.</summary>
    public static string? Refusal(string? from, RestoreCheckState to)
    {
        var saved = Parse(from);
        if (saved == to) return null;
        var allowed = saved switch
        {
            RestoreCheckState.Running or RestoreCheckState.Paused => true,
            RestoreCheckState.Cancelled => to == RestoreCheckState.Failed,
            _ => false,
        };
        return allowed ? null : $"the restore check already ended ({from ?? "no state"}); {Name(to)} is not saved";
    }
}
