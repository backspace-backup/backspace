using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Backspace.Models;
using Backspace.ViewModels;
using Serilog;

namespace Backspace.Services;

/// <summary>
/// The high-level "run this backup end-to-end" orchestrator.
/// Called by the GUI ("Run now") and by the unattended CLI entrypoint ("--run").
///
/// Responsibilities:
///   - Volume-mount check (skip if drive not mounted — not a failure)
///   - Start metered-network watchdog (if enabled)
///   - For each target destination: backup → prune → check
///   - Ping Healthchecks.io
///   - Send email notification
///   - Fire desktop notification
///   - Persist RunRecord
/// </summary>
public sealed partial class BackupOrchestrator
{
    /// <summary>De-duplicate a backup's targets by
    /// <c>(DestinationId, StorageName.ToLowerInvariant())</c>. Both
    /// the regular cell loop and the prune/check loop must agree on
    /// this grouping — otherwise a hand-edited config with duplicate
    /// targets fans out into multiple identical cells, truncates
    /// per-cell logs (BuildCellLogPath returns the same path), and
    /// produces indistinguishable runs of the same plan.
    /// Lowercasing matches MakeRepoId / Slug downstream which
    /// lowercase the entire repo id.
    /// Exposed as `internal static` so the regression test suite can
    /// call into the same code path the orchestrator does.</summary>
    internal static List<BackupTarget> DistinctTargets(IEnumerable<BackupTarget> targets)
    {
        return targets
            .GroupBy(t => (t.DestinationId, StorageName: (t.StorageName ?? "").ToLowerInvariant()))
            .Select(g => g.First())
            .ToList();
    }

    private readonly ConfigStore _config;
    private readonly SecretsStore _secrets;
    private readonly IBackupEngine _engine;
    private readonly LogStore _logs;
    private readonly HealthcheckService _hc;
    private readonly MailService _mail;
    private readonly NotificationService _notify;
    private readonly BackupProgressService _progress;
    internal Func<MeteredNetworkWatchdog> MeteredWatchdogFactory { get; init; } = static () => new();

    /// <summary>Whether the connection is metered as a run starts each network
    /// destination (U226). Set by tests; the real check asks Windows.</summary>
    internal Func<bool>? MeteredOverride { get; set; }
    private bool MeteredNow() => MeteredOverride?.Invoke() ?? ScheduleConditions.Metered();
    private static ILogger _log => AppLogger.For<BackupOrchestrator>();

    public BackupOrchestrator(
        ConfigStore config,
        SecretsStore secrets,
        IBackupEngine engine,
        LogStore logs,
        HealthcheckService hc,
        MailService mail,
        NotificationService notify,
        BackupProgressService progress)
    {
        _config = config;
        _secrets = secrets;
        _engine = engine;
        _logs = logs;
        _hc = hc;
        _mail = mail;
        _notify = notify;
        _progress = progress;
    }

    /// <summary>
    /// Fans the backup out across every (source × destination) cell.
    /// A backup with 2 sources and 2 destinations produces 4 cells, each
    /// with its own <c>ResticEngine</c> invocation, its own
    /// repo, and its own retry budget. Cell failures are isolated — one
    /// cell timing out or hitting an auth error never cancels the rest.
    /// A pre-cancelled token or a metered-network trip <em>does</em>
    /// cancel the whole run; that's the one global signal.
    /// </summary>
    /// <summary>
    /// Registry of in-flight runs so callers (the delete flow, Dashboard,
    /// CLI shutdown) can cancel a backup that's currently underway. We
    /// link the caller's external token with our own internal cancel
    /// source on entry, store the source keyed by Backup.Id, and
    /// dispose it on exit. Process-local — see <see cref="MutexNameFor"/>
    /// for the cross-process gate that pairs with this dictionary.
    /// </summary>
    private readonly ConcurrentDictionary<string, RunningInfo> _runningRuns = new();

    /// <summary>
    /// Per-cell retry cascade. First entry is immediate (initial try);
    /// subsequent entries are the post-failure waits. Tuned for
    /// "transient network blip" recovery without burning the user's
    /// time on a persistent failure — 5 + 20 + 60 s totals about
    /// 85 s of waiting before the cell gives up. Marked
    /// <see cref="INonRetriable"/> exceptions short-circuit this
    /// cascade entirely (see <see cref="RunCellWithRetryAsync"/>).
    /// </summary>
    private static readonly TimeSpan[] CellRetryBackoffs = BuildCellRetryBackoffs();

    /// <summary>
    /// Build the per-cell retry-backoff schedule. Production default
    /// is 0/5/20/60s (85s total) — generous for the rare transient
    /// network blip a real user might hit. The test suite sets
    /// <c>BACKSPACE_FAST_RETRIES=1</c> so failing scenarios drain in
    /// seconds, not minutes — the wider suite was burning ~85s per
    /// failed cell × 13 cells / retry-able scenario before this knob.
    /// </summary>
    /// <summary>Times one source and destination goes on after the computer
    /// slept during it (U330), before failures count again: a laptop closed
    /// and opened many times during one long first backup.</summary>
    private const int MaxWakeRetries = 50;

    /// <summary>Times one source and destination is tried again after restic
    /// lost its lock on the storage (U387), and how long it waits first
    /// (tests: shorter).</summary>
    private const int MaxLockLostRetries = 3;
    internal static TimeSpan LockLostWait = TimeSpan.FromMinutes(5);

