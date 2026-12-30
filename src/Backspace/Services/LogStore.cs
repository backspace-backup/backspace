using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using Backspace.Models;

namespace Backspace.Services;

/// <summary>Persists the latest per-backup run history and its retention policy.
/// Every append is a cross-process transaction: a GUI, scheduler or helper cannot
/// replace another writer's history. Reads return fresh records, including runs
/// completed by a different process since the Logs view was last opened.</summary>
public sealed class LogStore
{
    /// <summary>At most this many runs keep their record and log, whatever
    /// "Keep logs for" says, so a backup every few minutes cannot grow its
    /// history without bound (U390).</summary>
    public int RetainLastNRuns { get; init; } = 500;
    /// <summary>"Keep logs for" in days; Settings' value when not set (tests set it).</summary>
    public int? RetentionDays { get; init; }
    /// <summary>The test suite's default: its records carry fixed dates, some
    /// long past, and only the retention tests mean them to expire.</summary>
    internal static int? RetentionDaysForTests;
    /// <summary>"Keep run history for" in days (U423); Settings' value when not set.</summary>
    public int? HistoryDays { get; init; }
    /// <summary>The clock, for tests.</summary>
    internal Func<DateTime> UtcNow { get; init; } = () => DateTime.UtcNow;
    public event Action<RunRecord>? RunAppended;
    /// <summary>A cache refresh is not a newly completed operation. Consumers
    /// should refresh this backup without moving the user's selection.</summary>
    public event Action<string>? HistoryRefreshed;
    private static readonly object _gate = new();
    private readonly string? _explicitEngineLogsRoot;
    private string EngineLogsRoot => _explicitEngineLogsRoot ?? AppPaths.EngineLogsRoot;
    internal LogStore(string engineLogsRoot) => _explicitEngineLogsRoot = engineLogsRoot;
    /// <summary>The portable copy whose background service's history this
    /// store also reads, when set explicitly (tests).</summary>
    private readonly string? _explicitServiceInstallation;

    public LogStore() { }

    /// <summary>The desktop's own history, plus the background service's
    /// history and logs in <paramref name="installation"/>'s portable folder.</summary>
    internal static LogStore WithServiceOf(string installation) => new(installation, service: true);
    private LogStore(string installation, bool service) => _explicitServiceInstallation = installation;

    /// <summary>The copy whose service history is read: this one, when its
    /// settings are the portable ones beside it.</summary>
    private string? ServiceInstallation()
    {
#if WINDOWS
        if (_explicitServiceInstallation is not null) return _explicitServiceInstallation;
        if (_explicitEngineLogsRoot is not null) return null;
        var root = AppContext.BaseDirectory.TrimEnd('\\');
        return Platform.Windows.ServicePortableLayout.IsPortableConfig(root, AppPaths.ConfigRoot) ? root : null;
#else
        return null;
#endif
    }

    /// <summary>In the Windows service's worker, whose settings folder is the
    /// service's own: the window's history, read with it and never written. It
    /// alone records an erase and the checks run from Verify, and without it
    /// the worker checked a backup just erased (review, 29 December 2026, U463).</summary>
    internal static string? WindowHistory { get; set; }

    private List<RunRecord> WithServiceHistory(string backupId, List<RunRecord> local)
    {
        if (WindowHistory is { } window && _explicitEngineLogsRoot is null && _explicitServiceInstallation is null)
        {
            try { return local.Concat(new LogStore(window).LoadHistoryByBackupId(backupId)).GroupBy(r => r.Id).Select(g => g.First()).OrderByDescending(r => r.StartedUtc).ToList(); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                AppLogger.For<LogStore>().Warning(ex, "The window's run history could not be read; the service's own is used");
                return local;
            }
        }
#if WINDOWS
        if (ServiceInstallation() is { } installation)
        {
            // The service's history and logs are in the portable folder,
            // readable by the desktop: read as they are (U138).
            try { local.AddRange(Platform.Windows.ServiceHistoryFiles.Read(installation, backupId)); }
            // Not taken as "no runs": the cards said NEVER RUN (U433).
            catch (Exception ex) when (ex is not HistoryUnreadableException)
            {
                AppLogger.For<LogStore>().Warning(ex, "The background service's history could not be read");
                throw new HistoryUnreadableException("The background service's history could not be read.", ex);
            }
        }
        return local.GroupBy(r => r.Id).Select(g => g.LastOrDefault(r => !string.IsNullOrEmpty(r.LogPath)) ?? g.Last())
            .OrderByDescending(r => r.StartedUtc).ToList();
#else
        return local;
#endif
    }

    public void RefreshBackgroundHistory(string backupId)
    {
        if (string.IsNullOrEmpty(backupId) || ServiceLogsRoot() is not { } logs) return;
        // The service's files are read on every load (U138): tell the views
        // only when they changed since this backup last looked.
        var signature = ServiceFilesSignature(logs);
        if (signature.Length == 0 || _seenServiceFiles.TryGetValue(backupId, out var seen) && seen == signature) return;
        _seenServiceFiles[backupId] = signature;
        HistoryChanged();
        System.Threading.Tasks.Task.Run(() =>
        {
            try { HistoryRefreshed?.Invoke(backupId); } catch { /* views reload on their own next refresh */ }
        });
    }

