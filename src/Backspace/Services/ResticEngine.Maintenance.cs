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
/// The stand-alone cleanup and checks (their schedules, a check entry run
/// after each backup, the command line's <c>--prune</c> and <c>--check</c>)
/// and the erase tools ("free up space", removing a backup's snapshots,
/// erasing a destination's data) run restic directly through
/// <see cref="ResticRunner"/> (U175): <c>forget</c> with the keep rules, <c>prune</c>, <c>check</c>
/// (or <c>stats</c> then <c>check --read-data-subset</c>, or
/// <c>check --read-data</c>), <c>forget &lt;id&gt;</c> and
/// <c>prune --max-unused 25%</c>.
/// </summary>
public sealed partial class ResticEngine
{
    public Task<RunRecord> RunPruneOnlyAsync(
        Backup backup, string sourcePath, Destination destination, string storageName,
        CancellationToken ct, Action<string>? lineSink = null) =>
        RunDirectMaintenanceAsync(backup, sourcePath, destination, storageName, RunKind.Prune, ct, lineSink);

    public Task<RunRecord> RunCheckOnlyAsync(
        Backup backup, string sourcePath, Destination destination, string storageName,
        CancellationToken ct, Action<string>? lineSink = null, Action<CheckStep, double>? progress = null) =>
        RunDirectMaintenanceAsync(backup, sourcePath, destination, storageName, RunKind.Check, ct, lineSink, progress);

    /// <summary>The engine reads a check entry's data limit (U179): a data
    /// sample reads 1% of the stored data up to <see cref="Backup.DataCheckLimitBytes"/>
    /// (1 GiB when unset), and <see cref="long.MaxValue"/> reads all of it.</summary>
    public bool HonoursDataCheckLimit => true;

    /// <summary>What every direct operation on a destination starts with: this
    /// build's restic, the destination's drive identity and connection, its
    /// repository description, and the repository itself when
    /// <paramref name="create"/> (opened; a check or cleanup never creates
    /// one, only a backup does).</summary>
    private async Task<(string Restic, string RepoId, ResticRepository Repository)> PrepareDirectAsync(
        Backup? backup, Destination destination, string storageName, bool checkConnection, bool create,
        CancellationToken ct, Action<string>? lineSink)
    {
        var restic = await ResticBinaryAsync(ct).ConfigureAwait(false);
        var repoId = MakeRepoId(destination, storageName);
        await new RcloneConfigBuilder(_secrets).EnsureDriveIdentityAsync(destination, ct, ServiceLocator.Config).ConfigureAwait(false);
        if (checkConnection) await new CloudDestinationPreflight(_secrets).CheckAsync(destination, ct).ConfigureAwait(false);
        await RecoverChangedPasswordAsync(restic, destination, ct).ConfigureAwait(false);
        var repository = BuildResticRepository(destination, backup);
        if (create) await EnsureRepositoryAsync(restic, repoId, repository, destination, ct, lineSink, mayCreate: false).ConfigureAwait(false);
        return (restic, repoId, repository);
    }

