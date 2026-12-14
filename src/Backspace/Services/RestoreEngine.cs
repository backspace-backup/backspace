using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Backspace.Models;

namespace Backspace.Services;

/// <summary>
/// Coordinates restore requests through the engine's owned bundled restic
/// process:
/// ONE call into the engine per restore request, OVERALL progress
/// reporting, no per-file callbacks, no synthetic retry cascade.
///
/// 2026-06-12 refactor: dropped Phase-2 per-failed-file retry,
/// dropped Files dictionary in RestoreOutcome, dropped FileRestored /
/// FileFailed events. The engine is now a thin pump over
/// <see cref="IBackupEngine.RestoreFilesAsync"/>: forward progress,
/// translate the terminal result into a <see cref="RestoreOutcome"/>,
/// surface to subscribers.
/// </summary>
public sealed class RestoreEngine
{
    private static Serilog.ILogger _log => AppLogger.For<RestoreEngine>();

    private readonly ConfigStore _config;
    private readonly IBackupEngine _engine;
    private readonly SecretsStore _secrets;

    public RestoreEngine(ConfigStore config, IBackupEngine engine, SecretsStore secrets)
    {
        _config = config;
        _engine = engine;
        _secrets = secrets;
    }

    public event Action<string>? Log;
    public event Action<RestoreProgressSnapshot>? Progress;
    /// <summary>The temporary folder where restored output arrives before it
    /// is moved into place, or <c>null</c> once the restore no longer uses
    /// it (U154).</summary>
    public event Action<string?>? StagingChanged;

    // ---- public API ----

