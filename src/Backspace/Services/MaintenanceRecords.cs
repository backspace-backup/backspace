using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;

namespace Backspace.Services;

/// <summary>
/// Backspace's own memory of repository maintenance (U175), read before the
/// cleanup after a backup: when each repository last had a full prune, and
/// whether each plan's previous backup finished, shared by the app and the
/// background service.
///
/// <para>Kept in <c>maintenance.json</c> in the configuration folder: the
/// app writes <c>Backspace.config\maintenance.json</c>, the background
/// service <c>Backspace.config\service\maintenance.json</c>, and both read
/// both, like the run history. Times are UTC:</para>
/// <code>
/// { "version": 1,
///   "repositories": { "&lt;repository id&gt;": { "lastFullPruneUtc": "2026-11-10T06:13:11Z",
///     "storedDataBytes": 123456789, "storedDataMeasuredUtc": "2026-11-12T03:00:00Z" } },
///   "plans": { "&lt;plan id&gt;": { "lastBackupStartedUtc": "…", "lastBackupFinishedUtc": "…", "lastSnapshotId": "…" } } }
/// </code>
/// The repository id is <see cref="ResticEngine.MakeRepoId"/> (the
/// destination's id and storage name), the plan id
/// <see cref="ResticEngine.MakePlanId"/>. A record that cannot be
/// written leaves the backup alone: at worst one prune more or less.
/// </summary>
internal static class MaintenanceRecords
{
    internal const string FileName = "maintenance.json";

    /// <summary>This process's own file.</summary>
    internal static string OwnFile => Path.Combine(AppPaths.ConfigRoot, FileName);