    /// <summary>Where the background service records its runs. On macOS and
    /// Linux (U332) it runs as you with the same settings folder, so its
    /// history is this one, written by another process.</summary>
    private string? ServiceLogsRoot()
    {
#if WINDOWS
        if (OperatingSystem.IsWindows())
            return ServiceInstallation() is { } installation
                ? Path.Combine(Platform.Windows.SystemService.DataDirectoryFor(installation), "logs", "engine")
                : null;
#endif
        if (OperatingSystem.IsWindows() || _explicitServiceInstallation is not null || Platform.Unix.UnixBackgroundService.IsHost) return null;
        return EngineLogsRoot;
    }

    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, string> _seenServiceFiles = new(StringComparer.Ordinal);

    /// <summary>When and how large the service's history files are, all
    /// backups together: it changes whenever the service records a run.</summary>
    private (DateTime At, string Logs, string Value) _lastSignature;

    private string ServiceFilesSignature(string logs)
    {
        // Every card asks on the same tick: look once for all of them.
        var last = _lastSignature;
        if (DateTime.UtcNow - last.At < TimeSpan.FromSeconds(1) && last.Logs == logs && last.Value is not null) return last.Value;
        var value = ReadServiceFilesSignature(logs);
        _lastSignature = (DateTime.UtcNow, logs, value);
        return value;
    }

    private static string ReadServiceFilesSignature(string logs)
    {
        try
        {
            if (!Directory.Exists(logs)) return "";
            var parts = new System.Text.StringBuilder();
            foreach (var directory in Directory.EnumerateDirectories(logs).Order(StringComparer.OrdinalIgnoreCase))
                foreach (var name in new[] { "history.json", "timeline.json" })
                {
                    var file = new FileInfo(Path.Combine(directory, name));
                    if (file.Exists) parts.Append(file.FullName).Append('|').Append(file.LastWriteTimeUtc.Ticks).Append('|').Append(file.Length).Append(';');
                }
            return parts.ToString();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return ""; }
    }

    /// <summary>Every transcript has its own identity even when operations
    /// start in the same second or source folders share their final name.</summary>
    internal static string NewTranscriptPath(string folder, string label, DateTime startedUtc)
        => Path.Combine(folder, $"{startedUtc:yyyyMMdd-HHmmss}-{AppPaths.Sanitize(label)}-{Guid.NewGuid():N}.log");

    /// <summary>The history of a backup by its ID, or of the runs of no
    /// backup (<c>[Destinations]</c>) by that folder's name.</summary>
    public string GetHistoryFile(string folder)
        => Path.Combine(EngineLogsRoot, AppPaths.Sanitize(folder), "history.json");

    /// <summary>Where a run is recorded: its backup's folder, named after the
    /// backup's ID (U423), or, for a run of no backup, the folder of its name.</summary>
    internal static string FolderOf(RunRecord record) => string.IsNullOrEmpty(record.BackupId) ? record.BackupName : record.BackupId;

    // ---- Folders named after a backup's ID (U423) ----
    // Up to 1.23, a backup's runs and logs were in a folder named after the
    // backup, so a renamed backup had its runs in several folders, and every
    // read of one backup read every folder. Each folder's runs are moved once
    // into the folder of their backup's ID, their logs with them; the folder
    // goes when nothing is left in it. A folder that can't be sorted yet (a
    // file held) is read as before until it can.

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, List<string>> s_unsorted = new(PathComparer);
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, System.Threading.Tasks.Task> s_sorting = new(PathComparer);
    private static readonly object _sortGate = new();

    /// <summary>The folders holding a backup's runs: any not sorted yet, then
    /// its own. Its own comes last: runs are written there before they leave
    /// the other, so read in this order none is missed while they move.</summary>
    private List<string> FoldersOf(string backupId)
    {
        var own = Path.Combine(EngineLogsRoot, AppPaths.Sanitize(backupId));
        return Unsorted().Where(d => !PathComparer.Equals(d, own)).Append(own).ToList();
    }

    /// <summary>A folder named after a backup's ID holds that backup's runs
    /// only, so there is nothing in it to sort or look for.</summary>
    private static bool NamedAfterAnId(string directory)
        => Path.GetFileName(directory) is { Length: 32 } name && name.All(char.IsAsciiHexDigitLower);

