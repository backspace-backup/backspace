using System;
using System.Threading;
using System.Threading.Tasks;
using Backspace.Models;

namespace Backspace.Services;

/// <summary>
/// Run now and Save and run from the desktop. With administrator access on,
/// the background service runs the backup, so files in use are included and
/// Windows shows no prompt; the card follows that run through the service's
/// activity. Otherwise this process runs it, without VSS unless Backspace
/// was started as administrator (U026, 29 October 2026).
/// </summary>
internal static class DesktopBackupRun
{
    /// <summary>The run's record, or null when the service ran it and its
    /// result arrives through the background activity instead.</summary>
    /// <param name="queued">Hears "Queued" reasons while the service can't
    /// start the run yet, then "" (U156).</param>
    /// <param name="waived">"Run now anyway" (U226): the conditions that
    /// neither hold it back nor stop it, written in its log.</param>
    /// <param name="onlyTargets">Only these destinations (Backup.TargetKey):
    /// the parts a pause left, when it continues (U226).</param>
    internal static async Task<RunRecord?> RunAsync(Backup backup, CancellationToken ct, Action<string>? queued = null,
        WaivedConditions waived = default, System.Collections.Generic.IReadOnlyList<string>? onlyTargets = null)
    {
        // Ended here, whatever its result: a resume of it is no longer
        // pending (U316). Not reached when Windows or a crash ends Backspace.
        try { return await RunHereOrInServiceAsync(backup, ct, queued, waived, onlyTargets).ConfigureAwait(false); }
        finally { DesktopRunMarker.Finished(AppPaths.ConfigRoot, backup.Id); }
    }

    private static async Task<RunRecord?> RunHereOrInServiceAsync(Backup backup, CancellationToken ct, Action<string>? queued,
        WaivedConditions waived, System.Collections.Generic.IReadOnlyList<string>? onlyTargets)
    {
#if WINDOWS
        if (OperatingSystem.IsWindows())
        {
            try
            {
                string? notStarted = null;
                if (await Platform.Windows.ServiceCommandLineRun.TryRunFromDesktopAsync(
                        AppContext.BaseDirectory.TrimEnd('\\'), backup, ct, reason => notStarted = reason, queued, waived, onlyTargets).ConfigureAwait(false))
                    return notStarted is null ? null : new RunRecord
                    {
                        BackupId = backup.Id, BackupName = backup.Name, Kind = RunKind.Backup,
                        StartedUtc = DateTime.UtcNow, EndedUtc = DateTime.UtcNow, Status = BackupRunStatus.Skipped,
                        Summary = notStarted,
                    };
            }
            // Taken for a stop, a time-out left the card on "Running" (U463).
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex)
            {
                // The start may have reached the service, so never retry here.
                AppLogger.For(nameof(DesktopBackupRun)).Warning(ex, "The background service could not run {Backup}", backup.Name);
                return new RunRecord
                {
                    BackupId = backup.Id, BackupName = backup.Name, Kind = RunKind.Backup,
                    StartedUtc = DateTime.UtcNow, EndedUtc = DateTime.UtcNow, Status = BackupRunStatus.Failed,
                    Summary = "The background service could not run this backup: " + (ex is OperationCanceledException ? "The background service did not answer." : ex.Message),
                };
            }
        }
#endif
        // macOS and Linux (U332): the background service runs it too, reading
        // every file as its scheduled runs do; the card follows it.
        if (!OperatingSystem.IsWindows() && Platform.Unix.UnixServiceActivity.Reachable())
        {
            try { return await RunInUnixServiceAsync(backup, ct, queued, waived, onlyTargets).ConfigureAwait(false); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            // Its socket is left but the service is not running: never
            // reached, so it runs here, as with access off.
            catch (Platform.Unix.UnixServiceActivity.NotReachedException ex) when (!ct.IsCancellationRequested)
            {
                AppLogger.For(nameof(DesktopBackupRun)).Warning(ex, "The background service isn't running; {Backup} runs in the window", backup.Name);
            }
            catch (Exception ex)
            {
                // The start may have reached the service, so never retry here.
                AppLogger.For(nameof(DesktopBackupRun)).Warning(ex, "The background service could not run {Backup}", backup.Name);
                return new RunRecord
                {
                    BackupId = backup.Id, BackupName = backup.Name, Kind = RunKind.Backup,
                    StartedUtc = DateTime.UtcNow, EndedUtc = DateTime.UtcNow, Status = BackupRunStatus.Failed,
                    Summary = "The background service could not run this backup: " + (ex is OperationCanceledException ? "The background service did not answer." : ex.Message),
                };
            }
        }
        BackupOrchestrator.ConditionsWaived.Value = waived;
        // Cut short by a restart, a crash or Windows shutting down, it is
        // resumed at the next start; Quit resumes it too (U312).
        // Quit, or a stop for an update (U322), resumes it at the next start.
        using var running = DesktopRunMarker.Begin(AppPaths.ConfigRoot, backup.Id, keep: () => App.QuitRequested || ScheduleLoop.HeldForUpdate);
        try { return await ServiceLocator.Orchestrator.RunBackupAsync(ScheduledRuns.ForTargets(backup, onlyTargets), ct).ConfigureAwait(false); }
        finally { BackupOrchestrator.ConditionsWaived.Value = default; }
    }

    /// <summary>Asks the macOS and Linux service to run it and waits for its
    /// end, saying "Queued: …" meanwhile; null once it ran (its result arrives
    /// through the background activity, as on Windows).</summary>
    private static async Task<RunRecord?> RunInUnixServiceAsync(Backup backup, CancellationToken ct, Action<string>? queued,
        WaivedConditions waived, System.Collections.Generic.IReadOnlyList<string>? onlyTargets)
    {
        var refused = await Platform.Unix.UnixServiceActivity.StartAsync(backup.Id, waived, onlyTargets, ct).ConfigureAwait(false);
        if (refused is not null)
            return new RunRecord
            {
                BackupId = backup.Id, BackupName = backup.Name, Kind = RunKind.Backup,
                StartedUtc = DateTime.UtcNow, EndedUtc = DateTime.UtcNow, Status = BackupRunStatus.Skipped,
                Summary = refused == "busy" ? "Skipped: this backup is already running in the background service." : "Nothing was started: " + refused,
            };
        BackgroundServiceActivity.Poke();
        string? runId = null;
        var activity = await Platform.Unix.UnixServiceActivity.ReadAsync(ct).ConfigureAwait(false);
        var lastQueued = "";
        while (true)
        {
            var mine = ServiceActivity.ForBackup(activity, backup.Id);
            var going = mine is { BackupId: not null } && mine.BackupId == backup.Id && ServiceRunPhases.IsGoing(mine.State);
            if (going) runId ??= mine!.RunId;
            // Ended (or ended before it was seen): its result is in the activity.
            if (!going) break;
            var reason = going ? mine!.Progress?.Queued ?? "" : "";
            if (reason != lastQueued) { lastQueued = reason; queued?.Invoke(reason); }
            try { activity = await Platform.Unix.UnixServiceActivity.WaitAsync(activity.StateSequence, stateOnly: true, ct).ConfigureAwait(false); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested && runId is not null)
            {
                using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(30));
                await Platform.Unix.UnixServiceActivity.CancelAsync(runId, limit.Token).ConfigureAwait(false);
                throw;
            }
        }
        if (lastQueued.Length > 0) queued?.Invoke("");
        return null;
    }
}