    /// <summary>Every file read: this process's, and for this copy's portable
    /// folder the app's and the background service's.</summary>
    internal static IReadOnlyList<string> Files()
    {
        var files = new List<string> { OwnFile };
        if (EngineWorkPaths.IsPortableConfig())
        {
            var portable = AppPaths.OwnConfigRoot;
            files.Add(Path.Combine(portable, FileName));
            files.Add(Path.Combine(portable, "service", FileName));
        }
        return files.Select(Path.GetFullPath).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>When a full prune last succeeded in this repository, or null.</summary>
    internal static DateTime? LastFullPrune(string repoId, CancellationToken ct = default)
        => ReadAll(ct).Select(f => f.Repositories.TryGetValue(repoId, out var r) ? r.LastFullPruneUtc : null).Max();

    /// <summary>Snapshots are being removed on request (erase a backup, keep
    /// only the latest): their space is freed by a full prune afterwards.</summary>
    internal static void SnapshotsRemoved(string repoId, DateTime utc, CancellationToken ct = default)
        => Update(file => Repository(file, repoId).SnapshotsRemovedUtc = utc, ct);

    /// <summary>True when snapshots were removed on request and no full prune
    /// succeeded since (the destination went away, or it was stopped): the
    /// next erase or cleanup there frees their space (U438).</summary>
    internal static bool SpaceToFree(string repoId, CancellationToken ct = default)
        => ReadAll(ct).Select(f => f.Repositories.TryGetValue(repoId, out var r) ? r.SnapshotsRemovedUtc : null).Max() is { } removed
            && (LastFullPrune(repoId, ct) is not { } pruned || removed > pruned);

    /// <summary>True when this plan's latest backup started and did not
    /// finish (stopped, failed, or the computer or Backspace went down): it
    /// may have left data behind that only a full prune removes.</summary>
    internal static bool PreviousBackupUnfinished(string planId, CancellationToken ct = default)
    {
        var plans = ReadAll(ct).Select(f => f.Plans.TryGetValue(planId, out var p) ? p : null).Where(p => p is not null).ToList();
        var started = plans.Select(p => p!.LastBackupStartedUtc).Max();
        var finished = plans.Select(p => p!.LastBackupFinishedUtc).Max();
        return started is { } s && (finished is not { } f || f < s);
    }

    /// <summary>True when this plan's latest backup did not finish and no full
    /// prune of the repository has run since: what it had stored takes space
    /// that no snapshot uses (review, 28 December 2026, U463).</summary>
    internal static bool LeftDataBehind(string planId, string repoId, CancellationToken ct = default)
        => PreviousBackupUnfinished(planId, ct)
            && ReadAll(ct).Select(f => f.Plans.TryGetValue(planId, out var p) ? p.LastBackupStartedUtc : null).Max() is { } started
            && (LastFullPrune(repoId, ct) is not { } pruned || started > pruned);

    /// <summary>The snapshot this plan's latest finished backup made, as
    /// remembered (owner's answer of 10 November 2026 to U175's question 4):
    /// the next backup's parent once restic confirms it is still this plan's
    /// snapshot. Null when none is remembered.</summary>
    internal static string? RememberedSnapshot(string planId, CancellationToken ct = default)
        => ReadAll(ct).Select(f => f.Plans.TryGetValue(planId, out var p) ? p : null)
            .Where(p => p?.LastBackupFinishedUtc is not null && ResticEngine.IsValidSnapshotId(p.LastSnapshotId))
            .MaxBy(p => p!.LastBackupFinishedUtc)?.LastSnapshotId;

    /// <summary>How long this plan's last backup prepared before restic's
    /// first progress, or null when never measured.</summary>
    internal static double? PreparationSeconds(string planId, CancellationToken ct = default)
        => ReadAll(ct).Select(f => f.Plans.TryGetValue(planId, out var p) ? p.LastPreparationSeconds : null)
            .FirstOrDefault(s => s is > 0);

    internal static void PreparationMeasured(string planId, double seconds, CancellationToken ct = default)
        => Update(file => Plan(file, planId).LastPreparationSeconds = Math.Round(seconds, 1), ct);

    internal static void BackupStarted(string planId, DateTime utc, CancellationToken ct = default)
        => Update(file => Plan(file, planId).LastBackupStartedUtc = utc, ct);

    /// <summary>The backup finished and made <paramref name="snapshotId"/>.</summary>
    /// <param name="incomplete">The backup could not read every file.</param>
    /// <param name="lastWithFiles">Its source was empty: the latest snapshot
    /// that has files, for the cleanup to keep until one has some again.</param>
    internal static void BackupFinished(string planId, DateTime utc, string? snapshotId, CancellationToken ct = default, bool incomplete = false, string? lastWithFiles = null)
    {
        var known = ReadAll(ct).Select(f => f.Plans.TryGetValue(planId, out var p) ? p : null).OfType<PlanRecord>().ToList();
        var previous = known.Select(p => p.LastBackupFinishedUtc).Max();
        Update(file =>
        {
            var plan = Plan(file, planId);
            // Much longer than any before it: a drive connected every five
            // weeks is not away each time, and its cleanup has to run (U463).
            if (previous is { } before && utc - before > LongGap && (utc - before).TotalDays > 2 * (known.Select(p => p.GapDays).Max() ?? 0))
                (plan.GapEndedUtc, plan.GapDays) = (utc, Math.Round((utc - before).TotalDays, 1));
            // Older than the last one: the clock was ahead then, and is right
            // now. That time without backups never was.
            else if (previous is { } ahead && utc < ahead) (plan.GapEndedUtc, plan.GapDays) = (null, null);
            plan.LastBackupFinishedUtc = utc;
            plan.LastSnapshotId = snapshotId;
            plan.LastBackupIncomplete = incomplete ? true : null;
            plan.LastWithFilesSnapshotId = lastWithFiles;
        }, ct);
    }

    internal static readonly TimeSpan LongGap = TimeSpan.FromDays(30);
    internal static readonly TimeSpan CleanupHeldAfterGap = TimeSpan.FromDays(3);

    /// <summary>The days between this plan's last backup and the one before
    /// it, when they are many and the last is recent; null otherwise. A
    /// computer whose clock jumped ahead by a year makes one backup and every
    /// other one is then over a year old: the cleanup right after removed the
    /// whole history (review, 28 December 2026, U463). The cleanup waits
    /// three days, for the clock to be corrected; a backup that really was
    /// away for months loses nothing by it. A schedule with long times
    /// between its backups (<paramref name="period"/>) is not away.</summary>
    internal static double? AwayBefore(string planId, DateTime nowUtc, TimeSpan? period, CancellationToken ct = default)
        => ReadAll(ct).Select(f => f.Plans.TryGetValue(planId, out var p) ? p : null)
            .Where(p => p is { GapEndedUtc: { } ended, GapDays: { } days } && nowUtc >= ended.AddHours(-1) && nowUtc - ended < CleanupHeldAfterGap
                && days > (period ?? TimeSpan.Zero).TotalDays * 3)
            .Select(p => p!.GapDays).Max();

    /// <summary>For tests: as if the last long time without a backup never was.</summary>
    internal static void GapForgotten(string planId, CancellationToken ct = default)
        => Update(file => { var plan = Plan(file, planId); (plan.GapEndedUtc, plan.GapDays, plan.LastBackupFinishedUtc) = (null, null, DateTime.UtcNow); }, ct);

    /// <summary>The latest complete snapshot, when the latest backup could not
    /// read every file: what the next backup compares with, so a file only
    /// that backup missed is neither new nor read again (owner, 2 December
    /// 2026, U297). Null when the latest backup is complete, or none is known.</summary>
    internal static string? ParentInsteadOfIncomplete(string planId, CancellationToken ct = default)
    {
        var latest = ReadAll(ct).Select(f => f.Plans.TryGetValue(planId, out var p) ? p : null)
            .Where(p => p?.LastBackupFinishedUtc is not null).MaxBy(p => p!.LastBackupFinishedUtc);
        if (latest?.LastBackupIncomplete != true) return null;
        var complete = LastCompleteSnapshot(planId, ct);
        return complete != latest.LastSnapshotId ? complete : null;
    }

    /// <summary>The backup read every file (no warnings) and made
    /// <paramref name="snapshotId"/>: cleanup keeps the latest such snapshot
    /// while newer ones could not read every file (owner, 2 December 2026, U292).</summary>
    internal static void CompleteBackup(string planId, DateTime utc, string snapshotId, CancellationToken ct = default)
        => Update(file =>
        {
            var plan = Plan(file, planId);
            plan.LastCompleteUtc = utc;
            plan.LastCompleteSnapshotId = snapshotId;
        }, ct);

    /// <summary>While the source is empty (U463), the latest snapshot that has
    /// files, complete or not; null once a backup has files again.</summary>
    internal static string? LastWithFiles(string planId, CancellationToken ct = default)
        => ReadAll(ct).Select(f => f.Plans.TryGetValue(planId, out var p) ? p : null)
            .Where(p => p?.LastBackupFinishedUtc is not null).MaxBy(p => p!.LastBackupFinishedUtc)?.LastWithFilesSnapshotId is { } id
            && ResticEngine.IsValidSnapshotId(id) ? id : null;

    /// <summary>What stays of this plan beside its latest snapshot, whatever
    /// the keep settings or Prune say, and why: the latest backup that read
    /// every file (U292), and the latest that has files while the source is
    /// empty (U463).</summary>
    internal static IReadOnlyList<(string Id, string Why)> KeptBesideLatest(string planId, string? latest, CancellationToken ct = default)
        => new (string? Id, string Why)[]
            {
                (LastCompleteSnapshot(planId, ct), "it is the latest backup that read every file"),
                (LastWithFiles(planId, ct), "it is the latest backup that has files"),
            }
            .Where(k => k.Id is not null && k.Id != latest).Select(k => (k.Id!, k.Why)).DistinctBy(k => k.Item1).ToList();

    /// <summary>For tests: as if no backup had read every file yet.</summary>
    internal static void CompleteForgotten(string planId, CancellationToken ct = default)
        => Update(file => { var plan = Plan(file, planId); (plan.LastCompleteUtc, plan.LastCompleteSnapshotId) = (null, null); }, ct);

    /// <summary>The snapshot of this plan's latest backup that read every
    /// file, as remembered, or null.</summary>
    internal static string? LastCompleteSnapshot(string planId, CancellationToken ct = default)
        => ReadAll(ct).Select(f => f.Plans.TryGetValue(planId, out var p) ? p : null)
            .Where(p => p?.LastCompleteUtc is not null && ResticEngine.IsValidSnapshotId(p.LastCompleteSnapshotId))
            .MaxBy(p => p!.LastCompleteUtc)?.LastCompleteSnapshotId;

    /// <summary>The backup's source list (<paramref name="sources"/>, a
    /// fingerprint) last reconciled with what this destination holds, so the
    /// snapshots are listed again only after the list changed.</summary>
    internal static bool SourcesReconciled(string key, string sources, CancellationToken ct = default)
    {
        // The app and the service each keep a file: only the newest says what
        // this destination holds. With any of them enough, a folder removed,
        // added back and removed again was taken as done from the first time
        // (review, 28 December 2026, U463).
        return NewestIs(ReadAll(ct).Select(f => f.Sources.GetValueOrDefault(key)).OfType<string>(), sources);
    }

    internal static bool NewestIs(IEnumerable<string> saved, string sources)
    {
        var noted = saved.Select(ReadReconciled).ToList();
        return noted.Count > 0 && noted.Max(n => n.Ticks) is var newest && noted.Any(n => n.Ticks == newest && n.Sources == sources);
    }

    /// <summary>"fingerprint@ticks"; without a time in files saved before 1.28.6,
    /// which read this one as another fingerprint and only reconcile once more.</summary>
    private static (string Sources, long Ticks) ReadReconciled(string saved)
        => saved.LastIndexOf('@') is > 0 and var at && long.TryParse(saved.AsSpan(at + 1), System.Globalization.NumberStyles.None,
            System.Globalization.CultureInfo.InvariantCulture, out var ticks) ? (saved[..at], ticks) : (saved, 0);

    internal static void SourcesReconcile(string key, string sources, CancellationToken ct = default)
        => Update(file => file.Sources[key] = FormattableString.Invariant($"{sources}@{DateTime.UtcNow.Ticks}"), ct);

    // ---- a cleanup waiting for its destination (U414) ----

    /// <summary>The cleanup after a backup could not reach its destination
    /// (no network, or the service answering with its own error): it waits
    /// from <paramref name="utc"/>, or from when it began to wait.</summary>
    internal static void CleanupWaits(string planId, DateTime utc, CancellationToken ct = default)
        => Update(file => Plan(file, planId).CleanupWaitingSinceUtc ??= utc, ct);

    /// <summary>This plan's cleanup ran to its end: it no longer waits.</summary>
    internal static void CleanupDone(string planId, DateTime utc, CancellationToken ct = default)
        => Update(file =>
        {
            var plan = Plan(file, planId);
            plan.LastCleanupUtc = utc;
            plan.CleanupWaitingSinceUtc = null;
        }, ct);

    /// <summary>Since when this plan's cleanup waits, or null: the earliest
    /// wait after its last cleanup, in the app's file or the service's.</summary>
    internal static DateTime? CleanupWaitingSince(string planId, CancellationToken ct = default)
    {
        var plans = ReadAll(ct).Select(f => f.Plans.TryGetValue(planId, out var p) ? p : null).OfType<PlanRecord>().ToList();
        var done = plans.Select(p => p.LastCleanupUtc).Max();
        return plans.Select(p => p.CleanupWaitingSinceUtc).Where(w => w is { } at && (done is not { } d || at > d)).Min();
    }

    // ---- a first backup cut short (U315) ----

    /// <summary>How far this plan's interrupted first backups read (bytes) and
    /// the pace of new data they measured (bytes a second): the next attempt
    /// reads that far again without upload, then goes on at that pace.</summary>
    internal static (long Reached, double? NewDataPace) FirstBackupAttempts(string planId, CancellationToken ct = default)
    {
        var plans = ReadAll(ct).Select(f => f.Plans.TryGetValue(planId, out var p) ? p : null).Where(p => p is not null).ToList();
        return (plans.Select(p => p!.FirstBackupReachedBytes ?? 0).DefaultIfEmpty(0).Max(),
            plans.Select(p => p!.NewDataBytesPerSecond).FirstOrDefault(v => v is > 0));
    }

    internal static void FirstBackupReached(string planId, long bytes, double? newDataPace, CancellationToken ct = default)
        => Update(file =>
        {
            var plan = Plan(file, planId);
            plan.FirstBackupReachedBytes = Math.Max(plan.FirstBackupReachedBytes ?? 0, bytes);
            if (newDataPace is > 0) plan.NewDataBytesPerSecond = newDataPace;
        }, ct);

    /// <summary>The first backup finished: nothing is read again any more.</summary>
    internal static void FirstBackupDone(string planId, CancellationToken ct = default)
        => Update(file => { var plan = Plan(file, planId); plan.FirstBackupReachedBytes = null; plan.NewDataBytesPerSecond = null; }, ct);

    // ---- a backup's pass over its sources (U314) ----

    /// <summary>A pass over every source and destination of the backup
    /// starts (not a resume of one cut short).</summary>
    internal static void PassStarted(string backupId, DateTime utc, CancellationToken ct = default)
        => Update(file => { var pass = Pass(file, backupId); pass.StartedUtc = utc; pass.Done.Clear(); }, ct);

    /// <summary>One source to one destination (<paramref name="cell"/>) was
    /// backed up in the current pass.</summary>
    internal static void PassCellDone(string backupId, string cell, DateTime utc, CancellationToken ct = default)
        => Update(file => Pass(file, backupId).Done[cell] = utc, ct);

    /// <summary>The pass went over every source and destination, whatever
    /// their outcome: the next run starts a new one.</summary>
    internal static void PassCompleted(string backupId, DateTime utc, CancellationToken ct = default)
        => Update(file => Pass(file, backupId).CompletedUtc = utc, ct);

    /// <summary>A run cut short is not continued: what it backed up was erased,
    /// or a new backup starts on its drive (review, 28 December 2026, U463).</summary>
    internal static void ForgetPass(string backupId)
    {
        if (UnfinishedPass(backupId) is { } pass)
            PassCompleted(backupId, DateTime.UtcNow > pass.Started ? DateTime.UtcNow : pass.Started);
    }

    /// <summary>The backup's latest pass, when it was cut short (stopped, or
    /// the computer or Backspace went down): when it started, and the cells
    /// it backed up since, in the app's and the service's records alike.
    /// Null when the latest pass completed, or none is known.</summary>
    internal static (DateTime Started, IReadOnlyDictionary<string, DateTime> Done)? UnfinishedPass(string backupId, CancellationToken ct = default)
    {
        var passes = ReadAll(ct).Select(f => f.Passes.TryGetValue(backupId, out var p) ? p : null).Where(p => p is not null).ToList();
        var started = passes.Select(p => p!.StartedUtc).Max();
        var completed = passes.Select(p => p!.CompletedUtc).Max();
        if (started is not { } s || completed is { } c && c >= s) return null;
        var done = new Dictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);
        foreach (var (cell, at) in passes.SelectMany(p => p!.Done))
            if (at >= s && (!done.TryGetValue(cell, out var known) || at > known)) done[cell] = at;
        return (s, done);
    }