    public async Task<RestoreOutcome> RunAsync(RestoreRequest request, CancellationToken ct)
    {
        if ((request.IncludePatterns?.Count ?? 0) == 0 && request.Files.Count == 0)
            throw new ArgumentException("No files or include patterns provided.", nameof(request));

        // Maintenance gate (Erase / Wipe / Prune). Returns immediately
        // when no maintenance is in flight (common case).
        using var operationCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        ct = operationCts.Token;
        using var readLease = request.MaintenanceLeaseHeld ? null :
            await ServiceLocator.Maintenance.AcquireReadAsync(ct, operationCts.Cancel);

        using var _syncing = AppStatus.BeginSyncing();

        var includes = request.IncludePatterns is { Count: > 0 }
            ? request.IncludePatterns
            : request.Files;

        _log.Information(
            "Restore start: backup={Backup} source={Source} destination={Dest} revision={Rev} patterns={PatternCount} leaves={LeafCount} target={Target}",
            request.Backup.Name, request.SourcePath, request.Destination.Name, request.Revision,
            includes.Count, request.Files.Count, request.TargetPath);

        ResticEngine.ValidateRestoreTarget(request.TargetPath);
        System.IO.Directory.CreateDirectory(request.TargetPath);

        var outcome = new RestoreOutcome
        {
            RevisionNumber = request.Revision,
            TargetPath = request.TargetPath,
            TotalFiles = request.Files.Count > 0 ? request.Files.Count : includes.Count,
        };

        Log?.Invoke($"[restore] starting {outcome.TotalFiles} item(s)");

        // Register with the multi-restore registry so the "Restores"
        // left-nav cards reflect the in-flight operation.
        ActiveRestoreSession? session = null;
        var control = request.Control;
        try
        {
            if (request.ShowInRegistry)
            {
                session = ServiceLocator.ActiveRestores.Begin(request.Backup, request, request.CancelOperation ?? operationCts.Cancel, control);
                if (request.SessionOwner is not null) ServiceLocator.ActiveRestores.Open(session);
            }
        }
        catch (Exception ex) { _log.Debug(ex, "Couldn't register active-restore session — non-fatal"); }

        try
        {
            var result = await _engine.RestoreFilesAsync(
                request.Backup, request.SourcePath, request.Destination, request.StorageName,
                request.Revision, includes, request.TargetPath,
                onProgress: p =>
                {
                    outcome.TotalFiles = request.Files.Count > 0 ? request.Files.Count : p.TotalFiles;
                    outcome.RestoredCount = p.FilesRestored;
                    outcome.TotalBytes = p.TotalBytes;
                    outcome.BytesRestored = p.BytesRestored;
                    outcome.BytesDownloaded = p.BytesDownloaded;
                    outcome.DownloadTotal = p.DownloadTotal;
                    Progress?.Invoke(outcome.Snapshot());
                    request.ProgressObserver?.Invoke(outcome.Snapshot());
                    if (session is not null)
                    {
                        try
                        {
                            ServiceLocator.ActiveRestores.UpdateProgress(
                                session, outcome.TotalFiles, p.FilesRestored, p.TotalBytes, p.BytesRestored,
                                p.BytesDownloaded, p.DownloadTotal);
                        }
                        catch { /* registry update never blocks restore */ }
                    }
                },
                ct,
                expectedLeaves: request.Files.Count > 0 ? request.Files : null,
                expectedSnapshotId: request.SnapshotId, overwrite: request.Overwrite, preserveStructure: request.PreserveStructure, control: control,
                folderPermissions: request.FolderPermissions,
                onStaging: path =>
                {
                    try { StagingChanged?.Invoke(path); }
                    catch (Exception ex) { _log.Debug(ex, "Staging observer failed — non-fatal"); }
                    if (session is not null)
                        try { ServiceLocator.ActiveRestores.SetStagingPath(session, path); }
                        catch { /* registry update never blocks restore */ }
                });

            outcome.TotalFiles = request.Files.Count > 0 ? request.Files.Count : result.TotalFiles;
            outcome.RestoredCount = result.FilesRestored;
            outcome.FailedCount = Math.Max(0, outcome.TotalFiles - result.FilesRestored);
            outcome.TotalBytes = result.TotalBytes;
            outcome.BytesRestored = result.BytesRestored;
            outcome.TerminalStatus = result.Status;
            outcome.ErrorMessage = result.ErrorMessage;
            Progress?.Invoke(outcome.Snapshot());

            _log.Information(
                "Restore done: backup={Backup} status={Status} restored={Restored}/{Total} cancelled={Cancelled}",
                request.Backup.Name, result.Status, result.FilesRestored, outcome.TotalFiles,
                ct.IsCancellationRequested);
            if (!string.IsNullOrWhiteSpace(result.ErrorMessage))
                _log.Warning("Restore result needs attention: {Reason}", result.ErrorMessage);
            Log?.Invoke($"[restore] done: status={result.Status} {result.FilesRestored}/{outcome.TotalFiles}");
            if (request.BringBack.Count > 0 && result.Status is RestoreTerminalStatus.Success or RestoreTerminalStatus.Warning)
                await BringBackMissingAsync(request, outcome, ct);
            if (session is not null)
                try
                {
                    ServiceLocator.ActiveRestores.UpdateProgress(session, outcome.TotalFiles,
                        outcome.RestoredCount, outcome.TotalBytes, outcome.BytesRestored);
                }
                catch { /* never block */ }
        }
        catch (OperationCanceledException)
        {
            outcome.TerminalStatus = RestoreTerminalStatus.Cancelled;
            outcome.ErrorMessage = "Restore cancelled.";
            outcome.FailedCount = Math.Max(0, outcome.TotalFiles - outcome.RestoredCount);
        }
        catch (Exception ex)
        {
            outcome.TerminalStatus = RestoreTerminalStatus.Error;
            outcome.ErrorMessage = ex.Message;
            outcome.FailedCount = outcome.TotalFiles;
            _log.Warning(ex, "Restore threw: backup={Backup}", request.Backup.Name);
            Log?.Invoke($"[restore] error: {ex.Message}");
            control?.Failed();
            throw;
        }
        finally
        {
            if (session is not null)
            {
                ServiceLocator.ActiveRestores.UpdateProgress(session, outcome.TotalFiles, outcome.RestoredCount, outcome.TotalBytes, outcome.BytesRestored);
                ServiceLocator.ActiveRestores.FinishTransfer(session, outcome.TerminalStatus, outcome.ErrorMessage);
            }
        }

        return outcome;
    }

    /// <summary>How many revisions before the restored one are searched for
    /// what it lacks (U403).</summary>
    internal const int EarlierRevisionsSearched = 20;