    /// <summary>Tests: how long a wake waits for the network at most, and
    /// how long it lets the connection settle.</summary>
    internal static TimeSpan WakeNetworkWait = TimeSpan.FromMinutes(15), WakeSettle = TimeSpan.FromSeconds(10);
    internal static Func<bool> WakeNetworkAvailable = ScheduleConditions.NetworkAvailable;

    /// <summary>After a wake (U330): waits for a network, at most
    /// <see cref="WakeNetworkWait"/>, then lets Wi-Fi and the destination's
    /// sign-in settle. A destination still unreachable then fails as usual.</summary>
    private static async Task WaitAfterWakeAsync(CancellationToken ct)
    {
        var until = DateTime.UtcNow + WakeNetworkWait;
        while (!WakeNetworkAvailable() && DateTime.UtcNow < until)
            await Task.Delay(TimeSpan.FromSeconds(Math.Min(2, Math.Max(0.01, WakeSettle.TotalSeconds))), ct);
        await Task.Delay(WakeSettle, ct);
    }

    private static TimeSpan[] BuildCellRetryBackoffs()
    {
        var fast = string.Equals(
            Environment.GetEnvironmentVariable("BACKSPACE_FAST_RETRIES"),
            "1", StringComparison.Ordinal);
        return fast
            ? new[] { TimeSpan.Zero, TimeSpan.FromMilliseconds(100), TimeSpan.FromMilliseconds(200), TimeSpan.FromMilliseconds(500) }
            : new[] { TimeSpan.Zero, TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(20), TimeSpan.FromSeconds(60) };
    }

    /// <summary>Per-run state we keep alive while a run is in flight.
    /// Lets callers (LogsView's "current run" entry, BackupsView's
    /// hard-cancel watchdog) read more than just "is it running" — the
    /// start time so the LogsView's run dropdown can render an entry
    /// for the live run with a real "started …" label, and a reference
    /// to the synthesized record so the hard-cancel path can tag it as
    /// "stopped by user" before firing RunEnded.
    /// <see cref="CancelReason"/> is set by whoever signals the cancel
    /// (the user via Stop = "Manually skipped"; the metered-network
    /// watchdog = "Network became metered"; force-finalise =
    /// "force-finalised after timeout"). The cell-loop and BuildSummary
    /// read it back so the Skipped surface text tells the user WHY,
    /// instead of the previous generic "drive unplugged or network
    /// gone" line that was wrong for at least the manual-stop case.</summary>
    private sealed class RunningInfo
    {
        public CancellationTokenSource Cts { get; }
        public DateTime StartedUtc { get; }
        public RunRecord Record { get; }
        /// <summary>Time spent queued so far (U156): the card's time
        /// running leaves it out.</summary>
        private readonly object _queuedGate = new();
        private DateTime? _queuedSinceUtc;
        private TimeSpan _queuedFor;
        public void SetQueued(bool queued)
        {
            lock (_queuedGate)
            {
                if (queued) _queuedSinceUtc ??= DateTime.UtcNow;
                else if (_queuedSinceUtc is { } since) { _queuedFor += DateTime.UtcNow - since; _queuedSinceUtc = null; }
            }
        }
        public TimeSpan QueuedFor
        {
            get { lock (_queuedGate) return _queuedFor + (_queuedSinceUtc is { } since ? DateTime.UtcNow - since : TimeSpan.Zero); }
        }
        /// <summary>First-writer-wins cancel reason. Use
        /// <see cref="TrySetCancelReason"/> for atomic publication —
        /// the previous "if (string.IsNullOrEmpty(CancelReason))
        /// CancelReason = …" pattern was a non-atomic check-then-set
        /// that lost reasons when two cancel signals raced (user Stop
        /// + metered watchdog hit within microseconds of each
        /// other).</summary>
        private string? _cancelReason;
        public string? CancelReason
        {
            get => Volatile.Read(ref _cancelReason);
            set => Volatile.Write(ref _cancelReason, value);
        }
        public bool TrySetCancelReason(string? reason)
        {
            if (string.IsNullOrEmpty(reason)) return false;
            return Interlocked.CompareExchange(ref _cancelReason, reason, null) is null;
        }
        public RunningInfo(CancellationTokenSource cts, DateTime startedUtc, RunRecord record)
        {
            Cts = cts; StartedUtc = startedUtc; Record = record;
        }
    }

    /// <summary>
    /// Cross-process run gate name for a given backup id. Two different
    /// Backspace processes (typically: the GUI and a scheduled-task
    /// <c>--run</c> CLI invocation) must not run the same backup at the
    /// same time — both would spawn <c>the engine binary backup</c> against
    /// the same storage URL and could interleave snapshot revisions,
    /// corrupting the chain.
    ///
    /// The name is <c>Local\Backspace-Run-{sha1(backup.Id)[..16]}</c>
    /// so it scopes to the current Windows session+user (matching the
    /// <see cref="SingleInstanceCoordinator"/> convention) and is stable
    /// for a given backup across processes and across builds.
    ///
    /// Internal so the regression test can assert determinism without
    /// reaching into reflection.
    /// </summary>
    internal static string MutexNameFor(string backupId)
    {
        var h = System.Security.Cryptography.SHA1.HashData(
            System.Text.Encoding.UTF8.GetBytes(backupId ?? ""));
        var sb = new System.Text.StringBuilder(16);
        for (int i = 0; i < 8; i++) sb.Append(h[i].ToString("x2"));
        return $@"Local\Backspace-Run-{sb}";
    }