    private static PassRecord Pass(Record file, string backupId)
    {
        if (!file.Passes.TryGetValue(backupId, out var pass)) file.Passes[backupId] = pass = new();
        return pass;
    }

    /// <summary>The stored data a sampled data check last measured in this
    /// repository (U427), when measured within <paramref name="within"/>.</summary>
    internal static long? StoredData(string repoId, TimeSpan within, DateTime nowUtc, CancellationToken ct = default)
        => ReadAll(ct).Select(f => f.Repositories.TryGetValue(repoId, out var r) ? r : null)
            .Where(r => r is { StoredDataBytes: not null, StoredDataMeasuredUtc: { } at } && at <= nowUtc && nowUtc - at < within)
            .OrderByDescending(r => r!.StoredDataMeasuredUtc).Select(r => r!.StoredDataBytes).FirstOrDefault();

    internal static void StoredDataMeasured(string repoId, long bytes, DateTime utc, CancellationToken ct = default)
        => Update(file =>
        {
            var repository = Repository(file, repoId);
            repository.StoredDataBytes = bytes;
            repository.StoredDataMeasuredUtc = utc;
        }, ct);

    internal static void FullPruneDone(string repoId, DateTime utc, CancellationToken ct = default)
        => Update(file =>
        {
            var repository = Repository(file, repoId);
            repository.LastFullPruneUtc = utc;
            // What it freed makes the measure of the stored data old (U427).
            repository.StoredDataBytes = null;
            repository.StoredDataMeasuredUtc = null;
        }, ct);

