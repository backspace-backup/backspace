using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Backspace.Models;

namespace Backspace.Services;

/// <summary>
/// Backups and what follows them (the cleanup after a backup, the list of
/// changed files) run restic directly through <see cref="ResticRunner"/>
/// (U175), in the app and in the background service. Checks are entries of their own since U179, run after
/// the backup or on their schedule through <see cref="RunCheckOnlyAsync"/>,
/// which runs restic directly too, as do the stand-alone cleanup and the
/// erase tools (step 2, ResticEngine.Maintenance.cs).
///
/// <para>What every backup gets:
/// <c>--exclude-caches</c>, the labels <c>plan:&lt;id&gt;</c> and
/// <c>created-by:backspace</c>, <c>--parent</c>, the repository's options
/// (bandwidth limits, no password) and <c>-o sftp.args=-oBatchMode=yes</c>, in
/// this order. Run summaries say how it ended
/// (<c>Backup result: STATUS_…</c>), which history and
/// <see cref="WasStoppedOnRequest"/> read.</para>
/// </summary>
public sealed partial class ResticEngine
{
    /// <summary>The instance label every snapshot Backspace made carries
    /// (<c>created-by:backspace</c>).</summary>
    internal const string InstanceTag = "backspace";

    /// <summary>Raised after each restic command run directly, with what it
    /// returned (tests count and inspect them).</summary>
    internal event Action<ResticCommand, ResticResult>? ResticCommandFinished;

