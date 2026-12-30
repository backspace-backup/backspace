using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Backspace.Models;

namespace Backspace.Services;

public sealed record TestRestoreOptions(bool Full = false, double SamplePercent = 1, long MaximumSampleBytes = 1024L * 1024 * 1024,
    bool CompareOriginals = false)
{
    /// <summary>The check's name, as its entry names it (U408): every file is "all files".</summary>
    public string Label => EveryFile ? "Restore check (all files)" : $"Restore check ({SamplePercent:0.##}% of files)";
    /// <summary>Every file of the backup is restored: "all files", or 100% with
    /// no download limit (the owner's scheduled 100% check, U365).</summary>
    public bool EveryFile => Full || (SamplePercent >= 100 && MaximumSampleBytes == 0);
    public void Validate()
    {
        if (!double.IsFinite(SamplePercent) || SamplePercent <= 0 || SamplePercent > 100 || MaximumSampleBytes < 0)
            throw new ArgumentException("Choose a percentage above 0 and at most 100, and a non-negative download limit.");
    }
}

internal sealed class TestRestoreJournal
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string BackupId { get; set; } = "";
    public string BackupName { get; set; } = "";
    public string RouteFingerprint { get; set; } = "";
    /// <summary>The destinations it checks (<see cref="Backup.TargetKey"/>):
    /// one out of reach, or not this check's, isn't among them. Resumed with
    /// all the backup's, it was refused as "settings changed" (U463). Null in a
    /// record of an earlier version.</summary>
    public string[]? TargetKeys { get; set; }
    public TestRestoreOptions Options { get; set; } = new();
    public DateTime StartedUtc { get; set; } = DateTime.UtcNow;
    public DateTime? EndedUtc { get; set; }
    /// <summary>Its <see cref="RestoreCheckState"/>, by the name every version
    /// saves; changed only through <see cref="Move"/> (U431).</summary>
    public string State { get; set; } = RestoreCheckStates.Name(RestoreCheckState.Running);

    /// <summary>Not ended: it runs, or resumes at the next start.</summary>
    internal bool IsUnderway => RestoreCheckStates.IsUnderway(State);

    /// <summary>Moves the record to <paramref name="next"/>, unless its
    /// lifecycle forbids it (an ended check resuming, or ending again
    /// differently): that move is refused and logged (U431).</summary>
    internal bool Move(RestoreCheckState next)
    {
        if (RestoreCheckStates.Refusal(State, next) is { } refused)
        {
            AppLogger.For<TestRestoreJournal>().Warning("Restore check {Id} of {BackupName} was not moved: {Refusal}", Id, BackupName, refused);
            return false;
        }
        State = RestoreCheckStates.Name(next);
        return true;
    }
    public string Summary { get; set; } = "Preparing the restore check…";
    public bool Dismissed { get; set; }
    public bool Scheduled { get; set; }
    /// <summary>Run as a check you started (Verify), not by the schedule: not
    /// labelled "Automatic" in Activity.</summary>
    public bool StartedByOwner { get; set; }
    /// <summary>Run by a check run, whose record holds its result (U413, one
    /// record per check): it saves no record of its own and is not listed
    /// apart while it runs. Resumed after Backspace restarted, it runs on its
    /// own and saves its own record again.</summary>
    public bool CheckRun { get; set; }
    public List<TestRestoreCell> Cells { get; set; } = new();

    /// <summary>The cells' file lists and results, kept beside the record
    /// (U425): <c>&lt;id&gt;.&lt;cell&gt;.files.json</c>, written once, and
    /// <c>&lt;id&gt;.&lt;cell&gt;.results.jsonl</c>, to which each batch adds its
    /// results. The record itself stays small: it was rewritten whole, file list
    /// and results included, after every batch (100-300 MB for a million files).</summary>
    internal static string FilesFileName(string id, int cell) => $"{id}.{cell}.files.json";
    internal static string ResultsFileName(string id, int cell) => $"{id}.{cell}.results.jsonl";

    /// <summary>Reads a record and the lists kept beside it. A record saved by
    /// an earlier version holds them itself.</summary>
    internal static TestRestoreJournal Load(string path, CancellationToken ct = default)
    {
        var journal = JsonSerializer.Deserialize<TestRestoreJournal>(FileAccessRetry.Get(() => File.ReadAllText(path), path, ct: ct))
            ?? throw new IOException("Empty test restore journal.");
        var root = Path.GetDirectoryName(path)!;
        foreach (var cell in journal.Cells)
        {
            if (cell.FilesFile is { } files && Path.GetFileName(files) == files)
            {
                var filesPath = Path.Combine(root, files);
                cell.Files = JsonSerializer.Deserialize<List<RevisionFile>>(FileAccessRetry.Get(() => File.ReadAllText(filesPath), filesPath, ct: ct)) ?? new();
            }
            if (cell.ResultsFile is { } results && Path.GetFileName(results) == results && File.Exists(Path.Combine(root, results)))
            {
                var resultsPath = Path.Combine(root, results);
                // A later line for the same file replaces the earlier one; the
                // order is the first one's. A last line cut short is left out.
                var byPath = new Dictionary<string, int>(StringComparer.Ordinal);
                var read = new List<FileVerifyResult>();
                foreach (var line in FileAccessRetry.Get(() => File.ReadAllLines(resultsPath), resultsPath, ct: ct))
                {
                    FileVerifyResult? result;
                    try { result = JsonSerializer.Deserialize<FileVerifyResult>(line); }
                    catch (JsonException) { continue; }
                    if (result is null) continue;
                    if (byPath.TryGetValue(result.Path, out var at)) read[at] = result;
                    else { byPath[result.Path] = read.Count; read.Add(result); }
                }
                cell.Results = read;
            }
        }
        return journal;
    }

    /// <summary>Removes a record and the lists kept beside it.</summary>
    internal static void Delete(string path)
    {
        var root = Path.GetDirectoryName(path)!;
        var id = Path.GetFileNameWithoutExtension(path);
        foreach (var side in Directory.EnumerateFiles(root, id + ".*.files.json").Concat(Directory.EnumerateFiles(root, id + ".*.results.jsonl")).ToList())
            File.Delete(side);
        File.Delete(path);
    }
}

