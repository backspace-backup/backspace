using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Backspace.Models;
using Serilog.Context;

namespace Backspace.Services;

// Stand-alone maintenance half of BackupOrchestrator: cleanup (forget +
// prune) and the backup's checks, one entry at a time (U179). Fired by the
// schedule, by the command line, and right after a backup for checks that
// run after each backup or waited for their destination (U174).
public sealed partial class BackupOrchestrator
{
    /// <summary>One check at a time per backup (U179): checks due together
    /// queue here, in this process. Across processes the background service
    /// runs one operation per backup at a time, and the destination's
    /// exclusive access (<see cref="RepositoryAccess"/>) keeps backups and
    /// other backups' checks waiting while a check runs.</summary>
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _checkQueues = new(StringComparer.Ordinal);

    /// <summary>Run a stand-alone prune for every (source × target)
    /// cell of <paramref name="backup"/>. Persists one RunRecord
    /// covering the whole fan-out so Activity &amp; Logs shows a
    /// single "Prune ran Sunday 03:00" row, with the per-cell
    /// outcomes folded into the aggregate status. Stop on the card stops it (U463).</summary>
    /// <param name="onlyTargets">Only these destinations (after a backup); null for all.</param>
    public Task<RunRecord> RunPruneAsync(Backup backup, CancellationToken ct, IReadOnlyCollection<BackupTarget>? onlyTargets = null)
        => StoppableAsync(backup, ct, async stop =>
        {
            var record = await RunStandaloneMaintenanceAsync(backup, RunKind.Prune, check: null, stop, onlyTargets).ConfigureAwait(false);
            await SendMaintenanceAlertAsync(backup, record, "Cleanup").ConfigureAwait(false);
            return record;
        });

    /// <summary>Every check of the backup, one after another, in run order
    /// (the command line's --check). A backup without checks gets a structure
    /// check: the owner asked for one. Returns one record for them all, not
    /// saved: each check saved its own.</summary>
    public Task<RunRecord> RunCheckAsync(Backup backup, CancellationToken ct, IReadOnlyCollection<BackupTarget>? onlyTargets = null)
        => RunChecksAsync(backup, backup.Checks.Count > 0
            ? BackupCheck.InRunOrder(backup.Checks).ToList()
            : [new BackupCheck { Kind = CheckKind.Structure }], ct, onlyTargets);

    /// <summary>These checks, one after another, in the order given: the
    /// card's Verify (U213) passes the backup's own and, once, others not
    /// saved with it. Returns one record for them all; each saved its own.</summary>
    /// <param name="startedByOwner">The card's Verify: a restore check among
    /// them isn't labelled "Automatic".</param>
    public async Task<RunRecord> RunChecksAsync(Backup backup, IReadOnlyList<BackupCheck> checks, CancellationToken ct, IReadOnlyCollection<BackupTarget>? onlyTargets = null,
        bool startedByOwner = false)
    {
        ChecksStartedByOwner.Value = startedByOwner;
        var began = DateTime.UtcNow;
        var records = new List<RunRecord>();
        try
        {
            for (var i = 0; i < checks.Count; i++)
            {
                if (ct.IsCancellationRequested) break;
                // Says which check runs now: the card and Activity show it (U183).
                _progress.ReportActivity(backup.Id, checks.Count > 1 ? $"{checks[i].Title} ({i + 1} of {checks.Count})" : checks[i].Title);
                records.Add(await RunCheckAsync(backup, checks[i], ct, onlyTargets).ConfigureAwait(false));
                if (StopsByYou.Marks(backup.Id, began)) break; // Stop is for them all (U463)
            }
        }
        finally { _progress.ReportActivity(backup.Id, ""); }
        return CheckRunWording.Combine(backup, records);
    }

    /// <summary>One check entry (U179). Waits for any other check of this
    /// backup to end first, so checks due together run one after another.</summary>
    /// <param name="onlyTargets">Only these destinations (after a backup,
    /// U174); null for all.</param>
    public Task<RunRecord> RunCheckAsync(Backup backup, BackupCheck check, CancellationToken ct, IReadOnlyCollection<BackupTarget>? onlyTargets = null)
        => StoppableAsync(backup, ct, stop => RunOneCheckAsync(backup, check, stop, onlyTargets));

    /// <summary>A check or cleanup running on its own. Stop on the card stops
    /// it too (CancelRun), wherever it was started: one the macOS and Linux
    /// service runs is stopped from the window through it (U332).</summary>
    private async Task<RunRecord> StoppableAsync(Backup backup, CancellationToken ct, Func<CancellationToken, Task<RunRecord>> run)
    {
        LineOwner.Value = backup.Id;
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var stops = _checkStops.GetOrAdd(backup.Id, _ => new System.Collections.Concurrent.ConcurrentDictionary<CancellationTokenSource, byte>());
        stops[stop] = 0;
        try { return await run(stop.Token).ConfigureAwait(false); }
        finally { stops.TryRemove(stop, out _); }
    }

    /// <summary>The checks and cleanups of each backup running now, to stop them.</summary>
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, System.Collections.Concurrent.ConcurrentDictionary<CancellationTokenSource, byte>> _checkStops = new(StringComparer.Ordinal);

    /// <summary>Stops the checks and cleanups of this backup running now; true when there was one.</summary>
    internal bool CancelChecks(string backupId)
    {
        if (!_checkStops.TryGetValue(backupId, out var stops) || stops.IsEmpty) return false;
        foreach (var stop in stops.Keys) try { stop.Cancel(); } catch (ObjectDisposedException) { }
        return true;
    }

    private async Task<RunRecord> RunOneCheckAsync(Backup backup, BackupCheck check, CancellationToken ct, IReadOnlyCollection<BackupTarget>? onlyTargets)
    {
        var queue = _checkQueues.GetOrAdd(backup.Id, _ => new SemaphoreSlim(1, 1));
        var asked = DateTime.UtcNow;
        if (queue.CurrentCount == 0)
            _log.Information("{Check} of {Backup} waits for the check before it", check.Title, backup.Name);
        try { await queue.WaitAsync(ct).ConfigureAwait(false); }
        catch (OperationCanceledException)
        {
            var skipped = new RunRecord
            {
                BackupId = backup.Id, BackupName = backup.Name, Kind = RunKind.Check, CheckId = check.Id, CheckKind = check.Kind,
                StartedUtc = asked, EndedUtc = DateTime.UtcNow, Status = BackupRunStatus.Skipped,
                Summary = $"{check.Title} was cancelled before it could start.",
            };
            MarkIfStoppedByYou(skipped, check.Title);
            try { _logs.AppendRun(skipped); } catch (Exception ex) { _log.Warning(ex, "Failed to persist a cancelled check for {Backup}", backup.Name); }
            return skipped;
        }
        // Says which check runs, unless a list of checks already does: the
        // card shows "Checking · …" in the app and through the service.
        var named = string.IsNullOrEmpty(_progress.Snapshot(backup.Id)?.Activity);
        if (named) _progress.ReportActivity(backup.Id, check.Title);
        // Activity &amp; logs lists it while it runs, leading to its live
        // output (U216); its saved record replaces it when it ends.
        var live = new RunRecord { BackupId = backup.Id, BackupName = backup.Name, Kind = RunKind.Check, CheckId = check.Id, CheckKind = check.Kind,
            StartedUtc = DateTime.UtcNow, Status = BackupRunStatus.Running, Summary = "Running: " + check.Title };
        try { ServiceLocator.Activity?.Register(live); } catch (Exception ex) { _log.Debug(ex, "Could not list the running check"); }
        try
        {
            var record = await RunStandaloneMaintenanceAsync(backup, RunKind.Check, check, ct, onlyTargets).ConfigureAwait(false);
            var ping = PingChecksAsync(backup, record);
            try { await SendMaintenanceAlertAsync(backup, record, check.Title).ConfigureAwait(false); }
            finally { await ping.ConfigureAwait(false); }
            return record;
        }
        finally
        {
            try { ServiceLocator.Activity?.Unregister(live.Id); } catch (Exception ex) { _log.Debug(ex, "Could not unlist the running check"); }
            if (named) _progress.ReportActivity(backup.Id, "");
            queue.Release();
        }
    }