    private async Task<RunRecord> RunDirectMaintenanceAsync(
        Backup backup, string sourcePath, Destination destination, string storageName,
        RunKind kind, CancellationToken ct, Action<string>? lineSink, Action<CheckStep, double>? progress = null)
    {
        var started = DateTime.UtcNow;
        // A cleanup after each backup that waited for its destination, run by
        // the schedule once it can be reached (U414): what that cleanup does,
        // a full prune only when one is due, and still waiting if it can't.
        var catchUp = kind == RunKind.Prune && backup.PruneSchedule is null && backup.OnlyTargets is not null;
        var planId = MakePlanId(backup, sourcePath, destination, storageName);
        RunRecord StillWaits(DirectOutcome why)
        {
            var waits = CleanupWaits(backup, destination, planId, why, ct);
            Announce("[backspace] " + waits.Line, lineSink);
            return new RunRecord
            {
                BackupId = backup.Id, BackupName = backup.Name, Kind = kind,
                StartedUtc = started, EndedUtc = DateTime.UtcNow,
                Status = waits.TooLong ? BackupRunStatus.Failed : BackupRunStatus.Skipped, Summary = waits.Line,
                Errors = waits.TooLong ? new() { waits.Line } : new(),
                CleanupWaitingSinceUtc = waits.TooLong ? null : waits.Since,
            };
        }
        string restic, repoId;
        ResticRepository repository;
        try
        {
            (restic, repoId, repository) = await PrepareDirectAsync(backup, destination, storageName,
                checkConnection: true, create: true, ct, lineSink).ConfigureAwait(false);
        }
        catch (Exception ex) when (catchUp && ex is not OperationCanceledException
            && CleanupMayPassLater(new DirectOutcome(TerminalStatus.Error, ex.Message, (ex as EngineRunFailedException)?.ExitCode, (ex as EngineRunFailedException)?.SystemError)))
        {
            return StillWaits(new DirectOutcome(TerminalStatus.Error, ex.Message));
        }
        DirectOutcome terminal;
        CleanupResult cleanup = default;
        // Where this check or cleanup starts in the log (U176).
        Announce(LogSection.Line(backup.Name, kind == RunKind.Prune ? "cleanup" : backup.CheckTitle ?? "check", destination.Name), lineSink);
        if (kind == RunKind.Prune)
        {
            // Never while a snapshot here is mounted or restored (U159).
            using var change = SnapshotReaders.TryBeginChange(destination, storageName, out var inUse);
            if (change is null)
            {
                var skipped = SnapshotReaders.CleanupSkipped(inUse);
                Announce("[backspace] " + skipped, lineSink);
                return new RunRecord
                {
                    BackupId = backup.Id, BackupName = backup.Name, Kind = kind,
                    StartedUtc = started, EndedUtc = DateTime.UtcNow,
                    Status = BackupRunStatus.Skipped, Summary = skipped,
                };
            }
            // The cleanup schedule always ends with a full prune.
            var prune = !catchUp || NeedsPrune(MaintenanceRecords.PreviousBackupUnfinished(planId, ct) || MaintenanceRecords.SpaceToFree(repoId, ct), MaintenanceRecords.LastFullPrune(repoId, ct), DateTime.UtcNow);
            (terminal, cleanup) = await RunDirectRetentionAsync(restic, repoId, repository, planId, backup, destination, storageName, ct, lineSink, prune: prune, waitWhileLocked: true).ConfigureAwait(false);
            if (!terminal.Held && (terminal.Status is TerminalStatus.Success || cleanup != default)) Announce(cleanup.Recap(), lineSink);
            if (terminal is { Status: TerminalStatus.Success, Held: false }) MaintenanceRecords.CleanupDone(planId, DateTime.UtcNow, ct);
            else if (catchUp && CleanupMayPassLater(terminal)) return StillWaits(terminal);
        }
        else terminal = await RunDirectCheckAsync(restic, repoId, repository, backup, ct, lineSink, progress).ConfigureAwait(false);
        var status = StatusFromTerminal(terminal.Status);
        return new RunRecord
        {
            BackupId = backup.Id, BackupName = backup.Name, Kind = kind,
            StartedUtc = started, EndedUtc = DateTime.UtcNow,
            SnapshotsRemoved = cleanup.SnapshotsRemoved, BytesFreed = cleanup.BytesFreed,
            CleanupRan = kind == RunKind.Prune && terminal is { Status: TerminalStatus.Success, Held: false },
            Status = status,
            Checks = kind == RunKind.Check
                ? new() { CheckResult(backup, destination, storageName, status, terminal.DisplayMessage) }
                : new(),
            Summary = $"{(kind == RunKind.Prune ? "Cleanup" : "Backup check")} result: {terminal.Status}. {terminal.DisplayMessage} "
                + (kind == RunKind.Check ? RepositoryCheckDescription(backup) : ""),
            Errors = status == BackupRunStatus.Failed
                ? new() { string.IsNullOrWhiteSpace(terminal.DisplayMessage) ? $"Backup operation result: {terminal.Status}." : terminal.DisplayMessage }
                : new(),
            EngineExitCode = status == BackupRunStatus.Failed ? terminal.ExitCode : null,
            EngineSystemError = status == BackupRunStatus.Failed ? terminal.SystemError : null,
            EngineLockLost = status == BackupRunStatus.Failed && terminal.LockLost,
        };
    }