    /// <summary>What the restored revision lacks, its backup having been
    /// unable to read it (U403, an option off by default): each item is
    /// looked for in the revisions before it, newest first, and the newest
    /// copy found is restored beside the rest. That older copy never
    /// replaces anything already there. A search or restore that fails is
    /// said in the log and leaves the restore done as it is.</summary>
    internal async Task BringBackMissingAsync(RestoreRequest request, RestoreOutcome outcome, CancellationToken ct)
    {
        var wanted = request.BringBack.Select(p => p.Trim('/')).Where(p => p.Length > 0)
            .Distinct(StringComparer.Ordinal).ToList();
        outcome.BringBackAsked = wanted.Count;
        if (wanted.Count == 0) return;
        var earlier = request.EarlierRevisions.Where(r => r.Number < request.Revision)
            .OrderByDescending(r => r.Number).Take(EarlierRevisionsSearched).ToList();
        Log?.Invoke($"[restore] looking for {wanted.Count} item(s) revision #{request.Revision} lacks in the {earlier.Count} revision(s) before it");
        var remaining = new List<string>(wanted);
        try
        {
            foreach (var revision in earlier)
            {
                if (remaining.Count == 0) break;
                ct.ThrowIfCancellationRequested();
                var found = new List<(string Path, bool IsDirectory)>();
                foreach (var folder in remaining.GroupBy(ParentOf, StringComparer.Ordinal))
                {
                    var entries = await _engine.ListSnapshotDirectoryAsync(request.Backup, request.SourcePath, request.Destination,
                        request.StorageName, revision.Number, folder.Key, ct, revision.SnapshotId);
                    if (entries is null) continue;
                    foreach (var path in folder)
                        if (entries.FirstOrDefault(e => string.Equals(e.Name, NameOf(path), StringComparison.Ordinal)) is { } entry)
                            found.Add((path, entry.IsDirectory));
                }
                if (found.Count == 0) continue;
                remaining.RemoveAll(p => found.Any(f => f.Path == p));
                var when = revision.CreatedUtc.ToLocalTime();
                var result = await _engine.RestoreFilesAsync(request.Backup, request.SourcePath, request.Destination, request.StorageName,
                    revision.Number, found.Select(f => "/" + f.Path).ToList(), request.TargetPath, onProgress: null, ct,
                    expectedLeaves: found.All(f => !f.IsDirectory) ? found.Select(f => f.Path).ToList() : null,
                    expectedSnapshotId: revision.SnapshotId, overwrite: false, preserveStructure: request.PreserveStructure,
                    folderPermissions: request.FolderPermissions);
                if (result.Status is RestoreTerminalStatus.Cancelled) throw new OperationCanceledException(ct);
                if (result.Status is RestoreTerminalStatus.Error)
                {
                    foreach (var (path, _) in found)
                        Log?.Invoke($"[restore] {path}: in revision #{revision.Number}, but it could not be restored: {result.ErrorMessage}");
                    continue;
                }
                if (result.FilesRestored == 0)
                {
                    foreach (var (path, _) in found)
                        Log?.Invoke($"[restore] {path}: in revision #{revision.Number}, but already there: left as it is");
                    continue;
                }
                outcome.BroughtBack += found.Count;
                foreach (var (path, _) in found)
                    Log?.Invoke($"[restore] {path}: brought back from revision #{revision.Number} ({when.ToString("d MMM yyyy, HH:mm", System.Globalization.CultureInfo.InvariantCulture)})");
            }
            foreach (var path in remaining)
                Log?.Invoke($"[restore] {path}: not in the {earlier.Count} revision(s) before #{request.Revision}");
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            _log.Warning(ex, "Bringing back what revision {Revision} lacks failed", request.Revision);
            Log?.Invoke($"[restore] looking for what revision #{request.Revision} lacks stopped: {ex.Message}");
        }
    }

