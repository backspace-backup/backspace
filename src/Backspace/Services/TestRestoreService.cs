using System;
using System.Collections.Concurrent;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Threading;
using Backspace.Models;

namespace Backspace.Services;

/// <summary>Owns test restores independently of backup cards and navigation.</summary>
public sealed class TestRestoreService
{
    private readonly ConfigStore _config;
    private readonly BackupVerifier _verifier;
    private readonly ConcurrentDictionary<string, ActiveRestoreSession> _running = new();
    private readonly ConcurrentDictionary<string, byte> _loaded = new();
    private readonly object _launchGate = new();
    private string Root => RootFolder;

    private static readonly object s_moveGate = new();
    private static string? s_movedFrom;

    /// <summary>The restore checks' records, and which files each backup's
    /// checks already restored, in this computer's working folder (U425), not
    /// in Backspace.config, which Dropbox syncs: they are rewritten as a check
    /// goes. Lost, a check in progress starts again and the turn of which
    /// files are checked starts over. Those kept in Backspace.config by an
    /// earlier version are moved here when first needed.</summary>
    internal static string RootFolder
    {
        get
        {
            var root = Path.Combine(EngineWorkPaths.Root, "test-restores");
            var old = Path.Combine(AppPaths.ConfigRoot, "test-restores");
            lock (s_moveGate)
                if (s_movedFrom != old)
                {
                    MoveFrom(old, root);
                    s_movedFrom = old;
                }
            return root;
        }
    }