    /// <summary>A check: <c>restic check</c>; with a data sample, the stored
    /// size (from the disk for a local repository, otherwise <c>stats</c> once
    /// in <see cref="StoredDataRemembered"/>, U427) then <c>check --read-data-subset=&lt;bytes&gt;B</c>
    /// for 1% of it up to the entry's limit; a full data read
    /// <c>check --read-data</c> (U179). With <paramref name="progress"/>,
    /// restic writes its counts once a second and the check reports its
    /// steps and its share done (U198).</summary>
    private async Task<DirectOutcome> RunDirectCheckAsync(string restic, string repoId, ResticRepository repository, Backup backup,
        CancellationToken ct, Action<string>? lineSink, Action<CheckStep, double>? progress = null)
    {
        var reader = new CheckProgressReader(backup.CheckReadDataSample);
        Action<ResticLine>? onLine = progress is null ? null : line =>
        {
            if (line.IsJson || line.StandardError) return;
            if (reader.Read(ResticRunner.ResticOutput.Shown(line.Text))) progress(reader.Step, reader.Percent);
        };
        // restic makes a check a cache of its own, as large as the storage's
        // index and folder lists, and removes it only when it ends by itself:
        // ended by force, it stayed in the temporary folder for good (U463).
        using var cache = CheckCache();
        ResticCommand Check(IReadOnlyList<string> arguments) =>
            new(restic, repository, arguments) { OutputToTranscript = true, ProgressFps = progress is null ? 0 : 1, CacheFolder = cache?.Folder };
        progress?.Invoke(reader.Step, 0);
        // A check needs the repository alone: another operation using it (a
        // restore, a test restore, a backup) is waited out, not a failure (U215).
        void Waiting() => progress?.Invoke(new CheckStep("Waiting: another operation is using the repository"), reader.Percent);
        if (!backup.CheckReadDataSample)
            return Outcome(await RunResticAsync(repoId, Check(["check"]), lineSink, ct, onLine, waitWhileLocked: LockWaitLimit, waiting: Waiting).ConfigureAwait(false));
        if (ReadsAllData(backup))
        {
            Announce("[backspace] Data check reads all stored data; this downloads the whole repository.", lineSink);
            return Outcome(await RunResticAsync(repoId, Check(DataCheckArguments(backup, null)), lineSink, ct, onLine, waitWhileLocked: LockWaitLimit, waiting: Waiting).ConfigureAwait(false));
        }
        var stored = StoredDataOnDisk(repository.Uri) ?? MaintenanceRecords.StoredData(repoId, StoredDataRemembered, DateTime.UtcNow, ct);
        if (stored is null)
        {
            const int sizeLimit = 64 * 1024;
            progress?.Invoke(new CheckStep("Measuring the stored data"), 0);
            var stats = await RunResticAsync(repoId, new ResticCommand(restic, repository, ["stats", "--mode", "raw-data", "--json"]) { CaptureOutput = sizeLimit + 1 },
                lineSink, ct, waitWhileLocked: LockWaitLimit, waiting: Waiting).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            if (!stats.Succeeded)
                throw new IOException("Could not determine the data-check sample size. No data check was started. " + stats.ErrorText);
            if (stats.Output.Length > sizeLimit)
                throw new IOException("The engine's size result was unexpectedly large. No data check was started.");
            stored = ParseStoredDataSize(stats.Output);
            MaintenanceRecords.StoredDataMeasured(repoId, stored.Value, DateTime.UtcNow, ct);
        }
        // The entry's own limit (U179), 1 GiB when it has none.
        var sampleBytes = DataCheckSampleBytes(stored.Value, backup.DataCheckLimitBytes);
        Announce($"[backspace] Data check targets {sampleBytes:N0} bytes per repository; whole-pack sampling, metadata and retries can change actual traffic.", lineSink);
        return Outcome(await RunResticAsync(repoId, Check(DataCheckArguments(backup, sampleBytes)), lineSink, ct, onLine, waitWhileLocked: LockWaitLimit, waiting: Waiting).ConfigureAwait(false));
    }