    private static RepositoryRecord Repository(Record file, string repoId)
    {
        if (!file.Repositories.TryGetValue(repoId, out var repository)) file.Repositories[repoId] = repository = new();
        return repository;
    }

    private static PlanRecord Plan(Record file, string planId)
    {
        if (!file.Plans.TryGetValue(planId, out var plan)) file.Plans[planId] = plan = new();
        return plan;
    }

    private static IEnumerable<Record> ReadAll(CancellationToken ct)
    {
        foreach (var path in Files())
        {
            Record? record = null;
            try { record = Read(path, ct); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            {
                AppLogger.For(nameof(MaintenanceRecords)).Warning(ex, "Could not read {Path}", path);
            }
            if (record is not null) yield return record;
        }
    }

    private static Record? Read(string path, CancellationToken ct)
    {
        if (!File.Exists(path)) return null;
        // Another program holding the file is waited out (U135); a file that
        // is not a record is reported, never taken as empty.
        var text = FileAccessRetry.Get(() => File.ReadAllText(path), path, ct: ct);
        return JsonSerializer.Deserialize<Record>(text, Json) ?? throw new JsonException("The record is empty.");
    }

    /// <summary>Changes this process's file in one transaction across
    /// processes (several background workers write the same one). Never
    /// throws but for cancellation: a record is not worth a backup.</summary>
    private static void Update(Action<Record> change, CancellationToken ct)
    {
        var path = OwnFile;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            using var transaction = StateFileLock.Acquire(path);
            Record record;
            try { record = Read(path, ct) ?? new Record(); }
            catch (JsonException ex)
            {
                // Kept aside, never overwritten in place.
                var aside = path + ".unreadable-" + DateTime.UtcNow.ToString("yyyyMMddHHmmss", System.Globalization.CultureInfo.InvariantCulture);
                AppLogger.For(nameof(MaintenanceRecords)).Warning(ex, "{Path} could not be read; kept as {Aside}", path, aside);
                FileAccessRetry.Run(() => File.Move(path, aside), path, ct: ct);
                record = new Record();
            }
            change(record);
            var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.WriteAllText(temporary, JsonSerializer.Serialize(record, Json));
                FileAccessRetry.Run(() => File.Move(temporary, path, overwrite: true), path, ct: ct);
            }
            finally { try { if (File.Exists(temporary)) File.Delete(temporary); } catch (IOException) { } }
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            AppLogger.For(nameof(MaintenanceRecords)).Warning(ex, "Could not update {Path}", path);
        }
    }

    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    internal sealed class Record
    {
        [JsonPropertyName("version")] public int Version { get; set; } = 1;
        [JsonPropertyName("repositories")] public Dictionary<string, RepositoryRecord> Repositories { get; set; } = new(StringComparer.Ordinal);
        [JsonPropertyName("plans")] public Dictionary<string, PlanRecord> Plans { get; set; } = new(StringComparer.Ordinal);
        /// <summary>By repository and backup: the source list last reconciled there.</summary>
        [JsonPropertyName("sources")] public Dictionary<string, string> Sources { get; set; } = new(StringComparer.Ordinal);
        /// <summary>By backup: its latest pass over its sources (U314).</summary>
        [JsonPropertyName("passes")] public Dictionary<string, PassRecord> Passes { get; set; } = new(StringComparer.Ordinal);
        [JsonExtensionData] public Dictionary<string, JsonElement>? Other { get; set; }
    }

    internal sealed class PassRecord
    {
        [JsonPropertyName("startedUtc")] public DateTime? StartedUtc { get; set; }
        [JsonPropertyName("completedUtc")] public DateTime? CompletedUtc { get; set; }
        /// <summary>Source and destination (<c>source|destination/storage</c>)
        /// backed up in the pass, and when. Older entries are ignored, not
        /// removed: the pass's start tells them apart.</summary>
        [JsonPropertyName("done")] public Dictionary<string, DateTime> Done { get; set; } = new(StringComparer.OrdinalIgnoreCase);
        [JsonExtensionData] public Dictionary<string, JsonElement>? Other { get; set; }
    }

    internal sealed class RepositoryRecord
    {
        [JsonPropertyName("lastFullPruneUtc")] public DateTime? LastFullPruneUtc { get; set; }
        /// <summary>When snapshots were last removed on request (U438).</summary>
        [JsonPropertyName("snapshotsRemovedUtc")] public DateTime? SnapshotsRemovedUtc { get; set; }
        /// <summary>The stored data a sampled data check measured, and when (U427).</summary>
        [JsonPropertyName("storedDataBytes")] public long? StoredDataBytes { get; set; }
        [JsonPropertyName("storedDataMeasuredUtc")] public DateTime? StoredDataMeasuredUtc { get; set; }
        [JsonExtensionData] public Dictionary<string, JsonElement>? Other { get; set; }
    }

    internal sealed class PlanRecord
    {
        [JsonPropertyName("lastBackupStartedUtc")] public DateTime? LastBackupStartedUtc { get; set; }
        [JsonPropertyName("lastBackupFinishedUtc")] public DateTime? LastBackupFinishedUtc { get; set; }
        [JsonPropertyName("lastSnapshotId")] public string? LastSnapshotId { get; set; }
        /// <summary>When a backup ended the plan's last long time without
        /// one, and how many days that was (U463).</summary>
        [JsonPropertyName("gapEndedUtc")] public DateTime? GapEndedUtc { get; set; }
        [JsonPropertyName("gapDays")] public double? GapDays { get; set; }
        /// <summary>How long the last backup took before restic's first
        /// progress (U252): what the next one shows as "usually".</summary>
        [JsonPropertyName("lastPreparationSeconds")] public double? LastPreparationSeconds { get; set; }
        [JsonPropertyName("lastCompleteUtc")] public DateTime? LastCompleteUtc { get; set; }
        [JsonPropertyName("lastCompleteSnapshotId")] public string? LastCompleteSnapshotId { get; set; }
        [JsonPropertyName("lastBackupIncomplete")] public bool? LastBackupIncomplete { get; set; }
        [JsonPropertyName("lastWithFilesSnapshotId")] public string? LastWithFilesSnapshotId { get; set; }
        /// <summary>How far interrupted first backups read (U315).</summary>
        [JsonPropertyName("firstBackupReachedBytes")] public long? FirstBackupReachedBytes { get; set; }
        /// <summary>Their pace of new data, bytes a second (U315).</summary>
        [JsonPropertyName("newDataBytesPerSecond")] public double? NewDataBytesPerSecond { get; set; }
        /// <summary>The cleanup after a backup waits for its destination
        /// since then (U414); null when it does not wait.</summary>
        [JsonPropertyName("cleanupWaitingSinceUtc")] public DateTime? CleanupWaitingSinceUtc { get; set; }
        [JsonPropertyName("lastCleanupUtc")] public DateTime? LastCleanupUtc { get; set; }
        [JsonExtensionData] public Dictionary<string, JsonElement>? Other { get; set; }
    }
}

