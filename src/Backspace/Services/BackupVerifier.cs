using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Backspace.Models;
using Serilog;

namespace Backspace.Services;

/// <summary>
/// "Test restore" drill — the user-facing answer to "is this backup
/// actually restorable?". Restores the saved sample or every file, including
/// empty files, from each source at every destination and (when possible)
/// byte-compares each one against the live source. The public legacy entry
/// point without a context performs a full check.
///
/// Why this exists: a backup that succeeds for six months but produces
/// unrestorable bytes is the silent-killer scenario for any backup
/// product. "Run succeeded" alone isn't a trustworthy signal — the
/// only real signal is "we've actually pulled bytes back and verified
/// them." This drill turns that into a button.
///
/// Source-state handling. Sources change all the time, so a strict
/// "byte equal current source" check would be a noisy false-fail
/// machine. The drill is conservative:
///   * Restored bytes vs snapshot's recorded size — always asserted.
///     A mismatch means recovery did not produce the expected file.
///   * Restored bytes vs current source bytes — only when the source
///     file's size and mtime match the recorded per-file metadata. A
///     different date in either direction disqualifies comparison; we report
///     <see cref="FileVerifyStatus.OkNoCompare"/> in that case.
///
/// Cadence. The Test restore button and the optional automatic restore
/// comparison use the same service. Automatic comparison is off by default
/// because it consumes bandwidth. The card's due status follows the user's
/// configured repository-check schedule.
/// </summary>
public sealed class BackupVerifier
{
    /// <summary>
    /// One-shot startup sweep of <c>ConfigRoot/verify/*</c>. Each
    /// verify drill creates a subdirectory and tries to delete it in
    /// the run's finally block, but if anti-virus or another process
    /// holds a transient handle on a restored file the recursive
    /// delete fails and the dir is orphaned. Without this sweep the
    /// portable config folder grows unbounded across launches — a
    /// real exposure for a backup app whose users may copy
    /// Backspace.config between machines. Best-effort: a sweep
    /// failure is logged at Debug and ignored.
    /// </summary>
    /// <summary>Heartbeat sentinel filename written inside an active
    /// verify scratch dir. The active drill <c>touches</c> this file
    /// every <see cref="HeartbeatInterval"/> so the startup sweep can
    /// safely distinguish "in-flight drill that's been running for
    /// 32 hours over a slow cloud" from "orphan dir from a crashed
    /// drill 5 days ago". Without the heartbeat the sweep had to
    /// trust mtime alone — fine for backups under 24h but unsafe for
    /// the multi-day cloud verifies the app needs to support.</summary>
    internal const string HeartbeatFileName = ".backspace-verify-heartbeat";

    /// <summary>Cadence at which the active verify drill touches its
    /// heartbeat sentinel. Set comfortably below the sweep's "dead"
    /// cutoff so a healthy drill never crosses the threshold even on
    /// a heavily-loaded machine.</summary>
    internal static readonly TimeSpan HeartbeatInterval = TimeSpan.FromMinutes(5);

    /// <summary>How long without a heartbeat update before the sweep
    /// considers the drill dead and the scratch dir eligible for
    /// deletion. 30 minutes is ~6× HeartbeatInterval — generous enough
    /// to absorb a Defender scan stall, tight enough to clean up after
    /// a crashed unattended drill on the next launch.</summary>
    internal static readonly TimeSpan HeartbeatDeadCutoff = TimeSpan.FromMinutes(30);

    /// <summary>Where a test restore puts its temporary recovered files: this
    /// computer's engine folder (%LOCALAPPDATA%\Backspace\engine\…), never the
    /// portable Backspace.config, which a sync app such as Dropbox uploads and
    /// locks (U217: the owner saw "Waiting to remove temporary restore files"
    /// for a copy under Backspace.config\verify). Disposable scratch.</summary>
    internal static string VerifyRoot => Path.Combine(EngineWorkPaths.Root, "verify");

    public static void SweepStaleScratchDirs()
    {
        var root = VerifyRoot;
        if (!Directory.Exists(root)) return;
        // Heartbeat-aware sweep. The 24-hour mtime cutoff that was
        // here before code-review couldn't distinguish a slow cloud
        // drill that's been running for 32h from an orphaned crashed
        // dir, and the user wants backups (and verifies) to support
        // 24h+ runs. The replacement contract: every active drill
        // writes a HeartbeatFileName sentinel and touches it every
        // HeartbeatInterval. The sweep deletes a scratch dir IFF its
        // heartbeat is missing OR older than HeartbeatDeadCutoff;
        // fresh heartbeats keep the dir alive indefinitely. Falls
        // back to the dir's own mtime when the sentinel is missing
        // entirely (an older drill that pre-dates this code OR a
        // crashed drill that died before writing the sentinel) —
        // 1 hour for that case, the original "fresh enough to be
        // suspicious" cutoff.
        int deleted = 0, kept = 0, skippedYoung = 0;
        foreach (var dir in Directory.EnumerateDirectories(root).ToList())
        {
            try
            {
                // An active owner keeps this handle even through sleep or a
                // debugger pause; one that can be taken has ended, however
                // recent its heartbeat. These are readable copies of the
                // person's files: they don't wait for a later start, and a
                // batch still arriving when it ended goes too (U463; it was
                // kept for good, for an engine that outlived Backspace once).
                var owner = Path.Combine(dir, ".owner.lock");
                if (!File.Exists(owner) && IsScratchDirAlive(dir))
                {
                    skippedYoung++;
                    continue;
                }
                using (new FileStream(owner, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None)) { }
                OwnFolder.Delete(dir, recursive: true);
                deleted++;
            }
            catch (Exception ex)
            {
                _log.Debug(ex, "Couldn't sweep stale verify dir {Dir}", dir);
                kept++;
            }
        }
        if (deleted > 0 || kept > 0 || skippedYoung > 0)
            _log.Information("Verify scratch sweep: deleted {Deleted}, kept {Kept}, skipped-young {SkippedYoung}",
                deleted, kept, skippedYoung);
    }

    /// <summary>True iff <paramref name="dir"/> looks like an in-flight
    /// drill that the sweep shouldn't touch. Heartbeat file present and
    /// fresh → alive. Heartbeat file missing → fall back to mtime (legacy
    /// drills, drills that crashed before writing the sentinel) with
    /// a 1-hour grace window so we never delete a dir written to less
    /// than an hour ago.</summary>
    private static bool IsScratchDirAlive(string dir)
    {
        var heartbeat = Path.Combine(dir, HeartbeatFileName);
        if (File.Exists(heartbeat))
        {
            // Heartbeat-driven path: alive iff the file was touched
            // within HeartbeatDeadCutoff of now. Sweep would never
            // delete a healthy 32h cloud drill.
            return (DateTime.UtcNow - File.GetLastWriteTimeUtc(heartbeat)) < HeartbeatDeadCutoff;
        }
        // Legacy / sentinel-missing fallback: trust mtime alone with
        // the ORIGINAL 24h grace window so we don't delete:
        //   • An upgrade-mid-drill scratch dir (pre-heartbeat code).
        //   • A drill whose synchronous sentinel write failed
        //     silently (disk full, AV quarantine racing
        //     CreateDirectory). Round-4 review caught that this
        //     branch isn't ONLY for upgrades — any drill whose
        //     sentinel can't be written hits here.
        // 24h is generous enough to absorb both cases without
        // letting orphans pile up.
        var info = new DirectoryInfo(dir);
        var fallback = DateTime.UtcNow - TimeSpan.FromHours(24);
        return info.LastWriteTimeUtc > fallback || info.CreationTimeUtc > fallback;
    }

    private static ILogger _log => AppLogger.For<BackupVerifier>();

    private readonly ConfigStore _config;
    private readonly RestoreEngine _restore;
    private readonly RevisionBrowser _revisions;
    private readonly IBackupEngine _engine;

    public BackupVerifier(ConfigStore config, RestoreEngine restore, RevisionBrowser revisions, IBackupEngine engine)
    {
        _config = config;
        _restore = restore;
        _revisions = revisions;
        _engine = engine;
    }

    /// <summary>
    /// Run a verify drill against EVERY reachable destination this
    /// backup writes to. A multi-destination backup gets one verify
    /// per destination; the per-destination outcomes are combined into
    /// a single <see cref="VerifyOutcome"/> with file results
    /// concatenated and the OverallPass flag set to false if any one
    /// destination's verify failed. Each destination is independently
    /// try/caught so a Dropbox token expiry can't stop the verify of
    /// the local destination running in the same drill.
    /// </summary>
    public Task<VerifyOutcome> VerifyAsync(Backup backup, CancellationToken ct) => VerifyAsync(backup, ct, null);

    internal async Task<VerifyOutcome> VerifyAsync(Backup backup, CancellationToken ct, TestRestoreContext? context)
    {
        if (context?.Control is not null) await context.Control.WaitWhilePausedAsync(ct);
        // Maintenance gate (Erase / Wipe / Prune). Same as backup +
        // restore — test-restore drills also touch the storage chain
        // (read-only, but restic still acquires per-storage locks
        // we don't want to fight). Returns immediately when idle.
        // Cancellation is not a failed integrity check. The durable
        // test-restore service records an interrupted attempt separately
        // and leaves the last completed comparison result unchanged.
        using var operationCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        ct = operationCts.Token;
        using var readLease = context?.MaintenanceLeaseHeld == true ? null
            : await ServiceLocator.Maintenance.AcquireReadAsync(ct, operationCts.Cancel);

        var started = context?.Journal.StartedUtc ?? DateTime.UtcNow;
        using var _syncing = AppStatus.BeginSyncing();

        // Register a synthetic "Running" RunRecord so the LogsView's
        // RUN dropdown shows the test-restore drill in flight (just
        // like backup runs surface via Orchestrator.TryGetRunningRecord).
        // The ID stays the same across the lifetime; AppendRun at end
        // re-uses it so the persisted entry IS the same row the user
        // clicked while it was in flight. The user reported: "Doing
        // a test restore shows in the Live view instead of as a
        // Running test restore run (in RUN)."
        var runRecord = new RunRecord
        {
            Id = context?.Journal.Id ?? Guid.NewGuid().ToString("N"),
            BackupId   = backup.Id,
            BackupName = backup.Name,
            Kind       = RunKind.TestRestore,
            StartedUtc = started,
            Status     = BackupRunStatus.Running,
            Summary    = "Running…",
        };
        // Run by a check run: that run is listed and holds the result, one
        // record per check (U413).
        var checkRun = context?.Journal.CheckRun == true;
        if (!checkRun) ServiceLocator.Activity.Register(runRecord);

        // Capture every stdout line the engine emits during the
        // drill so the persisted log file contains the actual
        // restic output, not just the bullet-list summary
        // (writing only the summary made the terminal pane
        // replace the live log with that summary at end-of-run —
        // the user's exact complaint). The handler is hot-path
        // safe: append to a local StringBuilder, no allocation
        // per line beyond the one Append.
        var capturedLog = new System.Text.StringBuilder();
        Action<string> tee = ln =>
        {
            try { lock (capturedLog) capturedLog.AppendLine(ln); } catch { /* logging never fails the drill */ }
        };
        _engine.LineWritten += tee;

        // Tell the Activity &amp; logs view to flip into Live mode AND
        // pre-select the in-flight Running entry on this backup so
        // the user sees the test-restore stream as it happens.
        if (!checkRun) AppNavigator.SignalLiveActivity(backup.Name);

        try
        {
            return await VerifyCoreAsync(backup, runRecord, started, capturedLog, ct, context);
        }
        finally
        {
            // Symmetrical cleanup: always unsubscribe + unregister
            // even on early-return / cancellation / unexpected throw.
            _engine.LineWritten -= tee;
            if (!checkRun) ServiceLocator.Activity.Unregister(runRecord.Id);
        }
    }