    /// <summary>The folders a reader still has to look in. A reader never
    /// waits for the sorting (U433: after an update the window's first read
    /// waited 278 s for it): it goes on in the background, and until it is
    /// done every folder that may hold other backups' runs is read.</summary>
    private List<string> Unsorted()
    {
        string root;
        try { root = Path.GetFullPath(EngineLogsRoot); }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException) { return new(); }
        if (s_unsorted.TryGetValue(root, out var known)) return known;
        List<string> left;
        try { left = Directory.Exists(root) ? Directory.GetDirectories(root).Where(d => !NamedAfterAnId(d)).ToList() : new(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { throw new HistoryUnreadableException("The run history could not be listed.", ex); }
        // Nothing with runs to move: no need for another thread.
        if (left.Count == 0) { s_unsorted.TryAdd(root, left); return left; }
        s_sorting.GetOrAdd(root, _ => System.Threading.Tasks.Task.Run(SortIntoBackupFolders));
        return left;
    }

    // Windows' names ignore case; on macOS and Linux a name is compared as
    // written (a folder named after an ID differs from another only by case
    // nowhere: IDs are lower-case hex).
    private static StringComparer PathComparer => OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    private List<string> SortIntoBackupFolders()
    {
        string root;
        try { root = Path.GetFullPath(EngineLogsRoot); }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException) { return new(); }
        if (s_unsorted.TryGetValue(root, out var known)) return known;
        lock (_sortGate)
        {
            if (s_unsorted.TryGetValue(root, out known)) return known;
            var left = new List<string>();
            if (Directory.Exists(root))
                foreach (var directory in Directory.GetDirectories(root).Where(d => !NamedAfterAnId(d)))
                {
                    try { SortFolder(root, directory); }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or TimeoutException)
                    {
                        AppLogger.For<LogStore>().Warning(ex, "The runs in {Directory} were left where they are for now", directory);
                        left.Add(directory);
                    }
                }
            s_unsorted[root] = left;
            return left;
        }
    }

    /// <summary>Moves the runs of every backup but the one the folder is named
    /// after into that backup's folder.</summary>
    internal static void SortFolder(string root, string directory)
    {
        if (new DirectoryInfo(directory).Attributes.HasFlag(FileAttributes.ReparsePoint)) return;
        var name = Path.GetFileName(directory);
        var history = Path.Combine(directory, "history.json");
        var timelinePath = Path.Combine(directory, "timeline.json");
        if (!RunHistoryFile.Exists(history) && !RunHistoryFile.Exists(timelinePath)) return;
        bool emptied;
        using (StateFileLock.Acquire(history))
        {
            var records = ReadHistory(history);
            var timeline = ReadHistory(timelinePath);
            var moving = records.Concat(timeline).Select(r => r.BackupId)
                .Where(id => !string.IsNullOrEmpty(id) && !PathComparer.Equals(AppPaths.Sanitize(id), name))
                .Distinct(StringComparer.Ordinal).ToList();
            if (moving.Count == 0) return;
            foreach (var id in moving)
            {
                var target = Path.Combine(root, AppPaths.Sanitize(id));
                Directory.CreateDirectory(target);
                var targetHistory = Path.Combine(target, "history.json");
                var targetTimeline = Path.Combine(target, "timeline.json");
                using (StateFileLock.Acquire(targetHistory))
                {
                    var runs = records.Concat(timeline).Where(r => r.BackupId == id).ToList();
                    // The logs first: a record never names a log that isn't there.
                    foreach (var log in runs.SelectMany(LogPaths).Where(l => !string.IsNullOrWhiteSpace(l)).Distinct(PathComparer))
                    {
                        var from = Path.Combine(directory, Path.GetFileName(log));
                        var to = Path.Combine(target, Path.GetFileName(log));
                        if (string.Equals(Path.GetExtension(from), ".log", StringComparison.OrdinalIgnoreCase) && File.Exists(from) && !File.Exists(to))
                            FileAccessRetry.Run(() => File.Move(from, to), from);
                    }
                    foreach (var run in runs) Relocate(run, name, target);
                    RunHistoryFile.Write(targetHistory, Merged(ReadHistory(targetHistory), records.Where(r => r.BackupId == id)), JsonOpts);
                    WriteTimeline(targetTimeline, Merged(ReadHistory(targetTimeline), timeline.Where(r => r.BackupId == id)));
                }
            }
            records = records.Where(r => !moving.Contains(r.BackupId)).ToList();
            timeline = timeline.Where(r => !moving.Contains(r.BackupId)).ToList();
            RunHistoryFile.Write(history, records, JsonOpts);
            WriteTimeline(timelinePath, timeline);
            emptied = records.Count == 0 && timeline.Count == 0;
        }
        // Nothing else in it (no log of its own, no other file): it goes.
        if (emptied && Directory.EnumerateFiles(directory).All(f => Path.GetFileName(f).StartsWith("history.json", StringComparison.OrdinalIgnoreCase)
                || Path.GetFileName(f).StartsWith("timeline.json", StringComparison.OrdinalIgnoreCase))
            && !Directory.EnumerateDirectories(directory).Any())
            FileAccessRetry.Run(() => { if (Directory.Exists(directory)) OwnFolder.Delete(directory, recursive: true); }, directory, directoryCleanup: true);
    }

    /// <summary>A run's logs as they are after the move: those in the old
    /// folder (by its name: the portable folder may have moved since) now in
    /// <paramref name="target"/>.</summary>
    private static void Relocate(RunRecord run, string oldFolder, string target)
    {
        string Moved(string? log)
        {
            if (string.IsNullOrWhiteSpace(log)) return log ?? "";
            try
            {
                return PathComparer.Equals(Path.GetFileName(Path.GetDirectoryName(Path.GetFullPath(log))), oldFolder)
                    ? Path.Combine(target, Path.GetFileName(log)) : log;
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { return log; }
        }
        run.LogPath = Moved(run.LogPath);
        foreach (var cell in run.Cells) cell.LogPath = Moved(cell.LogPath);
    }

    private static List<RunRecord> Merged(IEnumerable<RunRecord> existing, IEnumerable<RunRecord> added) =>
        existing.Concat(added).GroupBy(r => r.Id)
            // The one that ended, if one did.
            .Select(g => g.FirstOrDefault(r => r.EndedUtc is not null) ?? g.First())
            .OrderByDescending(r => r.StartedUtc).ToList();

    // ---- The window's copies (U296) ----
    // The window's thread never waits on a history file while a copy is
    // there: Windows holds file openings while it makes a shadow copy, and
    // the window, rereading history every few seconds, froze for seconds.
    // A read on the window's thread gets the file read on another thread,
    // waiting at most WindowWait for it; past that it gets the last copy,
    // and HistoryRefreshed tells the views once the fresh one is in. A copy
    // is used until a history is written (any LogStore in this process) or
    // CheckForChanges sees the files changed on disk (another process).

    private static long _generation;
    internal static void HistoryChanged() => System.Threading.Interlocked.Increment(ref _generation);
    internal static TimeSpan WindowWait = TimeSpan.FromMilliseconds(250);
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, (long Generation, byte[] Json)> _windowCopies = new(StringComparer.Ordinal);
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, System.Threading.Tasks.Task<List<RunRecord>>> _windowReads = new(StringComparer.Ordinal);

    private static bool OnWindowThread => Avalonia.Application.Current is not null && Avalonia.Threading.Dispatcher.UIThread.CheckAccess();

    /// <param name="waitFirst">Without a copy yet, wait for the read as long
    /// as it takes; otherwise return null past <see cref="WindowWait"/>.</param>
    private List<RunRecord>? ForWindow(string key, Func<List<RunRecord>> read, Func<string?> backupId, bool waitFirst = true)
    {
        // Read here when this thread holds a lock the read may need.
        if (!OnWindowThread || StateFileLock.HeldByThisThread) return read();
        var generation = System.Threading.Interlocked.Read(ref _generation);
        var hasCopy = _windowCopies.TryGetValue(key, out var copy);
        if (hasCopy && copy.Generation == generation) return Copy(copy.Json);
        // Only the window's thread gets here: one read at a time per list.
        if (!_windowReads.TryGetValue(key, out var reading))
        {
            // A promise fed from a thread of its own: waiting for it never runs
            // the read on this thread, as waiting for a queued task may, and
            // the read never queues behind other work for a free thread (U438).
            var promise = new System.Threading.Tasks.TaskCompletionSource<List<RunRecord>>(System.Threading.Tasks.TaskCreationOptions.RunContinuationsAsynchronously);
            reading = promise.Task;
            _windowReads[key] = reading;
            new System.Threading.Thread(() =>
            {
                try
                {
                    var took = System.Diagnostics.Stopwatch.StartNew();
                    var records = read();
                    // Said, so a slow read can be found (U420).
                    if (took.Elapsed > SlowWindowRead)
                        AppLogger.For<LogStore>().Warning("Reading the history the window asked for ({Key}) took {Seconds:F0} s", key, took.Elapsed.TotalSeconds);
                    _windowCopies[key] = (generation, JsonSerializer.SerializeToUtf8Bytes(records, JsonOpts));
                    promise.SetResult(records);
                }
                catch (Exception ex) { promise.SetException(ex); }
                finally { _windowReads.TryRemove(new KeyValuePair<string, System.Threading.Tasks.Task<List<RunRecord>>>(key, promise.Task)); }
            }) { IsBackground = true, Name = "History for the window" }.Start();
        }
        // The first read waits as long as it takes: there is nothing to show
        // yet. A view that can say it is loading does not wait (U420).
        using (UiStallWatchdog.Doing($"waiting for the history ({key}) to be read"))
        {
            // Unreadable now: what the window already shows stays (U433).
            try { if (!hasCopy && waitFirst || reading.Wait(WindowWait)) return reading.GetAwaiter().GetResult(); }
            catch (AggregateException ex) when (!hasCopy) { throw ex.InnerException ?? ex; }
            catch (Exception) when (hasCopy) { return Copy(copy.Json); }
        }
        _ = reading.ContinueWith(done =>
        {
            if (done.IsCompletedSuccessfully && backupId() is { Length: > 0 } id)
                try { HistoryRefreshed?.Invoke(id); } catch { /* views reload on their own next refresh */ }
        }, System.Threading.Tasks.TaskScheduler.Default);
        return hasCopy ? Copy(copy.Json) : null;
    }

    internal static TimeSpan SlowWindowRead = TimeSpan.FromSeconds(3);

    private static List<RunRecord> Copy(byte[] json) => JsonSerializer.Deserialize<List<RunRecord>>(json, JsonOpts) ?? new();

    private string _localSignature = "";
    private int _checking;

    /// <summary>Off the window's thread: notices history another process
    /// wrote (its own and, with a background service, the service's), so the
    /// window's copies are reread and the views told (U296).</summary>
    internal void CheckForChanges(IEnumerable<string> backupIds)
    {
        if (System.Threading.Interlocked.Exchange(ref _checking, 1) == 1) return;
        try
        {
            var ids = backupIds.ToArray();
            var local = ReadServiceFilesSignature(EngineLogsRoot);
            if (local != _localSignature)
            {
                var first = _localSignature.Length == 0 && _windowCopies.IsEmpty;
                _localSignature = local;
                if (!first)
                {
                    HistoryChanged();
                    foreach (var id in ids)
                        try { HistoryRefreshed?.Invoke(id); } catch { /* views reload on their own next refresh */ }
                }
            }
            foreach (var id in ids) RefreshBackgroundHistory(id);
        }
        finally { System.Threading.Interlocked.Exchange(ref _checking, 0); }
    }

    public List<RunRecord> LoadHistory(string backupName)
        => ForWindow("name|" + backupName, () => ReadHistoryByName(backupName),
            () => ServiceLocator.Config?.Current.Backups.FirstOrDefault(b => b.Name == backupName)?.Id)!;

    /// <summary>As <see cref="HistoryByBackupIdIfReady"/>, for the runs of
    /// no backup (<c>[Destinations]</c>). <see cref="HistoryRefreshed"/> gives
    /// the name when they are in.</summary>
    internal List<RunRecord>? HistoryByNameIfReady(string backupName)
        => ForWindow("name|" + backupName, () => ReadHistoryByName(backupName), () => backupName, waitFirst: false);

    private List<RunRecord> ReadHistoryByName(string backupName)
    {
        var file = GetHistoryFile(backupName);
        try { return RunHistoryFile.ReadShared(file, file, JsonOpts); }
        catch (Exception ex)
        {
            AppLogger.For<LogStore>().Warning(ex, "Couldn't read history for {Backup}", backupName);
            return new();
        }
    }

    /// <summary>A backup's runs, from the folder named after its ID (U423).
    /// Throws <see cref="HistoryUnreadableException"/> when they can't be read:
    /// an unread history never looks like a backup that never ran (U433).</summary>
    public List<RunRecord> LoadHistoryByBackupId(string backupId)
    {
        if (string.IsNullOrEmpty(backupId)) return new();
        return ForWindow("id|" + backupId, () => ReadHistoryByBackupId(backupId), () => backupId)!;
    }

    /// <summary>For a view that can say it is loading (Activity &amp; logs):
    /// the backup's history, or null while the window has no copy yet and the
    /// read takes longer than <see cref="WindowWait"/>; <see cref="HistoryRefreshed"/>
    /// says when it is in. The window never waits for it (U420, owner, 18
    /// December 2026: picking local_c in Activity &amp; logs held the window
    /// for 616 s while its history was read).</summary>
    internal List<RunRecord>? HistoryByBackupIdIfReady(string backupId)
        => string.IsNullOrEmpty(backupId) ? new()
            : ForWindow("id|" + backupId, () => ReadHistoryByBackupId(backupId), () => backupId, waitFirst: false);

    private List<RunRecord> ReadHistoryByBackupId(string backupId)
    {
        if (!Directory.Exists(EngineLogsRoot)) return WithServiceHistory(backupId, new());
        return WithServiceHistory(backupId, ReadFolders(backupId, timeline: false));
    }

    /// <summary>The backup's runs from every folder that may hold them, read
    /// without a lock. A list that is damaged is made up for by the other of
    /// the pair (the timeline has every run, without its details); when a
    /// folder has neither, and it is the backup's own or no other has a run,
    /// the history is unreadable, which is not the same as empty.</summary>
    private List<RunRecord> ReadFolders(string backupId, bool timeline)
    {
        var own = Path.Combine(EngineLogsRoot, AppPaths.Sanitize(backupId));
        var merged = new List<RunRecord>();
        Exception? unreadable = null;
        var ownUnreadable = false;
        foreach (var directory in FoldersOf(backupId))
        {
            var history = Path.Combine(directory, "history.json");
            var here = NamesIn(directory);
            Exception? failed = null;
            List<RunRecord>? From(string file)
            {
                try { return RunHistoryFile.ReadShared(Path.Combine(directory, file), history, JsonOpts); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
                {
                    AppLogger.For<LogStore>().Warning(ex, "Skipping unreadable {File} in {Directory}", file, directory);
                    failed ??= ex;
                    return null;
                }
            }
            var detailed = From("history.json");
            var dated = timeline || detailed is null ? From("timeline.json") : null;
            merged.AddRange((dated ?? new()).Concat(detailed ?? new()).Where(r => r.BackupId == backupId).Select(r => WithLogsHere(r, directory, here)));
            // One of the two is enough to know the latest runs.
            if (failed is null || detailed is { Count: > 0 } || dated is { Count: > 0 }) continue;
            var isOwn = PathComparer.Equals(directory, own);
            // A damaged list of other backups is no reason to doubt this one's.
            if (!isOwn && failed is JsonException && !Mentions(directory, backupId)) continue;
            unreadable ??= failed;
            ownUnreadable |= isOwn;
        }
        if (unreadable is not null && (ownUnreadable || merged.Count == 0))
            throw new HistoryUnreadableException("This backup's history could not be read: " + unreadable.Message, unreadable);
        // The detailed record of a run comes after its dated one, and is kept.
        return merged.GroupBy(r => r.Id).Select(g => g.Last()).OrderByDescending(r => r.StartedUtc).ToList();
    }

    /// <summary>A record holds its logs' full paths: after Backspace's folder
    /// is moved (by hand, or out of Downloads) they name the old place, and
    /// every earlier log read as deleted (U463). The file of that name beside
    /// the record is the one; a log that is gone keeps its recorded path.</summary>
    private static RunRecord WithLogsHere(RunRecord record, string directory, Lazy<HashSet<string>> names)
    {
        string Here(string recorded)
        {
            if (string.IsNullOrEmpty(recorded) || recorded.StartsWith(directory, StringComparison.OrdinalIgnoreCase)) return recorded;
            // The folder may come from another system: both separators.
            var name = recorded[(recorded.LastIndexOfAny(['\\', '/']) + 1)..];
            return names.Value.Contains(name) && !File.Exists(recorded) ? Path.Combine(directory, name) : recorded;
        }
        record.LogPath = Here(record.LogPath);
        foreach (var cell in record.Cells) cell.LogPath = Here(cell.LogPath);
        return record;
    }

    /// <summary>The logs in a folder, listed once and only when a record
    /// names one elsewhere.</summary>
    private static Lazy<HashSet<string>> NamesIn(string directory) => new(() =>
    {
        try { return Directory.EnumerateFiles(directory, "*.log").Select(f => Path.GetFileName(f)!).ToHashSet(PathComparer); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return new(); }
    });

    /// <summary>Whether a list that can't be parsed names this backup.</summary>
    private static bool Mentions(string directory, string backupId)
    {
        try
        {
            return new[] { "history.json", "timeline.json" }.Select(f => Path.Combine(directory, f)).Where(File.Exists)
                .Any(f => { using var reader = new StreamReader(new FileStream(f, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete));
                    return reader.ReadToEnd().Contains(backupId, StringComparison.Ordinal); });
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return true; }
    }

    /// <summary>Saves a run's record, replacing the one with its id: the one
    /// place a run's record changes state (U413). An ended record is made
    /// consistent first (<see cref="RunLifecycle.Seal"/>), and a move the
    /// lifecycle does not allow (an ended run saved as running again, or as
    /// ended differently) is refused, the record saved first kept. Returns
    /// false when refused.</summary>
    public bool AppendRun(RunRecord record)
    {
        ArgumentNullException.ThrowIfNull(record);
        if (RunLifecycle.Seal(record) is { } sealedAs)
            AppLogger.For<LogStore>().Warning("The record of run {Id} ({Kind} of {Backup}) was made consistent: {Change}",
                record.Id, record.Kind, record.BackupName, sealedAs);
        lock (_gate)
        {
            var file = GetHistoryFile(FolderOf(record));
            using var transaction = StateFileLock.Acquire(file);
            List<RunRecord> previous;
            try { previous = ReadHistory(file); }
            catch (JsonException ex)
            {
                // Do not replace even corrupt history if its recovery copy
                // failed. The broken list may be a pending or previous copy
                // with no history.json beside it: keep every one.
                var preserved = RunHistoryFile.PreserveBroken(file);
                AppLogger.For<LogStore>().Error(ex, "Corrupt history preserved at {Preserved}", string.Join(", ", preserved));
                previous = new();
            }
            // Ended once: a second end, or a run starting again, is not saved.
            if (previous.FirstOrDefault(r => r.Id == record.Id) is { } saved
                && RunLifecycle.Refusal(RunLifecycle.StateOf(saved), RunLifecycle.StateOf(record)) is { } refusal)
            {
                AppLogger.For<LogStore>().Warning("Kept the saved record of run {Id} ({Kind} of {Backup}): {Refusal}",
                    record.Id, record.Kind, record.BackupName, refusal);
                return false;
            }
            var all = previous.Where(r => r.Id != record.Id).Append(record).OrderByDescending(r => r.StartedUtc).ToList();
            // Keep compact dated outcomes after detailed transcripts expire.
            // The same cross-process transaction protects both files. Writing
            // this first preserves the terminal result even if history fails.
            var timelinePath = Path.Combine(Path.GetDirectoryName(file)!, "timeline.json");
            var timelineSaved = false;
            try
            {
                List<RunRecord> earlier;
                try { earlier = ReadHistory(timelinePath); }
                catch (JsonException ex)
                {
                    // A corrupt timeline failed every later append, so no
                    // run was recorded any more (review, 30 November 2026):
                    // keep a copy and start it afresh from the detailed history.
                    var preserved = RunHistoryFile.PreserveBroken(timelinePath);
                    AppLogger.For<LogStore>().Error(ex, "Corrupt timeline preserved at {Preserved}", string.Join(", ", preserved));
                    earlier = new();
                }
                var merged = earlier.Concat(all).GroupBy(r => r.Id)
                    .Select(g => g.Last()).OrderByDescending(r => r.StartedUtc).ToList();
                // "Keep run history for" (U423): older runs go, but never the
                // few the schedule and the cards still need.
                var timeline = HistoryRetained(merged, HistoryDays ?? ServiceLocator.Config?.Current.Logging.HistoryRetentionDays
                        ?? LoggingSettings.DefaultHistoryRetentionDays, UtcNow())
                    .Select(r => new RunRecord
                    {
                        Id = r.Id, BackupId = r.BackupId, BackupName = r.BackupName, Kind = r.Kind,
                        TriggeredAutomatically = r.TriggeredAutomatically, StartedUtc = r.StartedUtc,
                        EndedUtc = r.EndedUtc, Status = r.Status, Summary = r.Summary, Checks = r.Checks,
                        // How it ended and which check it was: once its details
                        // expire this copy is all there is (U463).
                        StoppedByYou = r.StoppedByYou, Interrupted = r.Interrupted, CutShort = r.CutShort,
                        CheckId = r.CheckId, CheckKind = r.CheckKind,
                        LogPath = r.LogPath,
                        // What it added and freed stays after its log expires (U142).
                        FilesNew = r.FilesNew, FilesModified = r.FilesModified, BytesUploaded = r.BytesUploaded,
                        SnapshotsRemoved = r.SnapshotsRemoved, BytesFreed = r.BytesFreed, QueuedFor = r.QueuedFor,
                        Notes = r.Notes, ErasedDestinationId = r.ErasedDestinationId, ErasedStorageName = r.ErasedStorageName,
                    }).ToList();
                WriteTimeline(timelinePath, timeline);
                timelineSaved = true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // The archive is an extra copy. If a scanner holds it, keep
                // every pending result and transcript in detailed history.
                // The next append retries the archive before expiring anything.
                AppLogger.For<LogStore>().Warning(ex, "Timeline is unavailable; retaining all detailed history until it can be saved: {Path}", timelinePath);
            }
            var retained = timelineSaved ? Retained(all, RetentionDays ?? RetentionDaysForTests ?? AppLogger.RetentionDays, RetainLastNRuns, UtcNow()) : all;
            var kept = retained.Select(r => r.Id).ToHashSet(StringComparer.Ordinal);
            var expired = timelineSaved ? all.Where(r => !kept.Contains(r.Id)).ToList() : new List<RunRecord>();
            RunHistoryFile.Write(file, retained, JsonOpts);

            // Only a log named by an expired record is ours to remove. Sweeping
            // every unreferenced .log erased concurrent runs before they had a
            // terminal history entry. Keep pruning in the transaction so another
            // append cannot add a reference between the decision and deletion.
            var comparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
            var referenced = new HashSet<string>(retained.SelectMany(LogPaths), comparer);
            var directory = Path.GetFullPath(Path.GetDirectoryName(file)!);
            foreach (var obsolete in expired.SelectMany(LogPaths).Distinct(comparer))
            {
                if (string.IsNullOrWhiteSpace(obsolete) || referenced.Contains(obsolete)) continue;
                try
                {
                    var full = Path.GetFullPath(obsolete);
                    if (!comparer.Equals(Path.GetDirectoryName(full), directory)
                        || !string.Equals(Path.GetExtension(full), ".log", StringComparison.OrdinalIgnoreCase)) continue;
                    File.Delete(full);
                }
                catch (Exception ex) { AppLogger.For<LogStore>().Debug(ex, "Could not prune expired transcript"); }
            }
            if (timelineSaved) PruneUnnamedTranscripts(directory, retained.SelectMany(LogPaths), RetentionDays ?? RetentionDaysForTests ?? AppLogger.RetentionDays, UtcNow());
        }
        try { RunAppended?.Invoke(record); }
        catch { /* subscriber failures must not invalidate persisted history */ }
        return true;
    }

    /// <summary>The runs that keep their record and log (U390, owner, 14 December
    /// 2026: "We already have a retention logic in settings for logs"): those
    /// that ended within Settings' "Keep logs for" days, and always the newest
    /// of each kind (backup, check, cleanup...), so a card's last result can
    /// still be opened however long ago it ran; at most <paramref name="maximum"/>.
    /// Before, the 30 newest runs were kept whatever the setting said. What each
    /// run added and freed stays in the timeline after its log goes (U142).</summary>
    /// <param name="newestFirst">The history, newest run first.</param>
    internal static List<RunRecord> Retained(IReadOnlyList<RunRecord> newestFirst, int days, int maximum, DateTime nowUtc)
    {
        var since = nowUtc - TimeSpan.FromDays(Math.Max(1, days));
        var always = AlwaysKept(newestFirst);
        var recent = newestFirst.Where(r => (r.EndedUtc ?? r.StartedUtc) >= since).Take(Math.Max(0, maximum))
            .Select(r => r.Id).ToHashSet(StringComparer.Ordinal);
        return newestFirst.Where(r => always.Contains(r.Id) || recent.Contains(r.Id)).ToList();
    }

    /// <summary>The runs of a backup's History (timeline.json) kept: those
    /// that ended within Settings' "Keep run history for" days (U423), and
    /// always <see cref="AlwaysKept"/>.</summary>
    internal static List<RunRecord> HistoryRetained(IReadOnlyList<RunRecord> newestFirst, int days, DateTime nowUtc)
    {
        var since = nowUtc - TimeSpan.FromDays(Math.Clamp(days, LoggingSettings.MinimumHistoryRetentionDays, LoggingSettings.MaximumHistoryRetentionDays));
        var always = AlwaysKept(newestFirst);
        return newestFirst.Where(r => always.Contains(r.Id) || (r.EndedUtc ?? r.StartedUtc) >= since).ToList();
    }

    /// <summary>What both settings always keep, however long ago (owner, 19
    /// December 2026, U423): the newest run of each kind (each check on its
    /// own) and the newest that ended, whatever its result; the newest
    /// complete backup; and each check's newest pass. The schedule, the cards
    /// and the notifications read these.</summary>
    internal static HashSet<string> AlwaysKept(IReadOnlyList<RunRecord> newestFirst)
    {
        var kept = new HashSet<string>(StringComparer.Ordinal);
        var newest = new HashSet<string>(StringComparer.Ordinal);
        var ended = new HashSet<string>(StringComparer.Ordinal);
        var passed = new HashSet<string>(StringComparer.Ordinal);
        var complete = false;
        foreach (var run in newestFirst)
        {
            var kind = run.Kind + "|" + (run.CheckId ?? run.CheckKind?.ToString() ?? "");
            if (newest.Add(kind)) kept.Add(run.Id);
            if (run.EndedUtc is not null && ended.Add(kind)) kept.Add(run.Id);
            if (!complete && run.Complete) { complete = true; kept.Add(run.Id); }
            if (run.Kind is RunKind.Check or RunKind.TestRestore && run.EndedUtc is not null
                && run.Status == BackupRunStatus.Success && passed.Add(kind)) kept.Add(run.Id);
        }
        return kept;
    }

    /// <summary>A transcript no kept run names, untouched for longer than "Keep
    /// logs for" and at least a week (U390): older versions left some behind
    /// (the owner's folder had 17 from November), and nothing named them for
    /// the expiry above to find. A week of silence keeps the log of a run
    /// still going in another process, whose record is not written yet. Logs
    /// are matched by file name, which is unique: a record keeps the folder
    /// it was written in, and the portable folder may have moved since.</summary>
    internal static void PruneUnnamedTranscripts(string directory, IEnumerable<string> namedLogs, int days, DateTime nowUtc)
    {
        var named = new HashSet<string>(namedLogs.Where(p => !string.IsNullOrWhiteSpace(p)).Select(Path.GetFileName)!,
            OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        var before = nowUtc - TimeSpan.FromDays(Math.Max(7, days));
        try
        {
            foreach (var log in Directory.EnumerateFiles(directory, "*.log"))
            {
                try
                {
                    var file = new FileInfo(log);
                    if (named.Contains(file.Name) || file.Attributes.HasFlag(FileAttributes.ReparsePoint)
                        || file.LastWriteTimeUtc >= before) continue;
                    file.Delete();
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    AppLogger.For<LogStore>().Debug(ex, "Could not prune an old transcript");
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            AppLogger.For<LogStore>().Debug(ex, "Could not list old transcripts");
        }
    }

    /// <summary>Delete every run record and transcript of a removed backup,
    /// across the folders of its earlier names (U029, 29 October 2026).
    /// Records of other backups in a shared folder are kept; a folder left
    /// with nothing else in it is removed.</summary>
    public void ForgetBackup(string backupId)
    {
        if (string.IsNullOrEmpty(backupId) || !Directory.Exists(EngineLogsRoot)) return;
        var comparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        // Sorted first, so none of its runs is still on its way between folders.
        SortIntoBackupFolders();
        var folders = FoldersOf(backupId);
        lock (_gate)
        {
            foreach (var directory in folders.Where(Directory.Exists))
            {
                if (new DirectoryInfo(directory).Attributes.HasFlag(FileAttributes.ReparsePoint)) continue;
                var history = Path.Combine(directory, "history.json");
                var timelinePath = Path.Combine(directory, "timeline.json");
                try
                {
                    using (StateFileLock.Acquire(history))
                    {
                        // Where the logs are now, the folder moved or not (U463).
                        var here = NamesIn(directory);
                        var records = ReadHistory(history).ConvertAll(r => WithLogsHere(r, directory, here));
                        var timeline = ReadHistory(timelinePath).ConvertAll(r => WithLogsHere(r, directory, here));
                        var removed = records.Concat(timeline).Where(r => r.BackupId == backupId).ToList();
                        if (removed.Count == 0) continue;
                        var keptRecords = records.Where(r => r.BackupId != backupId).ToList();
                        var keptTimeline = timeline.Where(r => r.BackupId != backupId).ToList();
                        var stillReferenced = new HashSet<string>(keptRecords.Concat(keptTimeline).SelectMany(LogPaths), comparer);
                        var full = Path.GetFullPath(directory);
                        foreach (var log in removed.SelectMany(LogPaths).Distinct(comparer))
                        {
                            if (string.IsNullOrWhiteSpace(log) || stillReferenced.Contains(log)) continue;
                            try
                            {
                                var path = Path.GetFullPath(log);
                                if (comparer.Equals(Path.GetDirectoryName(path), full)
                                    && string.Equals(Path.GetExtension(path), ".log", StringComparison.OrdinalIgnoreCase)) FileAccessRetry.DeleteIfExists(path);
                            }
                            catch (Exception ex) { AppLogger.For<LogStore>().Debug(ex, "Could not delete a removed backup's transcript"); }
                        }
                        RunHistoryFile.Write(history, keptRecords, JsonOpts);
                        WriteTimeline(timelinePath, keptTimeline);
                        if (keptRecords.Count > 0 || keptTimeline.Count > 0) continue;
                    }
                    // Nothing else lives here: drop the folder, unless another
                    // file (for example an unrelated transcript) is still in it.
                    var others = Directory.EnumerateFileSystemEntries(directory)
                        .Where(e => !Path.GetFileName(e).StartsWith("history.json", StringComparison.OrdinalIgnoreCase)
                                 && !Path.GetFileName(e).StartsWith("timeline.json", StringComparison.OrdinalIgnoreCase));
                    if (!others.Any()) FileAccessRetry.Run(() => { if (Directory.Exists(directory)) OwnFolder.Delete(directory, recursive: true); }, directory, directoryCleanup: true);
                }
                catch (Exception ex) { AppLogger.For<LogStore>().Warning(ex, "A removed backup's history in {Directory} was kept", directory); }
            }
        }
    }

    public List<RunRecord> LoadTimelineByBackupId(string backupId)
    {
        if (string.IsNullOrEmpty(backupId)) return new();
        return ForWindow("timeline|" + backupId, () => ReadTimelineByBackupId(backupId), () => backupId);
    }

    private List<RunRecord> ReadTimelineByBackupId(string backupId)
    {
        if (!Directory.Exists(EngineLogsRoot)) return WithServiceHistory(backupId, new());
        return WithServiceHistory(backupId, ReadFolders(backupId, timeline: true));
    }

    private static void WriteTimeline(string path, List<RunRecord> records) => RunHistoryFile.Write(path, records, JsonOpts);

    private static List<RunRecord> ReadHistory(string file) => RunHistoryFile.Read(file, JsonOpts);

    private static IEnumerable<string> LogPaths(RunRecord record)
        => new[] { record.LogPath }.Concat(record.Cells.Select(c => c.LogPath));

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() },
    };
}