    /// <summary>What a request may bring back from earlier revisions (U403):
    /// of the items the revision lacks (<paramref name="notRead"/>, paths in
    /// the source), those it does not hold at all, that belong in a folder
    /// restored in full: the nearest folder above the item that the revision
    /// holds has every one of its files in <paramref name="selected"/>
    /// (the whole source, for an item whose folders are all missing).
    /// <paramref name="allFiles"/> are the revision's files. Paths with or
    /// without a leading "/"; the result has one.</summary>
    internal static IReadOnlyList<string> BringBackInScope(IEnumerable<string> allFiles, IEnumerable<string> selected, IEnumerable<string> notRead)
    {
        static string Norm(string p) => p.Trim('/');
        var chosen = new HashSet<string>(selected.Select(Norm), StringComparer.Ordinal);
        var files = new HashSet<string>(StringComparer.Ordinal);
        var total = new Dictionary<string, int>(StringComparer.Ordinal);
        var picked = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var file in allFiles.Select(Norm))
        {
            if (file.Length == 0 || !files.Add(file)) continue;
            var isChosen = chosen.Contains(file);
            for (var folder = ParentOf(file); ; folder = ParentOf(folder))
            {
                total[folder] = total.GetValueOrDefault(folder) + 1;
                if (isChosen) picked[folder] = picked.GetValueOrDefault(folder) + 1;
                if (folder.Length == 0) break;
            }
        }
        var result = new List<string>();
        foreach (var item in notRead.Select(Norm).Distinct(StringComparer.Ordinal))
        {
            // The source itself, or something the revision holds (saved without
            // part of its contents): nothing to bring back.
            if (item.Length == 0 || files.Contains(item) || total.ContainsKey(item)) continue;
            var folder = ParentOf(item);
            while (folder.Length > 0 && !total.ContainsKey(folder)) folder = ParentOf(folder);
            if (total.TryGetValue(folder, out var count) && picked.GetValueOrDefault(folder) == count)
                result.Add("/" + item);
        }
        return result;
    }

    private static string ParentOf(string path)
    {
        var at = path.LastIndexOf('/');
        return at <= 0 ? "" : path[..at];
    }

    private static string NameOf(string path) => path[(path.LastIndexOf('/') + 1)..];
}

// ================= request / result shapes =================

public sealed class RestoreRequest
{
    internal RestoreControl? Control { get; set; }
    internal Action? CancelOperation { get; set; }
    internal Action<RestoreProgressSnapshot>? ProgressObserver { get; init; }
    internal bool MaintenanceLeaseHeld { get; set; }
    /// <summary>Restored files take the target folder's permissions instead
    /// of their saved ones: for copies only read and deleted (U219).</summary>
    internal bool FolderPermissions { get; init; }
    public bool ShowInRegistry { get; init; } = true;
    public object? SessionOwner { get; init; }
    public required Backup Backup { get; init; }

    /// <summary>
    /// Which source of the backup this restore is for. Multi-source
    /// backups have independent snapshot chains per source, so the
    /// restore wizard picks a source explicitly when more than one
    /// exists. Must equal one of <see cref="Models.Backup.SourcePaths"/>.
    /// </summary>
    public required string SourcePath { get; init; }

    public required Destination Destination { get; init; }
    public required string StorageName { get; init; }
    public required int Revision { get; init; }
    public string? SnapshotId { get; init; }

    /// <summary>Forward-slash relative paths the user selected. Drives
    /// the bracket-fallback sweep when the engine's `?`-substitution
    /// over-fetches. Optional for callers that only have patterns
    /// (e.g. headless "restore everything"); the engine accepts an
    /// empty list and falls back to <see cref="IncludePatterns"/>.</summary>
    public IReadOnlyList<string> Files { get; init; } = Array.Empty<string>();

    /// <summary>Minimal cover of <c>--include</c> patterns the engine
    /// sends to restic. When the user picks whole folders in the
    /// picker, this collapses to one pattern per folder. Use
    /// <see cref="RestoreSelectionMinimizer.Compute"/> to derive.</summary>
    public IReadOnlyList<string>? IncludePatterns { get; init; }

    /// <summary>Absolute path to the restore target. Created if missing.
    /// If this equals the backup's original source path the OVERWRITE
    /// dialog up-stack confirmed before we got here.</summary>
    public required string TargetPath { get; init; }