    private async Task<VerifyOutcome> VerifyCoreAsync(
        Backup backup,
        RunRecord runRecord,
        DateTime started,
        System.Text.StringBuilder capturedLog,
        CancellationToken ct, TestRestoreContext? context)
    {
        var sourcePath = backup.SourcePaths.FirstOrDefault();
        if (string.IsNullOrEmpty(sourcePath))
            return Failed(backup, started, "Backup has no source paths configured.");

        var reachableDests = ResolveVerificationTargets(backup);
        if (reachableDests.Count == 0)
            return Failed(backup, started, "No destinations are configured for this backup.");

        if (context is not null) await context.PrepareAsync(backup, reachableDests, _revisions, ct);

        // Per-destination outcomes — collected as structured items so
        // the final Summary can group successes vs failures with bullet
        // lists (replaces the previous single ` · `-joined string the
        // user reported as unreadable). Each item carries enough
        // information to render the bullet line directly.
        var allFileResults = new List<FileVerifyResult>();
        var successItems = new List<string>(); // bullet body, e.g. "«Local» — rev 6 from 2026-04-29 09:15"
        var failedItems  = new List<string>(); // bullet body, e.g. "«Dropbox» — no snapshots yet"
        var perDestErrors = new List<string>();
        int destinationsOk = 0;
        int destinationsFailed = 0;
        int latestRevisionAcrossDests = 0;
        // Captured from the FIRST successful destination so the success
        // headline can read "10 files restored, 10 byte-identical (same
        // for all destinations normally)" once instead of repeating per
        // destination — multi-destination drills sample identical file
        // sets so the counts match.
        int? successFilesPicked = null;
        int? successFilesByteIdentical = null;
        int? successFilesSizeOnly = null;
        int successFilesRecovered = 0;

        foreach (var (dest, target, unavailable) in reachableDests)
        {
            ct.ThrowIfCancellationRequested();

            try
            {
                if (unavailable is not null) throw new IOException(unavailable);
                var (perDestResults, latest, latestCreatedUtc, err) = await VerifyOneDestinationAsync(
                    backup, sourcePath, dest, target, started, ct, context);
                allFileResults.AddRange(perDestResults);
                if (err is not null)
                {
                    destinationsFailed++;
                    perDestErrors.Add($"«{dest.Name}»: {err}");
                    failedItems.Add($"«{dest.Name}»: {err}");
                    continue;
                }
                latestRevisionAcrossDests = Math.Max(latestRevisionAcrossDests, latest);
                var failedHere = perDestResults.Count(r => r.Status is
                    FileVerifyStatus.SizeMismatch or
                    FileVerifyStatus.BytesMismatch or
                    FileVerifyStatus.RestoreFailed);
                // Surface the revision's local-time date in the summary
                // so the user knows WHEN the data they restored was
                // captured. "rev 7 from 2026-04-29 14:32" reads more
                // honestly than just "rev 7" — same backup at different
                // points in time is the whole point of revisions.
                var revStamp = $"rev {latest} from {latestCreatedUtc.ToLocalTime():yyyy-MM-dd HH:mm}";
                if (failedHere == 0)
                {
                    destinationsOk++;
                    var ok = perDestResults.Count(r => r.Status == FileVerifyStatus.OK);
                    var okNoCompare = perDestResults.Count(r => r.Status == FileVerifyStatus.OkNoCompare);
                    successItems.Add($"«{dest.Name}»: {revStamp}");
                    successFilesPicked = (successFilesPicked ?? 0) + perDestResults.Count;
                    successFilesByteIdentical = (successFilesByteIdentical ?? 0) + ok;
                    successFilesSizeOnly = (successFilesSizeOnly ?? 0) + okNoCompare;
                    successFilesRecovered += perDestResults.Count(r => r.Status == FileVerifyStatus.Recovered);
                }
                else
                {
                    destinationsFailed++;
                    failedItems.Add(FailureLine(dest.Name, revStamp, perDestResults));
                }
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                // Defensive: any throw escaping VerifyOneDestinationAsync
                // (an entire async-thrown exception or somehow bypassed
                // catch upstream) is recorded against THIS destination
                // and the loop continues. Earlier this would propagate
                // and fail the whole drill, including any destinations
                // the user could have gotten OK results for — that's
                // the user's "Test restore crashed the app" report.
                _log.Error(ex, "Verify of destination {Name} threw", dest.Name);
                destinationsFailed++;
                perDestErrors.Add($"«{dest.Name}»: {ex.Message}");
                failedItems.Add($"«{dest.Name}»: {ex.Message}");
            }
        }

        // Whole-drill verdict: OK iff every destination's verify
        // passed. A backup with two destinations and one of them
        // broken is NOT a passing verify.
        var pass = destinationsFailed == 0 && destinationsOk > 0;
        var totalDests = reachableDests.Count;
        var overallSummary = BuildOverallSummary(
            totalDests, destinationsOk, destinationsFailed,
            successItems, failedItems,
            successFilesPicked ?? 0,
            successFilesByteIdentical ?? 0,
            successFilesSizeOnly ?? 0, successFilesRecovered);
        // Files that could not be compared end the check with a warning (U365).
        if (NotComparedLine(allFileResults) is { } notCompared) overallSummary += "\n" + notCompared;

        var outcome = new VerifyOutcome(
            BackupId: backup.Id,
            BackupName: backup.Name,
            StartedUtc: started,
            EndedUtc: DateTime.UtcNow,
            RevisionNumber: latestRevisionAcrossDests,
            FilesPicked: allFileResults.Count,
            FilesOk: allFileResults.Count(r => r.Status is FileVerifyStatus.OK or FileVerifyStatus.OkNoCompare or FileVerifyStatus.Recovered),
            FilesFailed: allFileResults.Count(r => r.Status is
                FileVerifyStatus.SizeMismatch or
                FileVerifyStatus.BytesMismatch or
                FileVerifyStatus.RestoreFailed),
            OverallPass: pass,
            Files: allFileResults,
            FatalError: perDestErrors.Count > 0 ? string.Join(" · ", perDestErrors) : null,
            Summary: context is null ? overallSummary : context.Journal.Options.Label + "\n" + overallSummary
                + (context.Journal.Options.EveryFile ? "" : "\nThis checks a sample, not every file in the backup."))
            { IsSample = context?.Journal.Options.EveryFile == false, IsScheduled = context?.Journal is { Scheduled: true, StartedByOwner: false },
              Unreachable = !pass && destinationsOk == 0 && perDestErrors.Count > 0 && destinationsFailed == perDestErrors.Count
                  && !allFileResults.Any(FailedFile)
                  && perDestErrors.All(e => ResticEngine.MayPassLater(e, null, null)) };
        if (outcome.Unreachable)
        {
            var names = string.Join(", ", reachableDests.Select(d => "«" + d.Item1.Name + "»").Distinct());
            var reason = EngineErrorClassifier.Classify(string.Join("\n", perDestErrors)) == EngineErrorClassifier.Verdict.Tolerable
                ? EngineErrorClassifier.ReasonForTolerable(string.Join("\n", perDestErrors)) : "the service answered with an error";
            outcome = outcome with { Summary = (context is null ? "" : context.Journal.Options.Label + "\n")
                + $"{names} could not be reached ({reason}): "
                + (allFileResults.Count == 0 ? "nothing was checked" : $"the check did not finish, and the {allFileResults.Count:N0} {(allFileResults.Count == 1 ? "file" : "files")} checked before that passed") + ". It runs again "
                + (reachableDests.All(d => Backup.DestinationNeedsNetwork(d.Item1))
                    ? "when the network changes, a day later at the latest, or right after the next backup there.\n"
                    : "right after the next backup there.\n")
                + string.Join("\n", perDestErrors) };
        }

        // Persist a RunRecord so the test restore appears in the
        // Activity & logs RUN dropdown alongside backup and restore
        // entries — the user explicitly asked: "When doing a test
        // restore or a restore operation, it should show up the
        // related logs in Activity & logs". Best-effort: a failed
        // persist must never demote a successful drill.
        string logText;
        lock (capturedLog) logText = capturedLog.ToString();
        // A check run's restore check: the check run's record and log hold
        // the result and every file checked (U413).
        if (context?.Journal.CheckRun != true)
        try { PersistTestRestoreRunRecord(backup, outcome, runRecord.Id, logText, context?.Journal.Options); }
        catch (Exception ex)
        {
            _log.Warning(ex, "Failed to persist test-restore RunRecord for {Backup}", backup.Name);
        }

        return outcome;
    }