    /// <summary>
    /// Cross-process gate name for one (destination, storage) pair: the
    /// first of its slots (<see cref="RepositoryAccess"/>, U156). Backups
    /// beyond "Backups at once per destination" QUEUE on these instead of
    /// racing, and cleanup and checks take every slot, since restic needs
    /// the repository alone for them. Mirrors <see cref="MutexNameFor"/>'s
    /// hash-truncation pattern so the name is short, stable, and
    /// session-scoped (Local\) for multi-user safety.
    ///
    /// Internal so the regression test can pin determinism without
    /// reflection.
    /// </summary>
    internal static string MutexNameForDestination(string destinationId, string storageName)
    {
        // Queue the actual engine repository, not the spelling used by the
        // caller. Casing, empty/default names and normalized punctuation can
        // all address the same repository.
        var key = ResticEngine.MakeRepoId(new Destination { Id = destinationId ?? "" }, storageName);
        var h = System.Security.Cryptography.SHA1.HashData(
            System.Text.Encoding.UTF8.GetBytes(key));
        var sb = new System.Text.StringBuilder(16);
        for (int i = 0; i < 8; i++) sb.Append(h[i].ToString("x2"));
        return $@"Local\Backspace-Dest-{sb}";
    }

    /// <summary>
    /// Waits for one destination for one part of a run (U156): see
    /// <see cref="RepositoryAccess"/>. While it waits, the run record and the
    /// card say "Queued: …" with the reason, and say "Running…" again once it
    /// may go on. Cancellation while waiting throws
    /// <see cref="OperationCanceledException"/>.
    /// </summary>
    private async Task<RepositoryAccess> AcquireRepositoryAsync(Backup backup, RunRecord runRecord,
        Destination destination, string storageName, RepositoryAccess.Kind kind, CancellationToken ct, string? holder = null)
    {
        var gate = MutexNameForDestination(destination.Id ?? "", string.IsNullOrEmpty(storageName) ? "default" : storageName);
        return await RepositoryAccess.AcquireAsync(kind, gate, holder ?? backup.Name, destination.Name,
            _config.Current.Limits ?? new BackupLimits(), reason => ReportQueued(backup, runRecord, reason), ct,
            BackupOrder.RankOf(_config.Current, backup.Id)).ConfigureAwait(false);
    }

    /// <summary>From the start of a run: notes that this backup is on its way
    /// to each of its destinations, so a backup later in Backups started at
    /// the same moment lets it go first there (U303).</summary>
    private IDisposable IntendDestinations(Backup backup)
    {
        var destinations = _config.Current.Destinations;
        var gates = backup.Targets
            .Select(t => (Target: t, Destination: destinations.FirstOrDefault(d => d.Id == t.DestinationId)))
            .Where(x => x.Destination is not null)
            .Select(x => MutexNameForDestination(x.Destination!.Id ?? "", string.IsNullOrEmpty(x.Target.StorageName) ? "default" : x.Target.StorageName));
        try { return RepositoryAccess.Intend(gates, backup.Name, BackupOrder.RankOf(_config.Current, backup.Id)); }
        catch (Exception ex)
        {
            _log.Warning(ex, "Could not note {Name}'s destinations for the order of Backups", backup.Name);
            return RepositoryAccess.Intend([], backup.Name, int.MaxValue);
        }
    }

    private void ReportQueued(Backup backup, RunRecord runRecord, string reason)
    {
        if (reason.Length > 0)
        {
            runRecord.Summary = $"Queued: {reason}";
            _log.Information("Run {Name} queued: {Reason}", backup.Name, reason);
        }
        else if (runRecord.Summary?.StartsWith("Queued: ", StringComparison.Ordinal) == true) runRecord.Summary = "Running…";
        if (_runningRuns.TryGetValue(backup.Id, out var info) && ReferenceEquals(info.Record, runRecord)) info.SetQueued(reason.Length > 0);
        try { RunQueuedReasonChanged?.Invoke(backup.Id, reason); }
        catch (Exception ex) { _log.Warning(ex, "RunQueuedReasonChanged handler threw for {Name}", backup.Name); }
    }

    /// <summary>Fired on the thread that started the run, after the run
    /// passed the concurrency gate. ViewModels subscribe to flip rows
    /// into a "running" state with a cancel button. Argument is Backup.Id.</summary>
    public event Action<string>? RunStarted;

    /// <summary>Fired when a run leaves the registry — success, failure,
    /// or skipped/cancelled. Carries the final RunRecord so subscribers
    /// can refresh history listings without reloading from disk.</summary>
    public event Action<string, RunRecord>? RunEnded;

    // Each subscriber is called on its own: one that throws must not keep
    // the others (tray, cards, history) from hearing about the run.
    private void RaiseRunStarted(string backupId)
    {
        foreach (var handler in RunStarted?.GetInvocationList() ?? Array.Empty<Delegate>())
            try { ((Action<string>)handler)(backupId); }
            catch (Exception ex) { _log.Warning(ex, "RunStarted handler threw for {Id}", backupId); }
    }

    private void RaiseRunEnded(string backupId, RunRecord record)
    {
        foreach (var handler in RunEnded?.GetInvocationList() ?? Array.Empty<Delegate>())
            try { ((Action<string, RunRecord>)handler)(backupId, record); }
            catch (Exception ex) { _log.Warning(ex, "RunEnded handler threw for {Id}", backupId); }
    }

    /// <summary>
    /// Fired when a run's queued-status changes — empty string means
    /// "no longer queued / now running", non-empty is a human-readable
    /// reason like "waiting for «Daily Photos» on Dropbox". The
    /// BackupCard subscribes so its inline label flips between
    /// "Running…" and "Queued — waiting for X" without polling. Also
    /// fired (with empty) when the gate is acquired so the card can
    /// switch back. First arg is the queued backup's id; second is
    /// the reason (or empty).
    /// </summary>
    public event Action<string, string>? RunQueuedReasonChanged;

