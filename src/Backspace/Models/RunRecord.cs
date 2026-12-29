using System;
using System.Collections.Generic;
using System.Linq;

namespace Backspace.Models;

/// <summary>
/// What flavour of run this record describes. Defaults to
/// <see cref="Backup"/> so existing JSON history files (that pre-date
/// this field) deserialise unchanged. <see cref="Restore"/> and
/// <see cref="TestRestore"/> are surfaced in the Activity &amp; logs RUN
/// dropdown alongside backup runs — the user explicitly asked:
/// "Restore logs should show up in Activity &amp; Logs … There should
/// be a dedicated entry in RUN."
/// </summary>
public enum RunKind
{
    Backup,
    Restore,
    TestRestore,
    /// <summary>
    /// "Erase backup at destination" or "Delete destination entirely"
    /// — covers both flavours of cleanup that drive
    /// <see cref="Backspace.Services.StorageCleaner"/>. For
    /// destination-wide wipes the parent <see cref="RunRecord"/>'s
    /// <c>BackupName</c> is the literal <c>[Destinations]</c>
    /// sentinel; for per-backup erases it's the real backup name.
    /// </summary>
    Erase,
    /// <summary>Stand-alone retention/prune run, fired by a
    /// <see cref="Backspace.Models.Backup.PruneSchedule"/> entry in
    /// the OS scheduler. Distinct from <see cref="Backup"/> so
    /// Activity &amp; Logs can show "prune ran Sunday 03:00, took
    /// 14m" separately from the actual backup history.</summary>
    Prune,
    /// <summary>Stand-alone integrity check, fired by a
    /// <see cref="Backspace.Models.Backup.CheckSchedule"/> entry.
    /// Same separation rationale as <see cref="Prune"/>.</summary>
    Check,
}

/// <summary>
/// A single backup / restore / test-restore run outcome, serialized to disk
/// next to the log file. Lets the dashboard render recent history without
/// parsing the full log.
/// </summary>
public sealed class RunRecord
{
    /// <summary>A copy that no longer follows this one: its lists, and each
    /// cell, are its own (a run ended by force is saved while the stuck one
    /// may still write).</summary>
    internal RunRecord Copy()
    {
        var copy = (RunRecord)MemberwiseClone();
        copy.Notes = Notes is null ? null : [.. Notes];
        copy.Errors = [.. Errors];
        copy.Warnings = [.. Warnings];
        copy.Problems = Problems is null ? null : [.. Problems];
        copy.Checks = [.. Checks];
        copy.Cells = Cells.Select(c => c.Copy()).ToList();
        return copy;
    }

    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string BackupId { get; set; } = "";
    public string BackupName { get; set; } = "";

    /// <summary>
    /// What flavour of run this is. Defaults to <see cref="RunKind.Backup"/>
    /// so existing per-backup history.json files (which never wrote a
    /// Kind field) round-trip cleanly.
    /// </summary>
    public RunKind Kind { get; set; } = RunKind.Backup;
    public bool TriggeredAutomatically { get; set; }

    public DateTime StartedUtc { get; set; }
    public DateTime? EndedUtc { get; set; }

    public BackupRunStatus Status { get; set; }

    /// <summary>You pressed Stop (U242, owner 14 November 2026: stopping a
    /// run yourself "shouldn't cause the status to be a warning if nothing
    /// is overdue"). Such a run is not an outcome: the backup's status stays
    /// that of its last completed run, and nothing notifies about it.</summary>
    public bool StoppedByYou { get; set; }

    /// <summary>The reason a Stop you pressed gives the run.</summary>
    public const string StoppedByYouReason = "Stopped by you";

    /// <summary>A backup stopped before every source and destination had its
    /// turn: by you, an update, Quit, Windows shutting down (U321). It is no
    /// complete backup, even when a source it finished makes it a warning:
    /// checks don't follow it, and it doesn't end a first backup.</summary>
    public bool CutShort { get; set; }

    /// <summary>The reasons a run cut short to be resumed starts with.</summary>
    public const string InterruptedReason = "Interrupted";

    /// <summary>The reason a backup stopped for an update gives the run.</summary>
    public const string InterruptedForUpdateReason = "Interrupted for an update";