    /// <summary>
    /// Append a test-restore RunRecord to the backup's per-name
    /// history.json so the LogsView surfaces it. Writes the verifier's
    /// rendered <see cref="VerifyOutcome.Summary"/> as the log file
    /// (it's already the human-readable bullet-list form the
    /// notification uses, which is what the user wants to see in
    /// the terminal pane).
    /// </summary>
    private void PersistTestRestoreRunRecord(Backup backup, VerifyOutcome outcome, string runId, string capturedLog, TestRestoreOptions? options)
    {
        string? logPath = null;
        try
        {
            var dir = AppPaths.LogDirForBackup(backup);
            System.IO.Directory.CreateDirectory(dir);
            logPath = LogStore.NewTranscriptPath(dir, "test-restore", outcome.StartedUtc);
            // Persist the actual streamed restic output, then a
            // human-readable summary footer. Earlier the code wrote
            // ONLY the summary, so the LogsView's terminal pane
            // replaced the live log with that summary at end-of-run
            // — the user reported: "at the end the whole log
            // disappears and is replaced by the summary".
            var sb = new System.Text.StringBuilder();
            sb.Append(capturedLog ?? "");
            if (sb.Length > 0 && sb[^1] != '\n') sb.AppendLine();
            // Every file checked (shown with Verbose), then the result, last,
            // where a reader looks for it (U233).
            sb.AppendLine("=== Every file checked ===");
            foreach (var file in outcome.Files)
                sb.AppendLine($"[{file.Status}] {file.DestinationName} / {file.SourcePath} / {file.Path} — {file.ActualBytes:N0}/{file.ExpectedBytes:N0} bytes{(file.Detail is null ? "" : ": " + file.Detail)}");
            // The files to look at, with their dates and sizes, just above the
            // result (U364).
            var problems = ProblemReport(outcome.Files).ToList();
            if (problems.Count > 0) { sb.AppendLine(); foreach (var line in problems) sb.AppendLine(line); }
            if (!string.IsNullOrWhiteSpace(outcome.Summary))
            {
                sb.AppendLine();
                sb.AppendLine("=== Summary ===");
                sb.AppendLine(outcome.Summary);
            }
            System.IO.File.WriteAllText(logPath, sb.ToString());
        }
        catch (Exception ex)
        {
            _log.Warning(ex, "Couldn't write test-restore log file for {Backup}", backup.Name);
        }

        // One that could not reach its destination checked nothing: it waits
        // for it, never a failure (U416).
        var status = outcome.OverallPass
            ? (outcome.FilesFailed == 0 && !outcome.Files.Any(r => r.NotCompared) ? Models.BackupRunStatus.Success : Models.BackupRunStatus.Warning)
            : outcome.Unreachable ? Models.BackupRunStatus.Skipped : Models.BackupRunStatus.Failed;

        var summary = outcome.Summary;

        var rec = new Models.RunRecord
        {
            // Re-use the in-flight record's Id so the persisted
            // entry is the same row in the dropdown that was
            // showing as "Running" — clicking it during the run
            // and after the run lands on the same item.
            Id         = runId,
            BackupId   = backup.Id,
            BackupName = backup.Name,
            Kind       = Models.RunKind.TestRestore,
            StartedUtc = outcome.StartedUtc,
            EndedUtc   = outcome.EndedUtc,
            Status     = status,
            Summary    = summary,
            TriggeredAutomatically = outcome.IsScheduled,
            LogPath    = logPath ?? "",
            RestoreOptions = options,
            Checks = new() { new BackupCheckResult
            {
                Depth = outcome.IsSample ? CheckDepth.RestoreSample : CheckDepth.RestoreAllFiles,
                Status = status, EndedUtc = outcome.EndedUtc, Summary = outcome.Summary,
            } },
        };
        ServiceLocator.Logs.AppendRun(rec);
    }