/// <summary>
/// The repositories this computer has opened or created for backups (U175):
/// a backup to one of them goes straight to restic, without asking it first
/// whether the repository exists (on a cloud destination that costs a restic
/// start and several round trips). This record plays that part:
/// it ran <c>restic init</c> (or adopted an existing repository) only for a
/// destination it did not know. A repository that disappears later is reported
/// by restic as missing and is never created again in its place.
///
/// <para>A reproducible cache in this computer's working folder
/// (<see cref="EngineWorkPaths"/>, <c>repositories.json</c>): when it is
/// missing, the first backup to each destination asks restic again
/// (<c>restic cat config</c>, and <c>restic init</c> only when restic says
/// there is no repository).</para>
/// </summary>
internal static class KnownRepositories
{
    internal static string FilePath => Path.Combine(EngineWorkPaths.Root, "repositories.json");

    /// <summary>This computer knows the repository at <paramref name="uri"/>.
    /// A destination moved to another folder keeps its id: known by id
    /// alone, the new place was never set up ("Start fresh here?"), and
    /// every backup there failed (review, 1 December 2026).</summary>
    /// <param name="setting">The destination as its settings name it
    /// (<see cref="ResticEngine.RepositorySetting"/>): another drive given
    /// the same letter and folder is another place (review, 1 December 2026).</param>
    internal static bool Knows(string repoId, string uri, string? setting = null, CancellationToken ct = default)
    {
        try
        {
            return Read(FilePath, ct).Repositories.TryGetValue(repoId, out var entry)
                && string.Equals(entry.Uri, uri, StringComparison.Ordinal)
                && (entry.Setting is null || setting is null || string.Equals(entry.Setting, setting, StringComparison.OrdinalIgnoreCase)
                    // Recorded before its account was known (U292): the same place.
                    || setting.StartsWith(entry.Setting + "|account:", StringComparison.OrdinalIgnoreCase) && !entry.Setting.Contains("|account:", StringComparison.OrdinalIgnoreCase));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            AppLogger.For(nameof(KnownRepositories)).Warning(ex, "Could not read {Path}; the repository is checked again", FilePath);
            return false;
        }
    }