    public async Task<RunRecord> BackupPruneCheckAsync(
        Backup backup, string sourcePath, Destination destination, string storageName,
        CancellationToken ct, Action<string>? lineSink = null)
    {
        var restic = await ResticBinaryAsync(ct).ConfigureAwait(false);
        var repoId = MakeRepoId(destination, storageName);
        var planId = MakePlanId(backup, sourcePath, destination, storageName);
        // Before every use of the plan: restic reads it when it starts.
        WriteExcludeFile(planId, PickerExclusions.For(backup.FiltersText, sourcePath), ct);
        await new RcloneConfigBuilder(_secrets).EnsureDriveIdentityAsync(destination, ct, ServiceLocator.Config).ConfigureAwait(false);
        await new CloudDestinationPreflight(_secrets).CheckAsync(destination, ct).ConfigureAwait(false);
        await RecoverChangedPasswordAsync(restic, destination, ct).ConfigureAwait(false);
        var repository = BuildResticRepository(destination, backup);
        await EnsureRepositoryAsync(restic, repoId, repository, destination, ct, lineSink).ConfigureAwait(false);
        // The repository exists now: another backup to it may prepare (U156).
        RepositoryAccess.SetupDone();
        var started = DateTime.UtcNow;
        var previousUnfinished = MaintenanceRecords.PreviousBackupUnfinished(planId, ct);
        // Until restic reports, the first 2% of the bar and the card say what
        // happens and for how long (U252).
        using var preparation = new BackupPreparation(planId, line => Announce(line, lineSink), MaintenanceRecords.PreparationSeconds(planId, ct));
        preparation.Step("Looking for the previous backup");
        var previous = await ChooseParentAsync(restic, repoId, repository, planId, sourcePath, previousUnfinished, ct, lineSink).ConfigureAwait(false);
        foreach (var setup in SetupLines(backup, sourcePath, destination, previous)) Announce(setup, lineSink);
        // What this backup will read, compared with the last one's listing (U144).
        var changes = ChangePlanner.Start(ChangePlanStore.ForOwner(), planId, sourcePath, SourceSizeRules.For(backup, sourcePath, destination), previous?.Id, ct);
        var resticProcess = 0;
        var liveProgress = new BackupLiveProgress(ExpectedSize(backup, sourcePath, ct, destination),
            SentBytesMeter(destination, () => Volatile.Read(ref resticProcess)), changes);
        // The background service's shadow copy, shared with the backups that
        // start with this one (U382); otherwise restic makes its own below.
        using var sharedCopy = backup.UseVss && Platform.PlatformInfo.IsWindows
            ? await OpenSharedShadowCopyAsync(sourcePath, lineSink, ct).ConfigureAwait(false)
            : null;
        // One Windows snapshot made at a time across Backspace (U156): held
        // until restic reads files, or this backup waits for its turn here.
        using var snapshotTurn = backup.UseVss && Platform.PlatformInfo.IsWindows && sharedCopy is null
            ? await VssSnapshotGate.AcquireAsync(backup.Name, reason =>
                { if (reason.Length > 0) RepositoryAccess.Waiting(reason); else RepositoryAccess.NotWaiting(); }, ct).ConfigureAwait(false)
            : null;
        preparation.Step(PreparingText(backup, sourcePath));
        liveProgress.Preparation = preparation;
        // No earlier backup here: every file read is backed up (U280).
        liveProgress.FirstBackup = previous is null;
        // An interrupted first backup: how far it read, and its pace of new data (U315).
        if (previous is null) ResumeFirstBackup(liveProgress, planId, ct);
        liveProgress.Reading = () => snapshotTurn?.Dispose();
        liveProgress.HeldBack = () => snapshotTurn?.Dispose();
        // macOS and Linux (U338): a snapshot of the source from the helper,
        // held until restic has read it.
        if (backup.UseVss && !Platform.PlatformInfo.IsWindows) preparation.Step("Taking a snapshot of " + sourcePath);
        var (unixSnapshot, snapshotWarning) = backup.UseVss && !Platform.PlatformInfo.IsWindows
            ? await OpenUnixSnapshotAsync(sourcePath, lineSink, ct).ConfigureAwait(false)
            : (null, null);
        using var unixSnapshotHeld = unixSnapshot;
        var resticStarted = DateTime.UtcNow;
        var (terminalStatus, details, summary, engine) = await RunDirectBackupAsync(restic, repoId, repository, backup, destination, sourcePath, planId,
            previous?.Id, liveProgress, pid => Volatile.Write(ref resticProcess, pid), ct, lineSink, sharedCopy?.Flags ?? unixSnapshot?.Flags,
            readsLive: ReadsLive(backup, sourcePath, unixSnapshot?.Snapshotted == true)).ConfigureAwait(false);
        snapshotTurn?.Dispose();
        // A snapshot out of room answers "input/output error" for every file
        // from then on, as a failing disk does: said for what it is (U463).
        if (unixSnapshot is { Snapshotted: true } && terminalStatus != TerminalStatus.Success && !ct.IsCancellationRequested
            && await unixSnapshot.FailureAsync().ConfigureAwait(false) is { } broken)
        {
            Announce("[backspace] " + broken, lineSink);
            snapshotWarning = snapshotWarning is null ? broken : snapshotWarning + " " + broken;
        }
        unixSnapshot?.Dispose();
        // Let go now: a backup starting later never gets one Windows deleted.
        sharedCopy?.Dispose();
        // Windows deleted the shadow copy while restic read it, or wouldn't
        // make one (owner, 2 and 13 December 2026: its storage could not grow
        // in time on a busy disk). restic is stopped at once: files are never
        // read without the shadow copy the backup asks for (U402, owner, 14
        // December 2026: "NEVER run the backup without VSS if the user has
        // configured he wants VSS"). A busy disk is passing: backed up again
        // from a new shadow copy a minute later, as often as needed until the
        // backup's next scheduled time (ShadowCopyRetryUntil), with nothing to
        // tell the person. No room for shadow copies is theirs to fix: the
        // backup is skipped and says so.
        var shadowCopyTries = 1;
        DateTime? retryUntil = null;
        while (liveProgress.ShadowCopyStopped && !ct.IsCancellationRequested)
        {
            var lost = WindowsShadowCopyLoss.Since(resticStarted);
            var volume = lost?.Volume ?? VolumeOf(sourcePath);
            retryUntil ??= ShadowCopyRetryUntil(backup, DateTime.UtcNow);
            var next = ShadowCopyNext(lost, liveProgress.ShadowCopyRefused, DateTime.UtcNow, retryUntil.Value);
            if (next != ShadowCopyStep.Retry)
            {
                terminalStatus = TerminalStatus.SystemCancelled;
                summary = null;
                details = next == ShadowCopyStep.NoRoom
                    ? ShadowCopyNoRoomText(volume, lost?.Reason ?? "VSS_E_INSUFFICIENT_STORAGE")
                    : ShadowCopyGaveUpText(volume, shadowCopyTries);
                Announce("[backspace] " + details, lineSink);
                break;
            }
            Announce($"[backspace] {(liveProgress.ShadowCopyRefused is not null ? $"Windows couldn't make a shadow copy of {volume}" : $"Windows deleted the shadow copy of {volume} during the backup")}"
                + $" ({lost?.Reason ?? "the disk was busy"}). Backing up again from a new shadow copy in {HumanFormat.Duration(ShadowCopyRetryDelay)} (try {shadowCopyTries + 1}).", lineSink);
            await Task.Delay(ShadowCopyRetryDelay, ct).ConfigureAwait(false);
            using var retryTurn = await VssSnapshotGate.AcquireAsync(backup.Name, reason =>
                { if (reason.Length > 0) RepositoryAccess.Waiting(reason); else RepositoryAccess.NotWaiting(); }, ct).ConfigureAwait(false);
            var again = new BackupLiveProgress(ExpectedSize(backup, sourcePath, ct, destination),
                SentBytesMeter(destination, () => Volatile.Read(ref resticProcess)), changes)
                { FirstBackup = previous is null };
            if (previous is null) ResumeFirstBackup(again, planId, ct);
            again.Reading = () => retryTurn.Dispose();
            again.HeldBack = () => retryTurn.Dispose();
            resticStarted = DateTime.UtcNow;
            (terminalStatus, details, summary, engine) = await RunDirectBackupAsync(restic, repoId, repository, backup, destination, sourcePath, planId,
                previous?.Id, again, pid => Volatile.Write(ref resticProcess, pid), ct, lineSink).ConfigureAwait(false);
            retryTurn.Dispose();
            liveProgress = again;
            shadowCopyTries++;
        }
        if (summary is not null) Announce(BackupLiveProgress.RecapOf(summary), lineSink);
        // The folder is there and empty, where the backup before had files: a
        // disk not connected under it, a folder moved away. As a success it was
        // the latest complete backup, and the cleanup removed the real ones one
        // after another (review, 28 December 2026, U463).
        string? lastWithFiles = null, sourceProblem = null;
        if (summary is { TotalFilesProcessed: 0 }
            && await LastWithFilesAsync(restic, repoId, repository, planId, previous?.Id, ct, lineSink).ConfigureAwait(false) is { } before)
        {
            lastWithFiles = before.Id;
            if (terminalStatus == TerminalStatus.Success)
            {
                (terminalStatus, details) = (TerminalStatus.Warning, sourceProblem = EmptySourceText(sourcePath, before.Files));
                Announce("[backspace] " + details, lineSink);
            }
        }
        // Gone while it was read (a drive unplugged, a share dropped): restic
        // passes over what it no longer finds and ends without an error, so a
        // few files were the latest complete backup, and the cleanup removed
        // the full one (review, 28 December 2026, U463).
        else if (summary is not null && liveProgress.SourceGone && terminalStatus is TerminalStatus.Success or TerminalStatus.Warning)
        {
            lastWithFiles = (await LastWithFilesAsync(restic, repoId, repository, planId, previous?.Id, ct, lineSink).ConfigureAwait(false))?.Id;
            sourceProblem = SourceGoneText(sourcePath, lastWithFiles is not null);
            details = terminalStatus == TerminalStatus.Warning ? sourceProblem + " " + details : sourceProblem;
            terminalStatus = TerminalStatus.Warning;
            Announce("[backspace] " + sourceProblem, lineSink);
        }
        var snapshotId = summary?.SnapshotId;
        var status = StatusFromTerminal(terminalStatus);
        var saved = status is BackupRunStatus.Success or BackupRunStatus.Warning && IsValidSnapshotId(snapshotId);
        // The next backup's parent, and proof this one finished (U175). A
        // completed backup that made no snapshot left nothing behind either;
        // the next one then lists the plan's snapshots for its parent.
        // Noted even when Stop is pressed at this very moment: the snapshot is
        // there, and the next backup looked for its parent anew (U463).
        if (saved || summary is not null && status is BackupRunStatus.Success or BackupRunStatus.Warning)
            MaintenanceRecords.BackupFinished(planId, DateTime.UtcNow, saved ? snapshotId : null, CancellationToken.None, incomplete: terminalStatus == TerminalStatus.Warning, lastWithFiles);
        if (saved && previous is null) MaintenanceRecords.FirstBackupDone(planId, CancellationToken.None);
        // Every file read: the snapshot cleanup keeps while later ones miss files (U292).
        if (saved && terminalStatus == TerminalStatus.Success)
            MaintenanceRecords.CompleteBackup(planId, DateTime.UtcNow, snapshotId!, CancellationToken.None);
        if (saved) await SaveListAsync().ConfigureAwait(false);
        // What this destination holds, for when it is away (U367): the backup
        // is added to the saved list. Without one (a destination used before
        // 1.26.0), the destination is read once.
        async Task SaveListAsync()
        {
            var lists = SnapshotListStore.ForOwner();
            if (lists.Has(repoId, destination))
                lists.Added(repoId, new PlanSnapshot(snapshotId!, new DateTimeOffset(resticStarted).ToUnixTimeMilliseconds(),
                    summary!.TotalFilesProcessed, summary.TotalBytesProcessed, [sourcePath], ThisHost())
                    // What restic said it could not read; the snapshot's own count comes with the next reading.
                    { Tags = ["plan:" + planId], Errors = terminalStatus == TerminalStatus.Warning ? Math.Max(1, liveProgress.Problems.Total) : 0 });
            else
                try { await ListRepositoryAsync(restic, repoId, repository, destination, ct).ConfigureAwait(false); }
                catch (Exception ex) when (ex is not OperationCanceledException) { _log.Debug(ex, "The list of what {Destination} holds could not be read after a backup", destination.Name); }
        }
        // Backspace's restic skips online-only files quietly and does not
        // count them (U168): this run's own listing of the source does.
        long cloudOnlySkipped = 0;
        if (backup.ExcludeCloudFiles && (Platform.PlatformInfo.IsMacOS || Platform.PlatformInfo.IsWindows)
            && terminalStatus is TerminalStatus.Success or TerminalStatus.Warning
            && await changes.CloudOnlySkippedListAsync(TimeSpan.FromSeconds(30)).ConfigureAwait(false) is { Count: > 0 } skipped)
        {
            cloudOnlySkipped = skipped.Count;
            foreach (var line in CloudFileBehavior.SkippedLines(skipped.Count, skipped.Paths)) Announce(line, lineSink);
            // Where they are, for an email with details (U419): Sam's 26,977
            // were Windows' container images, not her files.
            foreach (var path in skipped.Paths) liveProgress.Problems.Add(path, CloudFileBehavior.SkippedReason);
            if (skipped.Count > skipped.Paths.Count)
                liveProgress.Problems.Add(new ProblemGroup { Reason = CloudFileBehavior.SkippedReason, Folder = sourcePath, Count = (int)Math.Min(int.MaxValue, skipped.Count - skipped.Paths.Count) });
        }
        // Before retention can remove the previous snapshot.
        if (saved && VerboseLogFilter.IsVerboseOn() && !ct.IsCancellationRequested)
            await WriteChangedFilesAsync(restic, repository, previous?.Id, snapshotId!, ct, lineSink,
                namedLive: liveProgress.NamedFiles <= MaxNamedBackedUpFiles).ConfigureAwait(false);
        if (saved) await changes.SaveAsync(snapshotId!, liveProgress.MeasuredPace).ConfigureAwait(false);
        CleanupResult cleanup = default;
        DateTime? cleanupWaitingSince = null;
        var cleanupRan = false;
        if (status is BackupRunStatus.Success or BackupRunStatus.Warning && !ct.IsCancellationRequested)
        {
            // Restic lets backups share a repository but needs it alone for
            // forget and prune: wait here for the other backups on this
            // destination ("Queued: … before cleanup and checks", U156).
            if (backup.PruneSchedule is null)
                await RepositoryAccess.ExclusiveAsync(ct).ConfigureAwait(false);
            async Task RunCleanup()
            {
                // Never while a snapshot here is mounted or restored (U159):
                // the backup itself only added a snapshot; cleanup catches up
                // after a later backup.
                using var change = SnapshotReaders.TryBeginChange(destination, storageName, out var inUse);
                if (change is null)
                {
                    Announce("[backspace] " + SnapshotReaders.CleanupSkipped(inUse), lineSink);
                    details += " " + SnapshotReaders.CleanupSkipped(inUse);
                    return;
                }
                try
                {
                    Announce(LogSection.Line(backup.Name, "cleanup", destination.Name), lineSink);
                    var prune = NeedsPrune(previousUnfinished || MaintenanceRecords.SpaceToFree(repoId, ct), MaintenanceRecords.LastFullPrune(repoId, ct), DateTime.UtcNow);
                    (var result, cleanup) = await RunDirectRetentionAsync(restic, repoId, repository, planId, backup, destination, storageName, ct, lineSink, prune).ConfigureAwait(false);
                    // A brief cloud-service error is tried again after a wait
                    // (U414: Google Drive answered 500 while the computer's
                    // network dropped); without a network there is no point.
                    for (var retry = 0; retry < BriefErrorRetryDelays.Length && CleanupMayPassLater(result) && !NetworkGone(destination); retry++)
                    {
                        Announce($"[backspace] The cleanup could not reach {destination.Name} ({FirstLine(result.DisplayMessage)}). "
                            + $"Trying again in {HumanFormat.Duration(BriefErrorRetryDelays[retry])} ({retry + 1} of {BriefErrorRetryDelays.Length}).", lineSink);
                        await Task.Delay(BriefErrorRetryDelays[retry], ct).ConfigureAwait(false);
                        (result, cleanup) = await RunDirectRetentionAsync(restic, repoId, repository, planId, backup, destination, storageName, ct, lineSink, prune).ConfigureAwait(false);
                    }
                    if (!result.Held && (result.Status is TerminalStatus.Success || cleanup != default)) Announce(cleanup.Recap(), lineSink);
                    if (result.Held) { }
                    else if (result.Status is TerminalStatus.Success)
                    {
                        cleanupRan = true;
                        MaintenanceRecords.CleanupDone(planId, DateTime.UtcNow, ct);
                    }
                    // Still unreachable: the backup is saved, so the cleanup
                    // waits for the destination, quietly, and runs once it can
                    // be reached or after the next backup (U414, owner 18
                    // December 2026: "build it this way"). One that waited
                    // longer than the backup's quiet period is said.
                    else if (CleanupMayPassLater(result))
                    {
                        var waits = CleanupWaits(backup, destination, planId, result, ct);
                        Announce("[backspace] " + waits.Line, lineSink);
                        if (waits.TooLong)
                        {
                            status = BackupRunStatus.Warning;
                            details += " Backup content completed. " + waits.Line;
                        }
                        else cleanupWaitingSince = waits.Since;
                    }
                    else
                    {
                        status = BackupRunStatus.Warning;
                        details += $" Backup content completed; maintenance reported {result.Status}: {result.DisplayMessage}";
                    }
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex)
                {
                    if (ServiceLocator.Maintenance.IsBlocked) throw;
                    status = BackupRunStatus.Warning;
                    details += " Backup content completed; maintenance failed: " + ex.Message;
                }
            }
            // Checks after each backup are entries of their own (U179): the
            // orchestrator runs them once the backup has ended.
            if (backup.PruneSchedule is null)
                await RunCleanup().ConfigureAwait(false);
            // With its own cleanup schedule, a folder removed from the backup
            // still has its backups removed now (owner, 2 December 2026: "at
            // the next backup run"); the space is freed by that cleanup.
            else if (!MaintenanceRecords.SourcesReconciled(repoId + "|" + backup.Id, SourcesFingerprint(backup), ct))
            {
                try
                {
                    cleanup = cleanup.Plus(new(await ReconcileSourcesAsync(restic, repoId, repository, backup, destination, storageName, ct, lineSink,
                        acting: async () =>
                        {
                            await RepositoryAccess.ExclusiveAsync(ct).ConfigureAwait(false);
                            // Not while a snapshot here is mounted or restored: done at a later backup.
                            return SnapshotReaders.TryBeginChange(destination, storageName, out _);
                        }).ConfigureAwait(false), 0));
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex)
                {
                    if (ServiceLocator.Maintenance.IsBlocked) throw;
                    status = BackupRunStatus.Warning;
                    details += " Backup content completed; matching earlier backups to the backup's folders failed: " + ex.Message;
                }
            }
        }
        var stats = summary is null ? ((int New, int Changed, long Added)?)null : BackupLiveProgress.StatsOf(summary);
        if (snapshotWarning is not null && status == BackupRunStatus.Success) status = BackupRunStatus.Warning;
        return new RunRecord
        {
            Warnings = status == BackupRunStatus.Failed ? new()
                : new[] { snapshotWarning, sourceProblem ?? (details.StartsWith(UnsavedDevicesStart, StringComparison.Ordinal) ? details : null) }.OfType<string>().ToList(),
            BackupId = backup.Id, BackupName = backup.Name, Kind = RunKind.Backup,
            StartedUtc = started, EndedUtc = DateTime.UtcNow, Status = status,
            FilesNew = stats?.New ?? 0, FilesModified = stats?.Changed ?? 0, BytesUploaded = stats?.Added ?? 0,
            SnapshotsRemoved = cleanup.SnapshotsRemoved, BytesFreed = cleanup.BytesFreed,
            CleanupWaitingSinceUtc = cleanupWaitingSince, CleanupRan = cleanupRan,
            CloudOnlySkipped = cloudOnlySkipped, SourceAway = sourceProblem is not null,
            Problems = liveProgress.Problems.ToGroups(),
            Summary = $"Backup result: {terminalStatus}. {details}".Trim(),
            Errors = status == BackupRunStatus.Failed
                ? new() { string.IsNullOrWhiteSpace(details) ? $"Backup result: {terminalStatus}." : details }
                : new(),
            // How restic ended, in numbers (U387): what the retries decide on,
            // rather than its words.
            EngineExitCode = status == BackupRunStatus.Failed ? engine.ExitCode : null,
            EngineSystemError = status == BackupRunStatus.Failed ? engine.SystemError : null,
            EngineLockLost = status == BackupRunStatus.Failed && engine.LockLost,
        };
    }