    private static void MoveFrom(string old, string root)
    {
        try
        {
            if (!Directory.Exists(old) || string.Equals(Path.GetFullPath(old), Path.GetFullPath(root), StringComparison.OrdinalIgnoreCase)) return;
            Directory.CreateDirectory(root);
            foreach (var file in Directory.GetFiles(old))
            {
                try
                {
                    var target = Path.Combine(root, Path.GetFileName(file));
                    // A check's owner lock is made again when needed.
                    if (file.EndsWith(".lock", StringComparison.Ordinal) || File.Exists(target)) File.Delete(file);
                    else File.Move(file, target);
                }
                // Held (a check running in another process): left for next time.
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
            if (!Directory.EnumerateFileSystemEntries(old).Any()) OwnFolder.Delete(old, recursive: false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
    internal TestRestoreService(ConfigStore config, BackupVerifier verifier) { _config = config; _verifier = verifier; }
    public bool IsRunning(string backupId) => _running.ContainsKey(backupId);
    public ActiveRestoreSession? FindRunning(string backupId) => _running.TryGetValue(backupId, out var session) ? session : null;

    public ActiveRestoreSession Start(Backup backup, TestRestoreOptions options)
    {
        options.Validate();
        if (_running.TryGetValue(backup.Id, out var active)) return active;
        backup = JsonSerializer.Deserialize<Backup>(JsonSerializer.Serialize(backup))!;
        var journal = new TestRestoreJournal { BackupId = backup.Id, BackupName = backup.Name,
            Options = options, RouteFingerprint = TestRestoreContext.Fingerprint(backup, _config), TargetKeys = Keys(backup) };
        return Launch(backup, journal, resumed: false);
    }

    /// <summary>A sample test restore check entry (U179), with its options.</summary>
    /// <param name="checkRun">Run by a check run that records the result
    /// (U413): no record of its own.</param>
    public async Task<VerifyOutcome> RunScheduledAsync(Backup backup, TestRestoreOptions options, CancellationToken ct, bool maintenanceLeaseHeld = false,
        bool startedByOwner = false, bool checkRun = false)
    {
        ct.ThrowIfCancellationRequested();
        backup = JsonSerializer.Deserialize<Backup>(JsonSerializer.Serialize(backup))!;
        options.Validate();
        var journal = new TestRestoreJournal { BackupId = backup.Id, BackupName = backup.Name,
            Options = options, Scheduled = true, StartedByOwner = startedByOwner, CheckRun = checkRun,
            RouteFingerprint = TestRestoreContext.Fingerprint(backup, _config), TargetKeys = Keys(backup) };
        var session = Launch(backup, journal, resumed: false, ct, maintenanceLeaseHeld);
        await session.Completion.ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        // Stopped on its own (its card's Stop, Activity's Cancel): the check
        // was stopped, it did not fail (U242).
        if (session.Status == RestoreTerminalStatus.Cancelled) throw new OperationCanceledException();
        return session.VerificationOutcome ?? throw new IOException(session.VerificationError ?? "The automatic restore check did not complete.");
    }

    private static string[] Keys(Backup backup) => [.. backup.Targets.Select(t => Backup.TargetKey(t.DestinationId, t.StorageName))];

    private ActiveRestoreSession Launch(Backup backup, TestRestoreJournal journal, bool resumed,
        CancellationToken externalCancellation = default, bool maintenanceLeaseHeld = false)
    {
        lock (_launchGate)
        {
            if (_running.TryGetValue(backup.Id, out var existing))
            {
                if (journal.Scheduled) throw new IOException("A restore check is already running for this backup.");
                return existing;
            }
            var cts = CancellationTokenSource.CreateLinkedTokenSource(externalCancellation);
            var control = new RestoreControl(paused: RestoreCheckStates.Parse(journal.State) == RestoreCheckState.Paused);
            var session = ServiceLocator.ActiveRestores.BeginTest(backup, journal.Options.Label, journal.StartedUtc, cts.Cancel, control);
            _running[backup.Id] = session;
            _loaded[journal.Id] = 0;
            var root = Root;
            _ = Task.Run(() => AcquireAndRunAsync(backup, journal, resumed, maintenanceLeaseHeld, root, session, control, cts));
            return session;
        }
    }

    private async Task AcquireAndRunAsync(Backup backup, TestRestoreJournal journal, bool resumed,
        bool maintenanceLeaseHeld, string root, ActiveRestoreSession session, RestoreControl control, CancellationTokenSource cts)
    {
        FileStream? owner = null;
        var handedOff = false;
        try
        {
            Directory.CreateDirectory(root);
            var lockPath = Path.Combine(root, TestRestoreContext.Hash(backup.Id) + ".lock");
            FileAccessRetry.Run(() => owner = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None),
                lockPath, FileWaitReason.TestRestoreOwner, cts.Token);
            cts.Token.ThrowIfCancellationRequested();
            var journalPath = Path.Combine(root, journal.Id + ".json");
            // Another process may have completed this saved attempt while we
            // waited. Never overwrite its terminal record with a stale resume.
            if (resumed)
            {
                journal = TestRestoreJournal.Load(journalPath, cts.Token);
                if (!journal.IsUnderway)
                    throw new IOException("This restore check has already ended; it can't be resumed.");
                // Saved as paused by an earlier version, resumed running: it
                // said "Paused" while it ran (review, 30 November 2026).
                if (RestoreCheckStates.Parse(journal.State) == RestoreCheckState.Paused
                    && control.State is not (RestoreControlState.Pausing or RestoreControlState.Paused))
                    journal.Move(RestoreCheckState.Running);
                // The check run that started it ended with Backspace: resumed,
                // it records its own result (U413).
                journal.CheckRun = false;
            }
            var context = new TestRestoreContext(journal, journalPath, session,
                Path.Combine(root, "history-" + TestRestoreContext.Hash(backup.Id) + ".json"), control, cts.Token)
                { MaintenanceLeaseHeld = maintenanceLeaseHeld };
            control.Changed += context.SavePauseState;
            session.DismissAction = context.Dismiss;
            context.Phase(RestoreCheckStates.Parse(journal.State) == RestoreCheckState.Paused ? "Paused. Resume continues the saved snapshots; completed batches are kept."
                : resumed ? "Resuming the saved snapshots · completed batches are kept" : "Preparing snapshot file lists…");
            context.PublishProgress();
            handedOff = true;
            await RunAsync(backup, context, session, cts, owner!);
        }
        catch (Exception ex)
        {
            if (handedOff) throw;
            // No journal belongs to us yet: cancellation or acquisition failure
            // must not modify the other owner's progress or history.
            owner?.Dispose(); owner = null;
            // A resumed check stopped before it got going (U413): unless
            // another process owns it, the stop ends it, once, instead of
            // leaving it to resume again at the next start.
            if (resumed && ex is OperationCanceledException) EndStoppedBeforeStart(root, backup, journal.Id);
            cts.Dispose();
            session.VerificationError = ex.Message;
            _running.TryRemove(backup.Id, out _);
            ServiceLocator.ActiveRestores.End(session, ex is OperationCanceledException
                ? RestoreTerminalStatus.Cancelled : RestoreTerminalStatus.Error, ex is OperationCanceledException ? null : ex.Message);
        }
        // After the check, never before it: reading old records must not
        // delay a check's start, when a Stop would leave no record of it.
        finally { PruneFinishedJournals(root); }
    }

    private async Task RunAsync(Backup backup, TestRestoreContext context, ActiveRestoreSession session,
        CancellationTokenSource cts, FileStream owner)
    {
        var terminal = RestoreTerminalStatus.Error;
        string? terminalError = null;
        try
        {
            context.Save();
            var outcome = await _verifier.VerifyAsync(backup, cts.Token, context);
            cts.Token.ThrowIfCancellationRequested();
            context.Control!.Complete(cancelled: false);
            if (!context.Finish(outcome.OverallPass ? RestoreCheckState.Completed : RestoreCheckState.Failed, outcome.Summary))
                throw new OperationCanceledException(cts.Token);
            // One that reached no destination says nothing about the backup (U416).
            try { if (!outcome.Unreachable) _verifier.PersistOutcome(outcome); }
            catch (Exception ex) { AppLogger.For<TestRestoreService>().Error(ex, "Could not update the backup card with the saved test restore result"); }
            ServiceLocator.ActiveRestores.Describe(session, outcome.Summary);
            terminal = outcome.OverallPass ? RestoreTerminalStatus.Success : RestoreTerminalStatus.Error;
            terminalError = outcome.OverallPass ? null : outcome.FatalError;
            session.VerificationOutcome = outcome;
            if (!context.Journal.Scheduled) _ = NotifyOutcomeAsync(backup, context.Journal.Options.Label, outcome);
        }
        // Stopped: whatever the engine threw as it was ended (a restic killed
        // mid-restore can end with an error rather than a cancellation) is
        // the stop, never a failed check (E53 on GitHub's Windows machine).
        catch (Exception stopped) when (stopped is OperationCanceledException || cts.IsCancellationRequested)
        {
            cts.Cancel();
            string? saveFailure = null;
            try
            {
                context.Control!.Complete(cancelled: true);
                context.Finish(RestoreCheckState.Cancelled, "Cancelled. Temporary copies were removed. Completed checks remain in the history; this test will not resume.");
            }
            catch (Exception ex)
            {
                AppLogger.For<TestRestoreService>().Error(ex, "Could not save cancelled test restore");
                saveFailure = "Cancellation needs attention. If its saved state could not be updated, this check may resume next time Backspace opens. " + ex.Message;
            }
            finally
            {
                ServiceLocator.ActiveRestores.Describe(session, context.Journal.Summary);
                terminal = saveFailure is null ? RestoreTerminalStatus.Cancelled : RestoreTerminalStatus.Error;
                terminalError = saveFailure;
                PersistInterruptedAttempt(context, BackupRunStatus.Skipped,
                    "Restore check stopped before it finished. Earlier results were kept.", stoppedByYou: StopsByYou.Marks(context.Journal.BackupId, context.Journal.StartedUtc));
            }
        }
        catch (Exception ex)
        {
            try { context.Control!.Complete(cancelled: true); } catch (Exception cleanup) { AppLogger.For<TestRestoreService>().Error(cleanup, "Test restore cleanup needs attention"); }
            try { context.Finish(RestoreCheckState.Failed, ex.Message, allowCancelledFailure: true); } catch (Exception saveError) { AppLogger.For<TestRestoreService>().Error(saveError, "Could not save test restore failure"); }
            terminal = RestoreTerminalStatus.Error; terminalError = ex.Message;
            PersistInterruptedAttempt(context, BackupRunStatus.Failed, "Restore check could not finish: " + ex.Message);
        }
        finally
        {
            session.VerificationError = terminalError;
            if (context.Control is not null) context.Control.Changed -= context.SavePauseState;
            cts.Dispose(); owner.Dispose();
            _running.TryRemove(backup.Id, out _);
            // Completion means the owner lock is released too. A caller that
            // immediately starts another check must not race the old owner.
            ServiceLocator.ActiveRestores.End(session, terminal, terminalError);
        }
    }

    /// <summary>Saves as stopped a resumed check stopped before it took its
    /// owner lock. Done only when the lock is free (no other process runs
    /// it) and its record still says it runs.</summary>
    private static void EndStoppedBeforeStart(string root, Backup backup, string journalId)
    {
        try
        {
            var lockPath = Path.Combine(root, TestRestoreContext.Hash(backup.Id) + ".lock");
            using var owner = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            var journalPath = Path.Combine(root, journalId + ".json");
            var journal = JsonSerializer.Deserialize<TestRestoreJournal>(File.ReadAllText(journalPath));
            if (journal is null || !journal.Move(RestoreCheckState.Cancelled)) return;
            journal.Summary = "Cancelled before it continued. Completed checks remain in the history; this test will not resume.";
            journal.EndedUtc = DateTime.UtcNow;
            TestRestoreContext.WriteSides(journalPath, journal);
            TestRestoreContext.WriteAtomic(journalPath, journal, reason: FileWaitReason.Result);
            PersistInterruptedAttempt(journal, BackupRunStatus.Skipped,
                "Restore check stopped before it finished. Earlier results were kept.",
                stoppedByYou: StopsByYou.Marks(journal.BackupId, journal.StartedUtc));
        }
        // Held by another process, or unreadable: it isn't ours to end.
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        catch (JsonException) { }
    }

    /// <summary>Not for a check run's restore check: the check run records
    /// how it ended (U413).</summary>
    private static void PersistInterruptedAttempt(TestRestoreContext context, BackupRunStatus status, string summary, bool stoppedByYou = false)
    {
        if (!context.Journal.CheckRun) PersistInterruptedAttempt(context.Journal, status, summary, stoppedByYou);
    }

    /// <summary>The attempt's record in the backup's Activity.</summary>
    /// <param name="stoppedByYou">You pressed Stop or Cancel (U242): not a result.</param>
    private static void PersistInterruptedAttempt(TestRestoreJournal journal, BackupRunStatus status, string summary, bool stoppedByYou = false)
    {
        if (stoppedByYou) summary = RunRecord.StoppedByYouReason + " · the restore check did not finish. Earlier results are kept.";
        try
        {
            var record = ServiceLocator.Logs.LoadHistoryByBackupId(journal.BackupId).FirstOrDefault(r => r.Id == journal.Id)
                ?? new RunRecord { Id = journal.Id, BackupId = journal.BackupId, BackupName = journal.BackupName,
                    Kind = RunKind.TestRestore, StartedUtc = journal.StartedUtc };
            record.EndedUtc = DateTime.UtcNow;
            record.Status = status;
            record.Summary = summary;
            record.TriggeredAutomatically = journal.Scheduled && !journal.StartedByOwner;
            record.StoppedByYou = stoppedByYou;
            record.RestoreOptions = journal.Options;
            record.Checks = new() { new BackupCheckResult
            {
                Depth = journal.Options.EveryFile ? CheckDepth.RestoreAllFiles : CheckDepth.RestoreSample,
                Status = status, EndedUtc = record.EndedUtc.Value, Summary = summary,
            } };
            ServiceLocator.Logs.AppendRun(record);
        }
        catch (Exception ex) { AppLogger.For<TestRestoreService>().Warning(ex, "Could not save interrupted restore-check history"); }
    }

    private static async Task NotifyOutcomeAsync(Backup backup, string label, VerifyOutcome outcome)
    {
        try
        {
            await ServiceLocator.Notifier.NotifyAsync(
                title: $"{backup.Name}: {label} {(outcome.OverallPass ? "succeeded" : outcome.Unreachable ? "could not reach its destination" : "FAILED")}",
                detail: outcome.Summary,
                severity: outcome.OverallPass ? NotificationSeverity.Success : outcome.Unreachable ? NotificationSeverity.Warning : NotificationSeverity.Failure,
                dismissAfter: TimeSpan.FromSeconds(13));
        }
        catch (Exception ex) { AppLogger.For<TestRestoreService>().Error(ex, "Could not show test restore notification"); }
    }

    /// <summary>How long a finished restore check's record is kept (U390).
    /// Its result stays in the backup's Activity; which files were checked
    /// when stays in the history file, so later checks still pick others.</summary>
    internal static readonly TimeSpan FinishedJournalKept = TimeSpan.FromDays(7);

    private static bool IsOldFinished(TestRestoreJournal journal)
        => !journal.IsUnderway && (journal.EndedUtc ?? journal.StartedUtc) < DateTime.UtcNow - FinishedJournalKept;

    private static void TryDelete(string path)
    {
        try { TestRestoreJournal.Delete(path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* At a later check. */ }
    }

    /// <summary>At start, in the window and the background service alike.</summary>
    internal static Task PruneFinishedInBackground()
    {
        return Task.Run(() => PruneFinishedJournals(RootFolder));
    }

    /// <summary>Removes the finished checks' records older than
    /// <see cref="FinishedJournalKept"/> in <paramref name="root"/>: at each
    /// check, in whichever process runs it (the window, or the background
    /// service in its own folder). Unreadable records stay as they are.</summary>
    internal static void PruneFinishedJournals(string root)
    {
        try
        {
            if (!Directory.Exists(root)) return;
            foreach (var path in Directory.EnumerateFiles(root, "*.json"))
            {
                if (Path.GetFileName(path).StartsWith("history-", StringComparison.Ordinal)
                    || !Guid.TryParseExact(Path.GetFileNameWithoutExtension(path), "N", out _)) continue;
                // Written within the week: can't have ended a week ago, and
                // isn't worth reading (a record can hold a few MB).
                if (DateTime.UtcNow - File.GetLastWriteTimeUtc(path) < FinishedJournalKept) continue;
                try
                {
                    var journal = JsonSerializer.Deserialize<TestRestoreJournal>(File.ReadAllText(path));
                    if (journal is not null && journal.Id == Path.GetFileNameWithoutExtension(path) && IsOldFinished(journal)) TryDelete(path);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { }
            }
            // Lists left without their record (removed by an earlier version,
            // or by hand), once untouched for as long.
            foreach (var path in Directory.EnumerateFiles(root, "*.files.json").Concat(Directory.EnumerateFiles(root, "*.results.jsonl")).ToList())
            {
                var id = Path.GetFileName(path).Split('.')[0];
                if (!Guid.TryParseExact(id, "N", out _) || File.Exists(Path.Combine(root, id + ".json"))
                    || DateTime.UtcNow - File.GetLastWriteTimeUtc(path) < FinishedJournalKept) continue;
                try { File.Delete(path); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    public async Task ResumeInterruptedAsync()
    {
        if (!Directory.Exists(Root)) return;
        string[] paths;
        try { paths = Directory.GetFiles(Root, "*.json"); }
        catch (Exception ex) { RecoveryError(Root, ex); return; }
        foreach (var path in paths)
        {
            // The history, and the lists kept beside each record (U425).
            if (Path.GetFileName(path).StartsWith("history-", StringComparison.Ordinal)
                || !Guid.TryParseExact(Path.GetFileNameWithoutExtension(path), "N", out _)) continue;
            try
            {
                var journal = TestRestoreJournal.Load(path);
                if (_loaded.ContainsKey(journal.Id)) continue;
                if (!Guid.TryParseExact(journal.Id, "N", out _) || Path.GetFileName(path) != journal.Id + ".json")
                    throw new IOException("Invalid test restore journal identity.");
                journal.Options.Validate();
                // Dismissed: its record goes a week after it ended, like the others (U390).
                if (journal.Dismissed) { if (IsOldFinished(journal)) TryDelete(path); continue; }
                var backup = _config.Current.Backups.FirstOrDefault(b => b.Id == journal.BackupId);
                // Finished: its result is in Activity (U205). Its record, with
                // the list of files checked (up to a few MB), stays a week,
                // then goes: they piled up for ever (U390).
                if (!journal.IsUnderway)
                {
                    _loaded[journal.Id] = 0;
                    if (IsOldFinished(journal)) TryDelete(path);
                    continue;
                }
                // Pause is gone with the Restores entry (U205): a test restore
                // paused by an earlier version simply continues.
                if (RestoreCheckStates.Parse(journal.State) == RestoreCheckState.Paused) journal.Move(RestoreCheckState.Running);
                if (_running.ContainsKey(journal.BackupId)) continue;
                // The macOS and Linux background service runs it, from the same
                // folder: this window waited to take it over, for hours, and
                // counted a restore as running (review, 29 December 2026, U463).
                if (await RunsElsewhereAsync(journal.BackupId))
                {
                    AppLogger.For<TestRestoreService>().Information("The restore check of {Backup} runs in another Backspace process; it is left to it", journal.BackupName);
                    continue;
                }
                if (backup is not null) backup = ScheduledRuns.ForTargets(backup, journal.TargetKeys);
                if (backup is null || TestRestoreContext.Fingerprint(backup, _config) != journal.RouteFingerprint)
                {
                    journal.Move(RestoreCheckState.Failed); journal.Summary = "Can't continue: the backup's sources or destination settings changed. Run a new restore check.";
                    journal.EndedUtc = DateTime.UtcNow;
                    await Task.Run(() => TestRestoreContext.WriteAtomic(path, journal, reason: FileWaitReason.Result));
                    // Said in the backup's Activity, now that test restores
                    // aren't listed in Restores (U205).
                    PersistInterruptedAttempt(journal, BackupRunStatus.Failed, journal.Summary);
                    _loaded[journal.Id] = 0;
                    continue;
                }
                // Run registration on the UI thread, just like an explicit click.
                await Dispatcher.UIThread.InvokeAsync(() => Launch(backup, journal, resumed: true));
            }
            catch (IOException ex) { RecoveryError(path, ex); }
            catch (Exception ex) { RecoveryError(path, ex); }
        }
    }

    /// <summary>Another process holds the check's owner lock, for two seconds
    /// on end: a virus scanner lets go sooner. It goes with its process, so a
    /// check whose process ended is never taken for one that runs.</summary>
    private async Task<bool> RunsElsewhereAsync(string backupId)
    {
        var path = Path.Combine(Root, TestRestoreContext.Hash(backupId) + ".lock");
        for (var look = 0; look < 5; look++)
        {
            if (look > 0) await Task.Delay(500);
            try { using var owner = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None); return false; }
            catch (FileNotFoundException) { return false; }
            catch (Exception ex) when (FileAccessRetry.IsLock(ex)) { }
        }
        return true;
    }

    private void RecoveryError(string path, Exception error)
    {
        AppLogger.For<TestRestoreService>().Error(error, "Could not resume test restore: {Path}", path);
        if (!_loaded.TryAdd("error:" + path, 0)) return;
        var session = ServiceLocator.ActiveRestores.BeginTest(new Backup { Name = "Interrupted restore check" },
            "Recovery needs attention", DateTime.UtcNow, null);
        ServiceLocator.ActiveRestores.End(session, RestoreTerminalStatus.Error,
            "Saved progress was preserved, but this check could not resume. Another Backspace window may own it, or the saved file may be unreadable. " + error.Message);
    }
}