    /// <summary>An external drive found by its name, now at another letter:
    /// the same folder as where this computer saw the repository, only the
    /// letter differs. A repository missing there is reported, never created
    /// again (review, 1 December 2026). Any other change of address (another
    /// folder, bucket or account chosen in the settings) is a new place.</summary>
    internal static bool SameFolderOtherLetter(string repoId, string uri, bool driveFollowsName, string setting, CancellationToken ct = default)
    {
        if (!driveFollowsName) return false;
        try
        {
            // The same drive name and folder in the settings: another drive
            // or folder chosen there (Locate, Start fresh) is a new place.
            return Read(FilePath, ct).Repositories.TryGetValue(repoId, out var entry)
                && entry.Setting is { } saved && string.Equals(saved, setting, StringComparison.OrdinalIgnoreCase)
                && WithoutDrive(entry.Uri) is { } before && WithoutDrive(uri) is { } now
                && string.Equals(before, now, StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            AppLogger.For(nameof(KnownRepositories)).Warning(ex, "Could not read {Path}; the repository is checked again", FilePath);
            return false;
        }
    }

    /// <summary>Forgets the repository, so the next backup asks restic again
    /// and creates it if there is none: after the person chose "Start a new
    /// backup here" for a drive or share without it (review, 1 December 2026:
    /// known by address, it was never created and every backup failed).</summary>
    internal static void Forget(string repoId, CancellationToken ct = default)
    {
        var path = FilePath;
        try
        {
            if (!System.IO.File.Exists(path)) return;
            using var transaction = StateFileLock.Acquire(path);
            File cache;
            try { cache = Read(path, ct); }
            catch (JsonException) { return; }
            if (!cache.Repositories.Remove(repoId)) return;
            var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                System.IO.File.WriteAllText(temporary, JsonSerializer.Serialize(cache, Json));
                FileAccessRetry.Run(() => System.IO.File.Move(temporary, path, overwrite: true), path, ct: ct);
            }
            finally { try { if (System.IO.File.Exists(temporary)) System.IO.File.Delete(temporary); } catch (IOException) { } }
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) { AppLogger.For(nameof(KnownRepositories)).Warning(ex, "Could not update {Path}", path); }
    }