    /// <summary>A first backup after interrupted attempts (U315): they read
    /// this far, so up to there the data is stored and read again without
    /// upload; the time left counts that part apart. Recorded once a minute.</summary>
    private static void ResumeFirstBackup(BackupLiveProgress progress, string planId, CancellationToken ct)
    {
        var (reached, pace) = MaintenanceRecords.FirstBackupAttempts(planId, ct);
        progress.StoredBefore = reached;
        progress.NewDataPaceBefore = pace;
        progress.Reached = (bytes, newPace) => MaintenanceRecords.FirstBackupReached(planId, bytes, newPace, CancellationToken.None);
    }

    /// <summary>restic's backup itself, with its live progress, and what it
    /// came to (status, display message).</summary>
    /// <summary>macOS and Linux (U338): asks the root helper for a snapshot
    /// of the source. Says in the log what is read from it and what as it is;
    /// a snapshot that should have worked and didn't is the run's warning.</summary>
    private async Task<(Platform.Unix.UnixFileSnapshots.Session? Session, string? Warning)> OpenUnixSnapshotAsync(
        string sourcePath, Action<string>? lineSink, CancellationToken ct)
    {
        var program = Platform.Unix.UnixFileSnapshots.Program;
        if (!Platform.Unix.UnixFileSnapshots.Reachable(program))
        {
            // Without the helper the orchestrator already said what to do
            // where a snapshot is possible; elsewhere there is none to take.
            Announce("[setup] " + UnixSnapshotNotPossible, lineSink);
            return (null, null);
        }
        try
        {
            var session = await Platform.Unix.UnixFileSnapshots.OpenAsync(program!, sourcePath, ct).ConfigureAwait(false);
            // A snapshot that failed says why below, not that none was possible.
            if (session.Snapshotted || session.Errors.Count == 0)
                Announce(!session.Snapshotted ? "[setup] " + UnixSnapshotNotPossible
                    // Made for a backup that started with this one (U382).
                    : session.Shared ? "[setup] Snapshot on: files are read from a snapshot made at "
                        + session.MadeUtc.ToLocalTime().ToString("HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture)
                        + " for a backup that started just before this one, so a file that changes meanwhile is saved as it was then."
                    : "[setup] Snapshot on: files are read from a snapshot taken as the backup started, so a file that changes meanwhile is saved as it was.", lineSink);
            foreach (var note in session.Notes) Announce("[setup] " + note, lineSink);
            foreach (var error in session.Errors) Announce("[backspace] " + error, lineSink);
            return (session, session.Errors.Count > 0 ? string.Join(" ", session.Errors) : null);
        }
        catch (IOException ex)
        {
            var warning = "Backspace couldn't take a snapshot, so files were read as they are: " + ex.Message;
            Announce("[backspace] " + warning, lineSink);
            return (null, warning);
        }
    }

    internal static string UnixSnapshotNotPossible => Platform.PlatformInfo.IsMacOS
        ? "No snapshot: this disk isn't APFS, so files are read as they are."
        : "No snapshot: snapshots need btrfs, ZFS, LVM, or the blksnap module for ext4 and xfs (Settings, Administrator access), so files are read as they are.";

    /// <summary>Set in the background service's backups (U382).</summary>
    internal static ISharedShadowCopies? SharedShadowCopies;

    /// <summary>The service's shared shadow copy of the source, or null for
    /// restic to make its own: outside the service, or when it failed.</summary>
    private async Task<SharedShadowCopy?> OpenSharedShadowCopyAsync(string sourcePath, Action<string>? lineSink, CancellationToken ct)
    {
        if (SharedShadowCopies is not { } sharing) return null;
        try
        {
            var copy = await sharing.OpenAsync(sourcePath, ct).ConfigureAwait(false);
            Announce(copy.Describe(sourcePath), lineSink);
            return copy;
        }
        catch (IOException ex)
        {
            Announce($"[setup] No shared shadow copy ({ex.Message.TrimEnd('.')}): restic makes this backup's own.", lineSink);
            return null;
        }
    }

    private async Task<(string Status, string Details, ResticBackupSummary? Summary, ResticResult Engine)> RunDirectBackupAsync(string restic, string repoId,
        ResticRepository repository, Backup backup, Destination destination, string sourcePath, string planId, string? parentId, BackupLiveProgress liveProgress,
        Action<int> onStarted, CancellationToken ct, Action<string>? lineSink, IEnumerable<string>? snapshotFlags = null, bool readsLive = false)
    {
        // A shadow copy given (U382): restic reads it and makes none itself.
        var snapshotList = snapshotFlags?.ToList();
        var trailing = BackupTrailing(backup, planId, parentId, ownShadowCopy: snapshotList is null || !snapshotList.Contains("--snapshot-map"));
        trailing.AddRange(OwnStorage.Arguments(backup, destination));
        snapshotFlags = snapshotList;
        if (snapshotFlags is not null) trailing.InsertRange(0, snapshotFlags);
        var command = new ResticCommand(restic, repository, BackupArguments(sourcePath), trailing) { ProgressFps = 2 };
        ResticBackupSummary? summary = null;
        BackupLiveProgress.Sample? lastSample = null;
        // A backup whose counts (files and bytes found, files and bytes done)
        // stay frozen while restic runs is stuck, for example on a network that
        // stopped answering (U111). Time waiting for its turn doesn't count;
        // restic reports its progress twice a second. Nor does time asleep: a
        // night's sleep ended the backup as stuck on waking (review, 30
        // December 2026, U463); it then has the whole time again.
        object moved = (SteadyClock.UtcNow, SleepWake.Now());
        void Moved() => Volatile.Write(ref moved, (SteadyClock.UtcNow, SleepWake.Now()));
        var running = 0;
        var filesNamed = 0L;
        var filesRead = 0;
        var metDevice = 0;
        var waited = false;
        EngineStalledException? stall = null;
        var shadowCopyLost = 0;
        var stopWhenShadowCopyLost = backup.UseVss && Platform.PlatformInfo.IsWindows;
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        using var watchEnd = new CancellationTokenSource();
        var watch = Task.Run(async () =>
        {
            var step = TimeSpan.FromMilliseconds(Math.Clamp(ProgressStallLimit.TotalMilliseconds / 4, 25, 5000));
            var looking = Task.CompletedTask;
            while (true)
            {
                try { await Task.Delay(step, watchEnd.Token).ConfigureAwait(false); }
                catch (OperationCanceledException) { return; }
                if (ct.IsCancellationRequested || Volatile.Read(ref running) == 0) continue;
                // On its own: a share that stopped answering holds this for a while.
                if (readsLive && !liveProgress.SourceGone && looking.IsCompleted)
                    looking = Task.Run(() => { if (SourceGone(sourcePath, Volatile.Read(ref filesRead) == 1)) liveProgress.SourceGone = true; });
                var since = Volatile.Read(ref moved);
                var (at, mark) = ((DateTime, SleepWake.Mark))since;
                if (SteadyClock.UtcNow - at < ProgressStallLimit) continue;
                if (SleepWake.SleptSince(mark) > TimeSpan.Zero) { Interlocked.CompareExchange(ref moved, (SteadyClock.UtcNow, SleepWake.Now()), since); continue; }
                stall = Stalled(lineSink, $"The backup made no progress for {Minutes(ProgressStallLimit)}, so Backspace stopped it.");
                stop.Cancel();
                return;
            }
        });
        ct.ThrowIfCancellationRequested();
        MaintenanceRecords.BackupStarted(planId, DateTime.UtcNow, ct);
        ResticResult result;
        try
        {
            result = await RunResticAsync(repoId, command, lineSink, stop.Token, onLine: line =>
            {
                // restic names Windows' device path when it meets a file named
                // like a device (U368), in an error or its own debug lines.
                if (line.Text.Contains(DevicePathMarker, StringComparison.Ordinal)) Volatile.Write(ref metDevice, 1);
                // restic writes a file it couldn't read on its error output. The
                // shadow copy's loss was looked for among its normal output only,
                // so Backspace never backed up again after Windows deleted it
                // (U374, owner's local_c on 2 and 11 December 2026).
                if (NoteFileError(line, liveProgress))
                {
                    // Never read on without the shadow copy (U402): stopped
                    // here, backed up again from a new one.
                    if (stopWhenShadowCopyLost && (liveProgress.ShadowCopyGone || liveProgress.ShadowCopyRefused is not null)
                        && Interlocked.Exchange(ref shadowCopyLost, 1) == 0)
                        stop.Cancel();
                    return;
                }
                if (line.StandardError) return;
                if (line.MessageType == "status")
                {
                    var sample = BackupLiveProgress.FromResticStatus(line.Json);
                    if (sample.FilesDone > 0) Volatile.Write(ref filesRead, 1);
                    if (sample != lastSample) { lastSample = sample; Moved(); }
                    liveProgress.Preparation?.Finished();
                    if (liveProgress.NextStatus(sample, SteadyClock.UtcNow) is { } progressLine)
                        Announce(liveProgress.Preparation is null ? progressLine : BackupPreparation.Rescale(progressLine), lineSink);
                }
                else if (line.MessageType == "summary") summary = BackupLiveProgress.FromResticSummary(line.Json);
                // Each new or changed file as it is backed up, shown with
                // Verbose (U285, owner 29 November 2026: "Verbose doesn't show
                // which files are being backed up. Is it at the end only?").
                else if (line.MessageType == "verbose_status")
                {
                    liveProgress.FileFinished(line.Json);
                    if (BackedUpFileLine(line.Json, ref filesNamed) is { } fileLine) Announce(fileLine, lineSink);
                }
            }, onStarted: pid =>
            {
                Moved();
                Volatile.Write(ref running, 1);
                if (waited) { waited = false; RepositoryAccess.NotWaiting(); }
                onStarted(pid);
            }, heldBack: () => liveProgress.HeldBack?.Invoke(),
            // Another computer checking or cleaning the same storage (U463):
            // waited for, as a check or cleanup waits for a backup, instead of
            // failing. Not a backup that is stuck.
            waitWhileLocked: LockWaitLimit, waiting: () =>
            {
                Volatile.Write(ref running, 0);
                waited = true;
                RepositoryAccess.Waiting(RepositoryAccess.EngineRepositoryReason);
            }).ConfigureAwait(false);
        }
        finally
        {
            watchEnd.Cancel();
            await watch.ConfigureAwait(false);
            liveProgress.NamedFiles = Interlocked.Read(ref filesNamed);
        }
        if (stall is not null && !ct.IsCancellationRequested) throw stall;
        if (readsLive && summary is { } read && SourceGone(sourcePath, read.TotalFilesProcessed > 0)) liveProgress.SourceGone = true;
        // Stopped because the shadow copy went (U402): no snapshot is saved,
        // the caller backs up again from a new one.
        if (Volatile.Read(ref shadowCopyLost) == 1 && !ct.IsCancellationRequested && !(summary?.SnapshotId is not null && result.ExitCode is 0 or 3))
        {
            liveProgress.ShadowCopyStopped = true;
            return (TerminalStatus.SystemCancelled, "", null, result);
        }
        var (status, details) = BackupOutcome(result, summary);
        // Which files, and why, rather than "some files" (U375).
        if (status == TerminalStatus.Warning)
            details = WarningText(liveProgress) ?? details;
        // restic on Windows saves a file named like a device ("nul") as that
        // device, without its contents, and still ends without errors (U368).
        // It says so only in passing: the new snapshot names each such file.
        if (status == TerminalStatus.Success && Volatile.Read(ref metDevice) == 1 && summary?.SnapshotId is { } savedSnapshot)
        {
            var devices = await SavedAsDevicesAsync(restic, repository, savedSnapshot, sourcePath, ct).ConfigureAwait(false);
            if (devices.Count > 0)
            {
                (status, details) = (TerminalStatus.Warning, UnsavedDevicesText(devices));
                Announce("[backspace] " + details, lineSink);
            }
        }
        return (status, details, summary, result);
    }

    /// <summary>What restic writes for Windows' device path (\\?\UNC\.\NUL)
    /// when a file has a device's name.</summary>
    internal const string DevicePathMarker = @"\\?\UNC\.\";

    /// <summary>The source's files that a snapshot holds as devices: on
    /// Windows, files named like a device whose contents restic did not save
    /// (U368). Shown as Windows paths.</summary>
    private async Task<IReadOnlyList<string>> SavedAsDevicesAsync(string restic, ResticRepository repository, string snapshotId, string sourcePath, CancellationToken ct)
    {
        var rootBound = "/" + SourcePathToSnapshotPrefix(sourcePath);
        var listing = new SnapshotTreeListing(rootBound, snapshotId);
        var start = ResticRunner.StartInfo(new ResticCommand(restic, repository, ["ls", "--json", "--no-lock", "--recursive"], ["--", snapshotId, rootBound]));
        try
        {
            var result = await StreamingRestoreProcess.RunAsync(start, listing.Accept, ct, operationName: "snapshot listing", includeStandardOutput: false, maximumLine: StreamingRestoreProcess.SnapshotListingLineCharacters).ConfigureAwait(false);
            if (result.Cancelled || !listing.IsComplete) return [];
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _log.Warning(ex, "Could not list the new snapshot's devices");
            return [];
        }
        return listing.Nodes.Where(n => n.Special is "chardev" or "dev")
            .Select(n => Path.Combine(sourcePath, n.Path.Replace('/', Path.DirectorySeparatorChar))).ToArray();
    }

    private const string UnsavedDevicesStart = "The contents of ";

    internal static string UnsavedDevicesText(IReadOnlyList<string> items)
    {
        var named = string.Join(", ", items.Take(5)) + (items.Count > 5 ? $" and {items.Count - 5:N0} more" : "");
        return items.Count == 1
            ? $"The contents of {named} are not in the backup: its name is one Windows keeps for a device, and restic saved the device instead. Rename it (for example to nul.txt) and the next backup saves it."
            : $"The contents of {items.Count:N0} files are not in the backup ({named}): their names are ones Windows keeps for devices, and restic saved the devices instead. Rename them (for example nul to nul.txt) and the next backup saves them.";
    }

    /// <summary>A backup with warnings in plain words: the shadow copy Windows
    /// couldn't make (U402), then the files not read (U375); null for neither.</summary>
    internal static string? WarningText(BackupLiveProgress progress)
    {
        var unread = progress.UnreadText();
        return progress.ShadowCopyRefused is { } refused ? (unread is null ? refused : refused + " " + unread) : unread;
    }

    /// <summary>How long a backup waits before a new shadow copy after
    /// Windows deleted or refused one (U402, owner: "Just retry every minute").</summary>
    internal static TimeSpan ShadowCopyRetryDelay = TimeSpan.FromMinutes(1);

    internal enum ShadowCopyStep { Retry, NoRoom, GiveUp }

    /// <summary>After Windows deleted a backup's shadow copy, or refused one
    /// (U402): no room for shadow copies (volsnap events 35 and 36, or VSS
    /// saying so) is the person's to fix; anything else, a busy disk most of
    /// all, is tried again until <paramref name="until"/>.</summary>
    internal static ShadowCopyStep ShadowCopyNext(WindowsShadowCopyLoss.Loss? loss, string? refused, DateTime nowUtc, DateTime until)
        => loss is { EventId: 35 or 36 } || refused?.Contains("VSS_E_INSUFFICIENT_STORAGE", StringComparison.Ordinal) == true ? ShadowCopyStep.NoRoom
            : nowUtc >= until ? ShadowCopyStep.GiveUp
            : ShadowCopyStep.Retry;

    /// <summary>Tried again until the backup's next scheduled time, when it
    /// starts afresh anyway; at least 15 minutes, at most 6 hours (a backup
    /// with no schedule: 6 hours).</summary>
    internal static DateTime ShadowCopyRetryUntil(Backup backup, DateTime nowUtc)
    {
        var next = backup.Schedule is { } schedule ? SchedulePlanner.NextAfter(schedule, nowUtc) : null;
        var until = next ?? nowUtc.AddHours(6);
        return until < nowUtc.AddMinutes(15) ? nowUtc.AddMinutes(15) : until > nowUtc.AddHours(6) ? nowUtc.AddHours(6) : until;
    }

    /// <summary>"C:" for a source on C:.</summary>
    internal static string VolumeOf(string sourcePath) => (Path.GetPathRoot(sourcePath) ?? sourcePath).TrimEnd('\\', '/');

    /// <summary>No room for the shadow copy: skipped, for the person to fix (U402).</summary>
    internal static string ShadowCopyNoRoomText(string volume, string reason)
        => $"Windows had no room for a shadow copy of {volume} ({reason}), so this backup was skipped: Backspace never reads the files without one. Free space on {volume}, or give shadow copies more room (System Protection, Configure, Max Usage).";

    /// <summary>A busy disk that never let a shadow copy last (U402).</summary>
    internal static string ShadowCopyGaveUpText(string volume, int tries)
        => $"Windows kept deleting the shadow copy of {volume} while the disk was busy, so this backup was skipped after {tries:N0} tries a minute apart: Backspace never reads the files without one. The next scheduled backup tries again.";

    /// <summary>restic's record of a file it couldn't read, on its error
    /// output: counted, and a shadow copy's file counted apart (U374). False
    /// for any other line.</summary>
    internal static bool NoteFileError(ResticLine line, BackupLiveProgress progress)
    {
        if (line.MessageType != "error") return false;
        var described = ResticFileError.Describe(line.Json);
        // Windows' own words are in its language: the event log says whether
        // the shadow copy went (WindowsShadowCopyLoss).
        if (described is not { IsFile: false } && line.Text.Contains("HarddiskVolumeShadowCopy", StringComparison.OrdinalIgnoreCase))
            Interlocked.Increment(ref progress.ShadowCopyErrors);
        if (described is { ShadowCopyRefused: true } refused) Interlocked.CompareExchange(ref progress.ShadowCopyRefused, refused.Reason, null);
        // A file the shadow copy no longer has: Windows deleted it (not the
        // copy restic deletes itself at the end, nor a file it may not read).
        if (described is { ShadowCopyGone: true, IsFile: true }) progress.ShadowCopyGone = true;
        if (described is { IsFile: true } d) progress.NoteUnread(d);
        return true;
    }

    /// <summary>What a backup's restic run comes to: exit
    /// code 0 with a summary is a success, 3 with a snapshot a backup with
    /// warnings (some files could not be read), a stop Backspace asked for is
    /// STATUS_USER_CANCELLED (<see cref="WasStoppedOnRequest"/>), anything else
    /// a failure carrying restic's own reason.</summary>
    internal static (string Status, string Details) BackupOutcome(ResticResult result, ResticBackupSummary? summary)
    {
        // A backup that completed as the stop arrived keeps its result.
        var completed = summary?.SnapshotId is not null && result.ExitCode is 0 or 3;
        if (result.Cancelled && !completed) return (TerminalStatus.UserCancelled, "Stopped on request.");
        return result.ExitCode switch
        {
            0 when summary is not null => (TerminalStatus.Success,
                summary.SnapshotId is null ? "No snapshot added, possibly due to no changes in the source data." : ""),
            3 when summary?.SnapshotId is not null => (TerminalStatus.Warning, "Partial backup, some files may not have been read completely."),
            0 or 3 => (TerminalStatus.Error, "restic ended without reporting a completed backup, so no snapshot is confirmed. " + result.ErrorText),
            // restic stops itself when it cannot renew its lock on the
            // storage for about 20 minutes (U387): a failed connection, not
            // Windows or another program. The backup is tried again.
            _ when result.LockLost => (TerminalStatus.Error, LockLostText + " " + result.ErrorText),
            130 => (TerminalStatus.SystemCancelled, "restic was stopped before it finished, by Windows or another program. " + result.ErrorText),
            _ => (TerminalStatus.Error, result.ErrorText),
        };
    }

    /// <summary>Why a backup stopped when restic lost its lock on the storage (U387).</summary>
    internal const string LockLostText = "The connection to the backup storage failed for too long, so restic could not keep its lock there and stopped the backup to keep the storage safe.";

    /// <summary>restic's verbose level 2 reports each file as it is done
    /// (U285): the run's log names the new and changed ones.</summary>
    internal static IReadOnlyList<string> BackupArguments(string sourcePath) => ["backup", "--json", "--verbose=2", sourcePath];

    /// <summary>At most this many backed-up files are named in a run's log; the
    /// count after it says how many more there were.</summary>
    internal const long MaxNamedBackedUpFiles = 100_000;

    /// <summary>"[file] New · C:\Users\me\a.docx · 1.2 MB" for a file restic
    /// has just backed up, new or changed (restic's verbose_status, level 2);
    /// null for an unchanged file, a folder, or past the first
    /// <see cref="MaxNamedBackedUpFiles"/>, after a last line that says so.</summary>
    internal static string? BackedUpFileLine(System.Text.Json.JsonElement status, ref long named)
    {
        if (status.ValueKind != System.Text.Json.JsonValueKind.Object
            || !status.TryGetProperty("action", out var a) || a.GetString() is not ("new" or "modified") || !status.TryGetProperty("item", out var i)
            || i.GetString() is not { Length: > 0 } item || item[^1] is '/' or '\\')
            return null;
        if (++named > MaxNamedBackedUpFiles)
            return named == MaxNamedBackedUpFiles + 1 ? $"[file] … more new or changed files are backed up; the first {MaxNamedBackedUpFiles:N0} are named above." : null;
        // restic names a Windows path /C/Users/…: shown as Windows does.
        if (item.Length >= 3 && item[0] == '/' && char.IsAsciiLetter(item[1]) && item[2] == '/')
            item = char.ToUpperInvariant(item[1]) + ":\\" + item[3..].Replace('/', '\\');
        // What it added to the storage (restic's data_size_in_repo, after
        // deduplication and compression): the part of it not already stored
        // (owner, 2 December 2026, U298). Older restic gives only data_size.
        var size = status.TryGetProperty("data_size_in_repo", out var r) && r.TryGetInt64(out var stored) ? " · " + HumanFormat.Size(stored) + " uploaded"
            : status.TryGetProperty("data_size", out var d) && d.TryGetInt64(out var bytes) ? " · " + HumanFormat.Size(bytes) : "";
        return $"[file] {(a.GetString() == "new" ? "New" : "Changed")} · {item}{size}";
    }

    /// <summary>The options after the repository's: the plan's labels and
    /// parent, then the backup's own options and its exclude file (U151).</summary>
    internal static List<string> BackupTrailing(Backup backup, string planId, string? parentId, bool ownShadowCopy = true)
    {
        var trailing = new List<string>();
        // With App caches and temporary files ticked (U468): MarkedCaches.
        if (MarkedCaches.AreLeftOut(backup.FiltersText)) trailing.Add(MarkedCaches.Flag);
        trailing.AddRange(["--tag", "plan:" + planId, "--tag", "created-by:" + InstanceTag]);
        if (parentId is not null) { trailing.Add("--parent"); trailing.Add(parentId); }
        trailing.AddRange(BuildBackupFlags(backup, ownShadowCopy));
        trailing.Add(FilterTranslator.ExcludeFileFlag);
        trailing.Add(ExcludeFilePath(planId));
        return trailing;
    }

    /// <summary>The repository description restic gets: built from the
    /// destination and the vault for each operation (the address, its environment, the password, and the
    /// options for every command).</summary>
    internal ResticRepository BuildResticRepository(Destination destination, Backup? backup)
    {
        var password = destination.StoragePasswordRef is null ? "" : _secrets.Get(destination.StoragePasswordRef);
        var rclonePath = RcloneConfigBuilder.DefaultPath;
        if (RcloneConfigBuilder.NeedsRcloneRemote(destination))
            rclonePath = new RcloneConfigBuilder(_secrets).MaterialiseDestination(destination, ServiceLocator.Config?.Current?.RcloneOAuthApps);
        var resticEnv = ResticUriResolver.Resolve(destination, _secrets, rclonePath);
        return new ResticRepository(resticEnv.Uri, password, resticEnv.Env.ToList(), BuildRepoFlagsForBackup(backup, destination));
    }

    /// <summary>The restic to run, after making sure this build's engines are
    /// here (releases fetch them on first use, and again on a new computer).</summary>
    private async Task<string> ResticBinaryAsync(CancellationToken ct)
    {
        await EngineInstallation.EnsureAsync(null, ct).ConfigureAwait(false);
        var binary = _resticOverride ?? AppPaths.ResticBinary;
        if (!File.Exists(binary))
            throw new EngineBinaryMissingException("A required backup component is missing. Restart Backspace while online to download it again. " +
                "Your Backspace.config folder is not affected.", binary);
        return binary;
    }

    /// <summary>Runs a restic command for this repository. One that could not
    /// lock the repository (exit code 11) gets one <c>restic unlock</c>, which
    /// removes stale locks only (never <c>--remove-all</c>), and one more try;
    /// a live lock survives and the second refusal stands.
    /// <para>With <paramref name="waitWhileLocked"/> (checks and cleanup, which
    /// need the repository alone, and backups, which wait for those), a live
    /// lock is waited out instead: another
    /// operation is using the repository (a restore, a test restore, a backup,
    /// perhaps on another computer), so the command tries again each minute, up
    /// to that long (U215: a check failed while a test restore was reading).
    /// <paramref name="waiting"/> hears each wait.</para></summary>
    private async Task<ResticResult> RunResticAsync(string repoId, ResticCommand command, Action<string>? lineSink, CancellationToken ct,
        Action<ResticLine>? onLine = null, Action<int>? onStarted = null, bool gated = true, bool lockRecovery = true, Action? heldBack = null,
        TimeSpan? waitWhileLocked = null, Action? waiting = null)
    {
        var started = DateTime.UtcNow;
        // Listed before the prune waits for anything (see HalfWrittenFiles),
        // off the window's thread: a network folder can take its time.
        var halfWritten = command.Arguments[0] == PruneCommand
            ? await Task.Run(() => HalfWrittenFiles.In(command.Repository.Uri, ct), ct).ConfigureAwait(false) : [];
        for (var attempt = 0; ; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            // A lock that will be handled is no error yet (U231).
            var retried = lockRecovery && (attempt == 0 || waitWhileLocked is { } wait && DateTime.UtcNow - started < wait);
            var result = await RunResticOnceAsync(repoId, retried ? command with { LockIsRetried = true } : command,
                lineSink, ct, onLine, onStarted, gated, heldBack).ConfigureAwait(false);
            if (result.Succeeded) HalfWrittenFiles.Remove(halfWritten, line => Announce(line, lineSink));
            if (!lockRecovery || result.Cancelled || result.ExitCode != 11) return result;
            if (attempt == 0)
            {
                Announce("[backspace] The repository is locked. Removing locks left by operations that no longer run (never one in use), then trying again.", lineSink);
                var unlock = await RunResticOnceAsync(repoId, new ResticCommand(command.Binary, command.Repository, ["unlock"]) { OutputToTranscript = true },
                    lineSink, ct, null, null, gated, heldBack).ConfigureAwait(false);
                if (!unlock.Succeeded) return unlock;
                continue;
            }
            if (waitWhileLocked is not { } limit || DateTime.UtcNow - started >= limit) return result;
            // A lock left by a computer that went down counts as left behind
            // only half an hour later: looked at again now and then (U463).
            if (attempt % 10 == 0)
                await RunResticOnceAsync(repoId, new ResticCommand(command.Binary, command.Repository, ["unlock"]) { OutputToTranscript = true },
                    lineSink, ct, null, null, gated, heldBack).ConfigureAwait(false);
            Announce("[backspace] The repository is in use by another operation (a restore, a backup or a check, perhaps on another computer); trying again in a minute.", lineSink);
            waiting?.Invoke();
            await Task.Delay(LockWaitInterval, ct).ConfigureAwait(false);
        }
    }

    /// <summary>How long a backup, check or cleanup waits for a repository in use,
    /// and how often it tries again (U215).</summary>
    internal static TimeSpan LockWaitLimit = TimeSpan.FromHours(3);
    internal static TimeSpan LockWaitInterval = TimeSpan.FromMinutes(1);

    // This process runs one task per repository: a backup waiting here is
    // not running, and its card says
    // so (U156). Backups to the same destination stay queued in one process,
    // as before (owner's answer to U175's question 6).
    private async Task<ResticResult> RunResticOnceAsync(string repoId, ResticCommand command, Action<string>? lineSink, CancellationToken ct,
        Action<ResticLine>? onLine, Action<int>? onStarted, bool gated, Action? heldBack)
    {
        var gate = gated ? _repoTaskGates.GetOrAdd(repoId, _ => new SemaphoreSlim(1, 1)) : null;
        if (gate is not null && !await gate.WaitAsync(0, ct).ConfigureAwait(false))
        {
            heldBack?.Invoke();
            RepositoryAccess.Waiting(RepositoryAccess.EngineRepositoryReason);
            try { await gate.WaitAsync(ct).ConfigureAwait(false); }
            finally { RepositoryAccess.NotWaiting(); }
        }
        // A command that may change the repository (it takes a lock: a backup,
        // a forget, a prune) makes the listing kept of it out of date, from
        // its start to its end (U426).
        var changes = !command.Arguments.Contains("--no-lock");
        if (changes) ForgetListing(repoId);
        try
        {
            var removes = command.Name == "forget" && !command.Arguments.Contains("--dry-run") ? new SnapshotListStore.ForgetReader() : null;
            var result = await ResticRunner.RunAsync(command, removes is null ? onLine : line => { if (!line.StandardError) removes.Accept(line.Text); onLine?.Invoke(line); },
                line => Announce(line, lineSink), ct, onStarted).ConfigureAwait(false);
            if (result.Succeeded) KeepSavedList(repoId, command, removes);
            try { ResticCommandFinished?.Invoke(command, result); } catch (Exception ex) { _log.Debug(ex, "restic command observer failed"); }
            return result;
        }
        finally
        {
            if (changes) ForgetListing(repoId);
            gate?.Release();
        }
    }

    /// <summary>What a cleanup removed or relabelled leaves the saved list of
    /// what the destination holds (<see cref="SnapshotListStore"/>).</summary>
    private static void KeepSavedList(string repoId, ResticCommand command, SnapshotListStore.ForgetReader? removes)
    {
        var ids = command.Arguments.Skip(1).Where(IsValidSnapshotId).ToList();
        if (removes is not null)
        {
            var store = SnapshotListStore.ForOwner();
            if (ids.Count > 0) store.Removed(repoId, ids);
            // By rules: restic says which. Not understood, the list is read
            // again the next time the destination is.
            else if (removes.Ids is { } removed) store.Removed(repoId, removed);
            else store.Forget(repoId);
        }
        else if (command.Name == "tag" && command.Arguments is [_, "--add", var added, "--remove", var gone, ..])
            SnapshotListStore.ForOwner().Relabelled(repoId, added, gone, ids);
    }

    /// <summary>The error a restic failure before the backup becomes: a wrong
    /// password is final (no retry with the same password); restic's own words
    /// stay in the message, so a missing repository or an offline network is
    /// classified as before.</summary>
    internal static Exception ResticFailure(string what, ResticResult result) => EngineErrorClassifier.NeedsPlainHttp(result.ErrorText)
        ? new EngineRunFailedException(EngineErrorClassifier.NoHttps + result.ErrorText, result.ExitCode, result.SystemError, result.LockLost)
        : result.ExitCode == 12
        ? new EngineAuthFailedException(what + " " + result.ErrorText)
        : new EngineRunFailedException(what + " " + (result is { ExitCode: 0, CutLineLimit: { } limit }
            // Its answer was too large to read, not a failure of restic (U428).
            ? $"restic's answer was larger than the {limit / (1024 * 1024.0):0.#} MiB Backspace reads in one line."
            : result.ErrorText), result.ExitCode, result.SystemError, result.LockLost);

    // ---- the repository ----

    /// <summary>Makes sure the repository exists: for a repository this computer has
    /// not used yet, <c>restic cat config</c> (it exists), and only when restic
    /// says there is no repository (exit code 10), <c>restic init</c>. A
    /// repository this computer knows is not asked again (one restic start and
    /// several round trips on a cloud destination); if it is gone, restic's
    /// backup says so, and nothing creates it again in its place.
    /// <c>cat config</c> takes no lock (U188): a lock left by a stopped run
    /// once failed it outright, before the backup's own lock recovery
    /// (<see cref="RunResticAsync"/>) could remove it.</summary>
    private async Task EnsureRepositoryAsync(string restic, string repoId, ResticRepository repository, Destination destination,
        CancellationToken ct, Action<string>? lineSink, bool mayCreate = true)
    {
        var setting = RepositorySetting(destination);
        if (KnownRepositories.Knows(repoId, repository.Uri, setting, ct)) { KnownRepositories.KeepSetting(repoId, setting, ct); return; }
        // Seen before in the same folder of a drive now at another letter: a
        // repository missing there is not created again.
        var samePlace = KnownRepositories.SameFolderOtherLetter(repoId, repository.Uri, DriveFollowsName(destination), setting, ct);
        var config = await RunResticAsync(repoId, new ResticCommand(restic, repository, ["cat", "--no-lock", "config"]) { CaptureOutput = 64 * 1024 },
            lineSink, ct, gated: false, lockRecovery: false).ConfigureAwait(false);
        if (config.Cancelled) throw new OperationCanceledException(ct);
        if (config.Succeeded) { KnownRepositories.Remember(repoId, RepositoryId(config.Output), repository.Uri, ct, setting); return; }
        // U045: a repository this backup's password does not open.
        if (config.ExitCode == 12) throw new EngineRepositoryInitializationException(AnotherBackupMessage + config.ErrorText, new IOException(config.ErrorText));
        if (config.ExitCode != 10) throw ResticFailure("The backup engine could not open this destination's repository.", config);
        // No repository, or a place restic could not look at (an unreachable
        // share, access denied)? The system's error code tells, in any
        // language (U387): nothing is created where restic could not look.
        if (config.SystemError is { } code && EngineErrorClassifier.FromSystemError(code) is not null)
            throw ResticFailure("The backup engine could not reach this destination's repository.", config);
        // Only a backup creates a repository: a check or cleanup of a place
        // without one says so (local_dropbox's cleanups ran restic init on a
        // drive that was not connected, 16, 17 and 24 November 2026).
        if (!mayCreate) throw new IOException(NoRepositoryMessage + config.ErrorText);
        if (samePlace) throw new IOException(MissingRepositoryMessage + config.ErrorText);
        // One backup at a time prepares a repository (RepositoryAccess's setup
        // gate): two creating one at once each wrote their own key (E64).
        var init = await RunResticAsync(repoId, new ResticCommand(restic, repository, ["init", "--json"]) { CaptureOutput = 64 * 1024 },
            lineSink, ct, gated: false, lockRecovery: false).ConfigureAwait(false);
        if (init.Cancelled) throw new OperationCanceledException(ct);
        if (init.Succeeded)
        {
            KnownRepositories.Remember(repoId, RepositoryId(init.Output), repository.Uri, ct, setting);
            // Known to hold nothing yet, without reading it (U367).
            SnapshotListStore.ForOwner().Write(repoId, destination, [], DateTime.UtcNow);
            Announce($"[setup] New repository created in «{destination.Name}».", lineSink);
            return;
        }
        // Created meanwhile by another program? Asked of the storage, not
        // read from restic's words (U387): use it if it opens.
        var again = await RunResticAsync(repoId, new ResticCommand(restic, repository, ["cat", "--no-lock", "config"]) { CaptureOutput = 64 * 1024 },
            lineSink, ct, gated: false, lockRecovery: false).ConfigureAwait(false);
        if (again.Cancelled) throw new OperationCanceledException(ct);
        if (again.Succeeded) { KnownRepositories.Remember(repoId, RepositoryId(again.Output), repository.Uri, ct, setting); return; }
        if (again.ExitCode == 12) throw new EngineRepositoryInitializationException(AnotherBackupMessage + again.ErrorText, new IOException(again.ErrorText));
        // Part of a repository without its configuration (a setup cut short):
        // told by restic's exit code 14 (patch 0008, U387), never set up again.
        if (init.ExitCode == ResticRunner.AlreadyInitializedExitCode)
            throw new EngineRepositoryInitializationException(UnfinishedSetupMessage + init.ErrorText, new IOException(init.ErrorText));
        throw ResticFailure("The backup engine could not create a repository at this destination.", init);
    }

    /// <summary>restic's id for a repository, from <c>cat config</c> or
    /// <c>init --json</c>, or null.</summary>
    internal static string? RepositoryId(string output)
    {
        try
        {
            var text = output.Trim();
            if (!text.StartsWith('{')) return null;
            using var json = JsonDocument.Parse(text);
            return json.RootElement.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.String ? id.GetString() : null;
        }
        catch (JsonException) { return null; }
    }

    // ---- the parent ----

    /// <summary>
    /// The previous snapshot of this plan: restic's <c>--parent</c>, the log's
    /// "Previous backup" line, the change plan and the changed-files list.
    /// The owner's answer to U175's question 4 (10 November 2026): the
    /// snapshot this plan's last finished backup made is remembered
    /// (<see cref="MaintenanceRecords.RememberedSnapshot"/>). restic reads that
    /// one snapshot (no lock, no list of the other snapshots) and it is used
    /// when it is still there, carries this plan's two labels, and holds these
    /// folders from this computer. Otherwise (none remembered, the previous
    /// backup did not finish, restic could not read it, or it is gone or
    /// another's) the plan's snapshots are listed and the latest is taken.
    /// </summary>
    internal async Task<(string Id, DateTime When)?> ChooseParentAsync(string restic, string repoId, ResticRepository repository,
        string planId, string sourcePath, bool previousUnfinished, CancellationToken ct, Action<string>? lineSink)
    {
        var remembered = previousUnfinished ? null : MaintenanceRecords.RememberedSnapshot(planId, ct);
        // The previous backup could not read every file (a shadow copy Windows
        // deleted, files in use): compared with it, every file it missed was
        // "new" again, read again in full, and listed as added (owner, 2
        // December 2026: 192,849 "new" files already backed up, in 1h 56m).
        // The latest backup that read every file is the parent instead.
        if (!previousUnfinished && MaintenanceRecords.ParentInsteadOfIncomplete(planId, ct) is { } complete && complete != remembered)
        {
            var (snapshot, problem) = await ReadRememberedAsync(restic, repoId, repository, planId, sourcePath, complete, ct, lineSink).ConfigureAwait(false);
            if (snapshot is not null)
            {
                Announce($"[backspace] The previous backup could not read every file: this one compares with snapshot {complete[..8]}, the latest that did.", lineSink);
                return snapshot;
            }
            Announce($"[backspace] The latest complete backup (snapshot {complete[..8]}) {problem}: comparing with the previous backup instead.", lineSink);
        }
        if (remembered is not null)
        {
            var (snapshot, problem) = await ReadRememberedAsync(restic, repoId, repository, planId, sourcePath, remembered, ct, lineSink).ConfigureAwait(false);
            if (snapshot is not null) return snapshot;
            Announce($"[backspace] The previous backup Backspace remembered (snapshot {remembered[..8]}) {problem}: reading the list of this backup's snapshots instead.", lineSink);
        }
        return await LatestPlanSnapshotAsync(restic, repoId, repository, planId, sourcePath, ct, lineSink).ConfigureAwait(false);
    }

    private async Task<((string Id, DateTime When)? Snapshot, string? Problem)> ReadRememberedAsync(string restic, string repoId,
        ResticRepository repository, string planId, string sourcePath, string remembered, CancellationToken ct, Action<string>? lineSink)
    {
        (string Id, DateTime When)? found = null;
        string? problem = null;
        var answered = false;
        var command = new ResticCommand(restic, repository, ["snapshots", "--json", "--no-lock"], [remembered]) { MaximumLine = 64 << 20 };
        var result = await RunResticAsync(repoId, command, lineSink, ct, onLine: line =>
        {
            if (line.StandardError || line.Json.ValueKind != JsonValueKind.Array) return;
            answered = true;
            (found, problem) = CheckRemembered(line.Json, remembered, planId, sourcePath, ThisHost());
        }, gated: false, lockRecovery: false).ConfigureAwait(false);
        if (result.Cancelled) throw new OperationCanceledException(ct);
        // The repository itself refused (wrong password, gone): listing would
        // fail the same way.
        if (result.ExitCode is 10 or 12) throw ResticFailure("The backup engine could not read this destination's repository.", result);
        if (!result.Succeeded) return (null, $"could not be read (restic exit code {result.ExitCode})");
        if (!answered) return (null, "could not be read");
        return (found, problem);
    }

    /// <summary>This plan's latest snapshot that has files, complete or not,
    /// and how many; null when none has, or when that can't be told.</summary>
    private async Task<(string Id, long Files)?> LastWithFilesAsync(string restic, string repoId, ResticRepository repository, string planId, string? previousId,
        CancellationToken ct, Action<string>? lineSink)
    {
        // The one kept already, while the source stays empty or gone: the backups
        // since then hold part of it at most. Then newest first.
        var known = new[] { MaintenanceRecords.LastWithFiles(planId, ct), MaintenanceRecords.RememberedSnapshot(planId, ct),
            MaintenanceRecords.LastCompleteSnapshot(planId, ct), previousId }.OfType<string>().Distinct(StringComparer.Ordinal).ToList();
        if (known.Count == 0) return null;
        var files = new Dictionary<string, long>(StringComparer.Ordinal);
        await RunResticAsync(repoId, new ResticCommand(restic, repository, ["snapshots", "--json", "--no-lock"], known) { MaximumLine = 64 << 20 }, lineSink, ct, onLine: line =>
        {
            if (line.StandardError || line.Json.ValueKind != JsonValueKind.Array) return;
            foreach (var snapshot in line.Json.EnumerateArray())
                if (snapshot.ValueKind == JsonValueKind.Object && Text(snapshot, "id") is { } id && snapshot.TryGetProperty("summary", out var made)
                    && made.ValueKind == JsonValueKind.Object && made.TryGetProperty("total_files_processed", out var count) && count.TryGetInt64(out var n))
                    files[id] = n;
        }, gated: false, lockRecovery: false).ConfigureAwait(false);
        foreach (var id in known)
            if (files.GetValueOrDefault(id) > 0) return (id, files[id]);
        return null;
    }

    private const string EmptySourceEnd = "Cleanup keeps the last backup that has them.";

    /// <summary>Whether restic reads the source itself, not a snapshot of it,
    /// so that it can go while it is read. On Windows with shadow copies on,
    /// only a network share is (U402).</summary>
    private static bool ReadsLive(Backup backup, string sourcePath, bool snapshotted)
        => Platform.PlatformInfo.IsWindows ? !backup.UseVss || OnNetwork(sourcePath) : !snapshotted;

    private static bool OnNetwork(string path)
    {
        try { return path.StartsWith(@"\\", StringComparison.Ordinal) || Path.GetPathRoot(path) is { Length: > 0 } root && new DriveInfo(root).DriveType == DriveType.Network; }
        catch (Exception ex) when (ex is ArgumentException or IOException) { return false; }
    }

    /// <summary>The source is no longer there, or is an empty folder though
    /// files were read from it (macOS and Linux: the folder a drive was
    /// mounted at).</summary>
    internal static bool SourceGone(string sourcePath, bool filesRead)
    {
        try
        {
            if (!Directory.Exists(sourcePath)) return !File.Exists(sourcePath);
            return filesRead && !Directory.EnumerateFileSystemEntries(sourcePath).Any();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    internal static string SourceGoneText(string sourcePath, bool earlierKept)
        => $"{sourcePath} was disconnected or moved while it was being backed up, so this backup may miss files. Check that it is back, then back up again."
            + (earlierKept ? " Cleanup keeps the last backup made before that." : "");

    internal static string EmptySourceText(string sourcePath, long before)
        => $"{sourcePath} holds no file to back up, and the backup before had {before:N0} {(before == 1 ? "file" : "files")}. If it is on another disk, or its files were moved, "
            + "check that they are back. " + EmptySourceEnd;

    /// <summary>The host name restic writes into a snapshot.</summary>
    internal static string ThisHost()
    {
        if (Environment.GetEnvironmentVariable("RESTIC_HOST") is { Length: > 0 } host) return host;
        try { return System.Net.Dns.GetHostName(); }
        catch (System.Net.Sockets.SocketException) { return Environment.MachineName; }
    }

    /// <summary>Whether <c>restic snapshots --json &lt;id&gt;</c>'s answer
    /// confirms the remembered snapshot: there, both of this plan's labels,
    /// exactly this source folder, this computer. Gives the snapshot, or why
    /// not. restic answers an id it cannot load (removed, or damaged) with an
    /// empty list and exit code 0, saying why on its error output.</summary>
    internal static ((string Id, DateTime When)? Snapshot, string? Problem) CheckRemembered(JsonElement answer, string id, string planId,
        string sourcePath, string host)
    {
        if (answer.ValueKind != JsonValueKind.Array) return (null, "could not be read");
        foreach (var snapshot in answer.EnumerateArray())
        {
            if (snapshot.ValueKind != JsonValueKind.Object || Text(snapshot, "id") != id) continue;
            var tags = Strings(snapshot, "tags");
            if (!tags.Contains("plan:" + planId, StringComparer.Ordinal) || !tags.Contains("created-by:" + InstanceTag, StringComparer.Ordinal))
                return (null, "belongs to another backup");
            var paths = Strings(snapshot, "paths");
            if (paths.Count != 1 || !SamePath(paths[0], sourcePath)) return (null, "holds other folders");
            if (!string.Equals(Text(snapshot, "hostname"), host, StringComparison.OrdinalIgnoreCase)) return (null, "was made on another computer");
            if (!DateTimeOffset.TryParse(Text(snapshot, "time"), System.Globalization.CultureInfo.InvariantCulture,
                    System.Globalization.DateTimeStyles.None, out var time)) return (null, "has no readable time");
            return ((id, time.UtcDateTime), null);
        }
        return (null, "is not in the repository any more, or could not be read");
    }

    private static string? Text(JsonElement element, string name)
        => element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static List<string> Strings(JsonElement element, string name)
        => element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Array
            ? value.EnumerateArray().Where(v => v.ValueKind == JsonValueKind.String).Select(v => v.GetString()!).ToList()
            : new List<string>();

    /// <summary>The same folder as restic stores it (absolute, without a
    /// trailing separator but for a drive's root).</summary>
    internal static bool SamePath(string stored, string sourcePath)
    {
        static string Normal(string path)
        {
            try { return Path.TrimEndingDirectorySeparator(Path.GetFullPath(path)); }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { return path; }
        }
        var (a, b) = (Normal(stored), Normal(sourcePath));
        if (string.Equals(a, b, StringComparison.Ordinal)) return true;
        if (!string.Equals(a, b, StringComparison.OrdinalIgnoreCase)) return false;
        if (OperatingSystem.IsWindows()) return true;
        // U331: macOS's disks (and some Linux ones) don't tell names apart by
        // case either: the folder decides, as found on the disk.
        return ActualPath(a) is { } real && string.Equals(real, ActualPath(b), StringComparison.Ordinal);
    }

    /// <summary>The path as the disk spells it: each name as listed in its
    /// folder (the one spelled exactly so, or the only one differing by case);
    /// null when a folder isn't there.</summary>
    internal static string? ActualPath(string path)
    {
        try
        {
            var root = Path.GetPathRoot(path);
            if (string.IsNullOrEmpty(root)) return null;
            var real = root;
            foreach (var name in path[root.Length..].Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries))
            {
                var entries = Directory.EnumerateFileSystemEntries(real).Select(Path.GetFileName).ToList();
                var match = entries.FirstOrDefault(e => string.Equals(e, name, StringComparison.Ordinal))
                    ?? (entries.Where(e => string.Equals(e, name, StringComparison.OrdinalIgnoreCase)).ToList() is { Count: 1 } one && Directory.Exists(Path.Combine(real, name)) ? one[0] : null);
                if (match is null) return null;
                real = Path.Combine(real, match);
            }
            return real;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { return null; }
    }

    /// <summary>The plan's latest snapshot, the backup's parent: <c>restic snapshots --json --tag plan:&lt;id&gt;,created-by:backspace</c>,
    /// sorted by time, the last one of these folders (every snapshot Backspace
    /// made with this plan's label is; a hand-made one may not be). Null for a
    /// first backup. A list that cannot be read stops the backup. Read
    /// without a lock, as every other listing (U429): a lock is a file written
    /// and deleted at the destination, a round trip each on a cloud, and it
    /// waited for any other lock there.</summary>
    private async Task<(string Id, DateTime When)?> LatestPlanSnapshotAsync(string restic, string repoId, ResticRepository repository,
        string planId, string sourcePath, CancellationToken ct, Action<string>? lineSink)
    {
        List<(string Id, long UnixMs)>? listed = null;
        var command = new ResticCommand(restic, repository, ["snapshots", "--json", "--no-lock"], ["--tag", $"plan:{planId},created-by:{InstanceTag}"])
            { MaximumLine = 64 << 20 };
        var result = await RunResticAsync(repoId, command, lineSink, ct, onLine: line =>
        {
            if (!line.StandardError && line.Json.ValueKind == JsonValueKind.Array) listed = SnapshotTimes(line.Json, sourcePath);
        }, gated: false).ConfigureAwait(false);
        if (result.Cancelled) throw new OperationCanceledException(ct);
        if (!result.Succeeded || listed is null)
            throw ResticFailure("The backup engine could not list this backup's earlier snapshots, so the backup was not started.", result);
        return LatestOf(listed);
    }

    /// <summary>The listed snapshots of <paramref name="sourcePath"/> (all, when null), with their times.</summary>
    internal static List<(string Id, long UnixMs)> SnapshotTimes(JsonElement list, string? sourcePath = null)
    {
        var times = new List<(string, long)>();
        foreach (var snapshot in list.EnumerateArray())
        {
            if (snapshot.ValueKind != JsonValueKind.Object || Text(snapshot, "id") is not { } id) continue;
            if (!DateTimeOffset.TryParse(Text(snapshot, "time"), System.Globalization.CultureInfo.InvariantCulture,
                    System.Globalization.DateTimeStyles.None, out var time)) continue;
            if (sourcePath is not null && Strings(snapshot, "paths") is var paths && (paths.Count != 1 || !SamePath(paths[0], sourcePath))) continue;
            times.Add((id, time.ToUnixTimeMilliseconds()));
        }
        return times;
    }

    /// <summary>The newest valid snapshot, or null: sorted by time keeping
    /// restic's order for equal times, the last one.</summary>
    internal static (string Id, DateTime When)? LatestOf(IEnumerable<(string Id, long UnixMs)> snapshots)
    {
        var latest = snapshots.Where(s => IsValidSnapshotId(s.Id)).OrderBy(s => s.UnixMs).LastOrDefault();
        return latest.Id is null ? null : (latest.Id, DateTimeOffset.FromUnixTimeMilliseconds(latest.UnixMs).UtcDateTime);
    }

    // ---- after the backup ----

    /// <summary>Whether a full prune follows this backup's cleanup: the
    /// plan's previous backup did not finish (it may have left data behind),
    /// snapshots were removed whose space was never freed, or no full prune has run here for <see cref="PruneAtLeastEvery"/>. Both
    /// come from Backspace's own records (<see cref="MaintenanceRecords"/>).</summary>
    internal static bool NeedsPrune(bool previousUnfinished, DateTime? lastFullPruneUtc, DateTime nowUtc)
        => previousUnfinished || lastFullPruneUtc is not { } at || nowUtc - at >= PruneAtLeastEvery;

    /// <summary>A maintenance command's end; how restic ended in numbers
    /// when it failed (U387).</summary>
    /// <summary>Waits before trying a cleanup or a check again after a brief
    /// network or cloud-service error (U414, U416), about 12 minutes in all.</summary>
    internal static TimeSpan[] BriefErrorRetryDelays = [TimeSpan.FromSeconds(30), TimeSpan.FromMinutes(2), TimeSpan.FromMinutes(10)];

    /// <summary>A cleanup that failed because the destination could not be
    /// reached, was busy or answered with its own error, or because restic lost
    /// its lock: worth trying again. A wrong password, a missing repository, a
    /// lock held by another program or a full disk are not.</summary>
    private static bool CleanupMayPassLater(DirectOutcome result) =>
        result.Status == TerminalStatus.Error
        && (result.LockLost || MayPassLater(result.DisplayMessage, result.ExitCode, result.SystemError));

    /// <summary>An error that a moment later may be gone (U414, U416): the
    /// destination could not be reached, was busy or answered with its own
    /// error. A wrong password, a missing or damaged repository are not.</summary>
    internal static bool MayPassLater(string? message, int? exitCode, int? systemError) =>
        EngineErrorClassifier.Classify(message, exitCode, systemError) is EngineErrorClassifier.Verdict.Tolerable
        || EngineErrorClassifier.SaysServerBusy(message ?? "");

    /// <summary>For tests: whether the network is there; the system says otherwise.</summary>
    internal static Func<bool>? NetworkAvailableForTests;

    /// <summary>A network destination while the computer has no network.</summary>
    internal static bool NetworkGone(Destination destination) =>
        Backup.DestinationNeedsNetwork(destination) && !(NetworkAvailableForTests?.Invoke() ?? ScheduleConditions.NetworkAvailable());

    /// <summary>A cleanup that could not reach its destination waits (U414):
    /// recorded, with since when, and what the log says. It is said as a
    /// warning once it has waited longer than the backup's quiet period for
    /// skipped runs (none: at once): the destination then keeps older backups
    /// than its rules say.</summary>
    private static (DateTime Since, bool TooLong, string Line) CleanupWaits(Backup backup, Destination destination, string planId, DirectOutcome result, CancellationToken ct)
    {
        var now = DateTime.UtcNow;
        MaintenanceRecords.CleanupWaits(planId, now, ct);
        var since = MaintenanceRecords.CleanupWaitingSince(planId, ct) ?? now;
        var why = NetworkGone(destination) ? "there is no network connection" : FirstLine(result.DisplayMessage);
        var tooLong = backup.SkipNotificationGraceDays <= 0 || now - since >= TimeSpan.FromDays(backup.SkipNotificationGraceDays);
        return (since, tooLong, tooLong
            ? $"The cleanup of {destination.Name} has waited since {since.ToLocalTime():g}: it could not reach it ({why}). Older backups are kept there until it runs."
            : $"The cleanup waits: {destination.Name} could not be reached ({why}). It runs once it can be, or after the next backup; older backups are kept there meanwhile.");
    }

    internal static string FirstLine(string text)
    {
        var lines = text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        // restic's last line says why it stopped ("Fatal: ...").
        var line = lines.LastOrDefault(l => l.StartsWith("Fatal:", StringComparison.Ordinal)) ?? lines.FirstOrDefault() ?? "";
        return line.Length > 200 ? line[..200] + "…" : line;
    }

    /// <param name="Held">A cleanup that removed nothing on purpose, and is
    /// still to be done (<see cref="MaintenanceRecords.AwayBefore"/>).</param>
    private sealed record DirectOutcome(string Status, string DisplayMessage, int? ExitCode = null, int? SystemError = null, bool LockLost = false, bool Held = false);

    /// <summary>A maintenance command's result.</summary>
    private static DirectOutcome Outcome(ResticResult result) =>
        result.Cancelled ? new(TerminalStatus.UserCancelled, "Stopped on request.")
        : result.ExitCode == 0 ? new(TerminalStatus.Success, "")
        : result.ExitCode == 3 ? new(TerminalStatus.Warning, result.ErrorText)
        : new(TerminalStatus.Error, result.ErrorText, result.ExitCode, result.SystemError, result.LockLost);

    /// <summary>The retention policy applied with restic's forget (U172) and,
    /// after a backup that may have left data behind or once a week, a full
    /// prune (U131). The stand-alone cleanup schedule always prunes.</summary>
    private async Task<(DirectOutcome Result, CleanupResult Cleanup)> RunDirectRetentionAsync(string restic, string repoId,
        ResticRepository repository, string planId, Backup backup, Destination destination, string storageName, CancellationToken ct,
        Action<string>? lineSink, bool prune, bool waitWhileLocked = false)
    {
        if (MaintenanceRecords.AwayBefore(planId, DateTime.UtcNow, backup.Schedule.Period, ct) is { } away)
        {
            Announce(FormattableString.Invariant($"[backspace] No older backup is removed yet: this one came {Math.Round(away)} days after the one before it. If the computer's date is wrong, correct it now. Older backups are removed as usual by the first cleanup {MaintenanceRecords.CleanupHeldAfterGap.TotalDays:0} days after it or later."), lineSink);
            return (new(TerminalStatus.Success, "No older backup was removed: the backup before this one is long ago.", Held: true), new(0, 0));
        }
        // Folders removed from the backup, or re-added with another spelling (U292).
        var reconciled = await ReconcileSourcesAsync(restic, repoId, repository, backup, destination, storageName, ct, lineSink).ConfigureAwait(false);
        prune |= reconciled > 0;
        // A cleanup on its own schedule waits out another operation using the
        // repository (U215); the one right after a backup keeps its warning and
        // runs again later, so the backup doesn't stay open for hours.
        TimeSpan? wait = waitWhileLocked ? LockWaitLimit : null;
        var policy = KeepPolicyRules.Parse(backup.KeepPolicy);
        if (!policy.Valid)
            Announce("[backspace] The retention policy could not be read, so no backup was removed: " + policy.Error, lineSink);
        // An earlier computer's folder said to be this one: one history (U367).
        var historyPlans = backup.SourcePaths.Where(s => MakePlanId(backup, s, destination, storageName) == planId)
            .SelectMany(s => EarlierComputers.HistoryOf(backup, s, DateTime.UtcNow))
            .Select(p => MakePlanId(backup, p, destination, storageName)).Where(p => p != planId).Distinct(StringComparer.Ordinal).ToList();
        var forget = RetentionArguments(planId, InstanceTag, KeepPolicyRules.ResticOptions(policy), historyPlans);
        DirectOutcome? result = null;
        CleanupResult cleanup = new(reconciled, 0);
        // The latest backup could not read every file: the latest one that
        // did is kept too, whatever the rules say (owner, 2 December 2026, U292).
        // So is the last backup of a computer this one took over, while it is
        // kept (U355, U367).
        var now = DateTime.UtcNow;
        IReadOnlyList<(string Id, string Why)> keepBeside = MaintenanceRecords.RememberedSnapshot(planId, ct) is { } latest
            ? MaintenanceRecords.KeptBesideLatest(planId, latest, ct) : [];
        if (forget is not null && (keepBeside.Count > 0 || EarlierComputers.Kept(backup, now).Any()))
        {
            List<ForgetSnapshot>? listed = null;
            var dry = await RunResticAsync(repoId, new ResticCommand(restic, repository, [.. forget, "--dry-run", "--json"]) { MaximumLine = 64 << 20 },
                lineSink, ct, onLine: line => { if (!line.StandardError && line.Json.ValueKind == JsonValueKind.Array) listed = ForgetSnapshots(line.Json); },
                waitWhileLocked: wait).ConfigureAwait(false);
            if (dry.Cancelled) throw new OperationCanceledException(ct);
            if (!dry.Succeeded || listed is null) return (Outcome(dry), cleanup);
            var removes = listed.Where(s => s.Removed).Select(s => s.Id).ToList();
            var kept = new HashSet<string>(StringComparer.Ordinal);
            foreach (var (id, why) in keepBeside)
                if (removes.Contains(id, StringComparer.Ordinal) && kept.Add(id))
                    Announce($"[backspace] Keeping snapshot {id[..8]} as well: {why}.", lineSink);
            foreach (var (last, from) in EarlierComputers.ProtectedSnapshots(backup, listed.Select(s => (s.Id, s.TimeUtc, s.Plan)), now))
                if (removes.Contains(last, StringComparer.Ordinal) && kept.Add(last))
                    Announce($"[backspace] Keeping snapshot {last[..8]} as well: it is {from.Computer}'s last backup of this folder, kept until {from.KeepUntilUtc.ToLocalTime():yyyy-MM-dd}.", lineSink);
            if (kept.Count > 0)
            {
                var others = removes.Where(id => !kept.Contains(id)).ToList();
                foreach (var batch in others.Chunk(100))
                {
                    var run = await RunResticAsync(repoId, new ResticCommand(restic, repository, ["forget", .. batch]) { OutputToTranscript = true },
                        lineSink, ct, waitWhileLocked: wait).ConfigureAwait(false);
                    result = Outcome(run);
                    if (result.Status is not TerminalStatus.Success) return (result, cleanup);
                    cleanup = cleanup.Plus(new(batch.Length, 0));
                }
                forget = null;
                // Without --prune here: the prune below frees the space.
                prune = prune || others.Count > 0;
            }
        }
        if (forget is not null)
        {
            if (!prune) forget.Add("--prune");
            var figures = new CleanupLines();
            result = Outcome(await RunResticAsync(repoId, new ResticCommand(restic, repository, forget) { OutputToTranscript = true },
                lineSink, ct, onLine: figures.Accept, waitWhileLocked: wait).ConfigureAwait(false));
            cleanup = cleanup.Plus(figures.Result());
            if (result.Status is not TerminalStatus.Success) return (result, cleanup);
        }
        if (prune)
        {
            Announce("[backspace] Removing stored data no backup uses any more", lineSink);
            var figures = new CleanupLines();
            var run = await RunResticAsync(repoId, new ResticCommand(restic, repository, [PruneCommand]) { OutputToTranscript = true },
                lineSink, ct, onLine: figures.Accept, waitWhileLocked: wait).ConfigureAwait(false);
            if (run.Succeeded) MaintenanceRecords.FullPruneDone(repoId, DateTime.UtcNow, ct);
            return (Outcome(run), cleanup.Plus(figures.Result()));
        }
        return (result ?? new(TerminalStatus.Success, "Retention keeps every snapshot; no cleanup was needed."), cleanup);
    }

    /// <summary>The lines of forget's and prune's output that say what they
    /// removed (U142), kept to read the figures at the end.</summary>
    private sealed class CleanupLines
    {
        private readonly List<string> _lines = new();
        internal void Accept(ResticLine line)
        {
            if (line.StandardError || line.IsJson) return;
            var text = line.Text.TrimStart();
            if (!text.StartsWith("remove ", StringComparison.Ordinal) && !text.StartsWith("total prune:", StringComparison.Ordinal)
                && !text.Contains(" snapshots have been removed", StringComparison.Ordinal)) return;
            lock (_lines) if (_lines.Count < 10_000) _lines.Add(text);
        }
        internal CleanupResult Result() { lock (_lines) return CleanupResult.Parse(string.Join('\n', _lines)); }
    }

    /// <summary>With Verbose on, lists the files this backup added, changed
    /// or removed (U115): restic diff
    /// against the previous snapshot, or every file of a first backup. Both
    /// read the snapshots' file lists (cached locally), not file data, without
    /// a repository lock (snapshots never change). The list is streamed and
    /// not capped. A failure only leaves the list out.</summary>
    private async Task WriteChangedFilesAsync(string restic, ResticRepository repository, string? parentId, string snapshotId,
        CancellationToken ct, Action<string>? lineSink, bool namedLive = false)
    {
        void Write(string line) => Announce(line, lineSink);
        if (parentId == snapshotId) return;
        // Every new or changed file was already named as it was backed up
        // (U285): listed again here, each one appeared twice. What is left is
        // what the backup itself can't name: removed files, and changes to a
        // file's type or details only.
        if (namedLive && parentId is null) return;
        bool Kept(string line) => !namedLive || !(line.StartsWith(BackupLiveProgress.FilePrefix + "added: ", StringComparison.Ordinal)
            || line.StartsWith(BackupLiveProgress.FilePrefix + "changed: ", StringComparison.Ordinal));
        try
        {
            var arguments = parentId is null
                ? new List<string> { "ls", "--json", "--no-lock", snapshotId }
                : new List<string> { "diff", "--no-lock", parentId, snapshotId };
            var result = await ResticRunner.RunAsync(new ResticCommand(restic, repository, arguments), line =>
            {
                if (line.StandardError) return;
                if ((parentId is null ? BackupLiveProgress.ListedFileLine(line.Text) : BackupLiveProgress.FileLine(line.Text)) is { } file && Kept(file)) Write(file);
            }, Write, ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            if (result.ExitCode != 0)
                Write("[backspace] The list of changed files is incomplete: restic stopped with code " + result.ExitCode + ".");
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            if (ServiceLocator.Maintenance.IsBlocked) throw;
            _log.Debug(ex, "Could not list the changed files");
            Write("[backspace] The list of changed files couldn't be made: " + ex.Message);
        }
    }

    /// <summary>What the engine has stored so far, when Windows can tell
    /// (U124): what this backup's own restic wrote. Two backups at once each
    /// read their own restic now.</summary>
    private static Func<long?>? SentBytesMeter(Destination destination, Func<int> resticProcess)
    {
#if WINDOWS
        return () => resticProcess() is var pid && pid > 0 && Platform.Windows.EngineTransfer.Written(pid) is { } written
            ? Platform.Windows.EngineTransfer.Stored(written, direct: destination.Kind == DestinationKind.S3Compatible) : null;
#else
        return null;
#endif
    }
}