    /// <summary>True if a run for this backup is currently in flight.</summary>
    public bool IsRunning(string backupId) => _runningRuns.ContainsKey(backupId);

    /// <summary>Backups whose checks after the backup are running, in the
    /// backup's own turn: the run has ended (RunEnded), its checks have not.</summary>
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, int> _checksAfterBackup = new(StringComparer.Ordinal);

    /// <summary>True while a backup's checks run after it, in its own turn.
    /// The tray's schedule waits for them: woken by the backup's end, it
    /// started the same check a second time (review, 30 November 2026).</summary>
    public bool ChecksAfterBackupRunning(string backupId) => _checksAfterBackup.TryGetValue(backupId, out var count) && count > 0;

    /// <summary>A backup's checks after it ended (with nothing to run, too).</summary>
    public event Action<string>? ChecksAfterBackupEnded;

    /// <summary>True while any backup, check or cleanup runs in this process.</summary>
    public bool AnyRunning => !_runningRuns.IsEmpty;

    /// <summary>
    /// Snapshot of an in-flight run for the LogsView "current run" entry.
    /// Returns true and writes <paramref name="startedUtc"/> when the
    /// backup is currently running; false otherwise. The start time is
    /// the moment the orchestrator added the entry to its registry —
    /// not the wall-clock time of the user's click — so multiple
    /// observers see a consistent "this run started at T" anchor.
    /// </summary>
    public bool TryGetRunningInfo(string backupId, out DateTime startedUtc)
    {
        if (_runningRuns.TryGetValue(backupId, out var info))
        {
            startedUtc = info.StartedUtc;
            return true;
        }
        startedUtc = default;
        return false;
    }

    /// <summary>
    /// Stable reference to the in-flight RunRecord for a backup. Used by
    /// LogsView's "current run" entry — earlier the view synthesised a
    /// fresh RunRecord on every reload, which broke ComboBox selection
    /// (the dropdown bound to SelectedRun ended up pointing at a record
    /// that was no longer in the ItemsSource after the next reload, so
    /// the selection silently went blank). Returning the orchestrator's
    /// own backing instance makes the synthetic dropdown entry a stable
    /// object across reloads, so SelectedRun continues to match.
    /// </summary>
    /// <summary>How long the running backup has waited its turn so far
    /// (U156), zero when none runs here.</summary>
    public TimeSpan QueuedTime(string backupId) => _runningRuns.TryGetValue(backupId, out var info) ? info.QueuedFor : TimeSpan.Zero;

    public bool TryGetRunningRecord(string backupId, out RunRecord record)
    {
        if (_runningRuns.TryGetValue(backupId, out var info))
        {
            record = info.Record;
            return true;
        }
        record = null!;
        return false;
    }

    /// <summary>
    /// Signal an in-flight run for <paramref name="backupId"/> to cancel.
    /// Returns immediately; the run itself will tear down at the next
    /// cancellation checkpoint (between cells, within a cell waiting on
    /// retry, or inside the engine binary via the spawned process being
    /// killed). Use <see cref="WaitForRunCompletionAsync"/> if you need
    /// to know it's finished. Optional <paramref name="reason"/> is
    /// recorded on the running-info so the run's final Summary surfaces
    /// it ("Manually skipped", "Network became metered", etc.) instead
    /// of the previous generic skip text.
    /// </summary>
    public void CancelRun(string backupId, string? reason = null)
    {
        // A check or cleanup you stop is not a result either (U242).
        if (reason == RunRecord.StoppedByYouReason) StopsByYou.Mark(backupId);
        // A check of it running on its own (scheduled, or after the backup).
        if (!_runningRuns.ContainsKey(backupId)) CancelChecks(backupId);
        if (_runningRuns.TryGetValue(backupId, out var info))
        {
            // First-writer-wins for the reason so a user-clicked Stop
            // doesn't overwrite a metered-network reason that fired
            // moments earlier (or vice versa). Atomic via
            // TrySetCancelReason — the prior check-then-set was a
            // TOCTOU race that lost a reason under tight contention.
            info.TrySetCancelReason(reason);
            try { info.Cts.Cancel(); } catch { /* already disposed */ }
        }
    }