    /// <summary>Records the destination's setting for a repository recorded
    /// before settings were kept (once).</summary>
    internal static void KeepSetting(string repoId, string setting, CancellationToken ct = default)
    {
        string? id = null, uri = null;
        try
        {
            if (!Read(FilePath, ct).Repositories.TryGetValue(repoId, out var entry) || entry.Setting is not null) return;
            (id, uri) = (entry.Id, entry.Uri);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { return; }
        Remember(repoId, id, uri, ct, setting);
    }

    /// <summary>"E:\Backup" → "/Backup"; null when it doesn't start with a drive.</summary>
    private static string? WithoutDrive(string uri)
        => uri.Length >= 3 && char.IsAsciiLetter(uri[0]) && uri[1] == ':' && uri[2] is '/' or '\\'
            ? uri[2..].Replace('\\', '/') : null;

    /// <summary>Remembers that the repository exists here (with restic's id
    /// for it, when known).</summary>
    internal static void Remember(string repoId, string? resticId, string uri, CancellationToken ct = default, string? setting = null)
    {
        var path = FilePath;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            using var transaction = StateFileLock.Acquire(path);
            File cache;
            try { cache = Read(path, ct); }
            catch (JsonException) { cache = new File(); } // a cache: rebuilt
            cache.Repositories[repoId] = new Entry { Id = resticId, Uri = uri, SeenUtc = DateTime.UtcNow, Setting = setting };
            var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                System.IO.File.WriteAllText(temporary, JsonSerializer.Serialize(cache, Json));
                FileAccessRetry.Run(() => System.IO.File.Move(temporary, path, overwrite: true), path, ct: ct);
            }
            finally { try { if (System.IO.File.Exists(temporary)) System.IO.File.Delete(temporary); } catch (IOException) { } }
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            AppLogger.For(nameof(KnownRepositories)).Warning(ex, "Could not update {Path}", path);
        }
    }

    private static File Read(string path, CancellationToken ct)
    {
        if (!System.IO.File.Exists(path)) return new File();
        var text = FileAccessRetry.Get(() => System.IO.File.ReadAllText(path), path, ct: ct);
        return JsonSerializer.Deserialize<File>(text, Json) ?? new File();
    }

    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    private sealed class File
    {
        [JsonPropertyName("version")] public int Version { get; set; } = 1;
        [JsonPropertyName("repositories")] public Dictionary<string, Entry> Repositories { get; set; } = new(StringComparer.Ordinal);
    }

    private sealed class Entry
    {
        [JsonPropertyName("id")] public string? Id { get; set; }
        [JsonPropertyName("uri")] public string Uri { get; set; } = "";
        [JsonPropertyName("seenUtc")] public DateTime SeenUtc { get; set; }
        [JsonPropertyName("setting")] public string? Setting { get; set; }
    }
}
