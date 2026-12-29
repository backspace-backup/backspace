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
        // Only what the revision lacks, picked in the list of files (U403):
        // nothing of the revision itself is restored.
        var onlyBringBack = (request.IncludePatterns?.Count ?? 0) == 0 && request.Files.Count == 0 && request.BringBack.Count > 0;
        if ((request.IncludePatterns?.Count ?? 0) == 0 && request.Files.Count == 0 && !onlyBringBack)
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

        if (!onlyBringBack) Log?.Invoke($"[restore] starting {outcome.TotalFiles} item(s)");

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
            var result = onlyBringBack ? new RestoreOpResult(0, 0, 0, 0, RestoreTerminalStatus.Success, null) : await _engine.RestoreFilesAsync(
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
            outcome.Diagnostics = result.Diagnostics;
            Progress?.Invoke(outcome.Snapshot());

            _log.Information(
                "Restore done: backup={Backup} status={Status} restored={Restored}/{Total} cancelled={Cancelled}",
                request.Backup.Name, result.Status, result.FilesRestored, outcome.TotalFiles,
                ct.IsCancellationRequested);
            if (!string.IsNullOrWhiteSpace(result.ErrorMessage))
                _log.Warning("Restore result needs attention: {Reason}", result.ErrorMessage);
            if (!onlyBringBack) Log?.Invoke($"[restore] done: status={result.Status} {result.FilesRestored}/{outcome.TotalFiles}");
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
                ServiceLocator.ActiveRestores.FinishTransfer(session, outcome.TerminalStatus, outcome.ResultMessage);
            }
        }

        return outcome;
    }

    /// <summary>What the restored revision lacks, its backup having been
    /// unable to read it, as picked in the list of files (U403; never by
    /// default): each item is looked for in every revision before it, newest
    /// first, and the newest copy found is restored beside the rest. That
    /// older copy never replaces anything already there. A copy that can't be
    /// read (its stored data is damaged) is said in the log and the search goes
    /// on in older revisions: for a folder, for its files that are missing
    /// (U452, U453, GitHub issue #4). What then comes from an older revision
    /// than it should, and what does not come back, is a warning that names it
    /// (U460). Pause holds the
    /// search between revisions and stops a copy being restored, as it does
    /// the restore itself; progress says how many revisions were looked in.
    /// A search or restore that fails is said in the log and leaves the
    /// restore done as it is.</summary>
    internal async Task BringBackMissingAsync(RestoreRequest request, RestoreOutcome outcome, CancellationToken ct)
    {
        var wanted = request.BringBack.Select(p => p.Trim('/')).Where(p => p.Length > 0)
            .Distinct(StringComparer.Ordinal).ToList();
        outcome.BringBackAsked = wanted.Count;
        if (wanted.Count == 0) return;
        // Counted with the restore's own items (U403: a restore of only what
        // the revision lacks said "0 restored" after bringing two back): each
        // item asked for is one more in all, restored once brought back, and
        // not restored when no earlier revision gave it.
        outcome.TotalFiles += wanted.Count;
        var earlier = request.EarlierRevisions.Where(r => r.Number < request.Revision)
            .OrderByDescending(r => r.Number).ToList();
        var control = request.Control;
        // The restore itself left the control publishing its output: the
        // search runs again, so Pause holds it too.
        control?.ContinueNextBatch();
        outcome.RevisionsToSearch = earlier.Count;
        Progress?.Invoke(outcome.Snapshot());
        Log?.Invoke($"[restore] looking for {wanted.Count} item(s) revision #{request.Revision} lacks in the {earlier.Count} revision(s) before it");
        // What is still looked for, each path with the item it is for: the item
        // itself, or files of a folder an earlier revision gave only in part.
        var remaining = wanted.Select(path => (Item: path, Path: path)).ToList();
        var given = new HashSet<string>(StringComparer.Ordinal);   // something was put in place for it
        var refused = new HashSet<string>(StringComparer.Ordinal); // could not be put in place
        // Paths whose copy, or the folder it would be in, can't be read, and
        // the newest revision where that is so.
        var unreadable = new Dictionary<string, int>(StringComparer.Ordinal);
        try
        {
            foreach (var revision in earlier)
            {
                if (remaining.Count == 0) break;
                if (control is not null) await control.WaitWhilePausedAsync(ct).ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
                var (found, unlisted) = await FindInAsync(request, revision, remaining.Select(r => r.Path).Distinct(StringComparer.Ordinal).ToList(), ct).ConfigureAwait(false);
                outcome.RevisionsSearched++;
                Progress?.Invoke(outcome.Snapshot());
                foreach (var path in unlisted) unreadable.TryAdd(path, revision.Number);
                if (unlisted.Count > 0) Log?.Invoke($"[restore] revision #{revision.Number}: the folder of {unlisted.Count} item(s) could not be read there; looking in the revisions before it");
                if (found.Count == 0) continue;
                var itemOf = remaining.ToLookup(r => r.Path, r => r.Item, StringComparer.Ordinal);
                var foundPaths = found.Select(f => f.Path).ToHashSet(StringComparer.Ordinal);
                var when = revision.CreatedUtc.ToLocalTime().ToString("d MMM yyyy, HH:mm", System.Globalization.CultureInfo.InvariantCulture);
                RestoreOpResult result;
                control?.BeginPart();
                try
                {
                    result = await _engine.RestoreFilesAsync(request.Backup, request.SourcePath, request.Destination, request.StorageName,
                        revision.Number, found.Select(f => "/" + f.Path).ToList(), request.TargetPath, onProgress: null, ct,
                        expectedLeaves: found.All(f => !f.IsDirectory) ? found.Select(f => f.Path).ToList() : null,
                        expectedSnapshotId: revision.SnapshotId, overwrite: false, preserveStructure: request.PreserveStructure,
                        control: control, folderPermissions: request.FolderPermissions);
                }
                finally
                {
                    foreach (var left in control?.EndPart() ?? []) Log?.Invoke($"[restore] {left}");
                }
                control?.ContinueNextBatch();
                if (result.Status is RestoreTerminalStatus.Cancelled) throw new OperationCanceledException(ct);
                remaining.RemoveAll(r => foundPaths.Contains(r.Path));
                // Not the copies in this revision but the place restored to: an
                // older copy would not go there either.
                if (result.Status is RestoreTerminalStatus.Error && result.NotRestored is null)
                {
                    foreach (var (path, _) in found)
                    {
                        refused.UnionWith(itemOf[path]);
                        outcome.NotBroughtBack.Add(new(path, NotBackReason.Refused, result.ErrorMessage));
                        Log?.Invoke($"[restore] {path}: in revision #{revision.Number}, but it could not be restored: {result.ErrorMessage}");
                    }
                    continue;
                }
                var missing = MissingOf(foundPaths, result.NotRestored ?? []);
                // Not written there (disk full, say, U463): an older copy
                // would not be either, so none is looked for.
                var notWritten = MissingOf(foundPaths, result.NotWritten.Keys.ToList());
                foreach (var (path, _) in found)
                {
                    var put = result.PutBack?.Contains(path) == true;
                    if (put) given.UnionWith(itemOf[path]);
                    if (notWritten.TryGetValue(path, out var stopped))
                    {
                        refused.UnionWith(itemOf[path]);
                        foreach (var part in stopped)
                        {
                            var reason = result.NotWritten.GetValueOrDefault(part) ?? result.NotWritten.Values.First();
                            outcome.NotBroughtBack.Add(new(part, NotBackReason.Refused, reason));
                            Log?.Invoke($"[restore] {part}: in revision #{revision.Number}, but it could not be written: {reason}");
                        }
                        if (!put && !missing.ContainsKey(path) || stopped is [var all] && all == path) { missing.Remove(path); continue; }
                    }
                    var newer = unreadable.GetValueOrDefault(path);
                    if (put && newer > 0) outcome.OlderCopies.Add(new(path, revision.Number, revision.CreatedUtc, newer));
                    if (missing.TryGetValue(path, out var parts))
                    {
                        // Its files that came back stay; the rest is looked for.
                        foreach (var item in itemOf[path]) remaining.AddRange(parts.Select(part => (item, part)));
                        foreach (var part in parts) unreadable.TryAdd(part, revision.Number);
                        Log?.Invoke($"[restore] {path}: in revision #{revision.Number}, but "
                            + (put ? $"{parts.Count} file(s) or folder(s) of it" : "its copy") + " could not be read there; looking in the revisions before it");
                    }
                    else if (put) Log?.Invoke($"[restore] {path}: brought back from revision #{revision.Number} ({when})"
                        + (newer > 0 ? $", an older version than expected: it could not be read in revision #{newer}" : ""));
                    else
                    {
                        outcome.NotBroughtBack.Add(new(path, NotBackReason.AlreadyThere));
                        Log?.Invoke($"[restore] {path}: in revision #{revision.Number}, but already there: left as it is");
                    }
                }
                if (result.Status is RestoreTerminalStatus.Warning && missing.Count == 0 && result.PutBack?.Count > 0)
                {
                    outcome.ErrorMessage ??= result.ErrorMessage;
                    if (outcome.TerminalStatus == RestoreTerminalStatus.Success) outcome.TerminalStatus = RestoreTerminalStatus.Warning;
                }
                var open = remaining.Select(r => r.Item).ToHashSet(StringComparer.Ordinal);
                var back = given.Count(item => !open.Contains(item) && !refused.Contains(item));
                outcome.RestoredCount += back - outcome.BroughtBack;
                outcome.BroughtBack = back;
                Progress?.Invoke(outcome.Snapshot());
            }
            foreach (var path in remaining.Select(r => r.Path).Distinct(StringComparer.Ordinal))
            {
                var damaged = unreadable.ContainsKey(path);
                outcome.NotBroughtBack.Add(new(path, damaged ? NotBackReason.Unreadable : NotBackReason.NotFound));
                Log?.Invoke(damaged
                    ? $"[restore] {path}: no copy of it in the {earlier.Count} revision(s) before #{request.Revision} could be read"
                    : $"[restore] {path}: not in the {earlier.Count} revision(s) before #{request.Revision}");
            }
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            _log.Warning(ex, "Bringing back what revision {Revision} lacks failed", request.Revision);
            Log?.Invoke($"[restore] looking for what revision #{request.Revision} lacks stopped: {ex.Message}");
            foreach (var path in remaining.Select(r => r.Path).Distinct(StringComparer.Ordinal))
                outcome.NotBroughtBack.Add(new(path, NotBackReason.Stopped, ex.Message));
        }
        outcome.OlderCopies.Sort((a, b) => string.CompareOrdinal(a.Path, b.Path));
        outcome.NotBroughtBack.Sort((a, b) => string.CompareOrdinal(a.Path, b.Path));
        var notBack = outcome.BringBackAsked - outcome.BroughtBack;
        outcome.FailedCount += notBack;
        if ((notBack > 0 || outcome.OlderCopies.Count > 0) && outcome.TerminalStatus == RestoreTerminalStatus.Success)
            outcome.TerminalStatus = RestoreTerminalStatus.Warning;
        Progress?.Invoke(outcome.Snapshot());
    }

    /// <summary>What each of <paramref name="found"/> lacks after a restore that
    /// could not give <paramref name="notRestored"/>: itself, or, for a folder,
    /// the paths in it. Those that lack nothing are left out.</summary>
    internal static Dictionary<string, List<string>> MissingOf(IReadOnlySet<string> found, IReadOnlyList<string> notRestored)
    {
        var comparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        var missing = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        if (notRestored.Count == 0) return missing;
        var not = notRestored.Select(p => p.Trim('/')).ToHashSet(comparer);
        foreach (var item in found)
            for (var path = item; path.Length > 0; path = ParentOf(path))
                if (not.Contains(path)) { missing[item] = [item]; break; }
        var items = new Dictionary<string, string>(comparer);
        foreach (var item in found) items.TryAdd(item, item);
        foreach (var part in not)
            for (var path = ParentOf(part); path.Length > 0; path = ParentOf(path))
                if (items.TryGetValue(path, out var item))
                {
                    if (!missing.TryGetValue(item, out var parts)) missing[item] = parts = [];
                    if (parts is not [var whole, ..] || whole != item) parts.Add(part);
                    break;
                }
        return missing;
    }

    /// <summary>Of the items a revision lacks (<paramref name="notRead"/>,
    /// paths in the source), those it does not hold at all, neither as a file
    /// nor as a folder of its files (<paramref name="allFiles"/>): what the
    /// list of files offers to bring back from earlier revisions (U403). An
    /// item the revision holds was saved without part of its contents; the
    /// source itself ("/") is never one. The result has a leading "/".</summary>
    internal static IReadOnlyList<string> MissingFrom(IEnumerable<string> allFiles, IEnumerable<string> notRead)
    {
        static string Norm(string p) => p.Trim('/');
        var held = new HashSet<string>(StringComparer.Ordinal);
        foreach (var file in allFiles.Select(Norm))
            for (var path = file; path.Length > 0 && held.Add(path); path = ParentOf(path)) { }
        return notRead.Select(Norm).Distinct(StringComparer.Ordinal)
            .Where(item => item.Length > 0 && !held.Contains(item)).Select(item => "/" + item).ToList();
    }

    /// <summary>Above this many folders, a revision's whole list of files is
    /// read once instead of one restic run per folder (U438: a backup that
    /// could not read 27,000 files in hundreds of folders took a restic run,
    /// each reading the repository's index, for each of them).</summary>
    internal const int FoldersListedOneByOne = 8;

    /// <summary>Which of <paramref name="wanted"/> <paramref name="revision"/>
    /// has, and those it may have, in a folder that can't be read there.</summary>
    private async Task<(List<(string Path, bool IsDirectory)> Found, List<string> Unlisted)> FindInAsync(RestoreRequest request, RevisionSummary revision,
        List<string> wanted, CancellationToken ct)
    {
        var found = new List<(string Path, bool IsDirectory)>();
        var unlisted = new List<string>();
        var folders = wanted.GroupBy(ParentOf, StringComparer.Ordinal).ToList();
        if (folders.Count > FoldersListedOneByOne
            && await _engine.ListSnapshotTreeAsync(request.Backup, request.SourcePath, request.Destination, request.StorageName,
                revision.Number, ct, revision.SnapshotId).ConfigureAwait(false) is { } tree)
        {
            var asked = wanted.ToHashSet(StringComparer.Ordinal);
            var directories = new Dictionary<string, bool>(StringComparer.Ordinal);
            foreach (var node in tree)
                if (asked.Contains(node.Path)) directories[node.Path] = node.IsDirectory;
            foreach (var path in wanted)
                if (directories.TryGetValue(path, out var isDirectory)) found.Add((path, isDirectory));
            return (found, unlisted);
        }
        foreach (var folder in folders)
        {
            var entries = await _engine.ListSnapshotDirectoryAsync(request.Backup, request.SourcePath, request.Destination,
                request.StorageName, revision.Number, folder.Key, ct, revision.SnapshotId,
                onUnreadable: () => unlisted.AddRange(folder)).ConfigureAwait(false);
            if (entries is null) continue;
            var names = new Dictionary<string, bool>(StringComparer.Ordinal);
            foreach (var entry in entries) names[entry.Name] = entry.IsDirectory;
            foreach (var path in folder)
                if (names.TryGetValue(NameOf(path), out var isDirectory)) found.Add((path, isDirectory));
        }
        return (found, unlisted);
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
    /// once it is restored (U403; empty unless the person ticked them in the
    /// list of files): paths in the source, from <see cref="RestoreEngine.MissingFrom"/>.
    /// With no <see cref="Files"/>, only these are restored.</summary>
    public IReadOnlyList<string> BringBack { get; init; } = Array.Empty<string>();
    /// <summary>The source's revisions, to look in for <see cref="BringBack"/>;
    /// those before <see cref="Revision"/> are searched, newest first.</summary>
    public IReadOnlyList<RevisionSummary> EarlierRevisions { get; init; } = Array.Empty<RevisionSummary>();
}