    /// <summary>
    /// Hard-cancel safety net for runs that are stuck in the registry
    /// despite an earlier <see cref="CancelRun(string)"/>. The natural
    /// path is: CancelRun → run hits its next cancellation checkpoint →
    /// finally block fires RunEnded → registry clears. Real-world bug
    /// (user-reported 2026-04-29): a run failed silently in init, the
    /// run-thread got stuck in a non-cancellable wait, and the card
    /// stayed on "Running…" with the Stop button doing nothing.
    /// This method is the escape hatch — synthesise a Failed RunRecord,
    /// fire <see cref="RunEnded"/> so subscribed VMs flip back to idle,
    /// then drop the registry entry. The original run thread is left
    /// alive (we can't safely abort an arbitrary Task); if it ever
    /// resumes its own finally will be a no-op (TryRemove already
    /// removed the entry, RunEnded subscribers see a no-op record).
    /// </summary>
    public void ForceFinaliseRun(string backupId, string reason)
    {
        if (!_runningRuns.TryRemove(backupId, out var info)) return;
        try { info.Cts.Cancel(); } catch { }

        // Snapshot the live record into a fresh instance instead of
        // mutating it in place. The orchestrator's RunningInfo.Record is
        // also handed to LogsViewModel via TryGetRunningRecord and lives
        // in an ObservableCollection — a concurrent ComboBox enumeration
        // of Errors/Cells could see torn state if we flipped Status from
        // Running → Skipped mid-bind. The snapshot lets the live record
        // stay immutable to its current observers; the new instance is
        // what gets persisted and surfaced via RunEnded.
        var live = info.Record;
        var record = new RunRecord
        {
            Id = live.Id,
            BackupId = live.BackupId,
            BackupName = live.BackupName,
            StartedUtc = live.StartedUtc,
            EndedUtc = DateTime.UtcNow,
            // The user's request was a Stop, not a generic Failure —
            // surface as Skipped so the card / banner / Logs view all
            // read "Manually skipped" rather than "Failed", which would
            // suggest the backup itself broke.
            Status = BackupRunStatus.Skipped,
            // Still your Stop when it took long to end (U242): not a
            // warning, and the last completed run's status stays.
            StoppedByYou = info.CancelReason == RunRecord.StoppedByYouReason,
            Summary = string.IsNullOrEmpty(live.Summary) || live.Summary == "Running…"
                ? reason
                : $"{live.Summary} · {reason}",
            LogPath = live.LogPath,
            RevisionNumber = live.RevisionNumber,
            TriggeredAutomatically = live.TriggeredAutomatically,
            QueuedFor = info.QueuedFor,
            BytesUploaded = live.BytesUploaded,
            FilesNew = live.FilesNew,
            FilesModified = live.FilesModified,
            FilesRemoved = live.FilesRemoved,
            Errors = new List<string>(live.Errors) { reason },
            Warnings = new List<string>(live.Warnings),
            Checks = new List<BackupCheckResult>(live.Checks),
            // CellOutcome is a class, so a list-copy still aliases each
            // element. The natural-completion path can mutate live.Cells
            // entries after force-finalise persists; without per-cell
            // deep-copy, any subsequent mutation back-propagates into
            // the persisted record AND tears any LogsView binding still
            // pointing at the live record. Clone each cell explicitly.
            Cells = live.Cells.Select(c => new CellOutcome
            {
                SourcePath = c.SourcePath,
                DestinationName = c.DestinationName,
                StorageName = c.StorageName,
                Status = c.Status,
                Summary = c.Summary,
                AttemptsMade = c.AttemptsMade,
                LastError = c.LastError,
                Duration = c.Duration,
                LogPath = c.LogPath,
                Checks = new List<BackupCheckResult>(c.Checks),
            }).ToList(),
        };
        _log.Warning("Force-finalising stuck run for backupId={Id}: {Reason}", backupId, reason);

        // Persist the synthetic outcome to the log store + Backup.LastRun
        // so a stuck-and-force-finalised run leaves the same audit trail
        // a natural completion does. Without this, the run is invisible
        // to the LogsView history and the Backup model still claims the
        // PRIOR run's status — so the card would briefly flip back to
        // "Manually skipped" then revert to whatever was there before
        // on the next config refresh.
        var backup = _config.Current.Backups.FirstOrDefault(b => b.Id == backupId);
        if (backup is not null)
        {
            try { _logs.AppendRun(record); }
            catch (Exception ex) { _log.Warning(ex, "AppendRun threw for force-finalise of {Id}", backupId); }
            try { UpdateBackupLastRun(backup, record); }
            catch (Exception ex) { _log.Warning(ex, "UpdateBackupLastRun threw for force-finalise of {Id}", backupId); }
        }

        try { _progress.ReportRunFinished(backupId); }
        catch (Exception ex) { _log.Warning(ex, "ReportRunFinished threw for force-finalise of {Id}", backupId); }
        RaiseRunEnded(backupId, record);
    }