    /// <summary>
    /// Verify one destination of a backup. Returns the per-file results,
    /// the revision number tested, and an error message if the verify
    /// couldn't run against this destination at all (no snapshots, no
    /// non-empty files, etc.). Throws only on cancellation; every
    /// other failure is reported via the returned tuple.
    /// </summary>
    private async Task<(IReadOnlyList<FileVerifyResult> Results, int Revision, DateTime RevisionCreatedUtc, string? Error)>
        VerifyOneDestinationAsync(Backup backup, string unusedSource, Destination dest, BackupTarget target,
            DateTime started, CancellationToken ct, TestRestoreContext? context)
    {
        var all = new List<FileVerifyResult>();
        var failures = new List<string>();
        int revision = 0;
        DateTime created = default;
        foreach (var source in backup.SourcePaths.Where(p => !string.IsNullOrWhiteSpace(p)))
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var result = await VerifyOneSourceAsync(backup, source, dest, target, started, ct, context);
                all.AddRange(result.Results.Select(f => f with { SourcePath = source, DestinationName = dest.Name }));
                revision = Math.Max(revision, result.Revision);
                if (result.RevisionCreatedUtc > created) created = result.RevisionCreatedUtc;
                if (result.Error is not null) failures.Add($"{source}: {result.Error}");
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                _log.Error(ex, "Test restore of source {Source} at destination {Destination} failed", source, dest.Name);
                failures.Add($"{source}: {ex.Message}");
            }
        }
        // A folder with nothing in it has nothing to check; a backup holding
        // no file at all is said (U463).
        if (all.Count == 0 && failures.Count == 0) failures.Add("The latest snapshot contains no files to restore.");
        return (all, revision, created, failures.Count == 0 ? null : string.Join("; ", failures));
    }

    internal const string CacheTagName = "CACHEDIR.TAG";
    private const string CacheTagSignature = "Signature: 8a477f597d28d172789f06886806bc55";

    /// <summary>A folder restic's --exclude-caches leaves out: it holds a
    /// CACHEDIR.TAG starting with the standard signature.</summary>
    internal static bool IsTaggedCache(string directory)
    {
        try
        {
            // By the folder's name as written (U369).
            var tag = ResticEngine.ToLiteral(Path.Combine(directory, CacheTagName));
            if (!File.Exists(tag)) return false;
            using var stream = new FileStream(tag, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var buffer = new byte[CacheTagSignature.Length];
            var read = 0;
            int n;
            while (read < buffer.Length && (n = stream.Read(buffer, read, buffer.Length - read)) > 0) read += n;
            return read == buffer.Length && System.Text.Encoding.ASCII.GetString(buffer) == CacheTagSignature;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    internal static List<FileVerifyResult> FindMissingSnapshotFiles(Backup backup, string sourceRoot,
        IReadOnlyList<RevisionFile> snapshot, DateTime capturedUtc, CancellationToken ct)
    {
        var result = new List<FileVerifyResult>();
        if (!Directory.Exists(sourceRoot)) return result;
        if ((File.GetAttributes(sourceRoot) & FileAttributes.ReparsePoint) != 0)
            throw new IOException("Verification does not follow a linked source folder: " + sourceRoot);
        var known = snapshot.Select(f => SnapshotPaths.Slashes(f.Path)).ToHashSet(
            OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        var rules = SavingsEstimator.ParseRules(OwnStorage.Filters(backup, sourceRoot));
        // The folders the snapshot has: those above a file it holds.
        var knownFolders = new HashSet<string>(known.Comparer) { "" };
        foreach (var path in known)
            for (var at = path.LastIndexOf('/'); at > 0 && knownFolders.Add(path[..at]); at = path.LastIndexOf('/', at - 1)) { }
        var changed = new Dictionary<string, bool>(known.Comparer);
        // Whether something arrived in this folder, or in one above it up to
        // the nearest the snapshot has, after the capture: a file moved or a
        // folder renamed keeps its own dates, and only the folder it went
        // into shows the change (owner's server, 16 December 2026: files
        // moved into a new folder, and the previous Backspace.exe moved aside
        // by an update, were reported as left out of the backup).
        bool ArrivedSince(string folderRelative, string folderPath)
        {
            if (changed.TryGetValue(folderRelative, out var cached)) return cached;
            bool result;
            try
            {
                var info = new DirectoryInfo(folderPath);
                result = info.ModifiedUtc() > capturedUtc || info.CreatedUtc() > capturedUtc
                    || (!knownFolders.Contains(folderRelative) && folderRelative.Length > 0
                        && ArrivedSince(ParentOf(folderRelative), Path.GetDirectoryName(folderPath)!));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { result = true; }
            return changed[folderRelative] = result;
        }
        static string ParentOf(string relative) { var at = relative.LastIndexOf('/'); return at < 0 ? "" : relative[..at]; }
        // A folder tagged as a cache keeps only its tag file (review,
        // 30 November 2026) with App caches and temporary files ticked; or when
        // the snapshot has nothing else of it, as one made while it was ticked,
        // or before the box decided (U468): the next backup takes the rest.
        var cachesLeftOut = MarkedCaches.AreLeftOut(backup.FiltersText);
        bool OnlyTagKept(string folder)
        {
            var inside = ResticEngine.RelativeLiteral(sourceRoot, folder);
            inside = inside is "" or "." ? "" : inside + "/";
            var tag = inside + CacheTagName;
            return known.Contains(tag) && !known.Any(path => path.Length != tag.Length && path.StartsWith(inside, DownloadsRelocation.PathComparison));
        }
        var stack = new Stack<string>();
        stack.Push(sourceRoot);
        while (stack.Count > 0)
        {
            ct.ThrowIfCancellationRequested();
            var directory = stack.Pop();
            var cache = IsTaggedCache(directory) && (cachesLeftOut || OnlyTagKept(directory));
            // A folder that can't be read is left out, as restic leaves it
            // (with a warning): it must not fail the whole check.
            // Each name as written (U369): a folder named "..." is that folder.
            List<(string Path, FileAttributes Attributes)> entries;
            try { entries = ResticEngine.LiteralEntries(directory).ToList(); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { continue; }
            foreach (var (entry, attributes) in entries)
            {
                ct.ThrowIfCancellationRequested();
                if ((attributes & FileAttributes.ReparsePoint) != 0) continue;
                var relative = ResticEngine.RelativeLiteral(sourceRoot, entry);
                var isDirectory = (attributes & FileAttributes.Directory) != 0;
                if (cache && !string.Equals(Path.GetFileName(entry), CacheTagName, StringComparison.OrdinalIgnoreCase)) continue;
                if (SavingsEstimator.IsExcluded(rules, FilterTranslator.ResticPath(ResticEngine.WithoutLiteralPrefix(entry)) + (isDirectory ? "/" : ""))) continue;
                if (isDirectory) { stack.Push(entry); continue; }
                if (known.Contains(relative)) continue;
                // Left out on purpose: only in the cloud. On a Mac such a file
                // is no link (iCloud's "Optimise Mac Storage"), and failed the
                // check for good (U463).
                if (backup.ExcludeCloudFiles && CloudFileBehavior.IsCloudOnly(Platform.Unix.MacDataless.Mark(entry, attributes))) continue;
                var file = new FileInfo(entry);
                if (!file.Exists) continue;
                // Files created or edited after capture belong to the next
                // backup. Only flag an unchanged pre-existing omission.
                if (file.ModifiedUtc() > capturedUtc || file.CreatedUtc() > capturedUtc) continue;
                if (ArrivedSince(ParentOf(relative), directory)) continue;
                result.Add(new FileVerifyResult(relative, 0, 0, FileVerifyStatus.RestoreFailed,
                    "This unchanged source file is included by the current filters but absent from the snapshot. Run a fresh backup to check completeness.")
                    { SourcePath = sourceRoot, NotInBackup = true, CurrentModifiedUtc = file.ModifiedUtc(), CurrentBytes = file.Length });
            }
        }
        return result;
    }
    private async Task<(IReadOnlyList<FileVerifyResult> Results, int Revision, DateTime RevisionCreatedUtc, string? Error)>
        VerifyOneSourceAsync(
            Backup backup, string sourcePath, Destination dest, BackupTarget target,
            DateTime started, CancellationToken ct, TestRestoreContext? context)
    {
        var cell = context?.Cell(sourcePath, dest, target.StorageName);
        if (cell?.Error is not null) return (cell.Results, cell.Snapshot.Number, cell.Snapshot.CreatedUtc, cell.Error);
        if (cell?.Complete == true) return (cell.Results.Concat(cell.Missing).ToList(), cell.Snapshot.Number, cell.Snapshot.CreatedUtc, null);
        // Latest revision at this destination.
        IReadOnlyList<RevisionSummary> revs;
        try
        {
            revs = cell is not null ? new[] { cell.Snapshot }
                : await _revisions.ListRevisionsAsync(backup, sourcePath, dest, target.StorageName, ct);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            return (Array.Empty<FileVerifyResult>(), 0, default,
                $"couldn't list revisions: {ex.Message}");
        }

        if (revs.Count == 0)
            return (Array.Empty<FileVerifyResult>(), 0, default,
                "no snapshots found at this destination yet; run a backup first");

        var latest = revs.OrderByDescending(r => r.Number).First();

        IReadOnlyList<RevisionFile> files;
        try
        {
            files = cell is not null ? cell.Files : await _revisions.ListFilesAsync(
                backup, sourcePath, dest, target.StorageName, latest.Number, ct, latest.SnapshotId);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            return (Array.Empty<FileVerifyResult>(), latest.Number, latest.CreatedUtc,
                $"couldn't list files in revision {latest.Number}: {ex.Message}");
        }

        // A saved context supplies the immutable sample/full plan. The legacy
        // entry point uses every file. Modified originals are reported as
        // size-only; they never cause a selected file to be silently omitted.
        var picked = files.ToList();
        var missing = cell?.Missing ?? (context?.Journal.Options.CompareOriginals == false
            ? new List<FileVerifyResult>()
            : await Task.Run(() => FindMissingSnapshotFiles(backup, sourcePath, files, latest.CreatedUtc, ct), ct));
        if (picked.Count == 0)
            return (missing, latest.Number, latest.CreatedUtc,
                missing.Count > 0 ? "Expected source files are absent from this snapshot." : null);
        // Per-destination temp dir — including the destination id so
        // a multi-destination drill doesn't have all dests writing
        // into the same folder (which would clobber each other's
        // restored files and corrupt the per-file verify).
        // Millisecond suffix so a user clicking Test Restore twice
        // in the same second on the same backup doesn't collide
        // (each click gets its own dir; the second drill won't
        // clobber the first's in-flight files).
        var verifyRoot = Path.Combine(
            VerifyRoot,
            $"{backup.Id}-{started:yyyyMMddHHmmssfff}-{ShortId(dest.Id)}-{Guid.NewGuid():N}");
        Directory.CreateDirectory(verifyRoot);
        using var scratchOwner = new FileStream(Path.Combine(verifyRoot, ".owner.lock"),
            FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);
        // Write the heartbeat sentinel SYNCHRONOUSLY before launching
        // the background refresh task. If the synchronous write
        // throws (disk full, AV quarantine, ACL race) we ALSO touch
        // the dir's mtime so the sweep's legacy fallback path still
        // sees a fresh signal, but the refresh task can't get into a
        // "no sentinel ever written" state. Round-4 review caught
        // that an async-first heartbeat lets the legacy 24h fallback
        // fire for healthy current drills whose sentinel write was
        // delayed past the kill point.
        try { File.WriteAllText(Path.Combine(verifyRoot, HeartbeatFileName), DateTime.UtcNow.ToString("o")); }
        catch (Exception ex)
        {
            _log.Debug(ex, "Initial heartbeat-sentinel write threw for {Path}", verifyRoot);
            // Fallback: touch the dir's mtime so the sweep's
            // legacy-fallback path (which trusts mtime when no
            // sentinel is found) sees a fresh signal even if the
            // sentinel itself couldn't be written.
            try { Directory.SetLastWriteTimeUtc(verifyRoot, DateTime.UtcNow); }
            catch { /* best-effort */ }
        }
        // Start the background task that refreshes the sentinel's
        // mtime every HeartbeatInterval. Observes the cell's CTS so
        // it stops on user-cancel or end-of-drill via the linked
        // cts disposed in finally below.
        using var heartbeatCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var heartbeatTask = StartHeartbeatAsync(verifyRoot, heartbeatCts.Token);
        try
        {
            // Initial restore + verify of the pre-filtered pick.
            List<FileVerifyResult> fileResults;
            try
            {
                fileResults = await RunRestoreAndVerifyAsync(
                    picked, backup, sourcePath, dest, target.StorageName,
                    latest.Number, verifyRoot, ct, latest.SnapshotId, context, cell);
            }
            catch (DestinationLostException ex) { return (ex.Checked, latest.Number, latest.CreatedUtc, ex.Message); }

            if (cell is not null) context!.Checkpoint(cell, fileResults, complete: true);
            fileResults.AddRange(missing);
            return ((IReadOnlyList<FileVerifyResult>)fileResults, latest.Number, latest.CreatedUtc, null);
        }
        finally
        {
            // Stop the heartbeat task BEFORE the dir is deleted so the
            // task's next touch can't race with Directory.Delete and
            // leave a dangling .lock file in a half-deleted dir.
            try { heartbeatCts.Cancel(); } catch { }
            try { await heartbeatTask.ConfigureAwait(false); }
            catch (OperationCanceledException) { /* expected */ }
            catch (Exception ex) { _log.Debug(ex, "Heartbeat task teardown threw"); }
            scratchOwner.Dispose();
            try
            {
                if (ServiceLocator.Maintenance.IsBlocked)
                    throw new IOException("The backup engine has not confirmed that it stopped. Restart Backspace before removing these files.");
                await Task.Run(() => ResticEngine.DeleteRestoreStaging(verifyRoot)).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _log.Warning(ex, "Cleanup of verify temp dir failed");
                throw new IOException($"The restore check stopped, but temporary copies could not be removed at {verifyRoot}. {ex.Message}", ex);
            }
        }
    }

    /// <summary>
    /// Spawn a background task that writes <see cref="HeartbeatFileName"/>
    /// inside <paramref name="dir"/> and touches its mtime every
    /// <see cref="HeartbeatInterval"/>. Exits cleanly when the token
    /// fires (either user-cancel or the drill's finally-block cancel).
    /// Write failures are logged at Debug; the drill itself continues
    /// even if the heartbeat can't be kept fresh (the worst case is a
    /// future sweep deletes the dir mid-drill, which is precisely the
    /// behaviour we had before this code was added).
    /// </summary>
    private static Task StartHeartbeatAsync(string dir, CancellationToken ct)
    {
        return Task.Run(async () =>
        {
            var path = Path.Combine(dir, HeartbeatFileName);
            // Initial write happens synchronously at the caller
            // (RunOnePerDestAsync) so the sweep can always find the
            // sentinel for healthy current drills. This task only
            // REFRESHES the mtime.
            while (!ct.IsCancellationRequested)
            {
                try { await Task.Delay(HeartbeatInterval, ct).ConfigureAwait(false); }
                catch (OperationCanceledException) { break; }
                try { File.SetLastWriteTimeUtc(path, DateTime.UtcNow); }
                catch (FileNotFoundException) { RecreateHeartbeat(dir, path); }
                catch (DirectoryNotFoundException)
                {
                    // Round-6 review caught: the sweep-deletes-the-
                    // scratch-dir race throws DirectoryNotFoundException
                    // (the dir itself is missing), not
                    // FileNotFoundException. The old code only handled
                    // file-missing and silently fell through to the
                    // generic Exception catch — heartbeat recreate
                    // never fired for the case the comment described.
                    try { Directory.CreateDirectory(dir); }
                    catch (Exception ex) { _log.Debug(ex, "Heartbeat dir re-create threw — will retry next interval"); }
                    RecreateHeartbeat(dir, path);
                }
                catch (Exception ex) { _log.Debug(ex, "Heartbeat touch threw for {Path}", path); }
            }
        }, ct);
    }

    /// <summary>
    /// One restore-and-verify round: ask the engine to restore the
    /// chosen <paramref name="files"/> into <paramref name="verifyRoot"/>,
    /// then per-file verify the bytes. Shared by the initial pick and
    /// every subsequent replacement round so the restore-request shape
    /// can't drift between call sites.
    /// </summary>
    private async Task<List<FileVerifyResult>> RunRestoreAndVerifyAsync(
        IReadOnlyList<RevisionFile> files,
        Backup backup, string sourcePath, Destination dest, string storageName,
        int revision, string verifyRoot, CancellationToken ct, string? snapshotId,
        TestRestoreContext? context, TestRestoreCell? cell)
    {
        var results = cell?.Results.ToList() ?? new List<FileVerifyResult>();
        var done = results.Select(r => r.Path).ToHashSet(StringComparer.Ordinal);
        // Bound scratch-space growth for large backups. Each batch is fully
        // restored and byte-compared before its output is removed.
        // Entries the backup holds as a device or a pipe have nothing to
        // restore: each is judged by itself, never restored (U368).
        foreach (var special in files.Where(f => f.Special is not null && !done.Contains(f.Path)))
            results.Add(SavedWithoutContents(special, sourcePath) with { SourcePath = sourcePath, DestinationName = dest.Name });
        var compareOriginals = context?.Journal.Options.CompareOriginals ?? true;
        // A batch is compared while the next one is recovered (U373): restic
        // opening the storage and downloading no longer waits for the
        // comparison, nor the comparison for them. Only one restic run and one
        // comparison are under way at a time; their files are distinct.
        Task? comparing = null;
        try
        {
            var batchBytes = BatchBytesFor(FreeBytes(verifyRoot));
            var again = false;
            foreach (var round in NameRounds(files.Where(f => f.Special is null && !done.Contains(f.Path))))
            foreach (var batch in VerificationBatches(round, batchBytes))
            {
                ct.ThrowIfCancellationRequested();
                // The next round's files take the same places as the one's
                // before it, which are compared and removed first.
                if (again && ReferenceEquals(batch.FirstOrDefault(), round[0]) && comparing is not null)
                {
                    var earlier = comparing; comparing = null; await earlier;
                    if (context?.Control is { } held) await Task.Run(held.ReleaseVerifiedBatch).ConfigureAwait(false);
                }
                again = true;
                if (context?.Control is not null)
                {
                    context.Control.ContinueNextBatch();
                    await context.Control.WaitWhilePausedAsync(ct);
                }
                context?.Phase($"{dest.Name} · recovering {batch.Length:N0} files from {sourcePath}");
                if (context is not null)
                {
                    // Restore staging and publication can briefly hold two copies.
                    var required = checked(batch.Sum(f => Math.Max(0, f.SizeBytes)) * 2 + 64L * 1024 * 1024);
                    if (FreeBytes(verifyRoot) < required)
                        throw new IOException($"Not enough temporary space to test this batch. It needs about {required / 1048576d:N0} MiB free. Free some space, then run the restore check again.");
                }
                var request = new RestoreRequest
                {
                    Control = context?.Control,
                    ProgressObserver = context is null ? null : p => context.BatchProgress(p.BytesRestored, p.ProgressBytes, p.BytesDownloaded, p.DownloadTotal),
                    MaintenanceLeaseHeld = true,
                    ShowInRegistry = false,
                    // Temporary copies, read then deleted: never their saved permissions (U219).
                    FolderPermissions = true,
                    Backup = backup, SourcePath = sourcePath, Destination = dest,
                    StorageName = storageName, Revision = revision, SnapshotId = snapshotId,
                    Files = batch.Select(f => f.Path).ToList(), TargetPath = verifyRoot,
                    Overwrite = true, PreserveStructure = true,
                    Threads = Math.Max(1, backup.Threads == 0 ? 4 : backup.Threads),
                };
                var clock = System.Diagnostics.Stopwatch.StartNew();
                var outcome = await _restore.RunAsync(request, ct);
                // The destination went out of reach (a laptop leaving its
                // Wi-Fi): tried again, then the check waits for it. Its files
                // are not files that could not be recovered (U463).
                for (var attempt = 0; LostTheDestination(outcome); attempt++)
                {
                    ct.ThrowIfCancellationRequested();
                    if (attempt >= ResticEngine.BriefErrorRetryDelays.Length || !Backup.DestinationNeedsNetwork(dest) || ResticEngine.NetworkGone(dest))
                    {
                        if (comparing is not null) { var before = comparing; comparing = null; await before; }
                        throw new DestinationLostException(string.Join("\n", new[] { outcome.ErrorMessage, outcome.Diagnostics }.Where(t => !string.IsNullOrWhiteSpace(t))), results);
                    }
                    var wait = ResticEngine.BriefErrorRetryDelays[attempt];
                    context?.Phase($"Could not reach {dest.Name}; trying again in {HumanFormat.Duration(wait)} ({attempt + 1} of {ResticEngine.BriefErrorRetryDelays.Length})");
                    await Task.Delay(wait, ct);
                    outcome = await _restore.RunAsync(request, ct);
                }
                var recovered = clock.Elapsed;
                ct.ThrowIfCancellationRequested();
                context?.Control?.ContinueNextBatch();
                // The batch before this one: compared, checkpointed. Its copies
                // are removed, and no restic run publishes now (U373).
                if (comparing is not null) { var previous = comparing; comparing = null; await previous; }
                if (context?.Control is { } control) await Task.Run(control.ReleaseVerifiedBatch).ConfigureAwait(false);
                context?.BatchStarting();
                comparing = Task.Run(() => CompareBatchAsync(batch, outcome, recovered, clock));
            }
            if (comparing is not null)
            {
                context?.Phase(compareOriginals
                    ? $"{dest.Name} · comparing recovered files with eligible originals"
                    : $"{dest.Name} · checking recovered files");
                var last = comparing; comparing = null; await last;
                if (context?.Control is { } control) await Task.Run(control.ReleaseVerifiedBatch).ConfigureAwait(false);
            }
        }
        finally
        {
            // A restic run that failed or was stopped: the comparison under
            // way ends before the scratch folder is removed.
            if (comparing is not null)
                try { await comparing.ConfigureAwait(false); }
                catch (Exception ex) { _log.Debug(ex, "A batch's comparison ended with the check"); }
        }
        return results;

        async Task CompareBatchAsync(RevisionFile[] batch, RestoreOutcome outcome, TimeSpan recovered, System.Diagnostics.Stopwatch clock)
        {
            var compareClock = System.Diagnostics.Stopwatch.StartNew();
            // Several files at once: a batch of small files waited on one
            // file's reads at a time (U373). Results keep the batch's order.
            var checkedFiles = new FileVerifyResult[batch.Length];
            // Each folder is looked at once for links, not once per file in it (U438).
            var folders = new System.Collections.Concurrent.ConcurrentDictionary<string, byte>(StringComparer.Ordinal);
            await Parallel.ForEachAsync(Enumerable.Range(0, batch.Length),
                new ParallelOptions { MaxDegreeOfParallelism = CompareParallelism, CancellationToken = ct }, async (i, token) =>
                {
                    if (context?.Control is not null) await context.Control.WaitWhilePausedAsync(token);
                    var file = batch[i];
                    checkedFiles[i] = VerifyOneFile(file, sourcePath, verifyRoot, outcome, token, compareOriginals, folders);
                    try { File.Delete(SafeVerificationPath(verifyRoot, file.Path, folders)); }
                    catch (Exception ex) { _log.Debug(ex, "Could not remove verified scratch file"); }
                }).ConfigureAwait(false);
            results.AddRange(checkedFiles);
            if (outcome.TerminalStatus == RestoreTerminalStatus.Cancelled)
                throw new OperationCanceledException("Restore check stopped.", ct);
            if (outcome.TerminalStatus is RestoreTerminalStatus.Error or RestoreTerminalStatus.Warning)
                results.Add(new FileVerifyResult(OperationRow, 0, 0, FileVerifyStatus.RestoreFailed,
                    outcome.ErrorMessage ?? $"The restore engine returned {outcome.TerminalStatus}."));
            if (cell is not null) context!.Checkpoint(cell, results);
            // Where a batch's time goes, in the check's log (U373).
            try
            {
                _engine.RaiseLineWritten(FormattableString.Invariant(
                    $"[backspace] restore check batch: {batch.Length:N0} files, {batch.Sum(f => Math.Max(0, f.SizeBytes)) / 1048576d:N1} MiB · recovered in {recovered.TotalSeconds:N1} s · compared in {compareClock.Elapsed.TotalSeconds:N1} s"));
            }
            catch (Exception ex) { _log.Debug(ex, "Batch timing line failed"); }
        }
    }

    private static bool LostTheDestination(RestoreOutcome outcome) =>
        outcome.TerminalStatus is RestoreTerminalStatus.Error or RestoreTerminalStatus.Warning 
        // The engine's own words are in the diagnostics; the message is for a person.
        && string.Join("\n", outcome.ErrorMessage, outcome.Diagnostics) is { Length: > 1 } error && ResticEngine.MayPassLater(error, null, null)
        // Damaged data said among them is the check's result, whatever the network did.
        && !EngineErrorClassifier.SaysDamaged(error);

    /// <summary>The destination went out of reach part-way through a restore check.</summary>
    private sealed class DestinationLostException(string message, List<FileVerifyResult> checkedBefore) : IOException(message)
    {
        public IReadOnlyList<FileVerifyResult> Checked { get; } = checkedBefore;
    }

    /// <summary>Files compared at once within a batch (U373).</summary>
    internal static int CompareParallelism => Math.Clamp(Environment.ProcessorCount, 1, 4);

    internal static long FreeBytes(string folder)
    {
        // Of the folder itself: on macOS and Linux the home folder is often on
        // another partition than / (U438; Windows reads its drive from it).
        try { return new DriveInfo(Path.GetFullPath(folder)).AvailableFreeSpace; }
        catch (Exception ex) when (ex is IOException or ArgumentException or UnauthorizedAccessException) { return MaxBatchBytes * 8; }
    }

    /// <summary>Files per restic restore. Each restore opens the storage again
    /// (about 45 s on the owner's Google Drive; 8 to 18 s on OneDrive for a
    /// small repository, U373), so 128 per call made a 5,209-file sample take
    /// about 35 minutes (U183), and 1,024 per call kept an 80,000-file check
    /// on OneDrive restarting restic every minute (U373). The patterns go in
    /// an include file, so a longer list costs no command-line length, and
    /// Backspace's restic looks each one up rather than comparing every item
    /// with it (patch 0011), so a longer list costs nothing of its own. The
    /// Windows Server check of 16 December 2026 spent 44 of its 64 minutes in
    /// 22 batches of 4,096 small files, about two minutes each, mostly
    /// restic starting and walking the revision again (U408): the batch's
    /// bytes (at most 1 GiB) now end most batches. A test sets a smaller
    /// number to see batches overlap with fewer files.</summary>
    internal static int MaxFilesPerBatch = 16384;

    /// <summary>The most a batch recovers at once (U373; was 256 MiB, then
    /// 1 GiB). Each restic run of the server's check spent about 20 s
    /// starting before downloading its 1 GiB (U408), 27 runs for 22 GB of
    /// large files; with room for them, batches of 4 GiB start a quarter as
    /// many. Less free space still means smaller batches.</summary>
    internal const long MaxBatchBytes = 4L << 30;

    /// <summary>A batch's bytes for this much free space: a batch can hold two
    /// copies while it is published, beside the batch being compared.</summary>
    internal static long BatchBytesFor(long freeBytes)
        => Math.Clamp((freeBytes - 64L * 1024 * 1024) / 6, 64L * 1024 * 1024, MaxBatchBytes);

    /// <summary>The row a batch adds when its restore reported a problem;
    /// not a file.</summary>
    internal const string OperationRow = "(restore operation)";

    /// <summary>A destination's line in a failed restore check. Files are
    /// counted, not <see cref="OperationRow"/> rows: counted as files, 4 files
    /// not restored read "8 files" (owner's local_c, 27 November 2026).</summary>
    internal static string FailureLine(string destination, string revStamp, IReadOnlyCollection<FileVerifyResult> results)
    {
        var line = FailureHeadline(destination, revStamp, results);
        // The first files, with their dates and sizes, so the result alone
        // says whether it matters (U364); the log lists them all.
        var failed = results.Where(FailedFile).ToList();
        foreach (var r in failed.Take(3)) line += "\n  • " + string.Join("\n    ", DescribeFile(r).Select(l => l.Trim()));
        if (failed.Count > 3) line += $"\n  • and {failed.Count - 3:N0} more, listed at the end of the log.";
        return line;
    }

    private static string FailureHeadline(string destination, string revStamp, IReadOnlyCollection<FileVerifyResult> results)
    {
        bool Failed(FileVerifyResult r) => r.Status is FileVerifyStatus.SizeMismatch or FileVerifyStatus.BytesMismatch or FileVerifyStatus.RestoreFailed;
        var files = results.Where(r => r.Path != OperationRow).ToList();
        var differences = files.Count(r => r.Status == FileVerifyStatus.BytesMismatch);
        var notRecovered = files.Count(Failed) - differences;
        var problem = results.FirstOrDefault(r => r.Path == OperationRow && r.Status == FileVerifyStatus.RestoreFailed);
        if (notRecovered == 0 && differences == 0)
            return $"«{destination}»: {revStamp} · Every file was recovered, but the restore reported a problem: {problem?.Detail}";
        if (notRecovered == 0)
            return $"«{destination}»: {revStamp} · Files recovered successfully, but {differences} {(differences == 1 ? "differs from today's original" : "differ from today's originals")}. This does not establish which copy changed."
                + (problem is null ? "" : $" The restore also reported a problem: {problem.Detail}");
        return $"«{destination}»: {revStamp} · {notRecovered} {(notRecovered == 1 ? "file" : "files")} could not be recovered correctly. {differences} additional {(differences == 1 ? "file differs" : "files differ")} from today's originals.";
    }

    /// <summary>A file that failed a restore check (not recovered, wrong size,
    /// or different from today's original).</summary>
    internal static bool FailedFile(FileVerifyResult r) => r.Path != OperationRow
        && r.Status is FileVerifyStatus.SizeMismatch or FileVerifyStatus.BytesMismatch or FileVerifyStatus.RestoreFailed;

    /// <summary>One file of a restore check, for a person deciding whether it
    /// matters (U364): where it is, the backup's date and size, today's, the
    /// recovered copy's size, and why.</summary>
    internal static string[] DescribeFile(FileVerifyResult r)
    {
        static string When(DateTime? utc) => utc is { } d ? d.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture) : "unknown date";
        var where = string.Join(" / ", new[] { r.DestinationName, r.SourcePath }.Where(s => !string.IsNullOrEmpty(s)));
        var today = r.CurrentBytes is { } bytes ? $"{When(r.CurrentModifiedUtc)}, {bytes:N0} bytes" : "not there";
        var newer = r.CurrentModifiedUtc is { } now && r.BackupModifiedUtc is { } then && now > then ? " (changed since the backup)" : "";
        if (r.NotInBackup)
            return
            [
                r.Path + (where.Length == 0 ? "" : $"   [{where}]"),
                $"    In the backup: not there · Today's original: {today}",
                $"    Why: {r.Detail ?? r.Status.ToString()}",
            ];
        return
        [
            r.Path + (where.Length == 0 ? "" : $"   [{where}]"),
            $"    In the backup: {When(r.BackupModifiedUtc)}, {r.ExpectedBytes:N0} bytes · Recovered: {r.ActualBytes:N0} bytes · Today's original: {today}{newer}",
            $"    Why: {r.Detail ?? r.Status.ToString()}",
        ];
    }

    /// <summary>The files a person should look at after a restore check, last
    /// in its log (U364, U365): those that failed, then those that could not
    /// be compared with today's originals (not failures), with their dates and
    /// sizes. Each line carries the prefix that colours it.</summary>
    internal static IEnumerable<string> ProblemReport(IEnumerable<FileVerifyResult> files)
    {
        var all = files.ToList();
        var failed = all.Where(FailedFile).ToList();
        var notCompared = all.Where(r => r.NotCompared).ToList();
        if (failed.Count > 0)
        {
            yield return $"[error] === {failed.Count:N0} {(failed.Count == 1 ? "file" : "files")} failed the check ===";
            foreach (var r in failed) foreach (var line in DescribeFile(r)) yield return "[error] " + line;
        }
        var operation = all.Where(r => r.Path == OperationRow && r.Status == FileVerifyStatus.RestoreFailed).ToList();
        foreach (var r in operation) yield return "[error] The restore reported a problem: " + r.Detail;
        if (notCompared.Count > 0)
        {
            yield return $"[skip] === {notCompared.Count:N0} {(notCompared.Count == 1 ? "file was" : "files were")} not compared with today's originals (not failures: recovered with the size the backup recorded) ===";
            foreach (var r in notCompared) foreach (var line in DescribeFile(r)) yield return "[skip] " + line;
        }
    }

    /// <summary>The line a restore check's result adds when files could not
    /// be compared (U365).</summary>
    internal static string? NotComparedLine(IReadOnlyCollection<FileVerifyResult> files)
    {
        var n = files.Count(r => r.NotCompared);
        return n == 0 ? null
            : $"{n:N0} {(n == 1 ? "file was" : "files were")} not compared with today's originals: changed since the backup, gone, or kept from being read by another program. "
              + "Recovered with the size the backup recorded, so not failures; the log lists them with their dates and sizes.";
    }

    /// <summary>The files in rounds in which no two names differ only in upper
    /// and lower case: this system would recover them as one file (a snapshot
    /// from Linux, a Mac or a case-sensitive Windows folder), and the check
    /// would find neither whole (U463). One round, nearly always.</summary>
    internal static IReadOnlyList<IReadOnlyList<RevisionFile>> NameRounds(IEnumerable<RevisionFile> files)
    {
        var rounds = new List<List<RevisionFile>>();
        var seen = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var file in files)
        {
            ref var round = ref System.Runtime.InteropServices.CollectionsMarshal.GetValueRefOrAddDefault(seen, ResticEngine.Folded(SnapshotPaths.Slashes(file.Path)), out _);
            if (rounds.Count == round) rounds.Add([]);
            rounds[round++].Add(file);
        }
        return rounds;
    }

    internal static IEnumerable<RevisionFile[]> VerificationBatches(IEnumerable<RevisionFile> files, long limit = MaxBatchBytes)
    {
        var batch = new List<RevisionFile>(); long bytes = 0;
        foreach (var file in files)
        {
            if (batch.Count > 0 && (batch.Count >= MaxFilesPerBatch || file.SizeBytes > limit - bytes))
            { yield return batch.ToArray(); batch.Clear(); bytes = 0; }
            batch.Add(file); bytes = checked(bytes + Math.Max(0, file.SizeBytes));
        }
        if (batch.Count > 0) yield return batch.ToArray();
    }
    /// <summary>Recreate the heartbeat sentinel file (used by both
    /// the file-missing and dir-missing recovery paths). Best-effort;
    /// failure is logged at Debug and the next refresh tick will
    /// try again.</summary>
    private static void RecreateHeartbeat(string dir, string path)
    {
        try { File.WriteAllText(path, DateTime.UtcNow.ToString("o")); }
        catch (Exception ex) { _log.Debug(ex, "Heartbeat re-create threw for {Path} — will retry next interval", path); }
    }

    private static string ShortId(string? id) =>
        string.IsNullOrEmpty(id) ? "x" : id.Substring(0, Math.Min(8, id.Length));

    /// <summary>Reachable destinations for verify — every target whose
    /// volume is mounted (local-like) or unconditionally reachable
    /// (cloud / S3). Returns the destinations in target-list order.</summary>
    private List<(Destination Destination, BackupTarget Target, string? Unavailable)> ResolveVerificationTargets(Backup backup)
    {
        var list = new List<(Destination, BackupTarget, string?)>();
        foreach (var t in backup.Targets)
        {
            var d = _config.Current.Destinations.FirstOrDefault(x => x.Id == t.DestinationId);
            if (d is null)
            {
                list.Add((new Destination { Id = t.DestinationId, Name = t.DestinationId }, t,
                    "This configured destination no longer exists. Verification could not run."));
                continue;
            }
            string? unavailable = null;
            if (d.IsLocalLike)
            {
                var v = VolumeDetector.Check(d.ExpectedDriveLetter, d.ExpectedVolumeLabel);
                if (v.Verdict != VolumeDetector.Verdict.Mounted)
                    unavailable = "The destination drive is not connected. Verification could not run.";
            }
            list.Add((d, t, unavailable));
        }
        return list;
    }

    /// <summary>
    /// Persist the outcome of a verify run onto the Backup record so the
    /// Dashboard can show "Verified 12 days ago — OK" without re-running
    /// the drill. Called by the VM after VerifyAsync returns.
    /// </summary>
    public void PersistOutcome(VerifyOutcome outcome)
    {
        _config.Update(cfg =>
        {
            var b = cfg.Backups.FirstOrDefault(x => x.Id == outcome.BackupId);
            if (b is null) return;
            b.LastVerifyUtc = outcome.EndedUtc;
            b.LastVerifyPass = outcome.OverallPass;
            b.LastVerifySummary = outcome.Summary;
            b.LastVerifyWasSample = outcome.IsSample;
        });
    }

    // ---- internals ----------------------------------------------------

    /// <summary>
    /// Normalise restic-parsed timestamps (which come back as Kind=Local
    /// or Kind=Unspecified after <c>DateTime.TryParse</c>) so we can
    /// compare them against <c>FileInfo.LastWriteTimeUtc</c> without a
    /// timezone-offset false positive flagging every file as "modified
    /// after snapshot".
    /// </summary>
    private static DateTime AsUtc(DateTime d) => d.Kind switch
    {
        DateTimeKind.Utc => d,
        DateTimeKind.Local => d.ToUniversalTime(),
        _ => DateTime.SpecifyKind(d, DateTimeKind.Local).ToUniversalTime(),
    };

    internal static FileVerifyResult VerifyOneFile(
        RevisionFile snapshot, string sourceRoot, string restoreRoot,
        RestoreOutcome restoreOutcome, CancellationToken ct = default, bool compareOriginals = true,
        System.Collections.Concurrent.ConcurrentDictionary<string, byte>? folders = null)
    {
        FileVerifyResult result;
        try { result = VerifyOneFileCore(snapshot, sourceRoot, restoreRoot, restoreOutcome, ct, compareOriginals, folders); }
        catch (Exception ex) when (compareOriginals && ex is IOException or UnauthorizedAccessException
            && RecoveredWithExpectedSize(snapshot, restoreRoot))
        {
            // Reading today's original failed some other way: one file that
            // can't be compared never fails the whole check (U363).
            result = new FileVerifyResult(snapshot.Path, snapshot.SizeBytes, snapshot.SizeBytes, FileVerifyStatus.OkNoCompare,
                "Today's original could not be read, so it was not compared: " + ex.Message) { NotCompared = true };
        }
        // What a reader needs to judge a file at a glance (U364): the date and
        // size the backup recorded, and today's original's.
        DateTime? currentDate = null; long? currentBytes = null;
        try
        {
            var original = SafeVerificationPath(sourceRoot, snapshot.Path, folders);
            if (File.Exists(original)) { var fi = new FileInfo(original); currentDate = fi.ModifiedUtc(); currentBytes = fi.Length; }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException) { }
        return result with { BackupModifiedUtc = AsUtc(snapshot.ModifiedUtc), CurrentModifiedUtc = currentDate, CurrentBytes = currentBytes };
    }

    private static bool RecoveredWithExpectedSize(RevisionFile snapshot, string restoreRoot)
    {
        try { var restored = new FileInfo(SafeVerificationPath(restoreRoot, snapshot.Path)); return restored.Exists && restored.Length == snapshot.SizeBytes; }
        catch (Exception) { return false; }
    }

    private static FileVerifyResult VerifyOneFileCore(
        RevisionFile snapshot, string sourceRoot, string restoreRoot,
        RestoreOutcome restoreOutcome, CancellationToken ct = default, bool compareOriginals = true,
        System.Collections.Concurrent.ConcurrentDictionary<string, byte>? folders = null)
    {
        ct.ThrowIfCancellationRequested();
        var rel = snapshot.Path;
        var restoredPath = SafeVerificationPath(restoreRoot, rel, folders);
        if (File.Exists(restoredPath) && (File.GetAttributes(restoredPath) & FileAttributes.ReparsePoint) != 0)
            return new FileVerifyResult(snapshot.Path, snapshot.SizeBytes, 0, FileVerifyStatus.OkNoCompare,
                "This is a symbolic link. Its target was not followed or byte-compared.");

        // 2026-06-12 refactor: the per-file outcome map is gone.
        // File.Exists is the ground truth — same check restic uses
        // internally to know whether a file landed. Failure detail
        // surfaces from the overall ErrorMessage.
        if (!File.Exists(restoredPath))
        {
            return new FileVerifyResult(
                Path: snapshot.Path,
                ExpectedBytes: snapshot.SizeBytes,
                ActualBytes: 0,
                Status: FileVerifyStatus.RestoreFailed,
                Detail: restoreOutcome.ErrorMessage ?? "File missing after restore.");
        }

        var restoredFi = new FileInfo(restoredPath);
        if (restoredFi.Length != snapshot.SizeBytes)
        {
            return new FileVerifyResult(
                Path: snapshot.Path,
                ExpectedBytes: snapshot.SizeBytes,
                ActualBytes: restoredFi.Length,
                Status: FileVerifyStatus.SizeMismatch,
                Detail: $"Snapshot recorded {snapshot.SizeBytes:N0} bytes, restored file is {restoredFi.Length:N0} bytes.");
        }

        if (!compareOriginals)
            return new FileVerifyResult(snapshot.Path, snapshot.SizeBytes, restoredFi.Length, FileVerifyStatus.Recovered,
                "File recovered with the expected size. Comparison with today's original was not requested.");

        // Byte-compare against current source only when explicitly requested.
        var sourcePath = SafeVerificationPath(sourceRoot, rel, folders);
        // Reading it would download it.
        if (Platform.Unix.MacDataless.IsDataless(sourcePath))
            return new FileVerifyResult(snapshot.Path, snapshot.SizeBytes, restoredFi.Length, FileVerifyStatus.OkNoCompare,
                "Today's original is only in the cloud, so it was not compared.") { NotCompared = true };
        if (File.Exists(sourcePath) && (File.GetAttributes(sourcePath) & FileAttributes.ReparsePoint) != 0)
            return new FileVerifyResult(snapshot.Path, snapshot.SizeBytes, restoredFi.Length, FileVerifyStatus.OkNoCompare,
                "The current source is a symbolic link; its target was not followed or byte-compared.");
        if (!File.Exists(sourcePath))
        {
            return new FileVerifyResult(
                snapshot.Path, snapshot.SizeBytes, restoredFi.Length,
                FileVerifyStatus.OkNoCompare,
                "Today's original no longer exists, so it was not compared. The recovered copy has the size the backup recorded.") { NotCompared = true };
        }

        var srcFi = new FileInfo(sourcePath);
        // Compare the per-file date, not the snapshot creation time.
        // A different date in either direction makes today's original
        // unsuitable for comparison. Equal dates still are only a heuristic.
        var snapMtimeUtc = AsUtc(snapshot.ModifiedUtc);
        if (srcFi.ModifiedUtc() != snapMtimeUtc)
        {
            // The legacy unchanged-file sampler can replace this slot;
            // full and durable samples retain the skipped-comparison result.
            return new FileVerifyResult(
                snapshot.Path, snapshot.SizeBytes, restoredFi.Length,
                FileVerifyStatus.OkNoCompare,
                "Today's original has a different date from the backup's (it changed since), so it was not compared.")
            { NotCompared = true };
        }

        if (srcFi.Length != restoredFi.Length)
        {
            return new FileVerifyResult(
                snapshot.Path, snapshot.SizeBytes, restoredFi.Length,
                FileVerifyStatus.OkNoCompare,
                "Today's original has a different size from the backup's, so it was not compared.") { NotCompared = true };
        }

        var previousWrite = srcFi.ModifiedUtc();
        var previousLength = srcFi.Length;
        bool matches;
        try { matches = BytesEqual(sourcePath, restoredPath, ct); }
        catch (IOException ex) when (IsInUse(ex))
        {
            // Another program has today's original open and lets nobody read
            // it (U363). The backup read it from a snapshot; the recovered copy
            // has the size the backup recorded. Not a failure of the backup.
            return new FileVerifyResult(snapshot.Path, snapshot.SizeBytes, restoredFi.Length, FileVerifyStatus.OkNoCompare,
                "Today's original is open in another program that lets no other program read it, so it was not compared. The recovered copy has the size the backup recorded.") { NotCompared = true };
        }
        catch (UnauthorizedAccessException)
        {
            return new FileVerifyResult(snapshot.Path, snapshot.SizeBytes, restoredFi.Length, FileVerifyStatus.OkNoCompare,
                "Today's original can't be read with this account's permissions, so it was not compared. The recovered copy has the size the backup recorded.") { NotCompared = true };
        }
        srcFi.Refresh();
        if (srcFi.ModifiedUtc() != previousWrite || srcFi.Length != previousLength)
            return new FileVerifyResult(snapshot.Path, snapshot.SizeBytes, restoredFi.Length, FileVerifyStatus.OkNoCompare,
                "Today's original changed while it was being compared, so the comparison tells nothing.") { NotCompared = true };
        if (!matches && IsSqliteSharedMemory(sourcePath))
            return new FileVerifyResult(snapshot.Path, snapshot.SizeBytes, restoredFi.Length, FileVerifyStatus.OkNoCompare,
                "SQLite's shared-memory index (-shm), which SQLite changes in memory without changing the file's date, and rebuilds from its database: it changed since the backup, so it was not compared.") { NotCompared = true };
        return matches
            ? new FileVerifyResult(
                snapshot.Path, snapshot.SizeBytes, restoredFi.Length,
                FileVerifyStatus.OK, null)
            : new FileVerifyResult(
                snapshot.Path, snapshot.SizeBytes, restoredFi.Length,
                FileVerifyStatus.BytesMismatch,
                "Recovered contents differ from today's original. The comparison failed; this alone does not show which copy changed.");
    }

    /// <summary>A SQLite database's shared-memory index, NAME-shm beside its
    /// database NAME or its log NAME-wal (U411, the server's crafty.sqlite-shm).
    /// SQLite writes it through a memory mapping, which does not change the
    /// file's date, so a -shm changed since the backup keeps the backup's date
    /// (on the server: 10 December for a file changed 39,021 times since).
    /// SQLite rebuilds it from the database when it opens it; its contents
    /// say nothing about the backup. The name alone is not trusted: the file
    /// must start as SQLite's index does (version 3007000, initialised), and
    /// beside it the database must start with "SQLite format 3" or its log
    /// with SQLite's WAL magic number.</summary>
    internal static bool IsSqliteSharedMemory(string path)
    {
        if (!path.EndsWith("-shm", StringComparison.OrdinalIgnoreCase) || path.Length <= 4) return false;
        var database = path[..^4];
        var index = Head(path, 136);
        // The index header is in the computer's own byte order; every system
        // Backspace runs on is little-endian.
        if (index.Length < 136 || BitConverter.ToUInt32(index, 0) != 3007000 || index[12] != 1) return false;
        var db = Head(database, 16);
        if (db.Length == 16 && System.Text.Encoding.ASCII.GetString(db) == "SQLite format 3\0") return true;
        var wal = Head(database + "-wal", 4);
        return wal.Length == 4 && wal[0] == 0x37 && wal[1] == 0x7f && wal[2] == 0x06 && (wal[3] == 0x82 || wal[3] == 0x83);
    }

    /// <summary>A file's first bytes, read alongside the program using it;
    /// empty when it is missing or can't be read.</summary>
    private static byte[] Head(string path, int count)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var buffer = new byte[count];
            var read = stream.ReadAtLeast(buffer, count, throwOnEndOfStream: false);
            return read == count ? buffer : buffer[..read];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return Array.Empty<byte>(); }
    }

    /// <summary>An entry the backup holds as a device, a pipe or another
    /// special file, so with no contents (U368). restic on Windows saves a
    /// file named "nul" (or "NUL.") as Windows' null device: when today's
    /// original is an ordinary file, its contents are not in the backup, and
    /// the check says so. A real device or pipe (on macOS or Linux) has no
    /// contents to keep: not a failure.</summary>
    internal static FileVerifyResult SavedWithoutContents(RevisionFile entry, string sourceRoot)
    {
        var kind = entry.Special switch
        {
            "chardev" or "dev" or "blockdev" => "a device",
            "fifo" => "a pipe",
            "socket" => "a socket",
            _ => "a special entry (" + entry.Special + ")",
        };
        bool ordinaryFileToday;
        try
        {
            var original = new FileInfo(SafeVerificationPath(sourceRoot, entry.Path));
            // Only Windows has no devices among a folder's files: elsewhere
            // restic saves a real device or pipe as one.
            ordinaryFileToday = OperatingSystem.IsWindows() && original.Exists && (original.Attributes & FileAttributes.ReparsePoint) == 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException) { ordinaryFileToday = false; }
        return ordinaryFileToday
            ? new FileVerifyResult(entry.Path, 0, 0, FileVerifyStatus.RestoreFailed,
                $"The backup has no contents for this file: restic saved it as {kind}, not as a file. On Windows, restic does this to a file named \"nul\" (Windows' name for its null device). "
                + "Rename it, for example to nul.txt, and the next backup saves its contents.")
            : new FileVerifyResult(entry.Path, 0, 0, FileVerifyStatus.OkNoCompare,
                $"Saved as {kind}, which has no contents to restore.") { NotCompared = true };
    }

    internal static string SafeVerificationPath(string root, string relative,
        System.Collections.Concurrent.ConcurrentDictionary<string, byte>? folders = null)
    {
        if (Path.IsPathRooted(relative)) throw new InvalidOperationException("Snapshot paths must be relative to the source.");
        relative = ResticEngine.NormalizeRestoreRelativePath(relative);
        if (relative.Length == 0) throw new InvalidOperationException("Snapshot path names no file.");
        var fullRoot = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar);
        // Read as written: a file named "nul", or "notes.", is that file, not
        // Windows' null device or "notes" (U368).
        var full = ResticEngine.JoinLiteral(fullRoot, relative);
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (!ResticEngine.WithoutLiteralPrefix(full).StartsWith(fullRoot + Path.DirectorySeparatorChar, comparison)
            || !ResticEngine.WithoutLiteralPrefix(Path.GetFullPath(full)).StartsWith(fullRoot + Path.DirectorySeparatorChar, comparison))
            throw new InvalidOperationException("Snapshot path escapes the verification folder: " + relative);
        List<string>? passed = folders is null ? null : new();
        for (var parent = Path.GetDirectoryName(full); parent is not null && ResticEngine.WithoutLiteralPrefix(parent).Length >= fullRoot.Length; parent = Path.GetDirectoryName(parent))
        {
            // Known to be no link, and none above it is one.
            if (folders?.ContainsKey(parent) == true) break;
            if (Directory.Exists(parent) && (File.GetAttributes(parent) & FileAttributes.ReparsePoint) != 0)
                throw new IOException("Verification does not follow linked folders: " + parent);
            passed?.Add(parent);
        }
        if (passed is not null) foreach (var folder in passed) folders!.TryAdd(folder, 0);
        return full;
    }

    /// <summary>A sharing or lock violation: another program has the file open
    /// in a way that lets no one else read it (Windows errors 32 and 33).</summary>
    internal static bool IsInUse(IOException ex) => OperatingSystem.IsWindows()
        ? (ex.HResult & 0xFFFF) is 32 or 33
        : FileAccessRetry.IsHeldOnUnix(ex);

    /// <summary>Opens a file for comparison as other programs allow: a file
    /// another program has open for writing (a database such as SQLite) is
    /// still read (U363), as Explorer would copy it.</summary>
    private static FileStream OpenShared(string path)
        => new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 64 * 1024, FileOptions.SequentialScan);

    internal static bool BytesEqual(string p1, string p2, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        const int BufSize = 64 * 1024;
        using var f1 = OpenShared(p1);
        using var f2 = OpenShared(p2);
        if (f1.Length != f2.Length) return false;
        var b1 = new byte[BufSize];
        var b2 = new byte[BufSize];
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            // Read never promises a full buffer (a network share returns
            // less): fill each chunk before comparing.
            int n1 = f1.ReadAtLeast(b1, BufSize, throwOnEndOfStream: false);
            int n2 = f2.ReadAtLeast(b2, BufSize, throwOnEndOfStream: false);
            if (n1 != n2) return false;
            if (n1 == 0) return true;
            if (!b1.AsSpan(0, n1).SequenceEqual(b2.AsSpan(0, n2))) return false;
        }
    }

    /// <summary>
    /// Build the multi-line user-facing summary for a verify drill. The
    /// shape (per user feedback 2026-04-29) is:
    /// <list type="bullet">
    ///   <item><c>"X of Y destinations FAILED:"</c> + blank line + bullet list of failures</item>
    ///   <item>blank line</item>
    ///   <item><c>"Z of Y destinations SUCCEEDED: 10 files restored, 10 byte-identical"</c> + blank line + bullet list of successes</item>
    /// </list>
    /// Replaces the previous middle-dot-joined run-on string ("...FAILED ·
    /// «Local» ... · «Dropbox» ...") which was unreadable. Single-
    /// destination drills get the simpler single-line format —
    /// the bullet structure is overkill when there's only one item.
    /// </summary>
    private static string BuildOverallSummary(
        int totalDests, int destinationsOk, int destinationsFailed,
        IReadOnlyList<string> successItems, IReadOnlyList<string> failedItems,
        int filesPicked, int filesByteIdentical, int filesSizeOnly, int filesRecovered)
    {
        if (destinationsOk == 0 && destinationsFailed == 0)
            return "No destinations could be verified.";

        // Restic validates recovered data independently of today's originals.
        // Report the optional comparison separately, never imply it is needed
        // to establish a successful recovery or claim all skipped sources changed.
        string FilesLine() => filesRecovered == filesPicked
            ? $"{filesPicked} files recovered successfully. Comparison with today's originals was not requested."
            : $"{filesPicked} files restored; {filesByteIdentical} matched today's originals, {filesSizeOnly} could not be compared"
                + (filesRecovered > 0 ? $", {filesRecovered} did not request comparison" : "");

        // Single-destination short form. Doesn't need the grouped layout.
        if (totalDests == 1)
        {
            if (destinationsFailed == 0)
                return successItems.Count > 0
                    ? $"{successItems[0]} · {FilesLine()}"
                    : "Verified.";
            return failedItems.Count > 0
                ? failedItems[0]
                : "Verify failed. Open Activity & logs for details.";
        }

        var sb = new System.Text.StringBuilder();

        // Failures group first — they're the urgent thing to act on.
        // Single line break before each list item (was double — the
        // extra blank line between the header and the first bullet
        // looked like a missing item).
        if (destinationsFailed > 0)
        {
            sb.Append($"{destinationsFailed} of {totalDests} destinations FAILED:");
            foreach (var item in failedItems)
            {
                sb.AppendLine();
                sb.Append("  • ");
                sb.Append(item);
            }
        }

        if (destinationsOk > 0)
        {
            if (sb.Length > 0)
            {
                sb.AppendLine();
                sb.AppendLine();
            }
            sb.Append($"{destinationsOk} of {totalDests} destinations SUCCEEDED: ");
            sb.Append(FilesLine());
            sb.Append(" across these destinations");
            foreach (var item in successItems)
            {
                sb.AppendLine();
                sb.Append("  • ");
                sb.Append(item);
            }
        }

        return sb.ToString();
    }

    private static VerifyOutcome Failed(Backup backup, DateTime started, string error) =>
        new(
            BackupId: backup.Id,
            BackupName: backup.Name,
            StartedUtc: started,
            EndedUtc: DateTime.UtcNow,
            RevisionNumber: 0,
            FilesPicked: 0,
            FilesOk: 0,
            FilesFailed: 0,
            OverallPass: false,
            Files: Array.Empty<FileVerifyResult>(),
            FatalError: error,
            Summary: error);
}