/// <summary>Brought back from an older revision than it should have been:
/// it could not be read in <paramref name="Newer"/>, the newest one before the
/// revision restored that has it, or may have it (U460). <paramref name="Source"/>
/// is set when several sources are restored.</summary>
public sealed record OlderCopy(string Path, int Revision, DateTime CreatedUtc, int Newer, string? Source = null);

public enum NotBackReason { NotFound, Unreadable, AlreadyThere, Refused, Stopped }

/// <summary>Asked for from earlier revisions and not brought back, and why.</summary>
public sealed record NotBroughtBack(string Path, NotBackReason Reason, string? Detail = null, string? Source = null);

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
    /// <summary>What the person must know of them (U460): older versions than
    /// expected, and what did not come back.</summary>
    public List<OlderCopy> OlderCopies { get; init; } = [];
    public List<NotBroughtBack> NotBroughtBack { get; init; } = [];
    /// <summary><see cref="ErrorMessage"/> and those two, short, for the restore's card.</summary>
    internal string? ResultMessage
    {
        get
        {
            static string Names(IEnumerable<string> paths, int count) => string.Join(", ", paths.Take(5).Select(p => p.Replace('/', System.IO.Path.DirectorySeparatorChar)))
                + (count > 5 ? $" and {count - 5:N0} more" : "");
            var parts = new List<string>();
            if (!string.IsNullOrWhiteSpace(ErrorMessage)) parts.Add(ErrorMessage);
            if (TerminalStatus is RestoreTerminalStatus.Success or RestoreTerminalStatus.Warning)
            {
                if (OlderCopies.Count > 0) parts.Add($"An older version was restored, because a newer copy could not be read: {Names(OlderCopies.Select(c => c.Path), OlderCopies.Count)}.");
                if (NotBroughtBack.Count > 0) parts.Add($"Not brought back from earlier revisions: {Names(NotBroughtBack.Select(c => c.Path), NotBroughtBack.Count)}.");
            }
            return parts.Count == 0 ? ErrorMessage : string.Join("\n", parts);
        }
    }
    /// <summary>While they are looked for: how many earlier revisions were
    /// looked in, of how many.</summary>
    public int RevisionsSearched { get; set; }
    public int RevisionsToSearch { get; set; }

    public RestoreTerminalStatus TerminalStatus { get; set; } = RestoreTerminalStatus.Success;
    public string? ErrorMessage { get; set; }
    /// <summary><see cref="RestoreOpResult.Diagnostics"/>.</summary>
    public string? Diagnostics { get; set; }

    public RestoreProgressSnapshot Snapshot() => new(
        TotalFiles, RestoredCount, FailedCount,
        InFlight: 0,
        TotalBytes: TotalBytes,
        BytesRestored: BytesRestored,
        Status: TerminalStatus,
        ErrorMessage: ErrorMessage,
        BytesDownloaded: BytesDownloaded,
        DownloadTotal: DownloadTotal,
        RevisionsSearched: RevisionsSearched,
        RevisionsToSearch: RevisionsToSearch);
}

public readonly record struct RestoreProgressSnapshot(
    int Total, int Restored, int Failed, int InFlight,
    long TotalBytes, long BytesRestored,
    RestoreTerminalStatus Status, string? ErrorMessage,
    long BytesDownloaded = 0, long DownloadTotal = 0,
    int RevisionsSearched = 0, int RevisionsToSearch = 0)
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