    public bool Overwrite { get; init; } = true;
    public bool PreserveStructure { get; init; } = true;
    public int Threads { get; init; } = 4;

    /// <summary>Legacy field — Phase-2 retry cascade was dropped in the
    /// 2026-06-12 refactor (overall results only). Kept on the
    /// shape for source-compatibility; the engine ignores it.</summary>
    public IReadOnlyList<int>? RetryDelaysSeconds { get; init; }

    /// <summary>What the revision lacks, to look for in earlier revisions
    /// once it is restored (U403; empty unless the person asked): paths in
    /// the source, from <see cref="RestoreEngine.BringBackInScope"/>.</summary>
    public IReadOnlyList<string> BringBack { get; init; } = Array.Empty<string>();
    /// <summary>The source's revisions, to look in for <see cref="BringBack"/>;
    /// those before <see cref="Revision"/> are searched, newest first.</summary>
    public IReadOnlyList<RevisionSummary> EarlierRevisions { get; init; } = Array.Empty<RevisionSummary>();
}

public sealed class RestoreOutcome
{
    public int RevisionNumber { get; init; }
    public string TargetPath { get; init; } = "";

    /// <summary>Where a version restored beside the current item, or into
    /// another folder, ended up under its own name (U351); null otherwise.</summary>
    public string? PlacedAs { get; set; }

    /// <summary>Total files the restore expected to touch. Filled from
    /// <see cref="RestoreRequest.Files"/> when present, else from the
    /// pattern count, then upgraded with restic's authoritative number
    /// once the engine returns.</summary>
    public int TotalFiles { get; set; }

    /// <summary>Files restic restored. Comes from
    /// <see cref="RestoreOpResult.FilesRestored"/>.</summary>
    public int RestoredCount { get; set; }

    /// <summary>TotalFiles - RestoredCount, never negative.</summary>
    public int FailedCount { get; set; }

    public long TotalBytes { get; set; }
    public long BytesRestored { get; set; }
    /// <summary>Read from the destination so far, and in all, by the current
    /// restic run (restic patch 0006, U357); 0 when restic does not say.</summary>
    public long BytesDownloaded { get; set; }
    public long DownloadTotal { get; set; }

    /// <summary>Items the revision lacked that were looked for in earlier
    /// revisions, and how many of them came back (U403).</summary>
    public int BringBackAsked { get; set; }
    public int BroughtBack { get; set; }

    public RestoreTerminalStatus TerminalStatus { get; set; } = RestoreTerminalStatus.Success;
    public string? ErrorMessage { get; set; }

    public RestoreProgressSnapshot Snapshot() => new(
        TotalFiles, RestoredCount, FailedCount,
        InFlight: 0,
        TotalBytes: TotalBytes,
        BytesRestored: BytesRestored,
        Status: TerminalStatus,
        ErrorMessage: ErrorMessage,
        BytesDownloaded: BytesDownloaded,
        DownloadTotal: DownloadTotal);
}

public readonly record struct RestoreProgressSnapshot(
    int Total, int Restored, int Failed, int InFlight,
    long TotalBytes, long BytesRestored,
    RestoreTerminalStatus Status, string? ErrorMessage,
    long BytesDownloaded = 0, long DownloadTotal = 0)
{
    /// <summary>How far the restore has come, in bytes of <see cref="TotalBytes"/>:
    /// half for what has been downloaded, half for what has been written.</summary>
    public long ProgressBytes => RestoreProgressMath.Blend(BytesRestored, TotalBytes, BytesDownloaded, DownloadTotal);
}

/// <summary>restic downloads whole parts of the backup (up to 32 MB each,
/// several at once) before writing the files in them, and reports written
/// bytes only. With its download counts (patch 0006, U357), progress counts
/// both halves: the bar moves as data arrives and ends when the last file is
/// written. Without them, written bytes alone.</summary>
public static class RestoreProgressMath
{
    public static long Blend(long written, long total, long downloaded, long downloadTotal)
    {
        if (downloadTotal <= 0 || total <= 0) return written;
        var arrived = Math.Clamp((double)downloaded / downloadTotal, 0, 1);
        return (long)((Math.Clamp(written, 0, total) + total * arrived) / 2);
    }
}
