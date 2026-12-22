using System;
using System.Collections.Generic;
using System.Linq;
using Backspace.Models;

namespace Backspace.Services;

/// <summary>
/// Whether a backup has stored anything to restore, mount or test (U079,
/// U157). The settings' <see cref="Backup.LastSuccessUtc"/> only records runs
/// made by this app: a backup run by the background service is in the run
/// history instead, so Restore files said "hasn't completed a successful run
/// yet" right after a successful background backup (7 November 2026). Every
/// gate asks here, with the history merged from both.
/// </summary>
public static class RestorableRuns
{
    /// <summary>A run stored something when it succeeded (or with warnings),
    /// or when at least one of its source → destination steps did.</summary>
    public static bool StoredSomething(RunRecord run)
        => run.Kind == RunKind.Backup && run.EndedUtc is not null
        && (run.Status is BackupRunStatus.Success or BackupRunStatus.Warning
            || run.Cells.Any(c => c.Status is BackupRunStatus.Success or BackupRunStatus.Warning));

    /// <summary>What the settings alone say: a recorded success, or a last
    /// run that ended successfully.</summary>
    public static bool InSettings(Backup backup)
        => backup.LastSuccessUtc is not null
        || backup.LastRunEndUtc is not null && backup.LastRunStatus is BackupRunStatus.Success or BackupRunStatus.Warning;

    public static bool Any(Backup backup, IEnumerable<RunRecord> history)
        => InSettings(backup) || SinceErase(backup, history).Any(r => r.BackupId == backup.Id && StoredSomething(r));

    /// <summary>The runs that began after the backup's storage was last
    /// erased: erasing makes it "like when it was never run" (owner), but
    /// the earlier backups and checks in the history kept its health green
    /// (review, 30 November 2026). Only once every destination the backup
    /// writes to has been erased: erasing one of two leaves the other's
    /// backups and checks standing. A run whose every stored copy is on
    /// storage erased since doesn't count either, wherever the backup writes
    /// now: a destination removed with its contents and another added left
    /// "Last backup: two days ago" over a backup with no copy anywhere (U438).
    /// Runs of other backups are kept.</summary>
    public static IEnumerable<RunRecord> SinceErase(Backup backup, IEnumerable<RunRecord> history)
    {
        var runs = history as IReadOnlyCollection<RunRecord> ?? history.ToList();
        // Each storage the backup writes to: one destination can hold two.
        var erasedAt = runs.Where(r => r.BackupId == backup.Id && r.Kind == RunKind.Erase && r.EndedUtc is not null
                && r.Status == BackupRunStatus.Success && r.ErasedDestinationId is { Length: > 0 })
            .GroupBy(r => (Destination: r.ErasedDestinationId!, Storage: Storage(r.ErasedStorageName)))
            .ToDictionary(g => g.Key, g => g.Max(r => r.StartedUtc));
        if (erasedAt.Count == 0) return runs;
        bool Gone(RunRecord run)
        {
            var copies = run.Cells.Where(c => c.Status is BackupRunStatus.Success or BackupRunStatus.Warning).ToList();
            if (copies.Count == 0) copies = run.Cells;
            return copies.Count > 0 && copies.All(c => c.DestinationId is { Length: > 0 } id
                && erasedAt.TryGetValue((id, Storage(c.StorageName)), out var at) && at >= run.StartedUtc);
        }
        var standing = runs.Where(r => r.BackupId != backup.Id || r.Kind == RunKind.Erase || !Gone(r)).ToList();
        var targets = backup.Targets.Select(t => (t.DestinationId, Storage(t.StorageName))).Distinct().ToList();
        if (targets.Count == 0) return standing;
        DateTime? cutoff = null;
        foreach (var target in targets)
        {
            if (!erasedAt.TryGetValue(target, out var erased)) return standing; // this destination still holds its backups
            cutoff = cutoff is null || erased < cutoff ? erased : cutoff;
        }
        return standing.Where(r => r.BackupId != backup.Id || r.StartedUtc > cutoff);
    }

    private static string Storage(string? name) => string.IsNullOrEmpty(name) ? "default" : name;

    /// <summary>The backup's first backup ran to its end, every source and
    /// destination having had its turn (U321): what scheduled checks and
    /// cleanups wait for. A first backup stopped after its first source has
    /// stored something, but isn't done. The recorded last complete backup
    /// (<see cref="Backup.LastSuccessUtc"/>) counts too.</summary>
    public static bool FirstBackupDone(Backup backup, IEnumerable<RunRecord> history)
        => backup.LastSuccessUtc is not null || SinceErase(backup, history).Any(r => r.BackupId == backup.Id && r.Complete);

    public static bool FirstBackupDone(Backup backup, LogStore logs)
    {
        if (backup.LastSuccessUtc is not null) return true;
        try { return FirstBackupDone(backup, logs.LoadHistoryByBackupId(backup.Id)); }
        catch (Exception ex)
        {
            AppLogger.For(nameof(RestorableRuns)).Warning(ex, "Run history unavailable for {Backup}", backup.Name);
            return true;
        }
    }

    /// <summary>Reads the merged history (this app's and the background
    /// service's) when the settings alone don't show a success.</summary>
    public static bool Any(Backup backup, LogStore logs)
    {
        if (InSettings(backup)) return true;
        try { return Any(backup, logs.LoadHistoryByBackupId(backup.Id)); }
        catch (Exception ex)
        {
            AppLogger.For(nameof(RestorableRuns)).Warning(ex, "Run history unavailable for {Backup}", backup.Name);
            // Unknown is not "nothing stored": let the snapshot listing decide.
            return true;
        }
    }
}