// =================== outcome shapes ===================

/// <summary>
/// Per-file result from a verify drill. <see cref="FileVerifyStatus.OK"/>
/// means the bytes were compared against the live source and matched;
/// <see cref="FileVerifyStatus.OkNoCompare"/> means we couldn't compare
/// (source missing or modified after the snapshot, or a symbolic link).
/// <see cref="FileVerifyStatus.Recovered"/> means recovery and size checks
/// passed and comparison with current originals was not requested. Restic's
/// data validation is independent of that optional comparison.
/// </summary>
public enum FileVerifyStatus
{
    OK,
    OkNoCompare,
    SizeMismatch,
    BytesMismatch,
    RestoreFailed,
    Recovered,
}

public sealed record FileVerifyResult(
    string Path,
    long ExpectedBytes,
    long ActualBytes,
    FileVerifyStatus Status,
    string? Detail)
{
    public string SourcePath { get; init; } = "";
    public string DestinationName { get; init; } = "";

    /// <summary>The file's date as the backup recorded it (U364).</summary>
    public DateTime? BackupModifiedUtc { get; init; }

    /// <summary>Today's original: its date and size, when it exists and
    /// could be looked at (U364).</summary>
    public DateTime? CurrentModifiedUtc { get; init; }
    public long? CurrentBytes { get; init; }

    /// <summary>Comparison with today's original was asked for and could not
    /// be made: the original changed since the backup, is gone, or another
    /// program keeps it from being read (U365). Not a failure; the check ends
    /// with a warning that lists these files.</summary>
    public bool NotCompared { get; init; }

    /// <summary>A source file the snapshot lacks (the completeness check):
    /// its date and size are today's original's.</summary>
    public bool NotInBackup { get; init; }
}

public sealed record VerifyOutcome(
    string BackupId,
    string BackupName,
    DateTime StartedUtc,
    DateTime EndedUtc,
    int RevisionNumber,
    int FilesPicked,
    int FilesOk,
    int FilesFailed,
    bool OverallPass,
    IReadOnlyList<FileVerifyResult> Files,
    string? FatalError,
    string Summary)
{
    public bool IsSample { get; init; }
    public bool IsScheduled { get; init; }
    /// <summary>No destination could be reached, after trying again (the
    /// network or the cloud service was briefly gone): nothing was checked,
    /// so this is no result about the backup; it waits (U416).</summary>
    public bool Unreachable { get; init; }
}
