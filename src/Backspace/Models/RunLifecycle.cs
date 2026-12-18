using System;

namespace Backspace.Models;

/// <summary>Where one operation (a backup, a check, a cleanup, a restore
/// check) is in its life (U413, owner 17 December 2026: "Proceed with
/// everything to get this done ... Do it extremely well"). Its saved record
/// keeps the fields older versions wrote (a status, and flags for a stop you
/// pressed or a run to be resumed); this is the one reading of them every
/// screen and rule uses, instead of each combining them its own way.</summary>
public enum RunState
{
    /// <summary>Started, not ended.</summary>
    Running,
    /// <summary>Ended having done all its work.</summary>
    Succeeded,
    /// <summary>Ended having done its work, with warnings.</summary>
    Warned,
    /// <summary>Ended without doing its work.</summary>
    Failed,
    /// <summary>Ended without starting its work: its destination or its
    /// conditions (the network, a drive, a first backup) were not there. It
    /// runs again when they are.</summary>
    Waited,
    /// <summary>You stopped it (U242). Not an outcome: the backup's status
    /// stays that of its last completed run, and nothing notifies.</summary>
    StoppedByYou,
    /// <summary>Stopped to be resumed by itself (an update, the background
    /// service stopping), or its worker ended before it could report (U282,
    /// U322). Not an outcome either.</summary>
    Interrupted,
}

/// <summary>The explicit lifecycle of a run's record (U413): its state, the
/// moves allowed between states, and what each state means for the rest of
/// Backspace. A record moves from nothing or <see cref="RunState.Running"/>
/// to one ended state, once; <see cref="Backspace.Services.LogStore"/> refuses any other move
/// when it saves, so two paths ending one run (a natural end and a forced
/// one, a worker's result and the service's recovery) can't both write it.</summary>
public static class RunLifecycle
{
    /// <summary>The state of a saved or live record. Records of every older
    /// version read the same way they were shown before.</summary>
    public static RunState StateOf(RunRecord record)
    {
        ArgumentNullException.ThrowIfNull(record);
        if (record.Status == BackupRunStatus.Running && record.EndedUtc is null) return RunState.Running;
        // A worker that ended before reporting, or a run stopped to be
        // resumed: whatever status it was left with, it did not finish.
        if (record.Interrupted) return RunState.Interrupted;
        if (record.StoppedByYou) return RunState.StoppedByYou;
        return record.Status switch
        {
            BackupRunStatus.Success => RunState.Succeeded,
            BackupRunStatus.Warning => RunState.Warned,
            BackupRunStatus.Skipped => RunState.Waited,
            // Running with an end, or never run, is an end without a result.
            _ => RunState.Failed,
        };
    }

    /// <summary>Whether a run in this state says something about the
    /// backup: Backup health, its card and notifications count it. A stop
    /// you pressed and a run to be resumed do not; neither does one still
    /// running.</summary>
    public static bool IsOutcome(RunState state) =>
        state is RunState.Succeeded or RunState.Warned or RunState.Failed or RunState.Waited;

    /// <summary>Whether a run in this state has ended.</summary>
    public static bool HasEnded(RunState state) => state != RunState.Running;

    /// <summary>Whether a run in this state did its work (all of it, or with
    /// warnings).</summary>
    public static bool DidItsWork(RunState state) => state is RunState.Succeeded or RunState.Warned;

    /// <summary>Why a record in state <paramref name="next"/> may not replace
    /// one saved in state <paramref name="saved"/>, or null when it may. A
    /// run starts once, may be saved while it runs, and ends once: an ended
    /// run never runs again, and never ends a second time differently. The
    /// same ended state may be saved again with more details (its log, a
    /// note).</summary>
    public static string? Refusal(RunState? saved, RunState next) => saved switch
    {
        null or RunState.Running => null,
        _ when next == RunState.Running => $"it already ended ({saved})",
        _ when next != saved => $"it already ended ({saved}); a second end ({next}) is not saved",
        _ => null,
    };

    /// <summary>Makes an ended record consistent before it is saved, so a
    /// combination that cannot happen is never written: an end without a
    /// result is a failure, a failure stays one (not a stop you pressed), a
    /// run is not both stopped by you and to be resumed (resumed wins: it is
    /// not over), and it does not end before it started. Returns what it
    /// changed, or null.</summary>
    public static string? Seal(RunRecord record)
    {
        ArgumentNullException.ThrowIfNull(record);
        if (record.EndedUtc is null) return null;
        string? changed = null;
        if (record.Status is BackupRunStatus.Running or BackupRunStatus.NeverRun)
        {
            changed = $"ended as {record.Status}: saved as failed";
            record.Status = BackupRunStatus.Failed;
            if (!record.Summary.StartsWith(NoResult, StringComparison.Ordinal))
                record.Summary = NoResult + (string.IsNullOrEmpty(record.Summary) ? "" : " " + record.Summary);
        }
        if (record.StoppedByYou && record.Interrupted)
        {
            changed = (changed is null ? "" : changed + "; ") + "stopped by you and interrupted: saved as interrupted";
            record.StoppedByYou = false;
        }
        if (record.StoppedByYou && record.Status == BackupRunStatus.Failed)
        {
            changed = (changed is null ? "" : changed + "; ") + "a failure stopped by you: saved as the failure";
            record.StoppedByYou = false;
        }
        if (record.EndedUtc < record.StartedUtc)
        {
            changed = (changed is null ? "" : changed + "; ") + "ended before it started: ends when it started";
            record.EndedUtc = record.StartedUtc;
        }
        return changed;
    }

    /// <summary>What a run that ended without a result says first.</summary>
    public const string NoResult = "The run ended without reporting a result.";
}