    /// <summary>
    /// Blocks until the in-flight run for <paramref name="backupId"/> has
    /// removed itself from the registry, or the timeout elapses. Used by
    /// the delete flow to make sure the orchestrator isn't still writing
    /// repo metadata while we're deleting it.
    /// </summary>
    public async Task WaitForRunCompletionAsync(string backupId, TimeSpan timeout, CancellationToken ct)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (_runningRuns.ContainsKey(backupId) && DateTime.UtcNow < deadline)
        {
            ct.ThrowIfCancellationRequested();
            try { await Task.Delay(100, ct); } catch (TaskCanceledException) { return; }
        }
    }

    /// <summary>
    /// Snapshot of every backup id currently registered as in flight.
    /// Used by <see cref="MaintenanceCoordinator"/> to fan-out
    /// cancellation before taking the maintenance gate. The dictionary
    /// is mutated by RunEnded fanout; iterating it directly would
    /// throw, so we materialise a list first.
    /// </summary>
    public IReadOnlyList<string> SnapshotRunningBackupIds() =>
        _runningRuns.Keys.ToArray();

    /// <summary>Cancels the running runs with <paramref name="cancel"/>, waits up
    /// to <paramref name="limit"/> for each to record how it ended (history,
    /// card and run log), then records any still going as stopped. Force quit
    /// used to exit at once, so a run in the app could vanish from its history
    /// (U126, 4 November 2026).</summary>
    public async Task CancelAndRecordRunsAsync(Action cancel, TimeSpan limit, string reason)
    {
        var pending = new HashSet<string>(_runningRuns.Keys);
        var all = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void Ended(string id, RunRecord _) { lock (pending) { if (pending.Remove(id) && pending.Count == 0) all.TrySetResult(); } }
        // Listening before cancelling: no run can end unseen in between.
        RunEnded += Ended;
        try
        {
            cancel();
            if (pending.Count > 0) await Task.WhenAny(all.Task, Task.Delay(limit)).ConfigureAwait(false);
        }
        finally { RunEnded -= Ended; }
        string[] late;
        lock (pending) late = pending.ToArray();
        foreach (var id in late) ForceFinaliseRun(id, reason);
    }

    /// <param name="automatic">True for a run its schedule started (the
    /// service's or the app's own), false for Run now and the command line.
    /// The run's history says which (U173).</param>
    /// <summary>The backup whose run is going on in this flow: its engine
    /// lines are its own in the macOS and Linux service's live output (U332).</summary>
    internal static readonly AsyncLocal<string?> LineOwner = new();

    public async Task<RunRecord> RunBackupAsync(Backup backup, CancellationToken ct, bool automatic = false)
    {
        LineOwner.Value = backup.Id;
        // Never while its settings are open for editing, and they cannot be
        // opened for editing until it and its checks have ended (U362).
        IDisposable use;
        try { use = await UseSettingsAsync(backup, "backup", ct).ConfigureAwait(false); }
        catch (OperationCanceledException) { return MakeSkippedRunRecord(backup, "Cancelled before run started."); }
        catch (Exception ex) { return await ReportAdmissionFailureAsync(backup, RunKind.Backup, ex,
            "Backspace could not check whether this backup's settings are being edited. No repository work was started."); }
        using var settingsUse = use;
        _checksAfterBackup.AddOrUpdate(backup.Id, 1, (_, count) => count + 1);
        try
        {
            RunRecord record;
            // The computer doesn't sleep by itself during the backup, on mains power (U387).
            using (BackupKeepAwake.Begin())
                record = await RunBackupOnceAsync(backup, ct, automatic).ConfigureAwait(false);
            record.TriggeredAutomatically = automatic;
            // Checks that run after each backup, and those that waited for a
            // destination this backup reached (U174), one after another (U179).
            await RunChecksAfterBackupAsync(backup, record, ct).ConfigureAwait(false);
            return record;
        }
        finally
        {
            _checksAfterBackup.AddOrUpdate(backup.Id, 0, (_, count) => Math.Max(0, count - 1));
            try { ChecksAfterBackupEnded?.Invoke(backup.Id); }
            catch (Exception ex) { _log.Debug(ex, "A checks-ended observer failed"); }
        }
    }

    /// <summary>The backup's use slot (U362): waits, and says so in the log,
    /// while Edit backup settings has the backup open.</summary>
    internal Task<IDisposable> UseSettingsAsync(Backup backup, string what, CancellationToken ct)
        => BackupSettingsGuard.UseAsync(backup.Id, () => _log.Information(
            "The {What} of {Backup} waits: its settings are open in Edit backup settings. It starts once they are saved or closed.",
            what, backup.Name), ct);

    private async Task<RunRecord> RunBackupOnceAsync(Backup backup, CancellationToken ct, bool automatic)
    {
        using var scope = Serilog.Context.LogContext.PushProperty("Backup", backup.Name);
        // Only the computer that backs up from these settings runs backups (U306).
        if (ComputerClaim.OtherComputer() is { } other)
            return MakeSkippedRunRecord(backup, $"Skipped: {other} backs up from these settings; this computer only restores.");
        var wasConfigured = _config.Current.Backups.Any(b => b.Id == backup.Id);

        // Maintenance gate (Erase / Wipe / Prune). While one of these
        // sensitive ops holds the lock, NO backup may run — they need
        // exclusive access to the storage chain to avoid metadata
        // corruption. The coordinator returns immediately when no
        // maintenance is in flight (the common case), so this is
        // free 99% of the time. Cancellation here surfaces as a
        // Skipped RunRecord so callers downstream don't have to
        // catch OCE separately.
        IDisposable maintenanceRead;
        try { maintenanceRead = await ServiceLocator.Maintenance.AcquireReadAsync(ct); }
        catch (OperationCanceledException)
        {
            return MakeSkippedRunRecord(backup, "Cancelled before run started.");
        }
        catch (Exception ex) { return await ReportAdmissionFailureAsync(backup, RunKind.Backup, ex,
            "Backspace could not safely coordinate this backup with other operations. No repository work was started."); }
        using var maintenanceReadLease = maintenanceRead;

        // A scheduled process can load settings before waiting for another
        // process to erase/remove a destination. Refresh after admission, while
        // our read lease prevents another destructive change from starting.
        try
        {
            var admitted = await RefreshBackupAfterAdmissionAsync(backup, wasConfigured, ct);
            if (admitted is null) return MakeSkippedRunRecord(backup, "Skipped: this backup was removed before the run could start.");
            backup = admitted;
        }
        catch (OperationCanceledException) { return MakeSkippedRunRecord(backup, "Cancelled before run started."); }
        catch (Exception ex) { return await ReportAdmissionFailureAsync(backup, RunKind.Backup, ex); }

        // Cross-process gate. See AcquireCrossProcessRunGate for the
        // full rationale. Returns (null, false) when the acquire was
        // refused — that means another instance (GUI or scheduled
        // task) is already running this backup id.
        CrossProcessGate? crossProc;
        bool crossProcAcquired;
        try { (crossProc, crossProcAcquired) = AcquireCrossProcessRunGate(backup); }
        catch (Exception ex) { return await ReportAdmissionFailureAsync(backup, RunKind.Backup, ex,
            "Backspace could not lock this backup against duplicate runs. No repository work was started."); }
        if (!crossProcAcquired)
        {
            crossProc?.Dispose();
            _log.Warning(
                "Run for {Name} already in progress in another process — refusing duplicate request", backup.Name);
            return MakeSkippedRunRecord(backup,
                "Skipped: another run for this backup is already in progress (scheduled task or another window).");
        }

        // From here on, the semaphore IS held. Wrap everything in a single
        // try/finally so a throw between this point and the inner try block
        // (e.g. a CTS allocation OOM, AppStatus throwing, _runningRuns
        // somehow throwing) cannot leak the semaphore across the user's
        // entire session. Earlier versions had a release-only-in-the-inner-
        // finally pattern that left a window where an exception would
        // permanently brick that backup id until process exit.
        try
        {
            // In-process gate. The cross-process semaphore alone would suffice
            // for serialisation, but the dictionary is what carries the CTS
            // for cancellation routing (CancelRun / WaitForRunCompletionAsync)
            // — the semaphore can't carry per-run state.
            // The Syncing lease is taken AFTER both gates so a refused duplicate
            // doesn't briefly flip the app's syncing icon for ~1µs.
            using var localCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            // Synthesize an in-flight Running record up-front; replace
            // it with the real outcome on success. This guarantees the
            // RunEnded event always carries a populated record, even if
            // RunBackupCoreAsync throws before returning one. The same
            // instance is also stashed in the running-info registry so
            // ForceFinaliseRun can mutate it when the user hard-cancels
            // a stuck run.
            //
            // EndedUtc MUST stay null while the run is in flight —
            // LogsViewModel.IsShowingLive checks for the (Status =
            // Running, EndedUtc = null) shape to pivot DisplayText to
            // LiveTail during a backup. Setting EndedUtc up-front made
            // the predicate fail, so the terminal pane stayed empty for
            // the entire run and only the persisted log appeared after
            // RunEnded swapped SelectedRun to the finished entry. The
            // user reported: "the terminal still doesn't show any logs
            // when running a backup; if I stop in the middle, then
            // it'll show log entries all at once."
            // The catch / finally branches below set EndedUtc to
            // DateTime.UtcNow when the run actually ends, so the
            // RunEnded payload is always a properly closed record.
            RunRecord result = new()
            {
                BackupId = backup.Id,
                BackupName = backup.Name,
                StartedUtc = DateTime.UtcNow,
                EndedUtc = null,
                Status = BackupRunStatus.Running,
                Summary = "Running…",
                TriggeredAutomatically = automatic,
                Notes = ConditionsWaived.Value.Notes().ToList() is { Count: > 0 } notes ? notes : null,
            };
            var runningInfo = new RunningInfo(localCts, result.StartedUtc, result);
            if (!_runningRuns.TryAdd(backup.Id, runningInfo))
            {
                _log.Warning("Run for {Name} already in progress — refusing duplicate request", backup.Name);
                return MakeSkippedRunRecord(backup,
                    "Skipped: another run for this backup is already in progress.");
            }

            // Re-check the maintenance gate now that we're registered.
            // A writer may be waiting for our held read lease by now.
            // Give it priority before dispatching new engine work.
            // Fast-path skip: if maintenance is now active, unwind
            // ourselves cleanly and return Skipped without waiting
            // for the cancel-loop to chase us. The maintenance
            // Acquire's NEXT loop iteration sees the empty registry
            // and proceeds.
            if (ServiceLocator.Maintenance.IsActive)
            {
                _runningRuns.TryRemove(backup.Id, out _);
                _log.Information(
                    "Run for {Name} aborting — a storage-maintenance task started during run startup", backup.Name);
                return MakeSkippedRunRecord(backup, "Skipped: storage maintenance is in progress.");
            }
            using var _syncing = AppStatus.BeginSyncing();
            ct = localCts.Token;
            RaiseRunStarted(backup.Id);

            // Destinations are taken one part at a time, inside the cell
            // loop (U156): each source-to-destination part waits for its
            // destination's slot and a total slot ("Backups at once per
            // destination" / "in total"), across every Backspace process,
            // and says "Queued: …" while it waits. Cleanup and checks wait
            // for the destination alone (RepositoryAccess).
            try
            {
                // Pass in `result` so RunBackupCoreAsync mutates the
                // SAME instance the registry is holding — TryGetRunningRecord
                // and ForceFinaliseRun then see live progress instead of
                // a stale "Running…" snapshot.
                await RunBackupCoreAsync(backup, result, ct);
                return result;
            }
            catch (OperationCanceledException)
            {
                // Any awaited cancellation point before the cells.
                // Convert to a clean Skipped RunRecord so callers that
                // await RunBackupAsync see the same record-shaped result
                // as a cancelled mid-cells run, instead of having to
                // catch OCE separately. RunBackupCoreAsync's own
                // cancellation path (cells already running) classifies
                // the same way via ClassifyFromCells.
                result.Status = BackupRunStatus.Skipped;
                result.Summary = "Cancelled before run started.";
                result.EndedUtc = DateTime.UtcNow;
                return result;
            }
            catch (Exception ex)
            {
                result.Status = BackupRunStatus.Failed;
                result.Errors.Add(ex.Message);
                result.Summary = "Run threw before completing.";
                result.EndedUtc = DateTime.UtcNow;
                throw;
            }
            finally
            {
                await FinaliseRunOwnershipAsync(backup, result);
            }
        }
        finally
        {
            // Always release + dispose the semaphore, even on the
            // early-return-Skipped path. Any throw between WaitOne(0)
            // succeeding and the inner try winds up here.
            try { crossProc?.Release(); } catch { /* not held — fine */ }
            try { crossProc?.Dispose(); } catch { }
        }
    }

    /// <summary>
    /// Build the "we couldn't run, here's why" RunRecord that's
    /// returned from the early-out paths (cancelled before start,
    /// duplicate already running, maintenance in progress). The
    /// duplicated factory used to live inline in four places, each
    /// risking a small drift in field defaults. Single helper now
    /// guarantees identical shape regardless of which gate refused
    /// the run.
    /// </summary>
    private static RunRecord MakeSkippedRunRecord(Backup backup, string summary) => new()
    {
        BackupId = backup.Id,
        BackupName = backup.Name,
        StartedUtc = DateTime.UtcNow,
        EndedUtc = DateTime.UtcNow,
        Status = BackupRunStatus.Skipped,
        Summary = summary,
    };

    private async Task<Backup?> RefreshBackupAfterAdmissionAsync(Backup backup, bool wasConfigured, CancellationToken ct)
    {
        var changed = await _config.ReloadIfChangedAsync(ct).ConfigureAwait(false);
        // Same-process updates already refresh the hash. They must still
        // replace the caller's pre-wait object, or a removed backup can run.
        if (!changed && !wasConfigured) return backup;
        // The saved settings, still limited to the parts this run is for (U226).
        return _config.Current.Backups.FirstOrDefault(b => b.Id == backup.Id) is { } saved ? ScheduledRuns.ForTargets(saved, backup.OnlyTargets) : null;
    }

    private async Task<RunRecord> ReportAdmissionFailureAsync(Backup backup, RunKind kind, Exception error,
        string summary = "Saved settings could not be read. No repository work was started.")
    {
        var result = MakeSkippedRunRecord(backup, summary);
        result.Kind = kind;
        result.Status = BackupRunStatus.Failed;
        result.Errors.Add(error.Message);
        _log.Warning(error, "Refusing {Kind} for {Backup}: {Reason}", kind, backup.Name, summary);
        if (kind is RunKind.Check or RunKind.Prune) DecideMaintenanceAlert(result);
        try { _logs.AppendRun(result); }
        catch (Exception ex) { _log.Warning(ex, "Could not save the admission failure for {Backup}", backup.Name); }
        if (kind == RunKind.Backup)
        {
            try { UpdateBackupLastRun(backup, result); }
            catch (Exception ex) { _log.Warning(ex, "Could not save backup status after admission failure"); }
            RaiseRunEnded(backup.Id, result);
            try { await SendAlertsAsync(backup, result); }
            catch (Exception ex) { _log.Warning(ex, "Could not notify about the admission failure"); }
        }
        // A check or cleanup tells you once its caller has it (U422).
        return result;
    }

    /// <summary>
    /// Take the cross-process gate for this backup id.
    /// Returns the gate and whether it was acquired. A busy gate refuses a
    /// duplicate run; an inaccessible or unsafe gate fails admission rather
    /// than allowing the backup to proceed without coordination.
    /// </summary>
    private (CrossProcessGate? gate, bool acquired) AcquireCrossProcessRunGate(Backup backup)
    {
        var gate = new CrossProcessGate(MutexNameFor(backup.Id));
        try { return (gate, gate.TryAcquire()); }
        catch { gate.Dispose(); throw; }
    }

    /// <summary>
    /// Atomic ownership handoff for the end-of-run housekeeping. The
    /// thread that successfully <c>TryRemove</c>s the registry entry
    /// owns the five-step "persist + alerts" sequence; the loser
    /// (typically <see cref="ForceFinaliseRun"/>) does nothing. The
    /// TryRemove call IS the decision — no TOCTOU window.
    /// Order of work matters: AppendRun first (so the history file is
    /// the source of truth even if a later step throws), then
    /// UpdateBackupLastRun (config), then progress clear, then UI
    /// fanout, then alerts last (toast / email can be slow + remote
    /// and shouldn't gate the others).
    /// </summary>
    private async Task FinaliseRunOwnershipAsync(Backup backup, RunRecord result)
    {
        var weOwnFinalisation = _runningRuns.TryRemove(backup.Id, out _);
        if (!weOwnFinalisation)
        {
            _log.Information(
                "Run for {Name} was force-finalised before natural completion — skipping duplicate persist + RunEnded + alerts",
                backup.Name);
            return;
        }

        var duration = (result.EndedUtc ?? DateTime.UtcNow) - result.StartedUtc;
        _log.Information("Run ended: {Name} status={Status} duration={DurationSec:F1}s summary={Summary}",
            backup.Name, result.Status, duration.TotalSeconds, result.Summary ?? "");

        try { _logs.AppendRun(result); }
        catch (Exception ex) { _log.Warning(ex, "AppendRun threw for {Name}", backup.Name); }
        try { UpdateBackupLastRun(backup, result); }
        catch (Exception ex) { _log.Warning(ex, "UpdateBackupLastRun threw for {Name}", backup.Name); }
        try { _progress.ReportRunFinished(backup.Id); }
        catch (Exception ex) { _log.Warning(ex, "ReportRunFinished threw for {Name}", backup.Name); }
        RaiseRunEnded(backup.Id, result);
        try { await SendAlertsAsync(backup, result); }
        catch (Exception ex) { _log.Warning(ex, "SendAlertsAsync threw for {Name}", backup.Name); }
        // The settings copy kept with the backups (U355). Only beside real
        // backup storage: a stand-in engine leaves none.
        if (_engine is ResticEngine)
        {
            try { await SettingsRecoveryCopyWriter.AfterBackupAsync(backup, result, _config, _secrets); }
            catch (Exception ex) { _log.Warning(ex, "The settings copy was not updated after {Name}", backup.Name); }
        }
    }
}