    /// <summary>A backup that ran to its end, every source and destination
    /// having had its turn, and stored what it read (successful, or with
    /// warnings). Records written before 1.1.96 have no
    /// <see cref="CutShort"/>: a source skipped because the run was stopped
    /// says so in its summary.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool Complete => Kind == RunKind.Backup && EndedUtc is not null && !CutShort
        && RunLifecycle.DidItsWork(RunLifecycle.StateOf(this))
        && !Warnings.Any(w => w.StartsWith("Backup stopped before", StringComparison.Ordinal))
        && !Cells.Any(c => c.Status == BackupRunStatus.Skipped && c.WaitingFor is null && c.Summary is { } s
            && (s.Contains("stopped", StringComparison.OrdinalIgnoreCase) || s.Contains("interrupted", StringComparison.OrdinalIgnoreCase)
                || s.Contains("cancel", StringComparison.OrdinalIgnoreCase) || s.Contains("manually", StringComparison.OrdinalIgnoreCase)
                || s.Contains("quit", StringComparison.OrdinalIgnoreCase) || s.Contains("paused", StringComparison.OrdinalIgnoreCase)));

    /// <summary>Nothing to do, so nothing was saved (a check or cleanup of a
    /// backup that has stored nothing yet, U257). Not kept in any file.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool NotRecorded { get; set; }

    /// <summary>The source was gone or empty when it should hold files (U463):
    /// this part is not done, and a run cut short later reads it again. Only
    /// from the engine to the run. Not kept in any file.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool SourceAway { get; set; }

    /// <summary>The worker stopped before it could report (recovered by the
    /// service, U282), or the run was cut short to be resumed by itself:
    /// Backspace stopping for an update, the background service stopping
    /// (U322, owner 5 December 2026: "it should not show any warning, just
    /// resume the ongoing backup"). The run did not finish, which says
    /// nothing about the backup's health: like a stop you pressed, it is
    /// not an outcome.</summary>
    public bool Interrupted { get; set; }

    /// <summary>Short human-readable summary ("1,234 new, 56 MB uploaded in 2m 11s").</summary>
    public string Summary { get; set; } = "";

    /// <summary>Absolute path to the stored log file.</summary>
    public string LogPath { get; set; } = "";

    /// <summary>For the "last revision" views in the UI.</summary>
    public int? RevisionNumber { get; set; }

    public long BytesUploaded { get; set; }
    public int FilesNew { get; set; }
    public int FilesModified { get; set; }
    public int FilesRemoved { get; set; }

    /// <summary>What the cleanup after this run removed (U142): old backups
    /// the keep rules no longer keep, and the storage that freed.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public int SnapshotsRemoved { get; set; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public long BytesFreed { get; set; }

    /// <summary>Online-only files the backup skipped (U168): restic skips
    /// them quietly, so this run's listing of the sources counts them.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public long CloudOnlySkipped { get; set; }

    /// <summary>How long the run waited for its turn ("Queued: waiting for
    /// local_c", U156) before and between its parts (U173). Its duration
    /// leaves this out; the hover shows it separately.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public TimeSpan QueuedFor { get; set; }

    /// <summary>The time the run spent working: from start to end, less
    /// the time it waited for its turn.</summary>
    public TimeSpan WorkingTime(DateTime nowUtc)
    {
        var total = (EndedUtc ?? nowUtc) - StartedUtc - QueuedFor;
        return total < TimeSpan.Zero ? TimeSpan.Zero : total;
    }

    /// <summary>How the run was started, when that explains it (U226):
    /// "Started on battery at your request."</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public List<string>? Notes { get; set; }

    public List<string> Errors { get; set; } = new();
    public List<string> Warnings { get; set; } = new();

    /// <summary>The files and folders the backup couldn't save, grouped by
    /// reason and folder, with a few examples each (U419): what an email with
    /// details shows. Kept small (<see cref="ProblemGroup.MaxGroups"/>);
    /// absent when there were none, and in records saved before 1.21.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public List<ProblemGroup>? Problems { get; set; }

    /// <summary>A failed run: restic's exit code (U387), so retries decide on
    /// the number rather than on restic's words.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public int? EngineExitCode { get; set; }

    /// <summary>A failed run: the system's error code restic reported (its
    /// exit error's <c>errno</c>: the Windows error code, errno elsewhere).
    /// Windows words its message in the installed language.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public int? EngineSystemError { get; set; }