    /// <summary>The Healthchecks.io check for the backup's checks (U211): a
    /// check that passed pings it, one that failed says so; one that waited
    /// for its destination or was stopped says nothing, so the check goes
    /// down only when none has passed for its period and grace. Nor does one
    /// that passed while another check, or the same one at another
    /// destination, still fails (U463): it turned the check green over
    /// damaged storage.</summary>
    private async Task PingChecksAsync(Backup backup, RunRecord record)
    {
        backup = _config.Current.Backups.FirstOrDefault(b => b.Id == backup.Id) ?? backup;
        var address = backup.HealthcheckChecksPingUrl;
        if (string.IsNullOrWhiteSpace(address)) return;
        if (record.Status == BackupRunStatus.Success)
        {
            try
            {
                if (BackupCheckHistory.State(backup, BackupCheckHistory.Entries(backup, _logs.LoadHistoryByBackupId(backup.Id)), DateTime.UtcNow) is { Failed: not null } state)
                {
                    _log.Information("Healthchecks.io is not told that a check of {Backup} passed: {State}", backup.Name, state.Label);
                    return;
                }
            }
            catch (Exception ex) { _log.Warning(ex, "Could not read whether another check of {Backup} still fails", backup.Name); }
        }
        try
        {
            if (record.Status == BackupRunStatus.Success) await _hc.PingSuccessAsync(address, record.Summary ?? "", CancellationToken.None).ConfigureAwait(false);
            else if (record.Status == BackupRunStatus.Failed) await _hc.PingFailureAsync(address, record.Summary ?? "", CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex) { _log.Warning(ex, "Could not ping the Healthchecks.io check of {Backup}'s checks", backup.Name); }
    }

    /// <summary>Why a check can't reach this destination now, or null: a
    /// drive not connected or not the expected one, a network share offline
    /// (U174). The check then waits for the next backup there.</summary>
    /// <param name="backup">With it, a network destination also waits while
    /// there is no network, or the connection is metered and the check runs
    /// only on an unmetered one (U226): a check of a backup with a local
    /// destination then still checks the local one.</param>
    /// <returns>Also what a network destination waits for ("connection",
    /// "unmetered", "reachable"): the schedule then runs the check again
    /// after a network change or a day later, as a waiting cleanup (U414,
    /// U416); null for a drive, which waits for the next backup there.</returns>
    private async Task<(string Reason, string? WaitingFor)?> UnavailableForCheckAsync(Destination dest, string sourcePath, string storageName, CancellationToken ct,
        Backup? backup = null, BackupCheck? check = null)
    {
        var network = Backup.DestinationNeedsNetwork(dest);
        if (backup is not null && network)
        {
            if (!NetworkAvailableNow()) return ("Waits for a network connection; it runs once the network is back, or right after the next backup there.", "connection");
            var unmeteredOnly = check?.Schedule is { OwnConditions: true } own ? own.UnmeteredOnly : backup.WaitForUnmeteredNetwork;
            if (unmeteredOnly && !ConditionsWaived.Value.Metered && MeteredNow()) return ("Waits for an unmetered connection; it runs once the connection isn't metered, or right after the next backup there.", "unmetered");
        }
        if (dest.IsLocalLike && VolumeDetector.Check(dest.ExpectedDriveLetter, dest.ExpectedVolumeLabel) is { Verdict: not VolumeDetector.Verdict.Mounted } volume)
            return (volume.Detail, null);
        return await ProbeReachabilityAsync(dest, sourcePath, storageName, ct).ConfigureAwait(false) is { Status: BackupRunStatus.Skipped } offline
            ? (offline.Summary, network ? "reachable" : null) : null;
    }

    /// <summary>Right after a backup, while its turn is over, in the tray app
    /// and the background service alike: the checks that run after each
    /// backup, then scheduled checks that waited for a destination this
    /// backup reached (U174) or never ran, did not finish, failed or are
    /// overdue (U266, U283), one after another (U179), then a scheduled
    /// cleanup that waited for one (U463). Only destinations
    /// the backup reached, with every part there succeeded or warned.</summary>
    private async Task RunChecksAfterBackupAsync(Backup backup, RunRecord backupRun, CancellationToken ct)
    {
        if (ct.IsCancellationRequested) return;
        // Stop on the card ends them all: the rest runs after the next backup (U463).
        var began = DateTime.UtcNow;
        bool Stopped() => ct.IsCancellationRequested || StopsByYou.Marks(backup.Id, began);
        try
        {
            if (_config.Current.Backups.FirstOrDefault(b => b.Id == backup.Id) is not { } current
                || current.Checks.Count == 0 && current.PruneSchedule is null) return;
            var destinations = _config.Current.Destinations;
            var reached = CheckOverdue.Reached(current, backupRun, destinations);
            if (reached.Count == 0) return;
            IReadOnlyList<RunRecord>? history = null;
            var due = new List<(BackupCheck Check, List<BackupTarget> Targets)>();
            foreach (var check in BackupCheck.InRunOrder(current.Checks))
            {
                if (check.Schedule is null) { due.Add((check, reached.ToList())); continue; }
                if (history is null)
                {
                    history = _logs.LoadHistoryByBackupId(current.Id);
                    if (backupRun.EndedUtc is not null && history.All(r => r.Id != backupRun.Id)) history = [.. history, backupRun];
                }
                var waiting = CheckOverdue.For(current, check, history, destinations)
                    .Select(w => w.Target).Where(t => reached.Any(r => SameTarget(r, t))).ToList();
                if (waiting.Count > 0)
                {
                    waiting.AddRange(reached.Where(r => !waiting.Any(w => SameTarget(r, w)) && CheckTiming.WantedAt(current, check, history, r, DateTime.UtcNow)));
                    due.Add((check, waiting));
                    continue;
                }
                // A scheduled check that has never run (the first backup,
                // U283), or did not finish, failed or is overdue (U266): in
                // the backup's own turn, so its next run cannot push it back.
                if (CheckTiming.FollowUp(current, check, history, DateTime.UtcNow, (_config.Current.Limits ?? new BackupLimits()).LongestRun) is { } follow)
                {
                    _log.Information("{Check} of {Backup} runs after its backup: {Why}", check.Title, current.Name, follow.Why);
                    // Not again where it passed, when only another destination made it wait (U463).
                    due.Add((check, reached.Where(r => follow.Only?.Contains(Backup.TargetKey(r.DestinationId, r.StorageName), StringComparer.OrdinalIgnoreCase) ?? true).ToList()));
                }
            }
            for (var i = 0; i < due.Count; i++)
            {
                var (check, targets) = due[i];
                if (Stopped()) break;
                // The backup's own work is over: the card says which check runs (U183).
                _progress.ReportActivity(current.Id, due.Count > 1 ? $"{check.Title} ({i + 1} of {due.Count})" : check.Title);
                _log.Information("Running {Check} of {Backup} after its backup: {Destinations}", check.Title, current.Name,
                    string.Join(", ", targets.Select(t => destinations.FirstOrDefault(d => d.Id == t.DestinationId)?.Name ?? t.DestinationId)));
                await RunCheckAsync(current, check, ct, targets).ConfigureAwait(false);
            }
            // Its own scheduled cleanup, missed because the destination was away (U463).
            if (current.PruneSchedule is not null && !Stopped())
            {
                history ??= _logs.LoadHistoryByBackupId(current.Id);
                var missed = CheckOverdue.CleanupWaiting(current, history, destinations, (_config.Current.Limits ?? new BackupLimits()).LongestRun).Where(t => reached.Any(r => SameTarget(r, t))).ToList();
                if (missed.Count > 0)
                {
                    _progress.ReportActivity(current.Id, "Cleanup");
                    _log.Information("Running the cleanup of {Backup} after its backup: it waited for {Destinations}", current.Name,
                        string.Join(", ", missed.Select(t => destinations.FirstOrDefault(d => d.Id == t.DestinationId)?.Name ?? t.DestinationId)));
                    await RunPruneAsync(current, ct, missed).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { _log.Warning(ex, "The checks after the backup of {Backup} could not run", backup.Name); }
        finally { _progress.ReportActivity(backup.Id, ""); }
    }

    /// <summary>Who holds the destination, as a backup waiting for it reads
    /// it: "local_c's data check", not "local_c", whose backup may have
    /// ended long before (U290, owner 30 November 2026).</summary>
    internal static string HolderOf(Backup backup, BackupCheck? check)
        => backup.Name + "'s " + (check is null ? "cleanup" : BackupCheck.Name(check.Kind).ToLowerInvariant());

    private static bool SameTarget(BackupTarget a, BackupTarget b) => a.DestinationId == b.DestinationId
        && string.Equals(a.StorageName, b.StorageName, StringComparison.OrdinalIgnoreCase);

    /// <summary>The copy of the backup the engine gets for one check (U179):
    /// a structure check, or a data read limited to the entry's size, or all
    /// of it.</summary>
    internal static Backup EngineViewFor(Backup backup, BackupCheck check)
    {
        var view = System.Text.Json.JsonSerializer.Deserialize<Backup>(System.Text.Json.JsonSerializer.Serialize(backup))!;
        view.CheckReadDataSample = check.Kind is CheckKind.DataSample or CheckKind.FullDataRead;
        view.DataCheckLimitBytes = check.Kind switch
        {
            CheckKind.DataSample => Math.Max(1, check.MaximumBytes),
            CheckKind.FullDataRead => long.MaxValue,
            _ => null,
        };
        view.CheckTitle = check.Title;
        return view;
    }

    private async Task<RunRecord> RunStandaloneMaintenanceAsync(
        Backup backup, RunKind kind, BackupCheck? check, CancellationToken ct, IReadOnlyCollection<BackupTarget>? onlyTargets = null)
    {
        using var scope = LogContext.PushProperty("Backup", backup.Name);
        var action = check is null ? "Cleanup" : check.Title;
        var wasConfigured = _config.Current.Backups.Any(b => b.Id == backup.Id);
        // A check run once from Verify (U213), not one of the backup's own.
        var oneOff = check is not null && !backup.Checks.Any(c => c.Id == check.Id);
        var started = DateTime.UtcNow;
        var aggregate = new RunRecord
        {
            BackupId = backup.Id,
            BackupName = backup.Name,
            Kind = kind,
            CheckId = check?.Id,
            CheckKind = check?.Kind,
            RestoreOptions = check is { Kind: CheckKind.TestRestore } ? check.RestoreOptions() : null,
            StartedUtc = started,
            EndedUtc = started,
            Status = BackupRunStatus.Success,
            Summary = $"{action} starting…",
        };

        // Nothing stored yet: nothing to check or clean up (U257, owner 16
        // November 2026: local_dropbox, never backed up, showed "Check failed"
        // after its scheduled check and cleanup ran against a drive with no
        // backup on it). They wait for the first backup, and nothing is
        // recorded, so Backup health stays neutral.
        // A scheduled check or cleanup waits until the first backup has run to
        // its end (U321, owner 5 December 2026: "definitely not do a check if
        // the first backup didn't even succeed"); one you start yourself only
        // needs something stored.
        bool storedSomething;
        try
        {
            storedSomething = ChecksStartedByOwner.Value || oneOff
                ? RestorableRuns.Any(backup, _logs)
                : RestorableRuns.FirstBackupDone(backup, _logs);
        }
        catch (Exception ex) { _log.Warning(ex, "Could not read {Backup}'s history; {Action} runs", backup.Name, action); storedSomething = true; }
        if (!storedSomething)
        {
            _log.Information("{Action} for {Backup} waits for its first backup to finish", action, backup.Name);
            aggregate.Status = BackupRunStatus.Skipped;
            aggregate.Summary = $"{action} waits until this backup's first backup has finished.";
            aggregate.EndedUtc = DateTime.UtcNow;
            aggregate.NotRecorded = true;
            return aggregate;
        }

        // Never while the settings are open for editing (U362); held to the end.
        IDisposable use;
        try { use = await UseSettingsAsync(backup, kind == RunKind.Prune ? "cleanup" : "check", ct).ConfigureAwait(false); }
        catch (OperationCanceledException) { return Ended(BackupRunStatus.Skipped, $"{action} was cancelled before it could start."); }
        catch (Exception ex) { return await ReportAdmissionFailureAsync(backup, kind, ex,
            "Backspace could not check whether this backup's settings are being edited. No repository work was started."); }
        using var settingsUse = use;

        // Maintenance gate. Backup + prune/check should not interleave
        // on the same storage; let in-flight backups finish first.
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
        IDisposable maintenanceRead;
        try { maintenanceRead = await ServiceLocator.Maintenance.AcquireReadAsync(ct, linked.Cancel); }
        catch (OperationCanceledException)
        {
            return Ended(BackupRunStatus.Skipped, $"{action} was cancelled before it could start.");
        }
        catch (Exception ex) { return await ReportAdmissionFailureAsync(backup, kind, ex,
            $"Backspace could not safely coordinate this {(kind == RunKind.Prune ? "cleanup" : "check")} with other operations. No repository work was started."); }
        using var maintenanceReadLease = maintenanceRead;

        try
        {
            var admitted = await RefreshBackupAfterAdmissionAsync(backup, wasConfigured, ct);
            if (admitted is null)
                return Ended(BackupRunStatus.Skipped, $"{action} skipped: this backup was removed before it could start.");
            backup = admitted;
            // The entry as saved now; one removed meanwhile does not run. A
            // check the owner asked for without one saved (--check on a
            // backup without checks, or once from Verify) runs as given.
            if (check is not null && wasConfigured && backup.Checks.Count > 0 && !oneOff)
            {
                if (backup.Checks.FirstOrDefault(c => c.Id == check.Id) is { } saved) check = saved;
                else return Ended(BackupRunStatus.Skipped, $"{action} skipped: this check was removed before it could start.");
            }
        }
        catch (OperationCanceledException)
        {
            return Ended(BackupRunStatus.Skipped, $"{action} was cancelled before it could start.");
        }
        catch (Exception ex) { return await ReportAdmissionFailureAsync(backup, kind, ex); }

        // A full data read needs an engine that reads all of it (U179).
        if (check is { Kind: CheckKind.FullDataRead } && !_engine.HonoursDataCheckLimit)
            return Ended(BackupRunStatus.Skipped, CheckRunWording.FullReadUnavailable);

        // Metered-network watchdog. Mirrors the in-process guard the
        // backup path adds when AbortOnMeteredNetwork is set on the
        // Backup: prune / check transfer less than a backup but they
        // can still pull GB of pack files on a real prune of a big
        // repo, and "I tethered to my phone after the scheduled task
        // started" is a real user-reported scenario. Inherits
        // AbortOnMeteredNetwork from the Backup so the user only has
        // one knob to flip — same setting governs both paths.
        bool meteredAborted = false;
        // A check with its own conditions follows its own (U226); only runs
        // that use the network are stopped by a metered connection.
        var stopsWhenMetered = (check?.Schedule is { OwnConditions: true } own ? own.UnmeteredOnly : backup.AbortOnMeteredNetwork)
            && backup.NeedsNetwork(_config.Current.Destinations);
        var watchdogTask = StartMeteredWatchdogIfEnabled(backup, linked, _ => meteredAborted = true, enabled: stopsWhenMetered);
        MaintenanceRunLog? runLog = null;

        try
        {
            var distinctTargets = DistinctTargets(backup.Targets);
            if (onlyTargets is not null)
                distinctTargets = distinctTargets.Where(t => onlyTargets.Any(o => SameTarget(o, t))).ToList();
            // Its own log (U233): what it does, step by step, live and saved.
            runLog = MaintenanceRunLog.Open(backup, check?.Title ?? "cleanup",
                distinctTargets.Select(t => _config.Current.Destinations.FirstOrDefault(d => d.Id == t.DestinationId)?.Name ?? t.DestinationId).Distinct(), started);
            var log = runLog;
            var teeing = new System.Runtime.CompilerServices.StrongBox<bool>(false);
            void Say(string line)
            {
                if (!ResticEngine.AlreadyAnnounced(line))
                    try { _engine.RaiseLineWritten(line); } catch { /* a live view can't stop the run */ }
                if (!teeing.Value) log.Write(line);
            }
            var progressLines = new MaintenanceRunLog.ProgressLines(Say);
            // What you chose to ignore for this run, in its log (U226).
            foreach (var note in ConditionsWaived.Value.Notes()) Say("[backspace] " + note);
            var waitingFor = new List<string>();
            if (check is { Kind: CheckKind.TestRestore })
                await RunTestRestoreCheckAsync(backup, check, distinctTargets, aggregate, waitingFor, linked, () => meteredAborted, Say, log, teeing).ConfigureAwait(false);
            else
            {
                var engineBackup = check is null ? backup : EngineViewFor(backup, check);
                // A check covers the entire repository, not one source's
                // snapshots: it runs once per destination. Cleanup stays per
                // source because retention is plan-specific.
                var sources = kind == RunKind.Check ? backup.SourcePaths.Take(1) : backup.SourcePaths;
                var interrupted = false;
                foreach (var src in sources)
                {
                    foreach (var target in distinctTargets)
                    {
                        var dest = _config.Current.Destinations.FirstOrDefault(d => d.Id == target.DestinationId);
                        if (interrupted || linked.IsCancellationRequested)
                        {
                            AddOutcome(aggregate, src, dest?.Name ?? "(missing)", target.StorageName, BackupRunStatus.Skipped,
                                meteredAborted ? "Not started because the network became metered." : "Not started because the operation was cancelled.");
                            continue;
                        }
                        if (dest is null)
                        {
                            AddOutcome(aggregate, src, "(missing)", target.StorageName, BackupRunStatus.Failed,
                                $"Destination id={target.DestinationId} no longer exists. Backup needs reconfiguration.");
                            continue;
                        }
                        // A check of a drive that is not connected (or a share
                        // offline) waits for the next backup there (U174),
                        // rather than failing and waiting a whole schedule.
                        (string Reason, string? WaitingFor)? away;
                        try { away = kind == RunKind.Check ? await UnavailableForCheckAsync(dest, src, target.StorageName, linked.Token, backup, check) : null; }
                        // Stopped while a share is asked: stopped, not failed (U463).
                        catch (OperationCanceledException)
                        {
                            interrupted = true;
                            AddOutcome(aggregate, src, dest.Name, target.StorageName, BackupRunStatus.Skipped,
                                meteredAborted ? "Cancelled because the network became metered (mobile / tethered)." : "Cancelled before completion.");
                            continue;
                        }
                        if (away is ({ } unavailable, var waitsFor))
                        {
                            _log.Information("{Check} of {Dest} waits for the destination: {Detail}", action, dest.Name, unavailable);
                            Say($"[skip] {action} of «{dest.Name}» waits: {unavailable}");
                            AddOutcome(aggregate, src, dest.Name, target.StorageName, BackupRunStatus.Skipped, unavailable);
                            aggregate.Cells[^1].DestinationUnavailable = true;
                            if (waitsFor is not null) (aggregate.Cells[^1].WaitingFor, aggregate.Cells[^1].DestinationId) = (waitsFor, dest.Id);
                            waitingFor.Add(dest.Name);
                            continue;
                        }
                        // A cleanup of a drive that is not connected waits too: it
                        // went on to the engine, which tried to create a new
                        // storage there (U256, 15 November 2026: local_dropbox's
                        // cleanup with M: not mounted).
                        var share = ShareProblem?.Invoke(dest);
                        if (kind == RunKind.Prune && (share is { Offline: true } off ? off.Message
                            : dest.IsLocalLike && VolumeDetector.Check(dest.ExpectedDriveLetter, dest.ExpectedVolumeLabel) is { Verdict: not VolumeDetector.Verdict.Mounted } volume ? volume.Detail
                            : null) is { } missing)
                        {
                            _log.Information("{Action} of {Dest} waits for the destination: {Detail}", action, dest.Name, missing);
                            Say($"[skip] {action} of «{dest.Name}» waits: {missing}");
                            AddOutcome(aggregate, src, dest.Name, target.StorageName, BackupRunStatus.Skipped, missing);
                            aggregate.Cells[^1].DestinationUnavailable = true;
                            waitingFor.Add(dest.Name);
                            continue;
                        }
                        // The service has no way into this share: only its part
                        // fails, saying what to enter (U438).
                        if (share is { Offline: false } refused)
                        {
                            Say($"[error] {action} of «{dest.Name}» could not start: {refused.Message}");
                            AddOutcome(aggregate, src, dest.Name, target.StorageName, BackupRunStatus.Failed, refused.Message);
                            continue;
                        }
                        try
                        {
                            // Cleanup and checks need the destination alone,
                            // whatever "Backups at once per destination" says:
                            // they wait for the backups running there (U156).
                            // A check gives way to a backup waiting for this
                            // destination, then runs again after it (U267),
                            // once: the second time, the backup waits for it
                            // (U283). A cleanup is not interrupted.
                            RunRecord cell;
                            var gaveWay = false;
                            var retries = 0;
                            TimeSpan? waitFirst = null;
                            while (true)
                            {
                                // Waits with the destination free, so a backup can use it meanwhile.
                                if (waitFirst is { } wait) { await Task.Delay(wait, linked.Token); waitFirst = null; }
                                using var access = await AcquireRepositoryAsync(backup, aggregate, dest, target.StorageName,
                                    RepositoryAccess.Kind.Exclusive, linked.Token, HolderOf(backup, check));
                                if (kind == RunKind.Prune)
                                {
                                    cell = await _engine.RunPruneOnlyAsync(engineBackup, src, dest, target.StorageName, linked.Token, Say);
                                    break;
                                }
                                using var giveWay = CancellationTokenSource.CreateLinkedTokenSource(linked.Token);
                                using (gaveWay ? null : access.GiveWayToBackups(giveWay))
                                {
                                    try
                                    {
                                        cell = await _engine.RunCheckOnlyAsync(engineBackup, src, dest, target.StorageName, giveWay.Token, Say,
                                            progress: CheckStepReporter(backup.Id, dest.Name, distinctTargets.IndexOf(target), distinctTargets.Count, progressLines));
                                    }
                                    catch (OperationCanceledException) when (access.GaveWayTo is not null && !linked.IsCancellationRequested) { cell = null!; }
                                }
                                // A brief network or cloud-service error (the
                                // computer's Wi-Fi coming back after sleep, Google
                                // Drive answering 500): tried again after a wait,
                                // as a cleanup is (U416, another laptop, 17
                                // December 2026). Without a network it waits for
                                // it instead, below.
                                var delays = ResticEngine.BriefErrorRetryDelays;
                                if (access.GaveWayTo is null && cell is { Status: BackupRunStatus.Failed } && retries < delays.Length
                                    && !linked.IsCancellationRequested && UsesNetwork(dest) && NetworkAvailableNow()
                                    && ResticEngine.MayPassLater(string.Join("\n", cell.Errors.Prepend(cell.Summary)), cell.EngineExitCode, cell.EngineSystemError))
                                {
                                    waitFirst = delays[retries++];
                                    _log.Information("{Check} of {Dest} met a brief error; trying again in {Wait}", action, dest.Name, waitFirst);
                                    Say($"[backspace] {action} could not reach «{dest.Name}» ({ResticEngine.FirstLine(cell.Summary ?? "")}). Trying again in {HumanFormat.Duration(waitFirst.Value)} ({retries} of {delays.Length}).");
                                    continue;
                                }
                                // One that passed just as the backup came is kept.
                                if (access.GaveWayTo is not { } other || linked.IsCancellationRequested || cell?.Status == BackupRunStatus.Success) break;
                                _log.Information("{Check} of {Dest} paused for {Other}'s backup; it runs again after it", action, dest.Name, other);
                                Say($"[backspace] {action} of «{dest.Name}» paused for {other}'s backup; it runs again right after it, and this time backups wait for it.");
                                gaveWay = true;
                            }
                            var status = cell.Status;
                            var summary = cell.Summary;
                            // An absent terminal result cannot establish that the
                            // repository was checked or its retention policy applied.
                            if (status is BackupRunStatus.NeverRun or BackupRunStatus.Running)
                            { status = BackupRunStatus.Failed; summary = "The engine did not report a completed result. " + summary; }
                            if (status == BackupRunStatus.Success && cell.Errors.Count > 0) status = BackupRunStatus.Failed;
                            if (status == BackupRunStatus.Success && cell.Warnings.Count > 0) status = BackupRunStatus.Warning;
                            if (check is { Kind: CheckKind.FullDataRead })
                                cell.Checks = cell.Checks.Select(c => c with { Depth = CheckDepth.AllData }).ToList();
                            AddOutcome(aggregate, src, dest.Name, target.StorageName, status, summary, cell);
                            // A cleanup that still waits for its destination, or ran (U414).
                            if (cell.CleanupWaitingSinceUtc is { } waits) (aggregate.Cells[^1].CleanupWaitingSinceUtc, aggregate.Cells[^1].DestinationId) = (waits, dest.Id);
                            else if (cell.CleanupRan) (aggregate.Cells[^1].CleanupRan, aggregate.Cells[^1].DestinationId) = (true, dest.Id);
                            Say(ResultLine(action, kind, dest.Name, status, summary, (cell.EndedUtc ?? DateTime.UtcNow) - cell.StartedUtc));
                        }
                        catch (OperationCanceledException)
                        {
                            interrupted = true;
                            var why = meteredAborted ? "Cancelled because the network became metered (mobile / tethered)." : "Cancelled before completion.";
                            AddOutcome(aggregate, src, dest.Name, target.StorageName, BackupRunStatus.Skipped, why);
                            Say($"[skip] {action} on «{dest.Name}» was stopped: {why}");
                        }
                        catch (Exception ex)
                        {
                            _log.Warning(ex, "{Action} threw for backup {Backup}, source {Source}, dest {Dest}",
                                action, backup.Name, src, dest.Name);
                            AddOutcome(aggregate, src, dest.Name, target.StorageName, BackupRunStatus.Failed, ex.Message,
                                failure: EngineErrorClassifier.RunFailure(ex));
                            Say($"[error] {action} failed on «{dest.Name}»: {ex.Message}");
                        }
                    }
                }
            }

            // The connection went away (or became metered) during a check or
            // cleanup: it didn't fail, it was stopped by its conditions. It is
            // skipped quietly and the schedule runs it again once they are met,
            // as for a backup (U185, owner, 11 November 2026).
            var networkGone = !NetworkAvailableNow();
            foreach (var cell in aggregate.Cells.Where(c => c.Status == BackupRunStatus.Failed))
            {
                var dest = _config.Current.Destinations.FirstOrDefault(d => string.Equals(d.Name, cell.DestinationName, StringComparison.OrdinalIgnoreCase));
                if (dest is null) continue;
                // A folder or drive here: only the system's error code can say
                // it could not be reached (a share mounted as a folder on macOS
                // or Linux, a drive that is not ready), U387.
                var network = UsesNetwork(dest);
                if (!network && cell.EngineSystemError is null) continue;
                if (network && networkGone)
                {
                    cell.Status = BackupRunStatus.Skipped;
                    cell.Summary = (kind == RunKind.Check ? "The connection was lost; it runs again once the connection is back. ("
                        : "The connection was lost; it runs again right after the next backup there. (") + cell.Summary + ")";
                    if (kind == RunKind.Check) (cell.WaitingFor, cell.DestinationId) = ("connection", dest.Id);
                }
                else if (network && meteredAborted)
                {
                    cell.Status = BackupRunStatus.Skipped;
                    cell.Summary = "Stopped because the connection became metered; it runs again once it isn't. (" + cell.Summary + ")";
                    if (kind == RunKind.Check) (cell.WaitingFor, cell.DestinationId) = ("unmetered", dest.Id);
                }
                // The destination could not be reached (a name that did not
                // resolve, no route): nothing was checked, so it waits for the
                // next backup there, as for a drive not plugged in (U287).
                else if (EngineErrorClassifier.Classify(cell.Summary + "\n" + cell.LastError, cell.EngineExitCode, cell.EngineSystemError) == EngineErrorClassifier.Verdict.Tolerable)
                {
                    cell.Status = BackupRunStatus.Skipped;
                    cell.DestinationUnavailable = true;
                    // Over the network, a check waits as a cleanup does (U414,
                    // owner 18 December 2026, U416: "the exact same kind of
                    // issue"): the schedule runs it again after a network
                    // change or a day later, or after the next backup there.
                    var overNetwork = network && kind == RunKind.Check;
                    if (overNetwork) (cell.WaitingFor, cell.DestinationId) = ("reachable", dest.Id);
                    cell.Summary = $"«{dest.Name}» could not be reached ({EngineErrorClassifier.ReasonForTolerable(cell.Summary, cell.EngineSystemError)}); "
                        + (overNetwork ? "it runs again when the network changes, a day later at the latest, or right after the next backup there." : "it runs again right after the next backup there.");
                    // Said in the run's summary too: it was empty when no
                    // other destination was checked (U416).
                    if (!waitingFor.Contains(dest.Name)) waitingFor.Add(dest.Name);
                }
                // It waits: what the engine reported there is no result (U463).
                if (cell.Status == BackupRunStatus.Skipped)
                    aggregate.Checks.RemoveAll(c => c.Status == BackupRunStatus.Failed && string.Equals(c.TargetKey, dest.Id + "/" + cell.StorageName, StringComparison.OrdinalIgnoreCase));
            }
            aggregate.EndedUtc = DateTime.UtcNow;
            if (ConditionsWaived.Value.Notes().ToList() is { Count: > 0 } notes) aggregate.Notes = notes;
            aggregate.Status = CheckRunWording.StatusOf(aggregate.Cells);
            aggregate.Summary = check is null
                ? CheckRunWording.CleanupSummary(aggregate, meteredAborted)
                : CheckRunWording.Summary(check, aggregate, waitingFor, meteredAborted,
                    limitIgnored: check.Kind == CheckKind.DataSample && check.MaximumBytes != BackupCheck.OneGiB && !_engine.HonoursDataCheckLimit);
            if (runLog.IsOpen)
            {
                aggregate.LogPath = runLog.Path;
                foreach (var cell in aggregate.Cells.Where(c => string.IsNullOrEmpty(c.LogPath))) cell.LogPath = runLog.Path;
                runLog.Outcome(aggregate);
            }

            MarkIfStoppedByYou(aggregate, action);
            // A waiting cleanup the schedule tried again that still waits
            // (U414): nothing to see, as after the backup that left it.
            if (kind == RunKind.Prune && aggregate.Cells.Count > 0 && aggregate.Cells.All(c => c.CleanupWaitingSinceUtc is not null))
            {
                aggregate.NotRecorded = true;
                return aggregate;
            }
            // Whether it tells you is kept with it: a check that keeps
            // failing then tells again only after a quiet while (U422).
            DecideMaintenanceAlert(aggregate);
            try { _logs.AppendRun(aggregate); }
            catch (Exception ex) { _log.Warning(ex, "Failed to persist {Action} run for {Backup}", action, backup.Name); }
            return aggregate;
        }
        finally
        {
            runLog?.Dispose();
            try { linked.Cancel(); } catch { }
            if (watchdogTask is not null)
            {
                try { await watchdogTask; }
                catch (OperationCanceledException) { /* expected on linked cancel */ }
                catch (Exception ex) { _log.Debug(ex, "Metered watchdog teardown threw for {Action}", action); }
            }
        }

        RunRecord Ended(BackupRunStatus status, string summary)
        {
            aggregate.EndedUtc = DateTime.UtcNow;
            aggregate.Status = status;
            aggregate.Summary = summary;
            MarkIfStoppedByYou(aggregate, action);
            try { _logs.AppendRun(aggregate); }
            catch (Exception ex) { _log.Warning(ex, "Failed to persist {Action} run for {Backup}", action, backup.Name); }
            return aggregate;
        }
    }

    /// <summary>A check or cleanup you stopped yourself (U242): not a
    /// result. A run with a failure keeps it; Backspace's own stops (quitting,
    /// a metered connection) are not marked.</summary>
    private static void MarkIfStoppedByYou(RunRecord record, string action)
    {
        if (record.Status is BackupRunStatus.Success or BackupRunStatus.Failed
            || !StopsByYou.Marks(record.BackupId, record.StartedUtc)) return;
        record.StoppedByYou = true;
        record.Summary = $"{RunRecord.StoppedByYouReason} · {action} did not finish. Earlier results are kept.";
    }

    /// <summary>A run the owner started with "Run now anyway" (U226, owner:
    /// "manual runs should never be stopped if user has specifically confirmed
    /// at the start he wanted to bypass the conditions"): no destination waits
    /// for an unmetered connection and nothing stops it when one becomes
    /// metered. Set around the run, on its flow.</summary>
    internal static readonly AsyncLocal<WaivedConditions> ConditionsWaived = new();

    /// <summary>Checks run from the card's Verify, on this flow.</summary>
    internal static readonly AsyncLocal<bool> ChecksStartedByOwner = new();

    /// <summary>Set by tests; the real check asks Windows.</summary>
    internal Func<bool>? NetworkAvailableOverride { get; set; }
    private bool NetworkAvailableNow() => NetworkAvailableOverride?.Invoke() ?? ScheduleConditions.NetworkAvailable();

    private static bool UsesNetwork(Destination d) =>
        d.Kind is not (DestinationKind.LocalFolder or DestinationKind.ExternalDrive)
        || (d.PathOrSubpath ?? "").StartsWith(@"\\", StringComparison.Ordinal);

    private static void AddOutcome(RunRecord aggregate, string source, string destination, string storage, BackupRunStatus status, string summary,
        RunRecord? result = null, EngineRunFailedException? failure = null)
    {
        aggregate.Cells.Add(new CellOutcome
        {
            SourcePath = source, DestinationName = destination, StorageName = storage,
            Status = status, Summary = summary,
            LastError = status == BackupRunStatus.Failed ? result?.Errors.FirstOrDefault() ?? summary : null,
            Duration = result is null ? TimeSpan.Zero : (result.EndedUtc ?? DateTime.UtcNow) - result.StartedUtc,
            LogPath = result?.LogPath ?? "", AttemptsMade = result is null ? 0 : 1,
            SnapshotsRemoved = result?.SnapshotsRemoved ?? 0, BytesFreed = result?.BytesFreed ?? 0,
            EngineExitCode = result?.EngineExitCode ?? failure?.ExitCode,
            EngineSystemError = result?.EngineSystemError ?? failure?.SystemError,
        });
        if (result is not null)
        {
            // What each cleanup freed, summed for the run (U142).
            aggregate.SnapshotsRemoved += result.SnapshotsRemoved;
            aggregate.BytesFreed += result.BytesFreed;
            aggregate.Checks.AddRange(result.Checks);
            aggregate.Errors.AddRange(result.Errors);
            aggregate.Warnings.AddRange(result.Warnings);
        }
        if (status == BackupRunStatus.Failed && (result is null || result.Errors.Count == 0))
            aggregate.Errors.Add($"[{source} → {destination}] {summary}");
        if (status is BackupRunStatus.Warning or BackupRunStatus.Skipped && (result is null || result.Warnings.Count == 0))
            aggregate.Warnings.Add($"[{source} → {destination}] {summary}");
    }

    /// <summary>Reports a restic check's steps for the card (U198): its share
    /// done across the destinations this check runs on, one after another.</summary>
    /// <param name="lines">Its log gets a line when the step changes or at each further tenth (U233).</param>
    private Action<CheckStep, double> CheckStepReporter(string backupId, string destination, int index, int count,
        MaintenanceRunLog.ProgressLines? lines = null)
    {
        var where = count > 1 ? $"{destination} ({index + 1} of {count})" : destination;
        return (step, percent) =>
        {
            var overall = (Math.Max(0, index) * 100 + percent) / Math.Max(1, count);
            _progress.ReportActivityStep(backupId, step.Text, where, overall);
            lines?.Report(step.Stage, step.Text, where, overall);
        };
    }

    private static bool NamesACheck(string line) => line.Length <= 60 && !line.Contains(':')
        && (line.StartsWith("Structure check", StringComparison.Ordinal) || line.StartsWith("Data check", StringComparison.Ordinal)
            || line.StartsWith("Restore check", StringComparison.Ordinal));

    /// <summary>How a check or cleanup on one destination ended, for its log (U233).</summary>
    internal static string ResultLine(string action, RunKind kind, string destination, BackupRunStatus status, string summary, TimeSpan took)
    {
        // A restore check's summary starts with its own name: say what happened instead.
        var lines = (summary ?? "").Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        // Its name may be worded otherwise ("1% of files" under "1% of files,
        // at most 1 GiB"): a first line naming a check is passed over too (U408).
        var first = lines.FirstOrDefault(l => l != action && !NamesACheck(l)) ?? lines.FirstOrDefault() ?? "";
        var after = MaintenanceRunLog.Took(took);
        return status switch
        {
            BackupRunStatus.Success => kind == RunKind.Prune
                ? $"[recap] {action} finished on «{destination}» in {after}."
                : $"[recap] {action} passed on «{destination}» in {after}.",
            BackupRunStatus.Warning => $"[skip] {action} on «{destination}» needs attention after {after}: {first}",
            BackupRunStatus.Skipped => $"[skip] {action} on «{destination}» was skipped after {after}: {first}",
            _ => $"[error] {action} failed on «{destination}» after {after}: {first}",
        };
    }

    /// <summary>A sample test restore's progress, read once a second from its
    /// session, until <paramref name="ct"/> ends it (U198).</summary>
    private async Task WatchTestRestoreAsync(string backupId, string where, CancellationToken ct, MaintenanceRunLog.ProgressLines? lines = null)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                if (ServiceLocator.ActiveRestores.RunningTestFor(backupId) is { } session)
                {
                    var known = !session.IsProgressIndeterminate && session.TotalBytes > 0;
                    var text = session.IsDownloading ? session.DownloadingLabel
                        : known ? session.CheckingLabel
                        : "Preparing the files to restore";
                    var percent = known ? session.PercentComplete * 100 : -1;
                    _progress.ReportActivityStep(backupId, text, where, percent);
                    lines?.Report(session.IsDownloading ? "Downloading" : known ? "Restoring" : "Preparing", text, where, percent);
                }
                await Task.Delay(TimeSpan.FromSeconds(1), ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { _log.Debug(ex, "Could not follow the test restore's progress"); }
    }

    /// <summary>A sample test restore entry (U179): rebuilds files from the
    /// latest backup at each destination it can reach, holding each one alone
    /// meanwhile, so backups and other checks there wait. A destination that
    /// is unavailable waits for the next backup there (U174).</summary>
    private async Task RunTestRestoreCheckAsync(Backup backup, BackupCheck check, IReadOnlyList<BackupTarget> targets,
        RunRecord aggregate, List<string> waitingFor, CancellationTokenSource linked, Func<bool> metered,
        Action<string> say, MaintenanceRunLog log, System.Runtime.CompilerServices.StrongBox<bool> teeing)
    {
        var source = backup.SourcePaths.FirstOrDefault() ?? "";
        var started = DateTime.UtcNow;
        var reachable = new List<(BackupTarget Target, Destination Destination)>();
        foreach (var target in targets)
        {
            var dest = _config.Current.Destinations.FirstOrDefault(d => d.Id == target.DestinationId);
            if (dest is null)
            {
                AddOutcome(aggregate, source, "(missing)", target.StorageName, BackupRunStatus.Failed,
                    $"Destination id={target.DestinationId} no longer exists. Backup needs reconfiguration.");
                continue;
            }
            (string Reason, string? WaitingFor)? away;
            try { away = await UnavailableForCheckAsync(dest, source, target.StorageName, linked.Token, backup, check).ConfigureAwait(false); }
            // Stopped while a share is asked: stopped, not failed (U463).
            catch (OperationCanceledException)
            {
                var why = metered() ? "Cancelled because the network became metered (mobile / tethered)." : "Cancelled before completion.";
                AddOutcome(aggregate, source, dest.Name, target.StorageName, BackupRunStatus.Skipped, why);
                say($"[skip] {check.Title} was stopped: {why}");
                return;
            }
            if (away is ({ } unavailable, var waitsFor))
            {
                say($"[skip] {check.Title} of «{dest.Name}» waits: {unavailable}");
                AddOutcome(aggregate, source, dest.Name, target.StorageName, BackupRunStatus.Skipped, unavailable);
                aggregate.Cells[^1].DestinationUnavailable = true;
                if (waitsFor is not null) (aggregate.Cells[^1].WaitingFor, aggregate.Cells[^1].DestinationId) = (waitsFor, dest.Id);
                waitingFor.Add(dest.Name);
                continue;
            }
            if (ShareProblem?.Invoke(dest) is { Offline: false } refused)
            {
                say($"[error] {check.Title} of «{dest.Name}» could not start: {refused.Message}");
                AddOutcome(aggregate, source, dest.Name, target.StorageName, BackupRunStatus.Failed, refused.Message);
                continue;
            }
            reachable.Add((target, dest));
        }
        if (reachable.Count == 0) return;
        var where = string.Join(", ", reachable.Select(r => r.Destination.Name));
        // Where it starts in the log (U233), named like the check.
        say(LogSection.Line(backup.Name, check.Title, where));
        var options = check.RestoreOptions();
        say($"[backspace] Picks {(options.Full ? "every file" : options.SamplePercent.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture) + "% of the files" + (options.MaximumSampleBytes > 0 ? $" (at most {BackupCheck.Size(options.MaximumSampleBytes)})" : ""))} of the latest backup at «{where}», restores them to a temporary folder and checks each one; your files are not touched.");
        // What the restore itself writes goes to this log too, while it runs.
        Action<string> tee = log.Write;
        var leases = new List<IDisposable>();
        try
        {
            var view = System.Text.Json.JsonSerializer.Deserialize<Backup>(System.Text.Json.JsonSerializer.Serialize(backup))!;
            view.Targets = reachable.Select(r => r.Target).ToList();
            // Its progress, once a second, for the card (U198), and in its log (U233).
            var shortWhere = reachable.Count == 1 ? reachable[0].Destination.Name : $"{reachable.Count} destinations";
            VerifyOutcome outcome;
            // It gives way to a backup waiting for one of its destinations,
            // then runs again after it (U267), once: the second time, the
            // backups wait for it (U283).
            var gaveWay = false;
            while (true)
            {
                // Always in the same order, so two checks never hold one each.
                foreach (var (target, dest) in reachable.OrderBy(r => r.Destination.Id, StringComparer.Ordinal).ThenBy(r => r.Target.StorageName, StringComparer.OrdinalIgnoreCase))
                    leases.Add(await AcquireRepositoryAsync(backup, aggregate, dest, target.StorageName, RepositoryAccess.Kind.Exclusive, linked.Token, HolderOf(backup, check)).ConfigureAwait(false));
                using var giveWay = CancellationTokenSource.CreateLinkedTokenSource(linked.Token);
                var watchers = gaveWay ? new List<IDisposable>() : leases.OfType<RepositoryAccess>().Select(a => a.GiveWayToBackups(giveWay)).ToList();
                using var watching = new CancellationTokenSource();
                var watch = WatchTestRestoreAsync(backup.Id, shortWhere, watching.Token, new MaintenanceRunLog.ProgressLines(say));
                teeing.Value = true;
                _engine.LineWritten += tee;
                try { outcome = await ServiceLocator.TestRestores.RunScheduledAsync(view, check.RestoreOptions(), giveWay.Token, maintenanceLeaseHeld: true,
                    startedByOwner: ChecksStartedByOwner.Value, checkRun: true).ConfigureAwait(false); }
                catch (OperationCanceledException) when (!linked.IsCancellationRequested && giveWay.IsCancellationRequested) { outcome = null!; }
                finally
                {
                    _engine.LineWritten -= tee;
                    teeing.Value = false;
                    watching.Cancel(); await watch.ConfigureAwait(false);
                    foreach (var watcher in watchers) watcher.Dispose();
                }
                var other = leases.OfType<RepositoryAccess>().Select(a => a.GaveWayTo).FirstOrDefault(w => w is not null);
                // One that passed just as the backup came is kept.
                if (other is null || linked.IsCancellationRequested || outcome?.OverallPass == true) break;
                foreach (var lease in leases) lease.Dispose();
                leases.Clear();
                _log.Information("{Check} of {Backup} paused for {Other}'s backup; it runs again after it", check.Title, backup.Name, other);
                say($"[backspace] {check.Title} paused for {other}'s backup; it runs again right after it, and this time backups wait for it.");
                gaveWay = true;
            }
            // Files not compared with today's originals: a warning, never a failure (U365).
            // Its destination could not be reached, also when tried again: it
            // waits for the next backup there, never a failure (U416).
            var status = outcome.Unreachable ? BackupRunStatus.Skipped
                : !outcome.OverallPass ? BackupRunStatus.Failed
                : outcome.Files.Any(r => r.NotCompared) ? BackupRunStatus.Warning : BackupRunStatus.Success;
            foreach (var (target, dest) in reachable)
            {
                AddOutcome(aggregate, source, dest.Name, target.StorageName, status, outcome.Summary);
                if (outcome.Unreachable)
                {
                    aggregate.Cells[^1].DestinationUnavailable = true;
                    // Waits as a cleanup does (U414, U416).
                    if (Backup.DestinationNeedsNetwork(dest)) (aggregate.Cells[^1].WaitingFor, aggregate.Cells[^1].DestinationId) = ("reachable", dest.Id);
                    if (!waitingFor.Contains(dest.Name)) waitingFor.Add(dest.Name);
                }
                // The restore check's result, in this run's record: one
                // record per check (U413). One that reached nothing checked
                // nothing, and is no result (U287).
                else aggregate.Checks.Add(new BackupCheckResult
                {
                    Depth = outcome.IsSample ? CheckDepth.RestoreSample : CheckDepth.RestoreAllFiles,
                    Status = status, EndedUtc = outcome.EndedUtc, Summary = outcome.Summary,
                    TargetKey = target.DestinationId + "/" + target.StorageName, DestinationName = dest.Name,
                });
            }
            // Every file checked, shown with Verbose; the result after it, last (U233).
            foreach (var file in outcome.Files)
                log.Write(file.Status is FileVerifyStatus.SizeMismatch or FileVerifyStatus.BytesMismatch or FileVerifyStatus.RestoreFailed
                    ? $"[error] {file.DestinationName} / {file.Path}: {file.Detail}"
                    : $"{BackupLiveProgress.FilePrefix}{file.Status} · {file.DestinationName} / {file.Path} · {file.ActualBytes:N0} bytes");
            // The files to look at, with their dates and sizes, above the result (U364).
            foreach (var line in BackupVerifier.ProblemReport(outcome.Files)) log.Write(line);
            say(ResultLine(check.Title, RunKind.Check, where, status, outcome.Summary, DateTime.UtcNow - started));
            foreach (var line in outcome.Summary.Split('\n').Skip(1).Where(l => l.Trim().Length > 0))
                say("[backspace] " + line.Trim());
            // The test restore's own record holds its result for the check
            // history (BackupCheckHistory); this record holds the plain
            // summary and which destinations it reached (U174).
            if (!outcome.OverallPass && !outcome.Unreachable) aggregate.Errors.Add("The restore check needs attention. " + outcome.Summary);
        }
        catch (OperationCanceledException)
        {
            var why = metered() ? "Cancelled because the network became metered (mobile / tethered)." : "Cancelled before completion.";
            foreach (var (target, dest) in reachable.Where(r => !aggregate.Cells.Any(c => c.DestinationName == r.Destination.Name)))
                AddOutcome(aggregate, source, dest.Name, target.StorageName, BackupRunStatus.Skipped, why);
            say($"[skip] {check.Title} was stopped: {why}");
        }
        catch (Exception ex)
        {
            _log.Warning(ex, "The sample test restore of {Backup} could not finish", backup.Name);
            foreach (var (target, dest) in reachable.Where(r => !aggregate.Cells.Any(c => c.DestinationName == r.Destination.Name)))
                AddOutcome(aggregate, source, dest.Name, target.StorageName, BackupRunStatus.Failed, ex.Message);
            say($"[error] {check.Title} could not finish: {ex.Message}");
        }
        finally { foreach (var lease in leases) lease.Dispose(); }
    }
}