    /// <summary>Null when it can't be made: restic then uses the temporary folder.</summary>
    private static WebDav.MountCache? CheckCache()
    {
        try { return WebDav.MountCache.Open(EngineWorkPaths.CheckCacheDir); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            AppLogger.For<ResticEngine>().Debug(ex, "Could not make a check's cache folder");
            return null;
        }
    }

    /// <summary>How long a measure of the stored data is used for the share a
    /// sampled data check reads (U427). Measuring it (restic stats --mode
    /// raw-data) walks every revision, as the check itself does: done at
    /// each check, it doubled the check's reading of the backup's structure,
    /// on a cloud too. The data grows slowly, and the share is 1% of it.</summary>
    internal static TimeSpan StoredDataRemembered { get; set; } = TimeSpan.FromDays(30);

    /// <summary>The size of a local repository's data folder, read from the
    /// disk without restic (U427); null for a repository elsewhere (a
    /// cloud), or when the folder can't be read.</summary>
    internal static long? StoredDataOnDisk(string repositoryUri)
    {
        try
        {
            if (!Path.IsPathFullyQualified(repositoryUri)) return null;
            var data = Path.Combine(repositoryUri, "data");
            if (!Directory.Exists(data)) return null;
            var info = new DirectoryInfo(data);
            if (info.Attributes.HasFlag(FileAttributes.ReparsePoint)) return null;
            long total = 0;
            foreach (var file in info.EnumerateFiles("*", new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint }))
                total += file.Length;
            return total;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            return null;
        }
    }

    /// <summary>restic's check for a data read: all of it, or the sample's
    /// size (the B suffix: an unadorned integer would be read as an n/t
    /// bucket selection), with the backup's download limit.</summary>
    internal static List<string> DataCheckArguments(Backup backup, long? sampleBytes)
    {
        var arguments = new List<string>
        {
            "check",
            sampleBytes is { } bytes ? "--read-data-subset=" + bytes.ToString(System.Globalization.CultureInfo.InvariantCulture) + "B" : "--read-data",
        };
        if (backup.BandwidthLimitKBps > 0)
            arguments.Add("--limit-download=" + backup.BandwidthLimitKBps.ToString(System.Globalization.CultureInfo.InvariantCulture));
        return arguments;
    }

    internal static string DataCheckCommand(Backup backup, long? sampleBytes) => string.Join(' ', DataCheckArguments(backup, sampleBytes));

    // ---- the erase tools ----

    /// <summary>Snapshots of this backup's source, removed with one
    /// <c>restic forget &lt;ids&gt;</c> once restic confirms they are all this
    /// plan's. The data they alone used stays until <see cref="PruneExhaustiveAsync"/>.</summary>
    public async Task RemoveSnapshotsAsync(
        Backup backup, string sourcePath, Destination destination, string storageName,
        IReadOnlyList<string> snapshotIds, CancellationToken ct)
    {
        if (snapshotIds.Count == 0) return;
        if (!snapshotIds.All(IsValidSnapshotId)) throw new InvalidOperationException("Invalid snapshot identity; nothing was removed.");
        var (restic, repoId, repository) = await PrepareDirectAsync(backup, destination, storageName,
            checkConnection: true, create: false, ct, null).ConfigureAwait(false);
        var owned = await PlanSnapshotsAsync(restic, repoId, repository, MakePlanId(backup, sourcePath, destination, storageName), ct, null).ConfigureAwait(false);
        if (snapshotIds.Except(owned.Select(s => s.Id), StringComparer.Ordinal).Any())
            throw new InvalidOperationException("The snapshot no longer belongs to this backup. Nothing was removed.");
        await ForgetAsync(restic, repoId, repository, destination, storageName, snapshotIds, ct).ConfigureAwait(false);
    }

    /// <summary>Removes snapshots just listed as one plan's. That their space
    /// is still to be freed is recorded first, so it is freed later should
    /// this stop in between (U438).</summary>
    private async Task ForgetAsync(string restic, string repoId, ResticRepository repository, Destination destination, string storageName,
        IReadOnlyList<string> snapshotIds, CancellationToken ct)
    {
        using var change = SnapshotReaders.TryBeginChange(destination, storageName, out var inUse)
            ?? throw new InvalidOperationException(SnapshotReaders.Refusal("Removing a snapshot", inUse));
        MaintenanceRecords.SnapshotsRemoved(repoId, DateTime.UtcNow, ct);
        // A command line holds about 32,000 characters on Windows, an id takes 65.
        foreach (var lot in snapshotIds.Chunk(StorageCleaner.SnapshotsAtOnce))
        {
            var result = await RunResticAsync(repoId, new ResticCommand(restic, repository, ["forget", .. lot]) { OutputToTranscript = true },
                null, ct).ConfigureAwait(false);
            if (result.Cancelled) throw new OperationCanceledException(ct);
            if (!result.Succeeded)
                throw new EngineRunFailedException($"Snapshot removal reported {Outcome(result).Status}: {result.ErrorText}", result.ExitCode, result.SystemError, result.LockLost);
        }
    }

    /// <summary>The stored data no snapshot uses any more, removed with
    /// <c>restic prune --max-unused 25%</c> (for the erase tools).</summary>
    public async Task PruneExhaustiveAsync(
        Backup backup, Destination destination, string storageName, CancellationToken ct)
    {
        var (restic, repoId, repository) = await PrepareDirectAsync(backup, destination, storageName,
            checkConnection: true, create: false, ct, null).ConfigureAwait(false);
        using var change = SnapshotReaders.TryBeginChange(destination, storageName, out var inUse)
            ?? throw new InvalidOperationException(SnapshotReaders.Refusal("Cleaning up this backup's storage", inUse));
        var result = await RunResticAsync(repoId, new ResticCommand(restic, repository, ErasePruneArguments) { OutputToTranscript = true },
            null, ct).ConfigureAwait(false);
        if (result.Cancelled) throw new OperationCanceledException(ct);
        if (!result.Succeeded)
            throw new EngineRunFailedException($"Repository cleanup reported {Outcome(result).Status}: {result.ErrorText}", result.ExitCode, result.SystemError, result.LockLost);
        MaintenanceRecords.FullPruneDone(repoId, DateTime.UtcNow, ct);
    }

    internal static readonly IReadOnlyList<string> ErasePruneArguments = ["prune", "--max-unused", "25%"];

    /// <summary>The full prune after a backup's cleanup: restic's own default
    /// for unused space (the erase tools keep 25%).</summary>
    internal const string PruneCommand = "prune";

    /// <summary>
    /// Forgets older snapshots belonging to this backup/source plan only.
    /// Explicit IDs preserve other plans sharing the repository and leave
    /// configured retention unchanged. The caller frees the space afterwards,
    /// once for every source (<see cref="PruneExhaustiveAsync"/>).
    /// </summary>
    public async Task<RunRecord> PruneToLatestAsync(
        Backup backup, string sourcePath, Destination destination, string storageName,
        CancellationToken ct, DateTime? olderThanUtc = null)
    {
        var (restic, repoId, repository) = await PrepareDirectAsync(backup, destination, storageName,
            checkConnection: true, create: true, ct, null).ConfigureAwait(false);
        var started = DateTime.UtcNow;
        RaiseLineWritten($"[backspace] prune-to-latest started for {destination.Name}/{storageName}");
        // Never run an unfiltered repository-wide retention command here.
        // Several backups, sources, or external tools can share this repository.
        var planId = MakePlanId(backup, sourcePath, destination, storageName);
        var snapshots = (await PlanSnapshotsAsync(restic, repoId, repository, planId, ct, null)
            .ConfigureAwait(false)).OrderByDescending(s => s.UnixTimeMs).ToList();
        // The latest is kept however old; with an age, only those older than it go.
        var removed = snapshots.Skip(1).Where(s => olderThanUtc is not { } cutoff
            || DateTimeOffset.FromUnixTimeMilliseconds(s.UnixTimeMs).UtcDateTime < cutoff).ToList();
        // What a cleanup keeps whatever the settings say, and tells the person
        // so, stays here too: the latest snapshot may be of an empty folder,
        // or this computer's while an earlier one's is kept (review, 28
        // December 2026, U463).
        var latest = snapshots.FirstOrDefault()?.Id;
        var stays = MaintenanceRecords.KeptBesideLatest(planId, latest, ct).ToDictionary(k => k.Id, k => k.Why, StringComparer.Ordinal);
        foreach (var (id, from) in EarlierComputers.ProtectedSnapshots(backup,
                     snapshots.Select(s => (s.Id, DateTimeOffset.FromUnixTimeMilliseconds(s.UnixTimeMs).UtcDateTime, planId)), DateTime.UtcNow))
            stays.TryAdd(id, $"it is {from.Computer}'s last backup of this folder, kept until {from.KeepUntilUtc.ToLocalTime():yyyy-MM-dd}");
        foreach (var s in removed.Where(s => stays.ContainsKey(s.Id)).ToList())
        {
            RaiseLineWritten($"[backspace] Keeping snapshot {s.Id[..8]} as well: {stays[s.Id]}.");
            removed.Remove(s);
        }
        if (removed.Count > 0)
            await ForgetAsync(restic, repoId, repository, destination, storageName, removed.Select(s => s.Id).ToList(), ct).ConfigureAwait(false);
        return new RunRecord
        {
            BackupId = backup.Id,
            BackupName = backup.Name,
            Kind = RunKind.Prune,
            StartedUtc = started,
            EndedUtc = DateTime.UtcNow,
            Status = BackupRunStatus.Success,
            SnapshotsRemoved = removed.Count,
            Summary = $"Removed {removed.Count} older snapshot(s) from this backup source. Other backup histories were preserved.",
        };
    }

    // ---- snapshot lists ----

    /// <summary>A snapshot as restic lists it: its id, time and, for restic
    /// 0.17 and later, the files and bytes its backup processed.</summary>
    internal sealed record PlanSnapshot(string Id, long UnixTimeMs, long TotalFiles, long TotalBytes, IReadOnlyList<string> Paths, string? Hostname = null)
    {
        /// <summary>The files and folders its backup could not read, or not
        /// completely: the summary's <c>errors</c>, written by Backspace's
        /// restic since 0.19.1-backspace.14 (patch 0010, U403). 0 when
        /// everything was read, or for a snapshot made before.</summary>
        public long Errors { get; init; }
        /// <summary>Its labels: which plan made it (U426: one listing of a
        /// repository serves every plan in it).</summary>
        public IReadOnlyList<string> Tags { get; init; } = [];
        /// <summary>Those files and folders, each once, as the backup read
        /// them (the path on disk, or in the snapshot for an error about the
        /// repository): the summary's <c>error_items</c>, written from
        /// 0.19.1-backspace.15 to .19 (the first 1000; every one from .16).
        /// Empty for a snapshot made before, and for one made since .20, which
        /// names them in <see cref="NotReadFileName"/> instead (U421).</summary>
        public IReadOnlyList<string> ErrorItems { get; init; } = [];
        /// <summary>Made by a restic that names every item its backup could
        /// not read (0.19.1-backspace.16 and later): what it doesn't name, it
        /// did not miss.</summary>
        public bool NamesErrors { get; init; }
    }

    /// <summary>The build of Backspace's restic that wrote a snapshot, from
    /// its <c>program_version</c> ("restic 0.19.1-backspace.22"); 0 for another.</summary>
    internal static int BackspaceBuild(string? programVersion)
    {
        const string Mark = "-backspace.";
        var at = programVersion?.IndexOf(Mark, StringComparison.Ordinal) ?? -1;
        if (at < 0) return 0;
        var digits = programVersion!.AsSpan(at + Mark.Length);
        var end = digits.IndexOfAnyExceptInRange('0', '9');
        return int.TryParse(end < 0 ? digits : digits[..end], out var build) ? build : 0;
    }

    /// <summary>The file at the top of a snapshot that names what its backup
    /// could not read, one item per line, written by Backspace's restic since
    /// 0.19.1-backspace.20 (patch 0010, U421, owner 19 December 2026: the
    /// list stays out of the snapshot's record, which every listing reads).
    /// Only a snapshot whose backup missed something has it; on Windows a
    /// restore marks it hidden.</summary>
    internal const string NotReadFileName = ".backspace-not-read.txt";
    internal const string NotReadFilePath = "/" + NotReadFileName;

    /// <summary>The items of <see cref="NotReadFileName"/>: lines starting
    /// with # are its header; an item with a line break, or starting with " or
    /// #, is written as a JSON string. The same rules as restic's
    /// <c>archiver.ParseErrorItems</c>.</summary>
    internal static IReadOnlyList<string> ParseNotReadFile(string text)
    {
        var items = new List<string>();
        foreach (var raw in text.Split('\n'))
        {
            var line = raw.TrimEnd('\r');
            if (line.Length == 0 || line.StartsWith('#')) continue;
            if (line.StartsWith('"'))
            {
                try
                {
                    if (JsonSerializer.Deserialize<string>(line) is { } item) { items.Add(item); continue; }
                }
                catch (JsonException) { }
            }
            items.Add(line);
        }
        return items;
    }

    /// <summary>Every snapshot of a backup's plan:
    /// <c>restic snapshots --json --tag plan:&lt;id&gt;,created-by:backspace</c>,
    /// read without a lock, as every other listing (U429): the forget that
    /// follows takes its own. A list that cannot be read is an error.</summary>
    internal async Task<List<PlanSnapshot>> PlanSnapshotsAsync(string restic, string repoId, ResticRepository repository,
        string planId, CancellationToken ct, Action<string>? lineSink)
    {
        List<PlanSnapshot>? listed = null;
        var command = new ResticCommand(restic, repository, ["snapshots", "--json", "--no-lock"], ["--tag", $"plan:{planId},created-by:{InstanceTag}"])
            { MaximumLine = 64 << 20 };
        var result = await RunResticAsync(repoId, command, lineSink, ct, onLine: line =>
        {
            if (!line.StandardError && line.Json.ValueKind == JsonValueKind.Array) listed = ParsePlanSnapshots(line.Json);
        }, gated: false).ConfigureAwait(false);
        if (result.Cancelled) throw new OperationCanceledException(ct);
        if (!result.Succeeded || listed is null)
            throw ResticFailure("The backup engine could not list this backup's snapshots.", result);
        return listed;
    }

    /// <summary>The snapshots of <c>restic snapshots --json</c>, those with
    /// a valid id and time.</summary>
    internal static List<PlanSnapshot> ParsePlanSnapshots(JsonElement list)
    {
        var snapshots = new List<PlanSnapshot>();
        foreach (var snapshot in list.EnumerateArray())
        {
            if (snapshot.ValueKind != JsonValueKind.Object || Text(snapshot, "id") is not { } id || !IsValidSnapshotId(id)) continue;
            if (!DateTimeOffset.TryParse(Text(snapshot, "time"), System.Globalization.CultureInfo.InvariantCulture,
                    System.Globalization.DateTimeStyles.None, out var time)) continue;
            long files = 0, bytes = 0, errors = 0;
            IReadOnlyList<string> errorItems = [];
            if (snapshot.TryGetProperty("summary", out var summary) && summary.ValueKind == JsonValueKind.Object)
            {
                if (summary.TryGetProperty("total_files_processed", out var f) && f.TryGetInt64(out var fv)) files = fv;
                if (summary.TryGetProperty("total_bytes_processed", out var b) && b.TryGetInt64(out var bv)) bytes = bv;
                if (summary.TryGetProperty("errors", out var e) && e.TryGetInt64(out var ev) && ev > 0) errors = ev;
                if (summary.TryGetProperty("error_items", out var items) && items.ValueKind == JsonValueKind.Array)
                    errorItems = items.EnumerateArray().Where(i => i.ValueKind == JsonValueKind.String)
                        .Select(i => i.GetString()!).Where(i => i.Length > 0).ToArray();
            }
            snapshots.Add(new PlanSnapshot(id, time.ToUnixTimeMilliseconds(), files, bytes, Strings(snapshot, "paths"), Text(snapshot, "hostname")) { Errors = errors, ErrorItems = errorItems, Tags = Strings(snapshot, "tags"), NamesErrors = BackspaceBuild(Text(snapshot, "program_version")) >= 16 });
        }
        return snapshots;
    }
}