    /// <summary>A failed run: restic lost its lock on the storage and stopped.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool EngineLockLost { get; set; }

    /// <summary>
    /// One outcome per (source × destination) cell in the run fan-out.
    /// A backup with two sources and two destinations produces four
    /// entries. Populated incrementally as cells complete, so the
    /// dashboard tile can show partial progress while long runs are
    /// still live.
    /// </summary>
    public List<CellOutcome> Cells { get; set; } = new();

    /// <summary>For an erase: the destination whose storage of this backup
    /// was erased (see RestorableRuns.SinceErase).</summary>
    public string? ErasedDestinationId { get; set; }

    /// <summary>For an erase: the storage name at that destination.</summary>
    public string? ErasedStorageName { get; set; }
    public List<BackupCheckResult> Checks { get; set; } = new();

    /// <summary>The check entry this check run was (U179). Null for checks
    /// recorded before checks were a list: those count for every entry.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? CheckId { get; set; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public CheckKind? CheckKind { get; set; }

    /// <summary>A restore check's choices (how many files, the download
    /// limit, compared with today's originals): what Retry runs again, the
    /// same check (U413). Null for other runs and older records.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public Backspace.Services.TestRestoreOptions? RestoreOptions { get; set; }

    /// <summary>A check or cleanup whose result was told to you, as chosen
    /// under Failures and warnings in Settings (U422): one that keeps failing
    /// tells again only after a quiet while, and one that passes again after
    /// it says so. Older records have none.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool Notified { get; set; }

    /// <summary>The engine's record of one part: its cleanup could not reach
    /// the destination and waits since then (U414). Not kept.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public DateTime? CleanupWaitingSinceUtc { get; set; }

    /// <summary>The engine's record of one part: its cleanup ran to its end. Not kept.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool CleanupRan { get; set; }

    /// <summary>A backup that stored everything it could reach, its network
    /// destinations left waiting for the network (U226): as quiet as a
    /// skipped run during the quiet period (B027, U269). So is one its
    /// conditions cut short after a part it finished: gone on battery between
    /// two sources, it said "completed with warnings" beside "paused: on
    /// battery" (24 December 2026).</summary>
    public bool OnlyWaits() =>
        Kind == RunKind.Backup && Errors.Count == 0
        && (Cells.Any(c => c.WaitingFor is not null) && Cells.All(c => c.Status == BackupRunStatus.Success || c.WaitingFor is not null)
            || CutShort && !StoppedByYou && Cells.All(c => c.Status is BackupRunStatus.Success or BackupRunStatus.Skipped));
}

/// <summary>
/// Outcome of a single (source × destination) cell within a
/// multi-source / multi-target run.
/// </summary>
public sealed class CellOutcome
{
    internal CellOutcome Copy()
    {
        var copy = (CellOutcome)MemberwiseClone();
        copy.Checks = [.. Checks];
        copy.Warnings = [.. Warnings];
        copy.Problems = Problems is null ? null : [.. Problems];
        return copy;
    }

    public List<BackupCheckResult> Checks { get; set; } = new();
    /// <inheritdoc cref="RunRecord.SourceAway"/>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool SourceAway { get; set; }
    /// <summary>Absolute source path this cell covered.</summary>
    public string SourcePath { get; set; } = "";

    /// <summary>Human-readable destination name (e.g. "Dropbox — personal").</summary>
    public string DestinationName { get; set; } = "";

    /// <summary>Which BackupTarget.StorageName the cell ran against
    /// (per-target alias; part of the repo id).</summary>
    public string StorageName { get; set; } = "default";

    public BackupRunStatus Status { get; set; }

    /// <summary>You pressed Stop (U242, owner 14 November 2026: stopping a
    /// run yourself "shouldn't cause the status to be a warning if nothing
    /// is overdue"). Such a run is not an outcome: the backup's status stays
    /// that of its last completed run, and nothing notifies about it.</summary>
    public bool StoppedByYou { get; set; }

    /// <summary>The reason a Stop you pressed gives the run.</summary>
    public const string StoppedByYouReason = "Stopped by you";

    /// <summary>Nothing to do, so nothing was saved (a check or cleanup of a
    /// backup that has stored nothing yet, U257). Not kept in any file.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool NotRecorded { get; set; }