internal sealed class TestRestoreCell
{
    public string Key { get; set; } = "";
    public RevisionSummary Snapshot { get; set; }
    /// <summary>Kept beside the record (<see cref="FilesFile"/>, U425).</summary>
    [System.Text.Json.Serialization.JsonIgnore] public List<RevisionFile> Files { get; set; } = new();
    /// <summary>Kept beside the record (<see cref="ResultsFile"/>, U425).</summary>
    [System.Text.Json.Serialization.JsonIgnore] public List<FileVerifyResult> Results { get; set; } = new();
    public string? FilesFile { get; set; }
    public string? ResultsFile { get; set; }
    /// <summary>A record saved by an earlier version holds the lists itself.</summary>
    [System.Text.Json.Serialization.JsonPropertyName("Files"), System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public List<RevisionFile>? SavedFiles { get => null; set { if (value is not null) Files = value; } }
    [System.Text.Json.Serialization.JsonPropertyName("Results"), System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public List<FileVerifyResult>? SavedResults { get => null; set { if (value is not null) Results = value; } }
    public List<FileVerifyResult> Missing { get; set; } = new();
    public string? Error { get; set; }
    public bool Complete { get; set; }
}

/// <summary>One invocation's durable plan and completed batches. Restored bytes
/// are temporary; the journal is outside the scratch-folder sweep.</summary>
internal sealed class TestRestoreContext
{
    private readonly object _sync = new();
    private readonly string _path;
    private readonly string _historyPath;
    private readonly Dictionary<string, DateTime> _history;
    private readonly ActiveRestoreSession _session;
    private readonly CancellationToken _cancellation;
    internal TestRestoreJournal Journal { get; }
    internal RestoreControl? Control { get; }
    internal bool MaintenanceLeaseHeld { get; init; }
    internal TestRestoreContext(TestRestoreJournal journal, string path, ActiveRestoreSession session, string historyPath, RestoreControl? control = null, CancellationToken cancellation = default)
    {
        _cancellation = cancellation;
        Control = control;
        Journal = journal; _path = path; _session = session; _historyPath = historyPath;
        _history = File.Exists(historyPath)
            ? ReadHistory(historyPath)
            : new();
    }

    /// <summary>It only decides which files a sample takes first: one that
    /// can't be read is started afresh, not a reason for every check to fail
    /// (review, 28 December 2026, U463).</summary>
    private static Dictionary<string, DateTime> ReadHistory(string path)
    {
        try { return JsonSerializer.Deserialize<Dictionary<string, DateTime>>(FileAccessRetry.Get(() => File.ReadAllText(path), path)) ?? new(); }
        catch (JsonException ex)
        {
            AppLogger.For<TestRestoreContext>().Warning(ex, "Which files were checked when could not be read; it is started afresh: {Path}", path);
            return new();
        }
    }

    internal static string Hash(string text) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text))).ToLowerInvariant();
    internal static string CellKey(string source, Destination dest, string storage) => Hash(source + "\0" + dest.Id + "\0" + storage);
    internal static string FileKey(string cell, RevisionFile file) => Hash(cell + "\0" + file.Path + "\0" + file.SizeBytes + "\0" + file.ModifiedUtc.ToUniversalTime().Ticks);
    internal static string Fingerprint(Backup backup, ConfigStore config) => Hash(JsonSerializer.Serialize(new
    {
        backup.Id, backup.SourcePaths, backup.FiltersText, backup.ExcludeCloudFiles,
        Targets = backup.Targets.Select(t =>
        {
            var d = config.Current.Destinations.FirstOrDefault(d => d.Id == t.DestinationId);
            return new { t.DestinationId, t.StorageName, d?.Kind, d?.PathOrSubpath, d?.ExpectedDriveLetter, d?.ExpectedVolumeLabel,
                d?.NetworkUsername, d?.NetworkPasswordRef, d?.S3Endpoint, d?.S3Region, d?.S3Bucket, d?.S3AccessKeyRef, d?.S3SecretKeyRef,
                d?.OAuthTokenRef, d?.OneDriveDriveId, d?.OneDriveDriveType, d?.OneDriveAppFolderId,
                d?.CloudAppFolderOnly, d?.StoragePasswordRef, d?.Encrypted };
        })
    }));

    internal static void WriteAtomic<T>(string path, T value, CancellationToken ct = default, FileWaitReason? reason = null)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(stream, value);
                stream.Flush(flushToDisk: true);
            }
            FileAccessRetry.Run(() => File.Move(temp, path, overwrite: true), path, reason ?? FileWaitReason.Progress, ct);
        }
        finally
        {
            // Waits out a held file (U135); other errors are ignored to
            // preserve the original save error.
            FileAccessRetry.DeleteIfExists(temp);
        }
    }

    internal void Save() { lock (_sync) WriteJournal(_cancellation); }

    /// <summary>Writes the record; a cell's lists not yet beside it (a cell
    /// read from an earlier version's record) are written first (U425).</summary>
    private void WriteJournal(CancellationToken ct = default, FileWaitReason? reason = null)
    {
        WriteSides(_path, Journal, ct);
        WriteAtomic(_path, Journal, ct, reason);
    }

    internal static void WriteSides(string path, TestRestoreJournal journal, CancellationToken ct = default)
    {
        var root = Path.GetDirectoryName(path)!;
        for (var i = 0; i < journal.Cells.Count; i++)
        {
            var cell = journal.Cells[i];
            if (cell.FilesFile is null)
            {
                var name = TestRestoreJournal.FilesFileName(journal.Id, i);
                WriteAtomic(Path.Combine(root, name), cell.Files, ct);
                cell.FilesFile = name;
            }
            if (cell.ResultsFile is null && cell.Results.Count > 0)
            {
                var name = TestRestoreJournal.ResultsFileName(journal.Id, i);
                AppendResults(Path.Combine(root, name), cell.Results, ct, replace: true);
                cell.ResultsFile = name;
            }
        }
    }

    /// <summary>Adds results to a cell's results file, one per line.</summary>
    private static void AppendResults(string path, IEnumerable<FileVerifyResult> results, CancellationToken ct, bool replace = false)
    {
        var text = new StringBuilder();
        foreach (var result in results) text.Append(JsonSerializer.Serialize(result)).Append('\n');
        FileAccessRetry.Run(() =>
        {
            using var stream = new FileStream(path, replace ? FileMode.Create : FileMode.Append, FileAccess.Write, FileShare.Read);
            stream.Write(Encoding.UTF8.GetBytes(text.ToString()));
            stream.Flush(flushToDisk: true);
        }, path, FileWaitReason.Progress, ct);
    }
    internal void Dismiss()
    {
        lock (_sync)
        {
            var previous = Journal.Dismissed;
            Journal.Dismissed = true;
            try { WriteJournal(reason: FileWaitReason.Dismiss); }
            catch { Journal.Dismissed = previous; throw; }
        }
    }
    internal bool Finish(RestoreCheckState state, string summary, bool allowCancelledFailure = false)
    {
        lock (_sync)
        {
            if (state is RestoreCheckState.Completed or RestoreCheckState.Failed && !allowCancelledFailure && _cancellation.IsCancellationRequested) return false;
            // A cancelled check becomes a failure only when its cancellation itself failed.
            if (!allowCancelledFailure && state == RestoreCheckState.Failed
                && RestoreCheckStates.Parse(Journal.State) == RestoreCheckState.Cancelled) return false;
            var previous = (Journal.State, Journal.Summary, Journal.EndedUtc);
            if (!Journal.Move(state)) return false;
            Journal.Summary = summary; Journal.EndedUtc = DateTime.UtcNow;
            // Cancellation of the work must not prevent saving its stopped result.
            try { WriteJournal(reason: FileWaitReason.Result); }
            catch { (Journal.State, Journal.Summary, Journal.EndedUtc) = previous; throw; }
            // A check stopped between two saves: what it confirmed counts too.
            if (_historyChanged)
                try { SaveHistory(CancellationToken.None); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                { AppLogger.For<TestRestoreContext>().Warning(ex, "Could not save which files were checked; the next sample may take some of them again"); }
            return true;
        }
    }
    internal void SavePauseState()
    {
        if (Control is null || Control.State is not (RestoreControlState.Running or RestoreControlState.Pausing or RestoreControlState.Paused)) return;
        lock (_sync)
        {
            if (!Journal.IsUnderway) return;
            var previous = Journal.State;
            Journal.Move(Control.State == RestoreControlState.Running ? RestoreCheckState.Running : RestoreCheckState.Paused);
            try { WriteJournal(_cancellation, FileWaitReason.Pause); }
            catch { Journal.State = previous; throw; }
        }
    }
    internal TestRestoreCell Cell(string source, Destination dest, string storage) =>
        Journal.Cells.Single(c => c.Key == CellKey(source, dest, storage));

    internal async Task PrepareAsync(Backup backup,
        IEnumerable<(Destination Destination, BackupTarget Target, string? Unavailable)> destinations,
        RevisionBrowser revisions, CancellationToken ct)
    {
        var targets = destinations.ToList();
        var count = Math.Max(1, targets.Count * backup.SourcePaths.Count);
        var cap = Journal.Options.MaximumSampleBytes == 0 ? long.MaxValue : Math.Max(1, Journal.Options.MaximumSampleBytes / count);
        // The files of every source at every destination, as their latest
        // revisions hold them: what the history may still need (U425).
        var current = new HashSet<string>(StringComparer.Ordinal);
        // Asked of the saved backup: this one holds only the destinations it checks.
        var everyFileListed = targets.Count > 0
            && targets.Count >= (ServiceLocator.Config.Current.Backups.FirstOrDefault(b => b.Id == backup.Id) ?? backup).Targets.Count;
        var asked = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (dest, target, unavailable) in targets)
        foreach (var source in backup.SourcePaths.Where(s => !string.IsNullOrWhiteSpace(s)))
        {
            ct.ThrowIfCancellationRequested();
            if (Control is not null) await Control.WaitWhilePausedAsync(ct);
            var key = CellKey(source, dest, target.StorageName);
            // Going on after a pause: a destination that couldn't be listed
            // then is asked again, not failed for what was away hours ago
            // (U463). Otherwise keep the exact saved snapshot and sample.
            var saved = Journal.Cells.FindIndex(c => c.Key == key);
            if (saved >= 0 && (Journal.Cells[saved] is not { Error: not null, Results.Count: 0 } || !asked.Add(key))) { everyFileListed = false; continue; }
            asked.Add(key);
            Phase($"Reading snapshot file lists · {dest.Name}");
            var cell = new TestRestoreCell { Key = key };
            try
            {
                if (unavailable is not null) throw new IOException(unavailable);
                // A brief network or cloud-service error is tried again after
                // a wait (U416: a laptop's Wi-Fi coming back from Modern
                // Standby failed its restore check). Without a network, or
                // after the last wait, it is said; the check then waits.
                IReadOnlyList<RevisionSummary> snapshots;
                for (var attempt = 0; ; attempt++)
                {
                    try { snapshots = await revisions.ListRevisionsAsync(backup, source, dest, target.StorageName, ct); break; }
                    catch (Exception ex) when (ex is not OperationCanceledException && attempt < ResticEngine.BriefErrorRetryDelays.Length
                        && Backup.DestinationNeedsNetwork(dest) && !ResticEngine.NetworkGone(dest) && ResticEngine.MayPassLater(ex.Message, null, null))
                    {
                        var wait = ResticEngine.BriefErrorRetryDelays[attempt];
                        Phase($"Could not reach {dest.Name}; trying again in {HumanFormat.Duration(wait)} ({attempt + 1} of {ResticEngine.BriefErrorRetryDelays.Length})");
                        await Task.Delay(wait, ct);
                    }
                }
                if (snapshots.Count == 0) throw new IOException("No snapshots yet. Run a backup first.");
                cell.Snapshot = snapshots.OrderByDescending(s => s.Number).First();
                if (string.IsNullOrWhiteSpace(cell.Snapshot.SnapshotId))
                    throw new IOException("The engine did not provide a stable snapshot identity; this check cannot safely resume.");
                var files = await revisions.ListFilesAsync(backup, source, dest, target.StorageName,
                    cell.Snapshot.Number, ct, cell.Snapshot.SnapshotId);
                foreach (var file in files) current.Add(FileKey(key, file));
                cell.Files = Journal.Options.Full ? files.ToList()
                    : SelectSample(files, Journal.Options.SamplePercent, cap,
                        f => _history.GetValueOrDefault(FileKey(key, f), DateTime.MinValue));
                // One with no file at all is compared with the source also in a sample (U463).
                if ((Journal.Options.Full || files.Count == 0) && Journal.Options.CompareOriginals)
                    cell.Missing = await Task.Run(() => BackupVerifier.FindMissingSnapshotFiles(backup, source, files, cell.Snapshot.CreatedUtc, ct), ct);
                if (cell.Files.Count == 0 && files.Count > 0) throw new IOException(NothingFits(cap));
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex) { cell.Error = ex.Message; everyFileListed = false; }
            // In its place: the files beside the record are named after it.
            lock (_sync) { if (saved >= 0) Journal.Cells[saved] = cell; else Journal.Cells.Add(cell); WriteJournal(_cancellation); }
        }
        // A file no longer in any latest revision (deleted, or changed since:
        // its size or date is part of the key) needs no turn any more. Only
        // when every destination was listed: one out of reach keeps its own.
        if (everyFileListed)
            lock (_sync)
            {
                var gone = _history.Keys.Where(k => !current.Contains(k)).ToList();
                if (gone.Count > 0)
                {
                    foreach (var key in gone) _history.Remove(key);
                    WriteAtomic(_historyPath, _history, _cancellation);
                }
            }
        PublishProgress();
    }

    /// <summary>The files a sample test restore rebuilds: never-tested files
    /// first, then those tested longest ago, so the sample rotates through
    /// the whole backup. Whole files only: a byte range cannot show that the
    /// whole file restores. The limit is never exceeded (U179, 10 November
    /// 2026: a 1 GB limit picked a 1.85 GB file and took 11 minutes). A file
    /// larger than what is left of it is passed over for a smaller one; when
    /// no file fits, none is picked (<see cref="NothingFits"/>): a smaller
    /// file that still exceeds the limit would break it all the same, and a
    /// test of nothing must not pass.</summary>
    internal static List<RevisionFile> SelectSample(IReadOnlyList<RevisionFile> files, double percent, long cap,
        Func<RevisionFile, DateTime> lastChecked)
    {
        var target = Math.Min(cap, Math.Max(1, (long)Math.Ceiling(files.Sum(f => (double)Math.Max(0, f.SizeBytes)) * percent / 100)));
        var pool = files.OrderBy(lastChecked).ThenBy(_ => Random.Shared.NextInt64()).ToList();
        var picked = new List<RevisionFile>(); long bytes = 0;
        var zeroOnly = files.All(f => f.SizeBytes == 0);
        var zeroLimit = Math.Max(1, (int)Math.Ceiling(files.Count * percent / 100));
        foreach (var file in pool)
        {
            if (picked.Count > 0 && (bytes >= target || (zeroOnly && picked.Count >= zeroLimit))) break;
            var size = Math.Max(0, file.SizeBytes);
            if (size > cap - bytes) continue;
            picked.Add(file); bytes = checked(bytes + size);
        }
        return picked;
    }

    /// <summary>Why a sample is empty although the backup has files: every
    /// file is larger than the limit.</summary>
    internal static string NothingFits(long cap) =>
        $"Every file in this backup is larger than the restore check's limit ({BackupCheck.Size(cap)} here), so no file was restored. "
        + "Raise the limit in the backup's Checks to test this backup.";

    /// <summary>The history of which files were checked when (it only decides
    /// which the next sample takes) is one file: 60 MB for 600,000 files. It
    /// is saved every few minutes and at the end of a destination, not with
    /// every batch (U438); the results themselves are, in their own file.</summary>
    internal static TimeSpan HistorySaveInterval = TimeSpan.FromMinutes(3);
    private bool _historyChanged;
    private long _historySaved = Environment.TickCount64;

    private void SaveHistory(CancellationToken ct)
    {
        WriteAtomic(_historyPath, _history, ct);
        _historyChanged = false;
        _historySaved = Environment.TickCount64;
    }

    internal void Checkpoint(TestRestoreCell cell, List<FileVerifyResult> results, bool complete = false)
    {
        lock (_sync)
        {
            var alreadyRecorded = cell.Results.Select(r => r.Path).ToHashSet(StringComparer.Ordinal);
            // Only what changed is added to the results file (U425); the
            // record is written when the cell's state changes.
            // Two batches can each add a row of their own, under one name.
            var before = new Dictionary<string, FileVerifyResult>(StringComparer.Ordinal);
            foreach (var r in cell.Results) before[r.Path] = r;
            var added = results.Where(r => !before.TryGetValue(r.Path, out var was) || !Equals(was, r)).ToList();
            var completed = complete && !cell.Complete;
            cell.Results = results.ToList(); cell.Complete = complete;
            // Keep confirmed results before updating sampling history.
            var index = Journal.Cells.IndexOf(cell);
            if (cell.ResultsFile is null)
            {
                cell.ResultsFile = TestRestoreJournal.ResultsFileName(Journal.Id, index);
                AppendResults(Path.Combine(Path.GetDirectoryName(_path)!, cell.ResultsFile), cell.Results, _cancellation, replace: true);
                WriteJournal(_cancellation);
            }
            else
            {
                if (added.Count > 0) AppendResults(Path.Combine(Path.GetDirectoryName(_path)!, cell.ResultsFile), added, _cancellation);
                if (completed) WriteJournal(_cancellation);
            }
            var success = results.Where(r => r.Status is FileVerifyStatus.OK or FileVerifyStatus.OkNoCompare or FileVerifyStatus.Recovered)
                .Select(r => r.Path).ToHashSet(StringComparer.Ordinal);
            // Once complete, also what an earlier, interrupted part of this check confirmed.
            var checkedNow = cell.Files.Where(f => success.Contains(f.Path) && (completed || !alreadyRecorded.Contains(f.Path))).ToList();
            foreach (var file in checkedNow)
                _history[FileKey(cell.Key, file)] = DateTime.UtcNow;
            _historyChanged |= checkedNow.Count > 0;
            if (_historyChanged && (completed || Environment.TickCount64 - _historySaved >= HistorySaveInterval.TotalMilliseconds))
                SaveHistory(_cancellation);
        }
        PublishProgress();
    }

    internal void Phase(string detail) => ServiceLocator.ActiveRestores.Describe(_session, detail);
    // The restic run under way: written so far, how far it has come with its
    // downloads counted (RestoreProgressMath), and its download counts (U357).
    // A batch is recovered while the one before it is compared (U373), so a
    // checkpoint of that one keeps this run's figures.
    private (long Bytes, long Progress, long Downloaded, long DownloadTotal) _inFlight;

    /// <summary>A batch's restic run starts: nothing of it is in flight yet.</summary>
    internal void BatchStarting() { lock (_sync) _inFlight = default; }

    /// <summary>What the batch's restic run reports.</summary>
    internal void BatchProgress(long bytes, long progress, long downloaded, long downloadTotal)
    {
        lock (_sync) _inFlight = (bytes, progress, downloaded, downloadTotal);
        PublishProgress();
    }

    internal void PublishProgress()
    {
        long inFlightBytes, inFlightProgress, downloaded, downloadTotal;
        lock (_sync) (inFlightBytes, inFlightProgress, downloaded, downloadTotal) = _inFlight;
        var cells = Journal.Cells;
        var done = cells.Sum(c => c.Results.Sum(r => Math.Max(0, r.ExpectedBytes)));
        ServiceLocator.ActiveRestores.UpdateProgress(_session, cells.Sum(c => c.Files.Count),
            cells.Sum(c => c.Results.Count(r => r.Path != BackupVerifier.OperationRow)),
            cells.Sum(c => c.Files.Sum(f => Math.Max(0, f.SizeBytes))),
            done + inFlightBytes, downloaded, downloadTotal, done + Math.Max(inFlightBytes, inFlightProgress));
    }
}