    /// <summary>Set when this destination's part waits for the network
    /// (U226): "unmetered" (the connection is metered), "connection" (no
    /// network) or "reachable" (it couldn't be reached). A scheduled backup
    /// runs it again once that changes, the other destinations meanwhile
    /// keeping their schedule.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? WaitingFor { get; set; }

    /// <summary>This destination's cleanup waits for it since then (U414):
    /// the schedule runs it once the destination can be reached, or the next
    /// backup does. Older backups are kept meanwhile.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public DateTime? CleanupWaitingSinceUtc { get; set; }

    /// <summary>This destination's cleanup ran to its end (U414): one that
    /// waited no longer does.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool CleanupRan { get; set; }

    /// <summary>The destination's id: for a part that backed up, one waiting
    /// for the network (U226) or whose cleanup waited or ran (U414). Records
    /// saved before 1.28.6 have it for the last two only.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? DestinationId { get; set; }

    /// <summary>When this part was really backed up, for one a run that went
    /// on found done by the run cut short (U314): that run's own start is
    /// later (U463).</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public DateTime? BackedUpUtc { get; set; }

    /// <summary>Short one-line summary for this cell; surfaced in notifications and the tile.</summary>
    public string Summary { get; set; } = "";

    /// <summary>Why the engine ended this part with a warning (the shadow
    /// copy or snapshot it couldn't take, devices it didn't save). Carried
    /// to the run's own warnings, which are saved; not kept here.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public List<string> Warnings { get; set; } = new();

    /// <summary>The files this part couldn't save, grouped (U419). Carried to
    /// the run's own <see cref="RunRecord.Problems"/>; not kept here.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public List<ProblemGroup>? Problems { get; set; }

    /// <summary>Number of retry attempts this cell burned before settling on Status.</summary>
    public int AttemptsMade { get; set; }

    /// <summary>Last error message captured from the engine's
    /// stdout/stderr, if the cell ultimately failed.</summary>
    public string? LastError { get; set; }

    /// <summary>A failed check or cleanup: restic's exit code and the
    /// system's error code it reported (U387), which decide whether it waits
    /// for the destination rather than failing. Used in the run; not kept.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public int? EngineExitCode { get; set; }

    [System.Text.Json.Serialization.JsonIgnore]
    public int? EngineSystemError { get; set; }

    /// <summary>How long this cell took, start to last attempt's end.</summary>
    public TimeSpan Duration { get; set; }

    /// <summary>Path to the per-cell engine log file, when one was
    /// created. Set to the LogPath of the underlying RunRecord
    /// produced by ResticEngine so LogsView can offer it as
    /// the Selected Run's history entry — earlier this stayed empty
    /// for cells that failed during init, leaving "Selected run"
    /// blank for the user.</summary>
    public string LogPath { get; set; } = "";

    /// <summary>What this cell's backup added, from restic's summary (U142):
    /// new and changed files, and the data added to the storage.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public int FilesNew { get; set; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public int FilesModified { get; set; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public long BytesAdded { get; set; }
    /// <summary>What this cell's cleanup removed (U142).</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public int SnapshotsRemoved { get; set; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public long BytesFreed { get; set; }
    /// <summary>Online-only files this cell's backup skipped (U168).</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public long CloudOnlySkipped { get; set; }

    /// <summary>A check part not started because its destination was
    /// unavailable (drive not connected, share offline): the check waits for
    /// the next backup there (U174, <see cref="Services.CheckOverdue"/>).</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool DestinationUnavailable { get; set; }
}

/// <summary>Files or folders a backup couldn't save for one reason in one
/// folder (U419): how many, and a few of them.</summary>
public sealed class ProblemGroup
{
    /// <summary>Groups kept in a run's record, examples kept per group.</summary>
    public const int MaxGroups = 40, MaxExamples = 5;

    /// <summary>Why, in plain words ("another program has it open").</summary>
    public string Reason { get; set; } = "";

    /// <summary>The folder holding them all (a drive's root at most).</summary>
    public string Folder { get; set; } = "";

    public int Count { get; set; }

    /// <summary>Up to <see cref="MaxExamples"/> of them, full paths.</summary>
    public List<string> Examples { get; set; } = new();
}
