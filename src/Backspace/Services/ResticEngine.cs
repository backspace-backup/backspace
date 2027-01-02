using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Backspace.Models;
using Serilog;

namespace Backspace.Services;

/// <summary>
/// <see cref="IBackupEngine"/> implementation that runs the bundled restic
/// directly (U175): backups and the cleanup after them
/// (ResticEngine.Direct.cs), checks, the stand-alone cleanup and the
/// erase tools (ResticEngine.Maintenance.cs), and, here, snapshot
/// lists, folder listings, the mounted drive's reads and every restore. Each
/// command carries the destination's repository, built from Backspace's
/// destination and vault (<see cref="ResticRepository"/>); nothing is stored
/// in another program's settings.
///
/// Naming: Backspace's per-(backup, sourcePath, storageName) cell is a
/// "plan" whose id labels its snapshots (<c>plan:&lt;id&gt;</c>), and a
/// <see cref="Destination"/> with a storage name is a "repo" id. Both ids are
/// deterministic.
/// </summary>
public sealed partial class ResticEngine : IBackupEngine
{
    private static ILogger _log => AppLogger.For<ResticEngine>();

    private readonly SecretsStore _secrets;
    private readonly string? _resticOverride;

    /// <param name="resticBinary">The restic to run; this build's own
    /// (<see cref="AppPaths.ResticBinary"/>) when null.</param>
    public ResticEngine(SecretsStore secrets, string? resticBinary = null)
    {
        _secrets = secrets;
        _resticOverride = resticBinary;
    }

    public event Action<string>? LineWritten;

    public void RaiseLineWritten(string line)
    {
        _justAnnounced = line;
        try { LineWritten?.Invoke(line); } catch { /* live-tail subscriber failure shouldn't escape */ }
    }

    /// <summary>Shows a line live and writes it to the run's log.</summary>
    private void Announce(string line, Action<string>? lineSink)
    {
        RaiseLineWritten(line); lineSink?.Invoke(line);
    }

    [ThreadStatic] private static string? _justAnnounced;

    /// <summary>True when this thread's last announced line is
    /// <paramref name="line"/>: the engine announces a line, then hands the
    /// same line to the run's log, whose writer announces what it receives
    /// for lines that come from elsewhere. Without this check the live view
    /// showed every progress line twice (4 November 2026).</summary>
    internal static bool AlreadyAnnounced(string line)
    {
        var announced = ReferenceEquals(_justAnnounced, line);
        _justAnnounced = null;
        return announced;
    }

    /// <summary>
    /// How a run ended (<c>STATUS_SUCCESS</c>…): run summaries carry them
    /// (<c>Backup result: STATUS_…</c>), and run history and
    /// <see cref="WasStoppedOnRequest"/> read them.
    /// <see cref="StatusFromTerminal"/> maps them to Backspace's.
    /// </summary>
    private static class TerminalStatus
    {
        public const string Success      = "STATUS_SUCCESS";
        public const string Warning      = "STATUS_WARNING";
        public const string Error        = "STATUS_ERROR";
        public const string UserCancelled = "STATUS_USER_CANCELLED";
        public const string SystemCancelled = "STATUS_SYSTEM_CANCELLED";
    }

    // Positive membership only: a snapshot ID identifies immutable bytes.
    // Reusing that identity avoids re-listing the whole cloud repository for
    // each folder or restore batch. The actual read must succeed: this is
    // never a cache of availability or recovered contents. A deleted snapshot
    // cannot become another version. The repository's address is part of it:
    // a destination pointed elsewhere lists again.
    private readonly record struct SnapshotIdentity(string RepoId, string PlanId, string RepoUri, string SnapshotId);
    private readonly System.Collections.Concurrent.ConcurrentDictionary<SnapshotIdentity, byte> _snapshotIdentities = new();
    private readonly Dictionary<SnapshotIdentity, IReadOnlyList<RevisionTreeNode>> _snapshotTrees = new();
    private readonly object _snapshotTreeGate = new();
    private int _cachedTreeNodeCount;

    /// <summary>A check of every piece of stored data (<c>check --read-data</c>).</summary>
    internal static bool ReadsAllData(Backup backup) => backup.CheckReadDataSample && backup.DataCheckLimitBytes == long.MaxValue;

    internal static string RepositoryCheckDescription(Backup backup) =>
        ReadsAllData(backup)
            ? "Check scope: repository structure and every piece of saved data, downloaded and checked against its fingerprint."
        : backup.CheckReadDataSample
            ? $"Check scope: repository structure and a sample of saved data. The sample targets 1%, up to {BackupCheck.Size(backup.DataCheckLimitBytes ?? BackupCheck.OneGiB)}; whole packs and metadata can change actual traffic. This is not a full-data check."
            : "Check scope: repository structure. Saved file contents were not downloaded for a data-integrity check.";

    private static BackupCheckResult CheckResult(Backup backup, Destination destination, string storage,
        BackupRunStatus status, string detail) => new()
    {
        Depth = ReadsAllData(backup) ? CheckDepth.AllData
            : backup.CheckReadDataSample ? CheckDepth.SavedDataSample : CheckDepth.RepositoryStructure,
        Status = status, EndedUtc = DateTime.UtcNow, TargetKey = destination.Id + "/" + storage,
        DestinationName = destination.Name, Summary = RepositoryCheckDescription(backup) + " " + detail,
    };

    /// <summary>The bytes a data sample reads: 1% of the stored data, at least
    /// one byte, at most <paramref name="limit"/> (1 GiB when null).</summary>
    internal static long DataCheckSampleBytes(long storedBytes, long? limit = null)
    {
        if (storedBytes < 0) throw new InvalidDataException("The engine reported an invalid stored-data size.");
        if (limit is < 1) throw new ArgumentOutOfRangeException(nameof(limit), "A data check's sample is at least one byte.");
        return Math.Min(limit ?? BackupCheck.OneGiB, Math.Max(1, storedBytes / 100));
    }

    internal static long ParseStoredDataSize(string output)
    {
        long? found = null;
        // restic prints one line of JSON. Require exactly one valid size
        // result rather than interpreting a diagnostic line, missing result
        // or duplicate as an unlimited check.
        foreach (var line in output.Split('\n'))
        {
            var text = line.Trim();
            if (!text.StartsWith('{')) continue;
            using var json = System.Text.Json.JsonDocument.Parse(text);
            if (!json.RootElement.TryGetProperty("total_size", out var size)) continue;
            if (found is not null || !size.TryGetInt64(out var value) || value < 0)
                throw new InvalidDataException("The engine's stored-data size was invalid or ambiguous. No data check was started.");
            found = value;
        }
        return found ?? throw new InvalidDataException("The engine did not return a stored-data size. No data check was started.");
    }

    /// <summary>How often a repository gets a full prune at the latest, for
    /// leftovers no record shows (a backup cut short where nothing recorded it).</summary>
    internal static readonly TimeSpan PruneAtLeastEvery = TimeSpan.FromDays(7);

    /// <summary>The forget that applies the backup's retention policy
    /// (<see cref="KeepPolicyRules.ResticOptions"/>, U172) to this plan's
    /// snapshots only, as restic's arguments, or null when the policy keeps
    /// everything. This is the only path that deletes snapshots.
    /// <para><paramref name="historyPlans"/>: the plans of an earlier
    /// computer's folders said to be this one (U367). restic takes each
    /// <c>--tag</c> as an alternative, and <c>--group-by=</c> makes one group:
    /// the policy thins them with this plan's snapshots, as one history.</para></summary>
    internal static List<string>? RetentionArguments(string planId, string instance, IReadOnlyList<string> keepOptions,
        IReadOnlyList<string>? historyPlans = null)
    {
        // An empty policy must never delete history: restic refuses a forget
        // without keep options, and Backspace never sends one.
        if (keepOptions.Count == 0) return null;
        // The plan's snapshots only: both its labels (plan and instance),
        // as every snapshot list reads them.
        historyPlans ??= [];
        if (string.IsNullOrWhiteSpace(planId) || string.IsNullOrWhiteSpace(instance) ||
            planId.Contains(',') || instance.Contains(',') || planId.Any(char.IsControl) || instance.Any(char.IsControl)
            || historyPlans.Any(p => string.IsNullOrWhiteSpace(p) || p.Contains(',') || p.Any(char.IsControl) || p == planId))
            throw new InvalidOperationException("The backup engine could not identify this backup's cleanup scope. Nothing was removed.");
        if (keepOptions.Any(o => !o.StartsWith("--keep-", StringComparison.Ordinal) || o.Any(c => char.IsWhiteSpace(c) || c is '\'' or '"')))
            throw new InvalidOperationException("The retention policy produced an unexpected engine option. Nothing was removed.");
        var arguments = new List<string> { "forget", "--tag", "plan:" + planId + ",created-by:" + instance };
        foreach (var history in historyPlans.Distinct(StringComparer.Ordinal)) arguments.AddRange(["--tag", "plan:" + history + ",created-by:" + instance]);
        arguments.Add("--group-by=");
        arguments.AddRange(keepOptions);
        return arguments;
    }

    /// <summary>The size a backup of <paramref name="sourcePath"/> is
    /// expected to read: the last backup's, or the estimate counted with its
    /// rules, or 0 when neither is known (U124).</summary>
    internal static long ExpectedBytes(Backup backup, string sourcePath, Destination? running = null)
    {
        if (backup.SourceLastSizeBytes.TryGetValue(sourcePath, out var last) && last > 0) return last;
        return ServiceLocator.SizeProbe?.TryGetCached(sourcePath, SourceSizeRules.For(backup, sourcePath, running))
            is { Completed: true, Approximate: false, Bytes: > 0 } estimate ? estimate.Bytes : 0;
    }

    /// <summary>The size expected, known at once or counted in the background
    /// while the backup starts (U129, 4 November 2026: backups run by the
    /// background service had neither a measured size nor the app's estimate,
    /// so the card stayed at 0% with 84 GB done while restic was still
    /// counting). Counting C:\ with its rules takes about 4 s; restic's own
    /// count, on the shadow copy and while it backs up, takes many minutes.</summary>
    internal static Func<long> ExpectedSize(Backup backup, string sourcePath, CancellationToken ct, Destination? running = null)
    {
        var known = ExpectedBytes(backup, sourcePath, running);
        if (known > 0 || !Directory.Exists(sourcePath)) return () => known;
        // A count made in the last minutes (for the app) is reused rather
        // than counting the same folder again; otherwise it is counted now
        // (seconds) and kept for the app. Never an old figure (U129).
        var counted = Task.Run(() => new SizeEstimateCache(AppPaths.ConfigRoot)
            .CountOrReuse(sourcePath, SourceSizeRules.For(backup, sourcePath, running), SizeEstimateCache.FreshFor, TimeSpan.FromMinutes(3), ct)?.Bytes ?? 0, ct);
        return () => counted.IsCompletedSuccessfully ? counted.Result : 0;
    }

    /// <summary>What a backup starts from (U115): the previous backup, the exclusion rules and
    /// whether a shadow copy is used.</summary>
    internal const string SnapshotOffLine = "[setup] Snapshot off: a file that changes while the backup reads it may be saved half-written.";

    internal static IEnumerable<string> SetupLines(Backup backup, string sourcePath, Destination destination, (string Id, DateTime When)? previous)
    {
        yield return "[setup] " + (previous is { } p
            ? $"Previous backup to «{destination.Name}»: {p.When.ToLocalTime():yyyy-MM-dd HH:mm}, snapshot {p.Id[..8]}. Only changes are sent."
            : $"No completed backup of this folder in «{destination.Name}» yet: every file is read; what an interrupted attempt already stored isn't sent again.");
        var rules = FilterTranslator.ReadRules(backup.FiltersText).Count;
        static string N(int n) => n.ToString("N0", System.Globalization.CultureInfo.InvariantCulture);
        yield return $"[setup] {N(rules)} exclusion rule{(rules == 1 ? "" : "s")} loaded"
            + (!Services.Platform.PlatformInfo.IsLinux && backup.ExcludeCloudFiles ? "; files kept only in the cloud are skipped." : ".");
        if (MarkedCaches.AreLeftOut(backup.FiltersText))
            yield return "[setup] Folders marked as caches (CACHEDIR.TAG) are left out.";
        foreach (var storage in OwnStorage.Folders(backup, destination).Where(f => OwnStorage.Within(f, sourcePath)))
            yield return $"[setup] This backup is stored in {storage}: what it stores there is left out.";
        if (Services.Platform.PlatformInfo.IsWindows)
            yield return backup.UseVss
                ? "[setup] Shadow copy on: open and locked files are read from a snapshot of the drive."
                : "[setup] Shadow copy off: files another program keeps locked may be skipped.";
        // macOS and Linux (U338): the snapshot's own line follows once it is taken.
        else if (!backup.UseVss)
            yield return SnapshotOffLine;

    }

    /// <summary>What a backup does before restic's first progress (U252,
    /// owner 14 November 2026: a run "seems stuck at 0%" for three minutes
    /// reading the backup's index from the cloud, then 15 s for the shadow
    /// copy). The card shows it until then.</summary>
    internal static string PreparingText(Backup backup, string sourcePath) =>
        Services.Platform.PlatformInfo.IsWindows && backup.UseVss
            ? $"Reading the backup's index, then taking a shadow copy of {Path.GetPathRoot(sourcePath)?.TrimEnd('\\') ?? sourcePath}"
            : "Reading the backup's index";

    // One restic task per repository in this process: a backup waiting for
    // its turn is not running, and its card says so (U156).
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, SemaphoreSlim> _repoTaskGates = new();

    /// <summary>How long a backup's counts may stay frozen before it counts
    /// as stuck (U111): restic reports its progress twice a second. Tests
    /// shorten it.</summary>
    internal static TimeSpan ProgressStallLimit = TimeSpan.FromMinutes(60);

    private EngineStalledException Stalled(Action<string>? lineSink, string reason)
    {
        var line = "[backspace] " + reason;
        RaiseLineWritten(line); lineSink?.Invoke(line);
        return new EngineStalledException(reason);
    }

    private static string Minutes(TimeSpan span) => span.TotalMinutes >= 1
        ? $"{span.TotalMinutes:0} minutes"
        : $"{span.TotalSeconds:0.#} seconds";

    /// <summary>
    /// Map a run's terminal status to our internal status.
    /// Unknown / empty status maps to Failed — a backup we can't
    /// confirm succeeded is NOT a success. Earlier this defaulted
    /// to Success, which combined with the 1.5 s pump cutoff to
    /// produce silent data loss: real backups that hadn't actually
    /// finished within 1.5 s showed green in the UI.
    /// </summary>
    /// <summary>True for a backup the engine stopped because it was asked to
    /// (Stop, Quit, the service stopping), as opposed to a skip it decided.</summary>
    internal static bool WasStoppedOnRequest(RunRecord record)
        => record.Summary?.StartsWith($"Backup result: {TerminalStatus.UserCancelled}", StringComparison.Ordinal) == true;

    internal static BackupRunStatus StatusFromTerminal(string status) => status switch
    {
        TerminalStatus.Success       => BackupRunStatus.Success,
        TerminalStatus.Warning       => BackupRunStatus.Warning,
        TerminalStatus.Error         => BackupRunStatus.Failed,
        TerminalStatus.UserCancelled => BackupRunStatus.Skipped,
        TerminalStatus.SystemCancelled => BackupRunStatus.Skipped,
        _                            => BackupRunStatus.Failed,
    };

    public async Task<RunRecord> ListRevisionsAsync(
        Backup backup, string sourcePath, Destination destination, string storageName,
        CancellationToken ct)
    {
        var snapshots = await ListSnapshotsSortedAsync(backup, sourcePath, destination, storageName, ct).ConfigureAwait(false);
        return new RunRecord
        {
            BackupId = backup.Id,
            BackupName = backup.Name,
            Kind = RunKind.Backup,
            StartedUtc = DateTime.UtcNow,
            EndedUtc = DateTime.UtcNow,
            Status = BackupRunStatus.Success,
            Summary = $"{snapshots.Count} snapshot(s)",
        };
    }

    public async Task<IReadOnlyList<RevisionSummary>> ListSnapshotsAsync(
        Backup backup, string sourcePath, Destination destination, string storageName,
        CancellationToken ct)
    {
        var sorted = await ListSnapshotsSortedAsync(backup, sourcePath, destination, storageName, ct)
            .ConfigureAwait(false);
        return Summaries(backup, sourcePath, destination, storageName, sorted.Select(s => (s, sourcePath)).ToList(), away: false);
    }

    /// <summary>The folder's own label, and those of the earlier computers'
    /// folders said to be it: one history (U367, owner, 23 December 2026).</summary>
    private static IReadOnlyList<string> HistoryFolders(Backup backup, string sourcePath)
        => [sourcePath, .. EarlierComputers.HistoryOf(backup, sourcePath, DateTime.UtcNow)];

    private static List<(PlanSnapshot Snapshot, string Folder)> OneHistory(IEnumerable<(PlanSnapshot Snapshot, string Folder)> all)
        => all.DistinctBy(s => s.Snapshot.Id).OrderByDescending(s => s.Snapshot.UnixTimeMs).ToList();

    public async Task<IReadOnlyList<RevisionSummary>> ListHistoryAsync(
        Backup backup, string sourcePath, Destination destination, string storageName, CancellationToken ct)
    {
        var (restic, repoId, repository) = await PrepareDirectAsync(backup, destination, storageName,
            checkConnection: true, create: false, ct, null).ConfigureAwait(false);
        var all = new List<(PlanSnapshot, string)>();
        // One reading of the repository serves every label (U426).
        foreach (var folder in HistoryFolders(backup, sourcePath))
            all.AddRange((await ListSnapshotsSortedAsync(restic, repoId, repository, MakePlanId(backup, folder, destination, storageName), destination, ct)
                .ConfigureAwait(false)).Select(s => (s, folder)));
        return Summaries(backup, sourcePath, destination, storageName, OneHistory(all), away: false);
    }

    public SavedHistory? SavedHistoryOf(Backup backup, string sourcePath, Destination destination, string storageName)
    {
        if (SnapshotListStore.ForOwner().Read(MakeRepoId(destination, storageName), destination) is not { } saved) return null;
        var all = HistoryFolders(backup, sourcePath).SelectMany(folder =>
        {
            var tag = "plan:" + MakePlanId(backup, folder, destination, storageName);
            return saved.Snapshots.Where(s => s.Tags.Contains(tag)).Select(s => (s, folder));
        });
        return new(saved.AsOfUtc, Summaries(backup, sourcePath, destination, storageName, OneHistory(all), away: true));
    }

    /// <summary>The same computer, however its network calls it today
    /// ("mac.local", "mac.lan").</summary>
    private static bool SameHost(string a, string b) => string.Equals(a.Split('.')[0], b.Split('.')[0], StringComparison.OrdinalIgnoreCase);

    /// <param name="sorted">Newest first, each with the folder it is of.</param>
    /// <param name="away">Not read from the destination now, which may not be
    /// there: what a revision could not read is counted, not named.</param>
    private List<RevisionSummary> Summaries(Backup backup, string sourcePath, Destination destination, string storageName,
        List<(PlanSnapshot Snapshot, string Folder)> sorted, bool away)
    {
        var here = ThisHost();
        // Named only where it tells revisions apart: several computers in the
        // list, or this one's take-over not backed up here yet.
        var several = EarlierComputers.Kept(backup, DateTime.UtcNow).Any() || sorted.Select(s => s.Snapshot.Hostname)
            .Where(h => !string.IsNullOrEmpty(h)).Select(h => h!.Split('.')[0]).Distinct(StringComparer.OrdinalIgnoreCase).Skip(1).Any();
        var revisions = new List<RevisionSummary>(sorted.Count);
        for (int i = 0; i < sorted.Count; i++)
        {
            var (s, folder) = sorted[i];
            revisions.Add(new RevisionSummary(
                Number: sorted.Count - i,
                CreatedUtc: DateTimeOffset.FromUnixTimeMilliseconds(s.UnixTimeMs).UtcDateTime,
                // Known from restic 0.17's snapshot summary; 0 when unknown.
                FileCount: (int)Math.Min(int.MaxValue, s.TotalFiles),
                TotalBytes: s.TotalBytes) { SnapshotId = s.Id, Hostname = s.Hostname, NotRead = (int)Math.Min(int.MaxValue, s.Errors), NamesNotRead = s.NamesErrors,
                    EarlierFolder = folder == sourcePath ? null : folder,
                    MadeOn = several && s.Hostname is { Length: > 0 } host && !SameHost(host, here) ? host : null,
                    NotReadItems = NotReadInSource(folder, s.ErrorItems),
                    // Since 0.19.1-backspace.20 the list is a file in the
                    // revision, read only when that revision is picked (U421).
                    NotReadSource = !away && s.Errors > 0 && s.ErrorItems.Count == 0
                        ? new NotReadItemsSource(token => ReadNotReadItemsAsync(backup, folder, destination, storageName, s.Id, token))
                        : null });
        }
        return revisions;
    }

    /// <summary>The items a snapshot's backup could not read (U403), as
    /// paths in the source, the way Restore lists its files: "/" for the
    /// source itself, "/Documents/report.docx" below it. restic names each
    /// as the backup read it, the path on disk ("C:\\Users\\me\\report.docx")
    /// or, for an error about the repository, in the snapshot
    /// ("/C/Users/me/report.docx/"); both give the same path here. An item
    /// outside the source (another source of the same run) is left out.</summary>
    internal static IReadOnlyList<string> NotReadInSource(string sourcePath, IReadOnlyList<string> items)
    {
        if (items.Count == 0) return [];
        var source = SourcePathToSnapshotPrefix(sourcePath);
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var result = new List<string>();
        var named = new HashSet<string>(StringComparer.Ordinal); // a lost shadow copy left 192,849 files unread
        foreach (var item in items)
        {
            var path = SourcePathToSnapshotPrefix(item);
            string? relative = source.Length == 0 ? path
                : string.Equals(path, source, comparison) ? ""
                : path.StartsWith(source + "/", comparison) ? path[(source.Length + 1)..] : null;
            if (relative is null) continue;
            var inSource = "/" + relative;
            if (named.Add(inSource)) result.Add(inSource);
        }
        return result;
    }

    public async Task<IReadOnlyList<RevisionFile>> ListSnapshotFilesAsync(
        Backup backup, string sourcePath, Destination destination, string storageName,
        int revision, CancellationToken ct, string? expectedSnapshotId = null)
    {
        // The complete source tree in one restic listing. Paths are relative
        // to the source ("notes/recipe.json", not "C/Users/…/notes/recipe.json"):
        // the restore wizard, a cherry-picked restore and the validators all
        // read RevisionFile.Path that way.
        var tree = await ListSnapshotTreeAsync(backup, sourcePath, destination,
            storageName, revision, ct, expectedSnapshotId).ConfigureAwait(false)
            ?? throw new IOException("The backup engine could not list this snapshot's files. Open Activity & logs for details.");
        return tree.Where(node => !node.IsDirectory)
            .Select(node => new RevisionFile(node.Path, node.SizeBytes, node.ModifiedUtc) { Special = node.Special })
            .OrderBy(file => file.Path, StringComparer.Ordinal).ToArray();
    }

    /// <summary>
    /// Translate a backup-source path on disk to the prefix restic
    /// stores it under in the snapshot. Windows
    /// <c>C:\Users\me\Documents</c> → <c>C/Users/me/Documents</c>;
    /// UNC <c>\\server\share\dir</c> → <c>server/share/dir</c>;
    /// POSIX <c>/data/photos</c> → <c>data/photos</c>. Forward slashes
    /// throughout because that's how restic writes them. No leading
    /// slash because RevisionFile.Path is already stripped of one.
    /// </summary>
    internal static string SourcePathToSnapshotPrefix(string sourcePath)
    {
        var s = SnapshotPaths.FullWithSlashes(sourcePath ?? "").TrimEnd('/');
        if (string.IsNullOrEmpty(s)) return "";
        if (s.StartsWith("//", StringComparison.Ordinal))
            return s.Substring(2);
        s = s.TrimStart('/');
        if (s.Length >= 2 && s[1] == ':')
            s = s[0] + "/" + s.Substring(2).TrimStart('/');
        // A drive root becomes "C/" above. Callers append their own separator
        // when bounding a subtree; retaining this one would ask for /C//file
        // and silently discard every file from a whole-volume snapshot.
        return s.TrimEnd('/');
    }

    public async Task<IReadOnlyList<RevisionDirEntry>?> ListSnapshotDirectoryAsync(
        Backup backup, string sourcePath, Destination destination, string storageName,
        int revision, string dirRelativePath, CancellationToken ct, string? expectedSnapshotId = null, Action? onUnreadable = null)
    {
        await new CloudDestinationPreflight(_secrets).CheckAsync(destination, ct).ConfigureAwait(false);
        var snapshot = await ResolveSnapshotIdAsync(
            backup, sourcePath, destination, storageName, revision, ct, expectedSnapshotId).ConfigureAwait(false);
        // The folder as the snapshot stores it: "/" + the source's prefix +
        // the source-relative folder ("/C/Users/me/Documents/notes").
        var srcPrefix = SourcePathToSnapshotPrefix(snapshot.SourcePath);
        var rel = SnapshotPaths.Slashes(dirRelativePath ?? "").Trim('/');
        var folder = "/" + (srcPrefix.Length == 0 ? rel : rel.Length == 0 ? srcPrefix : srcPrefix + "/" + rel);
        // Reads without a repository lock: keep cleanup out meanwhile (U159).
        using var reading = await SnapshotReaders.HoldAsync(destination, storageName, SnapshotReaders.Kind.Restore, null, ct).ConfigureAwait(false);
        // restic ls names the folder itself, then its children.
        var listing = new SnapshotTreeListing(folder, snapshot.SnapshotId);
        var result = await StreamingRestoreProcess.RunAsync(ResticRunner.StartInfo(new ResticCommand(snapshot.Restic, snapshot.Repository,
                ["ls", "--json", "--no-lock"], ["--", snapshot.SnapshotId, folder])), listing.Accept, ct,
            operationName: "folder listing", includeStandardOutput: false, maximumLine: StreamingRestoreProcess.SnapshotListingLineCharacters).ConfigureAwait(false);
        if (result.Cancelled) throw new OperationCanceledException(ct);
        // Not there, not a folder, or not read completely: the mounted drive
        // says "no such folder" rather than showing part of one.
        if (result.ExitCode != 0 || result.HadErrors || !listing.IsComplete
            || folder != "/" && !listing.Nodes.Any(node => node.Path.Length == 0 && node.IsDirectory))
        {
            _log.Debug("restic ls {Snap} {Folder} exited {Code}: {Err}", snapshot.SnapshotId[..8], folder, result.ExitCode, result.Output);
            // A folder that isn't there ends without an error and names nothing.
            if (result.ExitCode != 0 || result.HadErrors || !listing.IsComplete) onUnreadable?.Invoke();
            return null;
        }
        var children = listing.Nodes.Where(node => node.Path.Length > 0 && !node.Path.Contains('/'))
            .Select(node => new RevisionDirEntry(node.Path, node.IsDirectory, node.SizeBytes, node.ModifiedUtc)).ToList();
        children.Sort((a, b) => string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase));
        return children;
    }

    /// <summary>Raised with the snapshot ID each time a whole tree is read
    /// from the repository (not from memory), so E65 can prove a mount reads
    /// only the trees it was asked for (U162).</summary>
    internal event Action<string>? TreeListingStarted;

    public async Task<IReadOnlyList<RevisionTreeNode>?> ListSnapshotTreeAsync(
        Backup backup, string sourcePath, Destination destination, string storageName,
        int revision, CancellationToken ct, string? expectedSnapshotId = null, IProgress<int>? progress = null,
        Action<IReadOnlyList<RevisionTreeNode>>? onNodes = null)
    {
        // Entries heard as they come are read shared out, the faster way.
        if (onNodes is not null) progress ??= new InlineCount(_ => { });
        var snapshot = await ResolveSnapshotIdAsync(
            backup, sourcePath, destination, storageName, revision, ct, expectedSnapshotId).ConfigureAwait(false);
        var snapshotId = snapshot.SnapshotId;
        var identity = new SnapshotIdentity(snapshot.RepoId, snapshot.PlanId,
            snapshot.Repository.Uri, snapshotId);
        lock (_snapshotTreeGate)
            if (_snapshotTrees.TryGetValue(identity, out var cached)) { onNodes?.Invoke(cached); return cached; }
        // The background service lists it with its own, already filled cache
        // (U405); without a service, or when it can't, the window lists it.
        if (ServiceListing.Route is { } route)
        {
            var asked = Stopwatch.StartNew();
            try
            {
                if (await route(new ServiceListing.Request(backup.Id, sourcePath, destination.Id, storageName, snapshotId), progress, onNodes, ct)
                        .ConfigureAwait(false) is { } listedByService)
                {
                    _log.Information("Listed snapshot {Snap}: {Count} entries in {Ms} ms by the background service", snapshotId[..8], listedByService.Count, asked.ElapsedMilliseconds);
                    return Remember(listedByService.ToArray());
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                _log.Information(ex, "The background service did not list snapshot {Snap}; listing it here", snapshotId[..8]);
            }
        }
        TreeListingStarted?.Invoke(snapshotId);
        await new CloudDestinationPreflight(_secrets).CheckAsync(destination, ct).ConfigureAwait(false);
        // The listing reads without a repository lock: keep cleanup out (U159).
        using var reading = await SnapshotReaders.HoldAsync(destination, storageName, SnapshotReaders.Kind.Restore, null, ct).ConfigureAwait(false);

        var srcPrefix = SourcePathToSnapshotPrefix(snapshot.SourcePath);
        var rootBound = "/" + srcPrefix;
        // restic ls --json: the snapshot's line, then one line per file or
        // folder, read as they arrive (UTF-8, for accented names). A listing
        // reads only: no lock file to write and delete.
        ProcessStartInfo StartInfo(IEnumerable<string> paths, bool recursive)
        {
            var arguments = new List<string> { "ls", "--json", "--no-lock" };
            if (recursive) arguments.Add("--recursive");
            return ResticRunner.StartInfo(new ResticCommand(snapshot.Restic, snapshot.Repository, arguments, ["--", snapshotId, .. paths]));
        }

        // restic walks a tree one folder at a time in one thread: a 632,000
        // entry snapshot took 27-36 s in one process (U158). For a mount,
        // the whole listing starts at once and, beside it, a shared-out one:
        // the source's top level is listed (one short call), then its folders
        // are shared between several processes, each walking its share with
        // --recursive (measured: 9 s instead of 27 s; sharing out the second
        // level instead was slower, a process given many folders walks them
        // more slowly than one given a few). A small snapshot's whole
        // listing ends first and is used; otherwise it is stopped once the
        // shared-out listing is ready to fan out. Every part is validated
        // like a single listing; any incomplete part fails the tree.
        var listingClock = Stopwatch.StartNew();
        // Files listed so far (U166). The whole listing and the shared-out one
        // read the same files while both run: the further of the two counts.
        var counts = new System.Collections.Concurrent.ConcurrentDictionary<SnapshotTreeListing, int>();
        SnapshotTreeListing? wholeListing = null;
        void Report()
        {
            var whole = wholeListing is { } w && counts.TryGetValue(w, out var n) ? n : 0;
            progress?.Report(Math.Max(whole, counts.Where(kv => !ReferenceEquals(kv.Key, wholeListing)).Sum(kv => kv.Value)));
        }
        async Task<IReadOnlyList<RevisionTreeNode>?> Ls(IReadOnlyList<string> paths, bool recursive, CancellationToken token)
        {
            SnapshotTreeListing? listing = null;
            var partProgress = progress is null ? null : new InlineCount(count => { counts[listing!] = count; Report(); });
            listing = new SnapshotTreeListing(rootBound, snapshotId, partProgress, onNodes);
            if (recursive && paths.Count == 1 && paths[0] == rootBound) wholeListing = listing;
            try
            {
                // restic emits one JSON object per line: the first line is
                // the snapshot summary (struct_type=snapshot); every
                // subsequent line is a node (struct_type=node).
                var result = await StreamingRestoreProcess.RunAsync(StartInfo(paths, recursive), listing.Accept, token,
                    operationName: "snapshot listing", includeStandardOutput: false, maximumLine: StreamingRestoreProcess.SnapshotListingLineCharacters).ConfigureAwait(false);
                listing.Flush();
                if (result.Cancelled) throw new OperationCanceledException(token);
                if (result.ExitCode != 0 || result.HadErrors || !listing.IsComplete)
                {
                    // An incomplete listing must never become a complete directory
                    // cache: missing files would otherwise disappear from Explorer.
                    _log.Warning("restic ls --json {Snap} exited {Code}: {Err}",
                        snapshotId, result.ExitCode, result.Output);
                    return null;
                }
                counts[listing] = listing.Files;
                return listing.Nodes;
            }
            catch (OperationCanceledException) { counts.TryRemove(listing, out _); throw; }
        }
        string Absolute(string relative) => rootBound == "/" ? "/" + relative : rootBound + "/" + relative;

        var fanOut = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task<IReadOnlyList<RevisionTreeNode>?> SharedOut(CancellationToken token)
        {
            var all = new List<RevisionTreeNode>();
            var seenDirectories = new HashSet<string>(StringComparer.Ordinal);
            void Add(IEnumerable<RevisionTreeNode> part)
            {
                foreach (var node in part)
                    if (!node.IsDirectory || seenDirectories.Add(node.Path)) all.Add(node);
            }
            using var running = new SemaphoreSlim(ListingProcesses);
            async Task<IReadOnlyList<RevisionTreeNode>?[]> Shared(IReadOnlyList<string> folders, bool recursive) =>
                await Task.WhenAll(ShareOut(folders, ListingProcesses).Select(async group =>
                {
                    await running.WaitAsync(token).ConfigureAwait(false);
                    try { return await Ls(group, recursive, token).ConfigureAwait(false); }
                    finally { running.Release(); }
                })).ConfigureAwait(false);
            try
            {
                var level1 = await Ls(new[] { rootBound }, recursive: false, token).ConfigureAwait(false);
                if (level1 is null) return null;
                Add(level1);
                var top = level1.Where(n => n.IsDirectory && n.Path.Length > 0).Select(n => Absolute(n.Path)).ToArray();
                if (top.Length == 0) return all;
                fanOut.TrySetResult();
                _log.Information("Snapshot {Snap}: top level listed in {Ms} ms; {Count} folders shared out", snapshotId[..8], listingClock.ElapsedMilliseconds, top.Length);
                var parts = await Shared(top, recursive: true).ConfigureAwait(false);
                if (parts.Any(p => p is null)) return null;
                foreach (var part in parts) Add(part!);
                return all;
            }
            finally { fanOut.TrySetResult(); }
        }

        IReadOnlyList<RevisionTreeNode>? listed;
        if (progress is null)
            listed = await Ls(new[] { rootBound }, recursive: true, ct).ConfigureAwait(false);
        else
        {
            using var wholeStop = CancellationTokenSource.CreateLinkedTokenSource(ct);
            using var sharedStop = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var whole = Ls(new[] { rootBound }, recursive: true, wholeStop.Token);
            var shared = SharedOut(sharedStop.Token);
            await Task.WhenAny(whole, fanOut.Task).ConfigureAwait(false);
            if (whole.IsCompletedSuccessfully && whole.Result is not null)
            {
                sharedStop.Cancel();
                try { await shared.ConfigureAwait(false); } catch (Exception) { /* stopped: the whole listing answered */ }
                listed = whole.Result;
            }
            else
            {
                wholeStop.Cancel();
                try { await whole.ConfigureAwait(false); } catch (Exception) when (!ct.IsCancellationRequested) { /* stopped or failed: the shared-out listing answers */ }
                listed = await shared.ConfigureAwait(false);
            }
        }
        if (listed is null) return null;
        _log.Information("Listed snapshot {Snap}: {Count} entries in {Ms} ms ({How})", snapshotId[..8], listed.Count, listingClock.ElapsedMilliseconds,
            progress is null ? "one listing" : fanOut.Task.IsCompleted ? "shared out" : "one listing");
        return Remember(listed.ToArray());

        RevisionTreeNode[] Remember(RevisionTreeNode[] nodes)
        {
            if (nodes.Length <= 65536)
            {
                lock (_snapshotTreeGate)
                {
                    if (!_snapshotTrees.ContainsKey(identity))
                    {
                        if (_snapshotTrees.Count >= 8 || _cachedTreeNodeCount + nodes.Length > 65536)
                        { _snapshotTrees.Clear(); _cachedTreeNodeCount = 0; }
                        _snapshotTrees.Add(identity, Array.AsReadOnly(nodes));
                        _cachedTreeNodeCount += nodes.Length;
                    }
                }
            }
            return nodes;
        }
    }

    public async Task<bool> RestoreSnapshotSubtreeAsync(
        Backup backup, string sourcePath, Destination destination, string storageName,
        int revision, string targetDir, CancellationToken ct, string? expectedSnapshotId = null)
    {
        // Keep consumer-cloud mounts lazy; browsing a second small file must
        // not begin downloading a whole cloud snapshot as a side effect.
        if (destination.NeedsOAuth) return false;
        // Use the same staging, process ownership and terminal-result checks as
        // an ordinary restore. Cancellation must stop the owned engine before
        // the mount's repository lease can end. The provider publishes this
        // private cache only after every requested file has been recovered.
        var result = await RestoreFilesAsync(backup, sourcePath, destination, storageName,
            revision, new[] { "" }, targetDir, onProgress: null, ct,
            expectedSnapshotId: expectedSnapshotId).ConfigureAwait(false);
        if (result.Status == RestoreTerminalStatus.Cancelled)
            throw new OperationCanceledException(ct);
        return result.Status == RestoreTerminalStatus.Success;
    }

    /// <summary>How many restic processes share out a snapshot's tree (U158).
    /// Each loads the repository index once (285 MB for a 632,000-entry
    /// fixture), so they are limited to one per free core and per 2 GB of
    /// memory, at most 12; listing is otherwise one thread per process.</summary>
    internal static int ListingProcesses => (int)Math.Clamp(Math.Min(Environment.ProcessorCount - 2,
        GC.GetGCMemoryInfo().TotalAvailableMemoryBytes / (2L << 30)), 2, 12);

    /// <summary>Shares the folders out in turn (so neighbours, often alike in
    /// size, go to different listings) between <paramref name="processes"/>
    /// listings, or more when one command line would pass about 16,000
    /// characters (Windows allows 32,767). The caller runs at most
    /// <paramref name="processes"/> at once.</summary>
    internal static List<List<string>> ShareOut(IReadOnlyList<string> folders, int processes)
    {
        if (folders.Count == 0) return new();
        var characters = folders.Sum(f => (long)f.Length + 3);
        var count = (int)Math.Min(folders.Count, Math.Max(processes, (characters + 15_999) / 16_000));
        var groups = Enumerable.Range(0, count).Select(_ => new List<string>()).ToList();
        for (var i = 0; i < folders.Count; i++) groups[i % count].Add(folders[i]);
        return groups;
    }

    /// <summary>Reports on the calling thread.</summary>
    private sealed class InlineCount(Action<int> report) : IProgress<int>
    {
        public void Report(int value) => report(value);
    }

    /// <summary>One line from <c>restic ls --json</c>. restic emits one
    /// JSON object per line: the FIRST line is the snapshot summary
    /// (<c>struct_type=snapshot</c>) which we skip, every line after
    /// is a node (<c>struct_type=node</c>). The fields here are the
    /// subset we need — restic emits more (uid, gid, mode,
    /// permissions, atime, ctime) but they don't apply to a
    /// read-only WinFSP volume that presents an everyone-read SD.
    /// Lower-case field names match restic's JSON shape verbatim.</summary>
    internal sealed class SnapshotTreeListing(string rootBound, string snapshotId, IProgress<int>? progress = null,
        Action<IReadOnlyList<RevisionTreeNode>>? onNodes = null, bool links = false)
    {
        private readonly List<RevisionTreeNode> _nodes = new(2048);
        /// <summary>Entries read since <c>onNodes</c> last heard (U405).</summary>
        private int _heard;
        private bool _sawSnapshot;
        private bool _invalid;
        private int _files;
        internal bool IsComplete => _sawSnapshot && !_invalid;
        internal IReadOnlyList<RevisionTreeNode> Nodes => _nodes;
        /// <summary>Files (not folders) listed so far: what <c>progress</c>
        /// hears, comparable with the snapshot summary's file count (U166).</summary>
        internal int Files { get { lock (_nodes) return _files; } }

        internal void Accept(string line)
        {
            // Both output streams can call this concurrently. Publish nothing
            // until the complete process result and the header are validated.
            lock (_nodes)
            {
                line = line.TrimStart();
                if (!line.StartsWith('{')) return;
                ResticLsLine? parsed;
                try { parsed = System.Text.Json.JsonSerializer.Deserialize<ResticLsLine>(line); }
                catch (System.Text.Json.JsonException) { _invalid = true; return; }
                if (parsed?.struct_type == "snapshot")
                {
                    if (_sawSnapshot || parsed.id != snapshotId) _invalid = true;
                    _sawSnapshot = true;
                    return;
                }
                if (parsed?.struct_type != "node") return;
                var path = parsed.path ?? "";
                if (!_sawSnapshot || !path.StartsWith('/') || string.IsNullOrEmpty(parsed.type) || parsed.size < 0)
                { _invalid = true; return; }
                // Snapshot paths are case-sensitive even when browsed from
                // Windows. Never include a similarly named sibling tree.
                string relative;
                if (path == rootBound) relative = "";
                // The list of what the backup could not read, at the top of
                // the snapshot (U421): not one of the source's files.
                else if (path == NotReadFilePath) return;
                else if (rootBound == "/") relative = path[1..];
                else if (path.StartsWith(rootBound + "/", StringComparison.Ordinal)) relative = path[(rootBound.Length + 1)..];
                else return;
                if (HasDotSegment(relative)) { _invalid = true; return; }
                // Links are left out: creating one to another computer
                // (\\server\share) makes Windows connect there and sign in as
                // whoever restores, Windows itself for a background test
                // restore (U152). restic's listing doesn't say where a link
                // leads, so none is offered for a test restore, the mounted
                // drive or a single-file restore. Restoring its folder still
                // brings it back.
                if (parsed.type == "symlink" && !links) return;
                var directory = parsed.type == "dir";
                // A source that is not a folder has no file under it to offer.
                if (relative.Length == 0 && !directory) return;
                var modified = ParseFileTime(parsed.mtime);
                // restic on Windows saves a file named "nul" as Windows' null
                // device, without its contents (U368): kept, marked, so a
                // restore check can say so.
                var special = directory || parsed.type == "file" ? null : parsed.type;
                _nodes.Add(new(relative, directory, directory || special is not null ? 0 : parsed.size, modified, special));
                if (!directory) _files++;
                if (progress is not null && _nodes.Count % 5000 == 0) progress.Report(_files);
                if (onNodes is not null && _nodes.Count - _heard >= 2000) Tell();
            }
        }

        /// <summary>Tells <c>onNodes</c> what was read since it last heard.</summary>
        internal void Flush() { lock (_nodes) if (onNodes is not null && _nodes.Count > _heard) Tell(); }

        private void Tell()
        {
            var batch = _nodes.GetRange(_heard, _nodes.Count - _heard);
            _heard = _nodes.Count;
            try { onNodes!(batch); } catch (Exception) { /* a listener never stops the listing */ }
        }
    }

    /// <summary>
    /// A file's date as restic lists it, to the 100 ns the file system shows.
    /// restic gives nanoseconds; parsing rounds the extra digits, while the
    /// date read from the disk drops them, so on Linux and macOS (whose dates
    /// keep nanoseconds) about half the unchanged files looked changed and were
    /// never compared with their originals. Windows dates stop at 100 ns.
    /// </summary>
    internal static DateTime ParseFileTime(string? value)
    {
        if (string.IsNullOrEmpty(value)) return DateTime.MinValue;
        var dot = value.IndexOf('.');
        if (dot >= 0)
        {
            var end = dot + 1;
            while (end < value.Length && char.IsAsciiDigit(value[end])) end++;
            if (end - dot - 1 > 7) value = value[..(dot + 8)] + value[end..];
        }
        return DateTime.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var parsed)
            ? DateTime.SpecifyKind(parsed, DateTimeKind.Utc) : DateTime.MinValue;
    }

    private sealed class ResticLsLine
    {
        public string? id { get; set; }
        public string? struct_type { get; set; }
        public string? name { get; set; }
        public string? type { get; set; }
        public string? path { get; set; }
        public long size { get; set; }
        public string? mtime { get; set; }
    }

    /// <summary>Raised with the file's snapshot path each time a file is read
    /// from the repository for the mounted drive, so tests can prove that
    /// readers share one download (U167).</summary>
    internal event Action<string>? FileDumpStarted;

    /// <summary>Raised as each restore starts restic, with its command line
    /// and the include file's lines (null for the whole source), so tests can
    /// prove what restic was asked (U175).</summary>
    internal event Action<IReadOnlyList<string>, IReadOnlyList<string>?>? RestoreStarted;

    /// <summary><c>restic dump</c> of one file: its bytes reach
    /// <paramref name="output"/> as restic reads them, the first ones as soon
    /// as restic has found the file, with nothing written elsewhere (U167).
    /// The path is literal (no pattern), so brackets need no escaping.</summary>
    public async Task<bool> DumpSnapshotFileAsync(
        Backup backup, string sourcePath, Destination destination, string storageName,
        int revision, string fileRelativePath, Stream output, CancellationToken ct, string? expectedSnapshotId = null)
    {
        var relative = NormalizeRestoreRelativePath(fileRelativePath);
        if (relative.Length == 0) throw new InvalidOperationException("No file named.");
        WebDav.MountTrace.Note("finding the snapshot");
        var snapshot = await ResolveSnapshotIdAsync(
            backup, sourcePath, destination, storageName, revision, ct, expectedSnapshotId).ConfigureAwait(false);
        WebDav.MountTrace.Note("checking the destination");
        await new CloudDestinationPreflight(_secrets).CheckAsync(destination, ct).ConfigureAwait(false);
        // Reads without a repository lock: keep cleanup out meanwhile (U159).
        WebDav.MountTrace.Note("holding the destination against cleanup");
        using var reading = await SnapshotReaders.HoldAsync(destination, storageName, SnapshotReaders.Kind.Restore,
            waiting => WebDav.MountTrace.Note("holding the destination against cleanup: " + waiting), ct).ConfigureAwait(false);
        WebDav.MountTrace.Note("restic dump running");
        var srcPrefix = SourcePathToSnapshotPrefix(snapshot.SourcePath);
        var path = "/" + (srcPrefix.Length > 0 ? srcPrefix + "/" : "") + relative;
        FileDumpStarted?.Invoke(path);
        // The backup's download limit is among the repository's options.
        var result = await StreamingRestoreProcess.RunToStreamAsync(ResticRunner.StartInfo(new ResticCommand(snapshot.Restic, snapshot.Repository,
            ["dump", "--no-lock"], ["--", snapshot.SnapshotId, path])), output, ct, "file download").ConfigureAwait(false);
        if (result.Cancelled) throw new OperationCanceledException(ct);
        if (result.ExitCode != 0)
        {
            _log.Warning("restic dump {Snap} exited {Code}: {Err}", snapshot.SnapshotId[..8], result.ExitCode, result.Output);
            throw new IOException("The backup engine could not read this file from the destination. Open Activity & logs for details.");
        }
        return true;
    }

    /// <summary>Raised as a revision's list of what its backup could not
    /// read is read (U421), so tests can count the reads.</summary>
    internal event Action<string>? NotReadListRead;

    /// <summary>What a revision's backup could not read, from
    /// <see cref="NotReadFileName"/> at the top of the revision (U421), as
    /// paths in the source (<see cref="NotReadInSource"/>). Read without a
    /// lock, like any file of the revision.</summary>
    internal async Task<IReadOnlyList<string>> ReadNotReadItemsAsync(Backup backup, string sourcePath, Destination destination,
        string storageName, string snapshotId, CancellationToken ct)
    {
        var (restic, _, repository) = await PrepareDirectAsync(backup, destination, storageName,
            checkConnection: true, create: false, ct, null).ConfigureAwait(false);
        using var reading = await SnapshotReaders.HoldAsync(destination, storageName, SnapshotReaders.Kind.Restore, null, ct).ConfigureAwait(false);
        NotReadListRead?.Invoke(snapshotId);
        using var output = new MemoryStream();
        var result = await StreamingRestoreProcess.RunToStreamAsync(ResticRunner.StartInfo(new ResticCommand(restic, repository,
            ["dump", "--no-lock"], ["--", snapshotId, NotReadFilePath])), output, ct, "list of what a backup could not read").ConfigureAwait(false);
        if (result.Cancelled) throw new OperationCanceledException(ct);
        if (result.ExitCode != 0)
        {
            _log.Warning("restic dump {Snap} {File} exited {Code}: {Err}", snapshotId[..Math.Min(8, snapshotId.Length)], NotReadFilePath, result.ExitCode, result.Output);
            throw new IOException("The backup engine could not read which files this revision lacks. Open Activity & logs for details.");
        }
        return NotReadInSource(sourcePath, ParseNotReadFile(System.Text.Encoding.UTF8.GetString(output.GetBuffer(), 0, (int)output.Length)));
    }

    public async Task<RestoreOpResult> RestoreFilesAsync(
        Backup backup, string sourcePath, Destination destination, string storageName,
        int revision, IReadOnlyList<string> includePatterns, string targetPath,
        Action<RestoreProgressUpdate>? onProgress, CancellationToken ct,
        IReadOnlyList<string>? expectedLeaves = null, string? expectedSnapshotId = null, bool overwrite = true, bool preserveStructure = true,
        RestoreControl? control = null, Action<string?>? onStaging = null, bool folderPermissions = false)
    {
        if (includePatterns.Count == 0)
            return new RestoreOpResult(0, 0, 0, 0, RestoreTerminalStatus.Success, null);
        // Files of a Mac or Linux backup whose name Windows can't have, chosen
        // one by one ("Meeting 10:30.txt"): said, and the others restored, as
        // for a whole folder. One stopped the whole restore (U463).
        if (includePatterns.Any(NameNotAllowedHere))
        {
            var impossible = includePatterns.Where(NameNotAllowedHere).Select(path => SnapshotPaths.Slashes(path).TrimStart('/'))
                .Distinct(StringComparer.Ordinal).ToList();
            if (impossible.FirstOrDefault(path => HasDotSegment(path)) is { } unsafePath) throw new InvalidOperationException($"Unsafe snapshot path: {unsafePath}");
            var reasons = impossible.ToDictionary(path => path, _ => NameNotHere, StringComparer.Ordinal);
            var rest = includePatterns.Where(path => !NameNotAllowedHere(path)).ToList();
            if (rest.Count == 0)
                return new RestoreOpResult(impossible.Count, 0, 0, 0, RestoreTerminalStatus.Error, NotRestoredMessage(0, impossible, reasons)) { NotWritten = reasons };
            var others = await RestoreFilesAsync(backup, sourcePath, destination, storageName, revision, rest, targetPath, onProgress, ct,
                expectedLeaves?.Where(path => !NameNotAllowedHere(path)).ToList(), expectedSnapshotId, overwrite, preserveStructure, control, onStaging, folderPermissions).ConfigureAwait(false);
            if (others.Status == RestoreTerminalStatus.Cancelled) return others;
            foreach (var (path, why) in others.NotWritten) reasons.TryAdd(path, why);
            // One text for everything that did not come back.
            var lost = (others.NotRestored ?? []).Concat(reasons.Keys).Distinct(StringComparer.Ordinal).ToList();
            var alone = others.Status == RestoreTerminalStatus.Success || others.NotWritten.Count > 0;
            return others with
            {
                TotalFiles = others.TotalFiles + impossible.Count,
                Status = others.Status == RestoreTerminalStatus.Error ? RestoreTerminalStatus.Error : RestoreTerminalStatus.Warning,
                ErrorMessage = (alone ? "" : others.ErrorMessage + " ") + NotRestoredMessage(others.FilesRestored, lost, reasons),
                NotWritten = reasons,
            };
        }
        ValidateRestoreTarget(targetPath);
        await new CloudDestinationPreflight(_secrets).CheckAsync(destination, ct).ConfigureAwait(false);
        // What this restore reads stays in place until it ends (U159).
        using var reading = await SnapshotReaders.HoldAsync(destination, storageName, SnapshotReaders.Kind.Restore, null, ct).ConfigureAwait(false);
        var snapshot = await ResolveSnapshotIdAsync(
            backup, sourcePath, destination, storageName, revision, ct, expectedSnapshotId).ConfigureAwait(false);
        Directory.CreateDirectory(targetPath);
        var srcPrefix = SourcePathToSnapshotPrefix(snapshot.SourcePath);
        var includes = includePatterns.Select(NormalizeRestoreRelativePath).ToArray();
        var chosen = Chooser(includes);
        var exact = expectedLeaves?.Select(NormalizeRestoreRelativePath)
            .ToHashSet(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

        // Never restore wildcard overmatches into an occupied destination or
        // infer success from a file that existed before this operation. Stage
        // on the target volume, then move only requested output into place.
        // One restic restore of the source folder does it, the selection in an
        // include file (a test restore's batch names up to 1,024 files), its
        // progress read as it arrives. A paused transfer resumes into the same
        // staged bytes once restic has stopped.
        // Under C:\ for an ordinary account, in the folder the files go back to.
        var working = preserveStructure ? RestoreAccess.WorkingFolder(targetPath, includes) : targetPath;
        var staging = Path.Combine(working, RestoreStaging.Prefix + Guid.NewGuid().ToString("N"));
        using var noted = new RestoreStaging(staging);
        string OutputRelative(string path) => RelativeLiteral(staging, path);
        Directory.CreateDirectory(staging);
        // The whole source needs no selection. Restic looks up each path
        // named (patch 0011), so a choice of a hundred thousand files is
        // asked as it is and nothing else is downloaded (U405).
        IReadOnlyList<string> asked = includes.Any(path => path.TrimEnd('/').Length == 0) ? [""] : includes;
        var includeFile = asked is [""] ? null
            : Path.Combine(Path.GetTempPath(), $"backspace-restore-include-{Guid.NewGuid():N}.txt");
        var publication = control?.Output ?? new RestoreOutputTransaction();
        var status = RestoreTerminalStatus.Error;
        string? error = null;
        int restored = 0;
        long restoredBytes = 0;
        var total = expectedLeaves?.Select(NormalizeRestoreRelativePath).Distinct(StringComparer.Ordinal).Count() ?? 0;
        long totalBytes = 0;
        string captured = "";
        IReadOnlyList<string>? notRestored = null;
        IReadOnlyDictionary<string, string> notWritten = new Dictionary<string, string>();
        var putBack = new HashSet<string>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        // The progress card names the staging folder while output arrives
        // there (U154). A UI callback never interferes with the restore.
        var stagingReported = false;
        void ReportStaging(string? path)
        {
            if (path is not null && (stagingReported || !Directory.Exists(path))) return;
            if (path is null && !stagingReported) return;
            stagingReported = path is not null;
            try { onStaging?.Invoke(path); }
            catch (Exception ex) { _log.Debug(ex, "Restore staging observer failed"); }
        }
        try
        {
            ReportStaging(staging);
            var includeLines = includeFile is null ? null : asked.Select(ResticIncludeLine).ToArray();
            if (includeFile is not null)
                await WritePrivateLinesAsync(includeFile, includeLines!, ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            var start = BuildStreamingRestoreStartInfo(snapshot.Restic, snapshot.Repository,
                snapshot.SnapshotId + ":/" + srcPrefix, staging, includeFile, folderPermissions);
            try { RestoreStarted?.Invoke(start.ArgumentList.ToArray(), includeLines); } catch (Exception ex) { _log.Debug(ex, "Restore observer failed"); }
            // The runner only returns/throws after the child has exited.
            // The caller's repository lease and the staging folder therefore
            // remain owned during cancellation, including a failed kill.
            StreamingRestoreProcess.Result result;
            RestoreErrors said;
            var countedDirectories = 0;
            var countedAt = long.MinValue / 2;
            var countEvery = 5000L;
            while (true)
            {
                if (control is not null) await control.WaitWhilePausedAsync(ct).ConfigureAwait(false);
                using var transfer = control?.TransferCancellation(ct);
                var heard = said = new RestoreErrors(Path.GetFileName(staging));
                try
                {
                    result = await StreamingRestoreProcess.RunAsync(start, line =>
                    {
                        heard.Accept(line);
                        if (!TryParseRestoreProgress(line, out var update)) return;
                        if (exact is not null)
                        {
                            // Walking the staging tree on every progress line
                            // costs a full scan per second on a large restore:
                            // count again at most every 5 s (review, 30 November 2026).
                            if (Environment.TickCount64 - countedAt >= countEvery)
                            {
                                var counting = Environment.TickCount64;
                                countedDirectories = Directory.Exists(staging) ? CountRestoreDirectories(staging) : 0;
                                countedAt = Environment.TickCount64;
                                // Hundreds of thousands of folders: counted less often, not half the time.
                                countEvery = Math.Max(5000, 20 * (countedAt - counting));
                            }
                            var directories = countedDirectories;
                            update = update with { TotalFiles = exact.Count,
                                FilesRestored = Math.Clamp(update.FilesRestored - directories, 0, exact.Count) };
                        }
                        onProgress?.Invoke(update);
                    }, transfer?.Token ?? ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested && control?.State is RestoreControlState.Pausing or RestoreControlState.Paused)
                {
                    await control.WaitWhilePausedAsync(ct).ConfigureAwait(false);
                    continue;
                }
                ct.ThrowIfCancellationRequested();
                if (control?.State is RestoreControlState.Pausing or RestoreControlState.Paused)
                {
                    // The runner has acknowledged child exit. Keep staged
                    // bytes and the immutable snapshot while paused.
                    await control.WaitWhilePausedAsync(ct).ConfigureAwait(false);
                    continue;
                }
                break;
            }
            captured = result.Output;
            var succeeded = !result.Cancelled && result.ExitCode == 0 && !result.HadErrors;
            if (!result.Cancelled && !succeeded)
                _log.Warning("Restore process failed with exit code {ExitCode}. Last engine diagnostics: {Details}",
                    result.ExitCode, result.Output);
            status = ct.IsCancellationRequested || result.Cancelled ? RestoreTerminalStatus.Cancelled
                : succeeded ? RestoreTerminalStatus.Success : RestoreTerminalStatus.Error;
            error = status switch
            {
                RestoreTerminalStatus.Success => null,
                RestoreTerminalStatus.Cancelled => "Restore cancelled.",
                _ => "The backup engine could not finish this restore. Open Activity & logs for details.",
            };

            ParseResticRestoreSummary(captured, out var completedFiles, out var completedBytes,
                out var reportedTotal, out totalBytes, out var errors);
            totalBytes = Math.Max(0, totalBytes);
            if (exact is null && reportedTotal >= 0) total = (int)Math.Min(int.MaxValue, reportedTotal);

            // Files whose name holds a colon, which Windows took for a hidden
            // stream of another file: out of the way before anything is counted.
            var streams = result.Cancelled || !snapshot.SourcePath.StartsWith('/') ? []
                : await TakeOutStreamNamesAsync(snapshot.Restic, snapshot.Repository, snapshot.SnapshotId, srcPrefix, staging, ct).ConfigureAwait(false);

            // A success summary never overrides a backend error or cancellation.
            // Metadata warnings remain warnings even when all content recovered.
            var leaves = Directory.Exists(staging) ? EnumerateRestoreLeaves(staging).ToArray() : Array.Empty<string>();
            // Restic summary "files" includes directories and its byte total
            // deduplicates hardlinks, so neither equals our leaf-file counts.
            // A partial recovery after ERROR requires explicit completion for
            // every produced leaf, with no error for that leaf, plus a final
            // summary. An incomplete/preallocated file never replaces originals.
            var completedLeaves = ParseCompletedRestoreLeaves(captured);
            var stagedDirectories = Directory.Exists(staging) ? CountRestoreDirectories(staging) : 0;
            // Its counts include a file it could not write (disk full, held by
            // another program), which stays there incomplete: one an error names
            // is never put in place (U463).
            var incomplete = leaves.Where(path => said.IsDamaged(OutputRelative(path))).ToArray();
            var allOutputConfirmed = completedFiles == leaves.Length + stagedDirectories + streams.Count &&
                completedBytes >= 0 && completedBytes == totalBytes && incomplete.Length == 0;
            if (status == RestoreTerminalStatus.Error && reportedTotal >= 0 && leaves.Length > 0 &&
                (allOutputConfirmed || leaves.All(path => completedLeaves.Contains(SnapshotPaths.Slashes(Path.GetRelativePath(staging, path))))))
                status = RestoreTerminalStatus.Warning;
            // Only links that could not be made: say which, and why, instead
            // of "could not finish" (owner's server, 16 December 2026: the
            // junctions My Music, My Pictures and My Videos in Documents).
            var partly = false;
            if (status == RestoreTerminalStatus.Warning && LinksNotMade(captured) is { Count: > 0 } links)
                (error, notWritten) = (LinksNotMadeMessage(links), said.NotWritten);
            // Everything else is whole, and each item that is not is named
            // (a name Windows can't have, a pipe): said below, by name.
            else if (status == RestoreTerminalStatus.Warning && result.ExitCode == 1 && said.AllNamed(result.ErrorCount) && said.Damaged.Count > 0)
                (partly, notWritten) = (true, said.NotWritten);
            // More came than there is here: names differing only in upper and
            // lower case (from Linux, a Mac or a case-sensitive Windows folder)
            // are one file in this folder, a mix of both contents, and restic
            // says nothing of it (review, 28 December 2026, U463).
            // The folders above what was chosen are not in restic's count.
            var countedFolders = includeFile is null || !Directory.Exists(staging) ? stagedDirectories
                : EnumerateRestoreDirectories(staging).Count(folder => chosen(OutputRelative(folder)));
            var oneFile = status == RestoreTerminalStatus.Cancelled ? []
                : await SharedNamesAsync(snapshot.Restic, snapshot.Repository, snapshot.SnapshotId, srcPrefix, leaves.Select(OutputRelative).ToList(),
                    chosen, (long)reportedTotal - leaves.Length - countedFolders - streams.Count > said.Damaged.Count, ct).ConfigureAwait(false);
            // Every byte came down and the only errors are about folders that
            // are there (their date, attributes or permissions): the files are
            // whole, and are put in place (U432: a restore of 632 files, 2.4 GB,
            // was thrown away because the copy of C:\Users above them kept
            // C:\Users' permissions and restic could not set its date).
            var foldersOnly = false;
            if (status == RestoreTerminalStatus.Error && !result.Cancelled && reportedTotal >= 0
                && completedBytes >= 0 && completedBytes == totalBytes
                && FolderDetailErrors(captured, staging, result.ErrorCount) is { Count: > 0 } folders)
            {
                status = RestoreTerminalStatus.Warning;
                error = FolderDetailsMessage(folders);
                foldersOnly = true;
            }
            // Some files could not be restored (their stored data is damaged,
            // say): restic names each one and goes on. Its final summary means
            // that it finished all the others, so those are put in place
            // instead of nothing at all (U458).
            if (status == RestoreTerminalStatus.Error)
            {
                notRestored = includes;
                if (!result.Cancelled && result.ExitCode == 1 && reportedTotal >= 0 && said.AllNamed(result.ErrorCount))
                {
                    // Another name of an incomplete file (a hard link) is as
                    // incomplete, and restic says nothing of it (U463).
                    var alsoIncomplete = SameFilesAs(incomplete, leaves);
                    said.AddDamaged(alsoIncomplete.Select(OutputRelative), incomplete.Select(OutputRelative).ToList());
                    notWritten = said.NotWritten;
                    var whole = leaves.Except(incomplete).Except(alsoIncomplete).ToArray();
                    if (whole.Length > 0) { leaves = whole; partly = true; status = RestoreTerminalStatus.Warning; }
                    else if (notWritten.Count > 0)
                    {
                        error = NotRestoredMessage(0, said.Damaged, notWritten);
                        // Only the place restored to: the saved copies may well be whole.
                        if (said.Damaged.All(notWritten.ContainsKey)) notRestored = null;
                    }
                }
            }
            if (oneFile.Count > 0 && status is RestoreTerminalStatus.Success or RestoreTerminalStatus.Warning)
            {
                var shared = oneFile.ToHashSet(StringComparer.Ordinal);
                var fold = shared.Select(Folded).ToHashSet(StringComparer.Ordinal);
                leaves = leaves.Where(path => !fold.Contains(Folded(OutputRelative(path)))).ToArray();
                notWritten = notWritten.Where(item => !shared.Contains(item.Key))
                    .Concat(shared.Select(item => KeyValuePair.Create(item, OneFileHere))).ToDictionary(item => item.Key, item => item.Value, StringComparer.Ordinal);
                partly = true;
                status = RestoreTerminalStatus.Warning;
            }
            if (streams.Count > 0 && status != RestoreTerminalStatus.Cancelled)
            {
                notWritten = notWritten.Concat(streams.Where(item => !notWritten.ContainsKey(item)).Select(item => KeyValuePair.Create(item, NameNotHere)))
                    .ToDictionary(item => item.Key, item => item.Value, StringComparer.Ordinal);
                if (status is RestoreTerminalStatus.Success or RestoreTerminalStatus.Warning) (partly, status) = (true, RestoreTerminalStatus.Warning);
            }
            if (status is RestoreTerminalStatus.Success or RestoreTerminalStatus.Warning)
            {
                if (control is not null)
                {
                    do
                    {
                        await control.WaitWhilePausedAsync(ct).ConfigureAwait(false);
                        control.BeginPublishing();
                    } while (control.State is RestoreControlState.Pausing or RestoreControlState.Paused);
                }
                var output = leaves.Where(path =>
                {
                    var relative = OutputRelative(path);
                    return exact?.Contains(relative) ?? chosen(relative);
                }).ToArray();
                // What was asked for and is not there, or not whole.
                bool Staged(string relative) { var path = JoinLiteral(staging, relative.Replace('/', Path.DirectorySeparatorChar)); return File.Exists(path) || Directory.Exists(path) || new FileInfo(path).LinkTarget is not null; }
                var lacking = exact is not null && output.Length == exact.Count ? []
                    : (exact ?? (IEnumerable<string>)includes).Where(relative => relative.Length > 0 && !Staged(relative)).ToList();
                notRestored = said.Damaged.Where(relative => partly || !Staged(relative)).Where(relative => exact?.Contains(relative) ?? chosen(relative))
                    .Concat(lacking).Where(relative => !notWritten.ContainsKey(relative)).Distinct(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal).ToList();
                // Restic counts directories in its summary. The browser counts
                // files, so a confirmed whole-tree success must compare the
                // published leaves with the requested leaves, not directories.
                if (exact is null && (total == 0 || status == RestoreTerminalStatus.Success || foldersOnly))
                    total = output.Length;
                if (exact is null && partly) total = output.Length + notRestored.Count + notWritten.Count;
                var plainFolders = new HashSet<string>(StringComparer.Ordinal);
                var destinations = output.Select(path => SafeRestorePath(targetPath,
                    preserveStructure ? OutputRelative(path) : Path.GetFileName(path), plainFolders)).ToArray();
                var pathComparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
                if (destinations.Distinct(pathComparer).Count() != destinations.Length)
                    throw new IOException("Several selected files have the same name. Keep folder structure enabled or restore them separately. No files were replaced.");
                // A whole-folder restore must also preserve ordinary empty
                // directories. Exact leaf selections must not create extra
                // unselected folders. Only confirmed success publishes them.
                var directoryDestinations = exact is null && preserveStructure && (status == RestoreTerminalStatus.Success || foldersOnly || partly)
                    ? EnumerateRestoreDirectories(staging).Where(path =>
                    {
                        var relative = OutputRelative(path);
                        return chosen(relative);
                    }).Select(path => SafeRestorePath(targetPath, OutputRelative(path), plainFolders)).ToArray()
                    : Array.Empty<string>();
                foreach (var directory in directoryDestinations)
                {
                    ValidateRestoreTarget(directory);
                    if (File.Exists(directory)) throw new IOException($"A file already occupies the folder {directory}. Restore to another folder. No files were replaced.");
                }
                // Which of the items asked for something was put in place for:
                // only where what is there stays, to tell those left alone.
                var asItem = overwrite || includeFile is null ? null : new HashSet<string>(includes, pathComparer);
                void PutBack(string relative)
                {
                    for (var item = relative; asItem is not null && item.Length > 0; item = item.LastIndexOf('/') is > 0 and var at ? item[..at] : "")
                        if (asItem.TryGetValue(item, out var asked)) putBack.Add(asked);
                }
                foreach (var directory in directoryDestinations)
                {
                    ct.ThrowIfCancellationRequested();
                    if (asItem is not null && !Directory.Exists(directory)) PutBack(RelativeLiteral(targetPath, directory));
                    publication.CreateDirectory(directory);
                }
                var skipped = 0;
                // A link is restored as it was, wherever it is restored to, as
                // other backup programs do (owner, 17 December 2026, U407).
                for (var outputIndex = 0; outputIndex < output.Length; outputIndex++)
                {
                    ct.ThrowIfCancellationRequested();
                    var path = output[outputIndex];
                    var destinationPath = destinations[outputIndex];
                    if (!overwrite && (File.Exists(destinationPath) || Directory.Exists(destinationPath)))
                    {
                        skipped++;
                        continue;
                    }
                    var item = new FileInfo(path);
                    var length = (item.Attributes & (FileAttributes.ReparsePoint | FileAttributes.Directory)) == 0 ? item.Length : 0;
                    publication.Publish(path, destinationPath, working, overwrite, ct);
                    PutBack(OutputRelative(path));
                    restoredBytes += length;
                    restored++;
                }
                ct.ThrowIfCancellationRequested();
                if (partly && restored + skipped == 0)
                {
                    status = RestoreTerminalStatus.Error;
                    partly = false;
                    if (oneFile.Count + streams.Count > 0) error = NotRestoredMessage(0, notRestored.Concat(notWritten.Keys).ToList(), notWritten);
                }
                if (partly) error = NotRestoredMessage(restored, notRestored.Concat(notWritten.Keys).ToList(), notWritten);
                if (skipped > 0)
                {
                    status = RestoreTerminalStatus.Warning;
                    error = (partly ? error + " " : "") + $"Restored {restored} file(s). Left {skipped} existing item(s) unchanged because replacing existing files is turned off.";
                }
                if (status == RestoreTerminalStatus.Success && (errors > 0 || restored < total))
                {
                    status = restored == 0 ? RestoreTerminalStatus.Error : RestoreTerminalStatus.Warning;
                    error = $"Recovered {restored} of {total} requested files. {Math.Max(errors, total - restored)} item(s) could not be restored.";
                }
                var restoredEmptyFolder = exact is null && preserveStructure &&
                    (directoryDestinations.Length > 0 || (includes.Contains("") && Directory.Exists(staging)));
                // Asked for by name (--path) and not in the revision: it said
                // Success and named nothing (U463).
                if (exact is null && !partly && lacking.Count > 0 && restored + skipped + directoryDestinations.Length > 0)
                {
                    total += lacking.Count;
                    error = (error is null ? "" : error + " ") + NotRestoredMessage(restored, lacking,
                        status == RestoreTerminalStatus.Success ? lacking.ToDictionary(path => path, _ => NotInRevision, StringComparer.Ordinal) : null);
                    status = RestoreTerminalStatus.Warning;
                }
                if (status == RestoreTerminalStatus.Success && restored == 0 && !restoredEmptyFolder)
                {
                    status = RestoreTerminalStatus.Error;
                    error = "The backup engine completed without producing any requested files.";
                }
            }
        }
        catch (OperationCanceledException)
        {
            status = RestoreTerminalStatus.Cancelled;
            error = "Restore cancelled. Temporary downloads and this restore's output are being removed; replaced originals are being recovered.";
        }
        catch (Exception ex)
        {
            status = RestoreTerminalStatus.Error;
            error = ex.Message;
            // Not the saved copies: the place restored to.
            notRestored = null;
            control?.Failed();
        }
        finally
        {
            if (control is null)
            {
                try
                {
                    if (status is RestoreTerminalStatus.Cancelled or RestoreTerminalStatus.Error || ct.IsCancellationRequested)
                    {
                        await Task.Run(publication.Rollback).ConfigureAwait(false); restored = 0; restoredBytes = 0;
                        if (status != RestoreTerminalStatus.Error && (status == RestoreTerminalStatus.Cancelled || ct.IsCancellationRequested))
                        {
                            status = RestoreTerminalStatus.Cancelled;
                            error = "Restore cancelled. Its output was removed and existing originals were preserved.";
                        }
                    }
                    else await Task.Run(publication.Commit).ConfigureAwait(false);
                }
                catch (Exception ex) { status = RestoreTerminalStatus.Error; error = ex.Message; }
            }
            // restic has ended (the runner returns only then): its output and
            // the include file can go.
            if (includeFile is not null) try { File.Delete(includeFile); } catch { }
            try { await Task.Run(() => DeleteRestoreStaging(staging)).ConfigureAwait(false); }
            catch (Exception ex)
            {
                _log.Warning(ex, "Restore staging cleanup failed");
                // The files are already in place: they stay restored, and the
                // folder left behind is named (U432).
                if (status is RestoreTerminalStatus.Success or RestoreTerminalStatus.Warning && restored > 0)
                {
                    status = RestoreTerminalStatus.Warning;
                    error = (error is null ? $"Restored {restored} file(s). " : error + " ")
                        + $"A temporary folder could not be removed: {staging}. {ex.Message}";
                }
                else
                {
                    status = RestoreTerminalStatus.Error;
                    error = $"The transfer has stopped, but temporary files could not be removed at {staging}. {ex.Message}";
                }
            }
            ReportStaging(null);
        }
        // A bracket pattern can download extra siblings into staging. Once all
        // requested files are safely promoted, those discarded bytes must not
        // leave a successful selected-file restore showing a partial progress bar.
        if (status == RestoreTerminalStatus.Success) totalBytes = restoredBytes;
        onProgress?.Invoke(new RestoreProgressUpdate(total, restored, Math.Max(totalBytes, restoredBytes), restoredBytes,
            total == 0 ? 0 : (double)restored / total));
        return new RestoreOpResult(total, restored, Math.Max(totalBytes, restoredBytes), restoredBytes, status, error)
            { Diagnostics = status == RestoreTerminalStatus.Error ? captured[Math.Max(0, captured.Length - 16_000)..] : null,
              NotRestored = notRestored, NotWritten = notWritten, PutBack = putBack };
    }

    /// <summary>restic's restore of <paramref name="snapshot"/>
    /// (<c>&lt;id&gt;:/&lt;source prefix&gt;</c>) into <paramref name="target"/>,
    /// limited to the include file's patterns when there is one, its progress
    /// as JSON twice a second (drained as it arrives, never kept). The
    /// backup's download limit is among the repository's options.</summary>
    internal static ProcessStartInfo BuildStreamingRestoreStartInfo(string binary, ResticRepository repository,
        string snapshot, string target, string? includeFile, bool folderPermissions = false)
    {
        var arguments = new List<string> { "restore", "--json", "--target", target };
        if (includeFile is not null) arguments.AddRange(["--include-file", includeFile]);
        // A whole revision of a source that is the whole disk ("/"): not the
        // list of what its backup could not read, at the top (U421).
        else if (snapshot.EndsWith(":/", StringComparison.Ordinal)) arguments.AddRange(["--exclude", NotReadFilePath]);
        var start = ResticRunner.StartInfo(new ResticCommand(binary, repository, arguments, ["--", snapshot]) { ProgressFps = 2 });
        // Copies only read and deleted (a test restore) take the folder's
        // permissions, not the saved ones (U219): a saved descriptor granting
        // only SYSTEM or administrators left copies the user, Dropbox and
        // Backspace's cleanup could neither read nor delete. Keeping the saved
        // permissions keeps files' only: Backspace makes the folders in place
        // itself, and the temporary copy of C:\Users above the files, with
        // C:\Users' own, made restic fail and could not be removed (U432).
        // Always set, so a value in Backspace's own environment is not used.
        // Patch 0004 of Backspace's Windows restic reads this ("folders" since
        // backspace.21); elsewhere it has no effect.
        start.Environment[SkipSecurityDescriptorsVariable] = folderPermissions ? "1" : "folders";
        return start;
    }

    internal const string SkipSecurityDescriptorsVariable = "RESTIC_RESTORE_SKIP_SECURITY_DESCRIPTORS";

    internal static bool TryParseRestoreProgress(string line, out RestoreProgressUpdate progress)
    {
        progress = default!;
        try
        {
            using var json = System.Text.Json.JsonDocument.Parse(line);
            var root = json.RootElement;
            if (root.ValueKind != System.Text.Json.JsonValueKind.Object ||
                !root.TryGetProperty("message_type", out var type) ||
                type.ValueKind != System.Text.Json.JsonValueKind.String ||
                type.GetString() is not ("status" or "summary")) return false;
            long Read(string name) => root.TryGetProperty(name, out var p) &&
                p.ValueKind == System.Text.Json.JsonValueKind.Number && p.TryGetInt64(out var n) ? Math.Max(0, n) : 0;
            var total = Read("total_files");
            var restored = Read("files_restored") + Read("files_skipped");
            var bytes = Read("bytes_restored") + Read("bytes_skipped");
            var fraction = root.TryGetProperty("percent_done", out var done) &&
                done.ValueKind == System.Text.Json.JsonValueKind.Number && done.TryGetDouble(out var value) && double.IsFinite(value)
                ? value : total == 0 ? 0 : (double)restored / total;
            progress = new RestoreProgressUpdate((int)Math.Min(int.MaxValue, total), (int)Math.Min(int.MaxValue, restored),
                Read("total_bytes"), bytes, Math.Clamp(fraction, 0, 1),
                Read("bytes_downloaded"), Read("total_download_bytes"));
            return true;
        }
        catch (System.Text.Json.JsonException) { return false; }
    }

    /// <summary>The items of a restore's errors when every one is a link
    /// restic could not make ("symlink <target> <path>: ..."); otherwise
    /// empty. On Windows making a link takes administrator rights or
    /// Developer Mode, and a backed-up junction is restored as a link.</summary>
    internal static List<string> LinksNotMade(string output)
    {
        var links = new List<string>();
        foreach (var line in output.Split('\n'))
        {
            try
            {
                using var doc = System.Text.Json.JsonDocument.Parse(line);
                var root = doc.RootElement;
                if (root.ValueKind != System.Text.Json.JsonValueKind.Object || !root.TryGetProperty("message_type", out var type)
                    || type.GetString() != "error") continue;
                var message = root.TryGetProperty("error", out var error) && error.TryGetProperty("message", out var text) ? text.GetString() ?? "" : "";
                if (!message.StartsWith("symlink ", StringComparison.Ordinal)
                    || !root.TryGetProperty("item", out var item) || item.GetString() is not { Length: > 0 } path)
                    return new List<string>();
                links.Add(NormalizeRestoreRelativePath(path));
            }
            catch (Exception ex) when (ex is System.Text.Json.JsonException or InvalidOperationException) { }
        }
        return links;
    }

    /// <summary>The folders named by restic's errors, when every error (all
    /// <paramref name="errorCount"/> of them still in <paramref name="output"/>)
    /// names a folder that is in the staging folder: only a folder's details
    /// (date, attributes, permissions) could not be set. Empty otherwise.</summary>
    internal static List<string> FolderDetailErrors(string output, string staging, int errorCount)
    {
        var folders = new List<string>();
        foreach (var line in output.Split('\n'))
        {
            try
            {
                using var doc = System.Text.Json.JsonDocument.Parse(line);
                var root = doc.RootElement;
                if (root.ValueKind != System.Text.Json.JsonValueKind.Object || !root.TryGetProperty("message_type", out var type)
                    || type.GetString() != "error") continue;
                if (!root.TryGetProperty("item", out var item) || item.GetString() is not { Length: > 0 } path) return [];
                // About something in the folder that was left out.
                if (root.TryGetProperty("error", out var error) && error.TryGetProperty("message", out var text)
                    && text.GetString()?.StartsWith("invalid child node name", StringComparison.Ordinal) == true) return [];
                var relative = NormalizeRestoreRelativePath(path);
                if (relative.Length == 0 || relative.Split('/').Any(part => part is "." or "..")) return [];
                var full = Path.Combine(staging, relative.Replace('/', Path.DirectorySeparatorChar));
                if (!Directory.Exists(full) || (File.GetAttributes(full) & FileAttributes.ReparsePoint) != 0) return [];
                folders.Add(relative);
            }
            catch (Exception ex) when (ex is System.Text.Json.JsonException or InvalidOperationException) { }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return []; }
        }
        return folders.Count == errorCount ? folders : [];
    }

    /// <summary>What a restore's errors are about, taken line by line as restic
    /// writes them: the end of its output, which is all that is kept, may no
    /// longer name every file.</summary>
    /// <param name="place">The temporary folder's name: an error that names it
    /// is about writing there, not about the saved copy.</param>
    internal sealed class RestoreErrors(string? place = null)
    {
        private readonly object _gate = new();
        /// <summary>Each item an error names; true while every one of its errors
        /// is about its dates or permissions, set once its contents are whole.</summary>
        private readonly Dictionary<string, bool> _items = new(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        /// <summary>Those that could not be written, and why.</summary>
        private readonly Dictionary<string, string> _notWritten = new(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        private readonly HashSet<string> _unreadable = new(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        /// <summary>Names that could not be linked to their file, which did not come back.</summary>
        private readonly Dictionary<string, string> _links = new(StringComparer.Ordinal);
        private int _named;

        internal void Accept(string line)
        {
            if (!line.Contains("\"error\"", StringComparison.Ordinal)) return;
            try
            {
                using var doc = System.Text.Json.JsonDocument.Parse(line);
                var root = doc.RootElement;
                if (root.ValueKind != System.Text.Json.JsonValueKind.Object || !root.TryGetProperty("message_type", out var type)
                    || type.GetString() != "error" || !root.TryGetProperty("item", out var item)) return;
                // Only compared and shown: a name this system can't have ("Icon\r"
                // from a Mac on Windows) is one error among others (U463).
                var relative = SnapshotPaths.Slashes(item.GetString() ?? "").TrimStart('/');
                var message = root.TryGetProperty("error", out var error) && error.TryGetProperty("message", out var text) ? text.GetString() ?? "" : "";
                // A name restic refuses here ("dev-disk\x2d.swap" from Linux):
                // the item is the folder it is in.
                if (NameRefused(message) is { } refused)
                {
                    relative = relative.Length == 0 ? refused : relative + "/" + refused;
                    if (HasDotSegment(relative)) return;
                    lock (_gate) { _named++; _items[relative] = false; _notWritten.TryAdd(relative, NameNotHere); }
                    return;
                }
                if (relative.Length == 0 || relative.Split('/').Any(part => part is "." or "..")) return;
                var detail = message.StartsWith("error restoring ", StringComparison.Ordinal);
                lock (_gate)
                {
                    _named++;
                    _items[relative] = detail && _items.GetValueOrDefault(relative, true);
                    if (detail) return;
                    // Whatever restic says of it, that is why.
                    if (NameNotAllowedHere(relative)) { _notWritten.TryAdd(relative, NameNotHere); return; }
                    if (LinkedTo(message) is { } first) _links[relative] = first;
                    else if (place is not null && message.Contains(place, StringComparison.Ordinal))
                        _notWritten.TryAdd(relative, message.LastIndexOf(": ", StringComparison.Ordinal) is > 0 and var at ? message[(at + 2)..].Trim() : message);
                    else _unreadable.Add(relative);
                }
            }
            catch (Exception ex) when (ex is System.Text.Json.JsonException or InvalidOperationException or ArgumentException or IOException) { }
        }

        /// <summary>The name in restic's "invalid child node name …" when it is
        /// one only Windows can't have; null for anything else.</summary>
        internal static string? NameRefused(string message)
        {
            const string said = "invalid child node name ";
            return OperatingSystem.IsWindows() && message.StartsWith(said, StringComparison.Ordinal)
                && message[said.Length..] is var name && name.AsSpan().IndexOfAny(':', '\\') >= 0 ? name : null;
        }

        /// <summary>Whether every one of <paramref name="errors"/> errors named its item.</summary>
        internal bool AllNamed(int errors) { lock (_gate) return errors > 0 && _named == errors; }
        internal bool IsDamaged(string relative) { lock (_gate) return _items.TryGetValue(relative, out var detail) && !detail; }
        /// <summary>Other names of the files in <paramref name="incomplete"/>: not
        /// written either when that is what is wrong with every one of those.</summary>
        internal void AddDamaged(IEnumerable<string> items, IReadOnlyCollection<string> incomplete)
        {
            lock (_gate)
            {
                var reason = incomplete.Count > 0 && incomplete.All(i => _notWritten.ContainsKey(i) && !_unreadable.Contains(i)) ? _notWritten[incomplete.First()] : null;
                foreach (var item in items) { _items[item] = false; if (reason is not null) _notWritten.TryAdd(item, reason); }
            }
        }

        /// <summary>The file another name (a hard link) could not be linked to, in
        /// Go's "link &lt;file&gt; &lt;name&gt;: no such file or directory": that file did
        /// not come back, so what is wrong with it is what is wrong with this one.</summary>
        private string? LinkedTo(string message)
        {
            if (place is null || !message.EndsWith(": no such file or directory", StringComparison.Ordinal)) return null;
            var at = message.IndexOf(place + "/", StringComparison.Ordinal);
            var link = at < 0 ? -1 : message.LastIndexOf("link ", at, StringComparison.Ordinal);
            if (link < 0) return null;
            var second = message.IndexOf(" " + message[(link + 5)..at] + place + "/", at, StringComparison.Ordinal);
            return second < 0 ? null : message[(at + place.Length + 1)..second];
        }
        /// <summary>Items that could not be written where they go, and why; not
        /// one whose saved copy could not be read either.</summary>
        internal IReadOnlyDictionary<string, string> NotWritten
        {
            get
            {
                lock (_gate)
                {
                    var written = _notWritten.Where(item => !_unreadable.Contains(item.Key)).ToDictionary(item => item.Key, item => item.Value, _notWritten.Comparer);
                    foreach (var (name, first) in _links)
                        if (written.TryGetValue(first, out var reason) && !_unreadable.Contains(name)) written.TryAdd(name, reason);
                    return written;
                }
            }
        }
        internal IReadOnlyList<string> Damaged { get { lock (_gate) return _items.Where(item => !item.Value).Select(item => item.Key).ToList(); } }
    }

    /// <summary>Which of <paramref name="files"/> are other names (hard links)
    /// of the files in <paramref name="incomplete"/>, all in the temporary folder:
    /// a date given to the incomplete one is then theirs too. One that takes no
    /// date rules out every file of its size.</summary>
    internal static HashSet<string> SameFilesAs(IReadOnlyCollection<string> incomplete, IEnumerable<string> files)
    {
        var same = new HashSet<string>(StringComparer.Ordinal);
        var plain = incomplete.Where(path => new FileInfo(path) is { Exists: true, LinkTarget: null }).ToList();
        if (plain.Count == 0) return same;
        var mark = new DateTime(1985, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddSeconds(Random.Shared.Next(1, 100_000_000));
        var sizes = new HashSet<long>();
        foreach (var path in plain)
            try { File.SetLastWriteTimeUtc(path, mark); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { sizes.Add(new FileInfo(path).Length); }
        foreach (var path in files.Except(incomplete))
            if (new FileInfo(path) is { LinkTarget: null } && (File.GetLastWriteTimeUtc(path) == mark || sizes.Count > 0 && sizes.Contains(new FileInfo(path).Length)))
                same.Add(path);
        return same;
    }

    /// <summary>Why two names differing only in upper and lower case are not restored.</summary>
    internal const string OneFileHere = "the folder restored to can't hold names that differ only in upper and lower case; each can be restored on its own";

    /// <summary>A name as a system that ignores case, and how accents are
    /// written (macOS), sees it.</summary>
    internal static string Folded(string path) => (FilterTranslator.IgnoresCase ? path : path.Normalize(System.Text.NormalizationForm.FormC)).ToUpperInvariant();

    /// <summary>The chosen files that share one name in the temporary folder
    /// with another: this system took their names for the same. Where it told
    /// them apart (each is there by its own name), only Windows' own folders,
    /// which ignore case, would join them later. The snapshot is listed only
    /// when <paramref name="fewer"/> files are there than restic restored.</summary>
    private async Task<IReadOnlyList<string>> SharedNamesAsync(string restic, ResticRepository repository, string snapshotId, string srcPrefix,
        IReadOnlyList<string> staged, Func<string, bool> chosen, bool fewer, CancellationToken ct)
    {
        IEnumerable<string> names = FilterTranslator.IgnoresCase && staged.Distinct(StringComparer.OrdinalIgnoreCase).Count() < staged.Count ? staged : [];
        if (fewer)
        {
            names = (await NamesInAsync(restic, repository, snapshotId, srcPrefix, ct).ConfigureAwait(false)).Where(node => node.Path.Length > 0 && (node.IsDirectory || chosen(node.Path))).Select(node => node.IsDirectory ? node.Path + "/" : node.Path);
        }
        return SharedNames(names, staged);
    }

    private static async Task<IReadOnlyList<RevisionTreeNode>> NamesInAsync(string restic, ResticRepository repository, string snapshotId, string srcPrefix, CancellationToken ct)
    {
        var rootBound = "/" + srcPrefix;
        var listing = new SnapshotTreeListing(rootBound, snapshotId, links: true);
        var start = ResticRunner.StartInfo(new ResticCommand(restic, repository, ["ls", "--json", "--no-lock", "--recursive"], ["--", snapshotId, rootBound]));
        var result = await StreamingRestoreProcess.RunAsync(start, listing.Accept, ct, operationName: "snapshot listing", includeStandardOutput: false, maximumLine: StreamingRestoreProcess.SnapshotListingLineCharacters).ConfigureAwait(false);
        if (result.Cancelled || result.ExitCode != 0 || !listing.IsComplete)
            throw new IOException("Backspace could not check which files share a name in this folder. No files were replaced.");
        return listing.Nodes;
    }

    /// <summary>On Windows, a file of a Mac or Linux backup named
    /// "Meeting 10:30.txt" is written, without any error, into a hidden stream
    /// of a file "Meeting 10": an empty file that took the place of a real one
    /// (review, 30 December 2026, U463). Those are taken out of the temporary
    /// folder, and their names given back. The snapshot is listed only when
    /// there are streams; one its listing doesn't know (Dropbox marks its files
    /// with one) is left as it is.</summary>
    private static async Task<IReadOnlyList<string>> TakeOutStreamNamesAsync(string restic, ResticRepository repository, string snapshotId,
        string srcPrefix, string staging, CancellationToken ct)
    {
#if WINDOWS
        if (!Directory.Exists(staging)) return [];
        var found = new Dictionary<string, (string Path, bool Folder, string Stream)>(StringComparer.OrdinalIgnoreCase);
        void Look(string path, bool folder)
        {
            ct.ThrowIfCancellationRequested();
            var relative = RelativeLiteral(staging, path);
            foreach (var stream in Platform.Windows.HiddenStreams.Of(path)) found[(relative == "." ? "" : relative) + ":" + stream] = (path, folder, stream);
        }
        Look(staging, true);
        foreach (var folder in EnumerateRestoreDirectories(staging)) Look(folder, true);
        foreach (var file in EnumerateRestoreLeaves(staging)) if ((File.GetAttributes(file) & FileAttributes.ReparsePoint) == 0) Look(file, false);
        if (found.Count == 0) return [];
        var nodes = await NamesInAsync(restic, repository, snapshotId, srcPrefix, ct).ConfigureAwait(false);
        var files = nodes.Where(node => !node.IsDirectory).Select(node => node.Path).ToList();
        var real = files.ToHashSet(StringComparer.OrdinalIgnoreCase);
        // A folder's own stream: ":notes" in "Docs" is listed as "Docs/:notes".
        string Key(string name) { var at = name.IndexOf("/:", StringComparison.Ordinal); return at < 0 ? name : name.Remove(at, 1); }
        var names = files.Where(name => name.Contains(':') && found.ContainsKey(Key(name))).ToList();
        // A read-only one (0444 on a Mac) can't be changed: nothing at all was
        // restored then. It is read-only again once its date is put back.
        var readOnly = new List<string>();
        foreach (var (path, folder, stream) in names.Select(name => found[Key(name)]).Distinct())
        {
            var literal = ToLiteral(path);
            if (File.GetAttributes(literal) is var attributes && (attributes & FileAttributes.ReadOnly) != 0)
            {
                File.SetAttributes(literal, attributes & ~FileAttributes.ReadOnly);
                readOnly.Add(literal);
            }
            // The file has a name of its own in the backup: only what was added to it goes.
            if (folder || real.Contains(RelativeLiteral(staging, path))) Platform.Windows.HiddenStreams.Delete(path, stream);
            else File.Delete(literal);
        }
        // Those files took the date of what was written in them last.
        var dates = nodes.Where(node => !node.IsDirectory).GroupBy(node => node.Path, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.First().ModifiedUtc, StringComparer.OrdinalIgnoreCase);
        foreach (var path in names.Select(name => found[Key(name)]).Where(f => !f.Folder).Select(f => f.Path).Distinct(StringComparer.OrdinalIgnoreCase))
            if (dates.TryGetValue(RelativeLiteral(staging, path), out var date) && date > DateTime.MinValue) File.SetLastWriteTimeUtc(ToLiteral(path), date);
        foreach (var path in readOnly) if (File.Exists(path) || Directory.Exists(path)) File.SetAttributes(path, File.GetAttributes(path) | FileAttributes.ReadOnly);
        return names;
#else
        await Task.CompletedTask.ConfigureAwait(false);
        return [];
#endif
    }

    /// <summary>Of <paramref name="names"/> (a folder's ends in <c>/</c>), the
    /// files another one shares its place with.</summary>
    internal static IReadOnlyList<string> SharedNames(IEnumerable<string> names, IReadOnlyCollection<string> staged)
    {
        var there = staged.ToHashSet(StringComparer.Ordinal);
        return names.GroupBy(name => Folded(name.TrimEnd('/')), StringComparer.Ordinal)
            .Where(group => group.Count() > 1 && group.Any(name => !name.EndsWith('/'))
                && (FilterTranslator.IgnoresCase || group.Any(name => !name.EndsWith('/') && !there.Contains(name))))
            .SelectMany(group => group.Where(name => !name.EndsWith('/'))).ToList();
    }

    /// <param name="notWritten">Those of <paramref name="items"/> that could not
    /// be written there, and why.</param>
    internal static string NotRestoredMessage(int restored, IReadOnlyList<string> items, IReadOnlyDictionary<string, string>? notWritten = null)
    {
        var names = string.Join(", ", items.Take(5).Select(item => item.Replace('/', Path.DirectorySeparatorChar).ReplaceLineEndings(" ").Trim()))
            + (items.Count > 5 ? $" and {items.Count - 5:N0} more" : "");
        return $"Restored {restored:N0} {(restored == 1 ? "file" : "files")}. {items.Count:N0} could not be restored: {names}."
            + (notWritten is { Count: > 0 } ? $" {(notWritten.Count == items.Count ? "Reason" : $"{notWritten.Count:N0} of them could not be written there")}: {notWritten.Values.First().TrimEnd('.')}." : "")
            + " Anything already there was left as it is.";
    }

    internal static string FolderDetailsMessage(IReadOnlyList<string> folders)
    {
        var names = string.Join(", ", folders.Take(5).Select(folder => folder.Replace('/', Path.DirectorySeparatorChar)))
            + (folders.Count > 5 ? $" and {folders.Count - 5} more" : "");
        return $"Every file was restored. The date or permissions of {(folders.Count == 1 ? "a folder" : "some folders")} above them could not be set: {names}.";
    }

    internal static string LinksNotMadeMessage(IReadOnlyList<string> links)
    {
        var names = string.Join(", ", links.Take(5).Select(link => link.Replace('/', Path.DirectorySeparatorChar)))
            + (links.Count > 5 ? $" and {links.Count - 5} more" : "");
        return OperatingSystem.IsWindows()
            ? $"Everything was restored except links, which Windows lets only administrators or Developer Mode create: {names}."
            : $"Everything was restored except links that could not be made: {names}.";
    }

    internal static HashSet<string> ParseCompletedRestoreLeaves(string output)
    {
        var completed = new HashSet<string>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        var failed = new HashSet<string>(completed.Comparer);
        foreach (var line in output.Split('\n'))
        {
            try
            {
                using var doc = System.Text.Json.JsonDocument.Parse(line);
                var item = doc.RootElement;
                if (!item.TryGetProperty("item", out var path) || path.ValueKind != System.Text.Json.JsonValueKind.String) continue;
                var relative = NormalizeRestoreRelativePath(path.GetString()!);
                var type = item.GetProperty("message_type").GetString();
                if (type == "error") failed.Add(relative);
                else if (type == "verbose_status" && item.TryGetProperty("action", out var action) &&
                    action.GetString() is "restored" or "updated" or "unchanged") completed.Add(relative);
            }
            catch (Exception ex) when (ex is System.Text.Json.JsonException or InvalidOperationException or KeyNotFoundException) { }
        }
        completed.ExceptWith(failed);
        return completed;
    }

    private static int CountRestoreDirectories(string root)
        => EnumerateRestoreDirectories(root).Count();

    private static IEnumerable<string> EnumerateRestoreDirectories(string root)
    {
        if (!Directory.Exists(root)) yield break;
        var pending = new Stack<string>();
        pending.Push(root);
        while (pending.Count > 0)
        {
            foreach (var (directory, attributes) in LiteralEntries(pending.Pop()))
            {
                if ((attributes & FileAttributes.Directory) == 0 || (attributes & FileAttributes.ReparsePoint) != 0) continue;
                yield return directory;
                pending.Push(directory);
            }
        }
    }

    // A colon is a drive or a hidden stream on Windows only; elsewhere names may hold one.
    /// <summary>A path part that is "." or "..". Asked of every entry of a
    /// listing, a million of them in a large backup: nothing is allocated.</summary>
    internal static bool HasDotSegment(ReadOnlySpan<char> path)
    {
        while (true)
        {
            var slash = path.IndexOf('/');
            if ((slash < 0 ? path : path[..slash]) is "." or "..") return true;
            if (slash < 0) return false;
            path = path[(slash + 1)..];
        }
    }

    /// <summary>A temporary file only this account reads: on Linux the
    /// temporary folder is shared, and the lines name files being restored.</summary>
    internal static async Task WritePrivateLinesAsync(string path, IEnumerable<string> lines, CancellationToken ct)
    {
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None };
        if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        await using var writer = new StreamWriter(new FileStream(path, options), new System.Text.UTF8Encoding(false));
        foreach (var line in lines) await writer.WriteLineAsync(line.AsMemory(), ct).ConfigureAwait(false);
    }

    /// <summary>A path of a Mac or Linux backup that Windows can't write: a
    /// colon would name a drive or a file's hidden stream.</summary>
    internal static bool NameNotAllowedHere(string path) => OperatingSystem.IsWindows() && path.AsSpan().IndexOfAny(':', '\n', '\r') >= 0;
    internal const string NameNotHere = "Windows does not allow a colon, a backslash or a line break in a name";
    internal const string NotInRevision = "not in this revision";

    internal static string NormalizeRestoreRelativePath(string path)
    {
        var relative = SnapshotPaths.Slashes(path).TrimStart('/');
        // A line break is part of ordinary names on macOS and Linux: a Mac's
        // folder with an icon of its own holds "Icon\r" (U463).
        if (relative.Split('/').Any(p => p is ".." or ".") || NameNotAllowedHere(relative))
            throw new InvalidOperationException($"Unsafe snapshot path: {path}");
        return relative;
    }

    /// <summary>Names Windows rewrites when a path is read the ordinary way
    /// (U368): "nul", "con" and the other device names, with or without an
    /// extension (older Windows), and names ending in a dot or a space, which
    /// lose it. Such a name can still exist on disk, and must be reached as it
    /// is.</summary>
    internal static bool WindowsRewritesName(string name)
    {
        if (name.Length == 0) return false;
        if (name[^1] is '.' or ' ') return true;
        var stem = name.Split('.')[0].TrimEnd(' ');
        if (stem.Equals("CON", StringComparison.OrdinalIgnoreCase) || stem.Equals("PRN", StringComparison.OrdinalIgnoreCase)
            || stem.Equals("AUX", StringComparison.OrdinalIgnoreCase) || stem.Equals("NUL", StringComparison.OrdinalIgnoreCase)
            || stem.Equals("CONIN$", StringComparison.OrdinalIgnoreCase) || stem.Equals("CONOUT$", StringComparison.OrdinalIgnoreCase))
            return true;
        return stem.Length == 4 && (stem.StartsWith("COM", StringComparison.OrdinalIgnoreCase) || stem.StartsWith("LPT", StringComparison.OrdinalIgnoreCase))
            && (char.IsAsciiDigit(stem[3]) || stem[3] is '¹' or '²' or '³');
    }

    /// <summary><paramref name="root"/> (a full path) and the source-relative
    /// <paramref name="relative"/> joined without any rewriting: on Windows,
    /// when a name in <paramref name="relative"/> is one Windows rewrites, the
    /// path is given in its \\?\ form, read exactly as written (U368). Every
    /// name was checked by <see cref="NormalizeRestoreRelativePath"/>.</summary>
    internal static string JoinLiteral(string fullRoot, string relative)
    {
        var joined = fullRoot.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar + relative.Replace('/', Path.DirectorySeparatorChar);
        // Nothing Windows would change: the ordinary full path, as before.
        if (!OperatingSystem.IsWindows() || !relative.Split('/').Any(WindowsRewritesName)) return Path.GetFullPath(joined);
        if (joined.StartsWith(@"\\?\", StringComparison.Ordinal)) return joined;
        return joined.StartsWith(@"\\", StringComparison.Ordinal) ? @"\\?\UNC\" + joined[2..] : @"\\?\" + joined;
    }

    /// <summary><paramref name="path"/> (a full path) in its \\?\ form on
    /// Windows, which Windows reads exactly as written.</summary>
    internal static string ToLiteral(string path)
    {
        if (!OperatingSystem.IsWindows() || path.StartsWith(@"\\?\", StringComparison.Ordinal) || path.StartsWith(@"\\.\", StringComparison.Ordinal) || !Path.IsPathFullyQualified(path))
            return path;
        // The \\?\ form is taken as written, separators included: an ordinary
        // path is made full first (forward slashes, "." and ".."); one with a
        // name Windows would change only gets its separators.
        var full = path.Split('\\', '/').Any(WindowsRewritesName) ? path.Replace('/', '\\') : Path.GetFullPath(path);
        return full.StartsWith(@"\\", StringComparison.Ordinal) ? @"\\?\UNC\" + full[2..] : @"\\?\" + full;
    }

    /// <summary>The entries of a folder, each with its attributes as listed,
    /// by their names as written (U369). Windows' ordinary path handling turns a
    /// file named "nul" into its null device, reads "notes." as "notes" and a
    /// folder named "..." as the folder holding it: walking into that one never
    /// ended. An entry whose name, or a folder above it here, Windows would
    /// change is given in its \\?\ form, so every later use of it (attributes,
    /// size, opening, moving, deleting) reaches that entry.</summary>
    internal static IEnumerable<(string Path, FileAttributes Attributes)> LiteralEntries(string directory)
    {
        var literal = directory.StartsWith(@"\\?\", StringComparison.Ordinal);
        var bare = WithoutLiteralPrefix(directory).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        var options = new EnumerationOptions { AttributesToSkip = 0, IgnoreInaccessible = false, RecurseSubdirectories = false };
        foreach (var info in new DirectoryInfo(ToLiteral(directory)).EnumerateFileSystemInfos("*", options))
        {
            var path = bare + info.Name;
            yield return (literal || (OperatingSystem.IsWindows() && WindowsRewritesName(info.Name)) ? ToLiteral(path) : path, info.Attributes);
        }
    }

    /// <summary><paramref name="path"/> relative to <paramref name="root"/>, with
    /// forward slashes, from the names as written: Path.GetRelativePath would
    /// resolve "..." and drop final dots on Windows.</summary>
    internal static string RelativeLiteral(string root, string path)
    {
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var bareRoot = WithoutLiteralPrefix(root).TrimEnd(Path.DirectorySeparatorChar);
        var barePath = WithoutLiteralPrefix(path).TrimEnd(Path.DirectorySeparatorChar);
        if (string.Equals(barePath, bareRoot, comparison)) return ".";
        if (!barePath.StartsWith(bareRoot + Path.DirectorySeparatorChar, comparison))
            throw new InvalidOperationException($"{barePath} is not inside {bareRoot}.");
        return SnapshotPaths.Slashes(barePath[(bareRoot.Length + 1)..]);
    }

    /// <summary>A path without its \\?\ prefix, to show or to compare with
    /// one written the ordinary way.</summary>
    internal static string WithoutLiteralPrefix(string path)
        => path.StartsWith(@"\\?\UNC\", StringComparison.Ordinal) ? @"\\" + path[8..]
         : path.StartsWith(@"\\?\", StringComparison.Ordinal) ? path[4..] : path;

    /// <param name="plainFolders">Folders already seen not to be links, with all
    /// those above them: each is looked at once, not once per file (U438).</param>
    private static string SafeRestorePath(string root, string relative, HashSet<string> plainFolders)
    {
        if (!plainFolders.Contains(root)) { ValidateRestoreTarget(root); plainFolders.Add(root); }
        relative = NormalizeRestoreRelativePath(relative);
        var fullRoot = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        // Written as the backup has it: a file named "nul", or "notes.", is
        // restored as that file (U369).
        var result = relative.Length == 0 ? Path.GetFullPath(Path.Combine(fullRoot, relative)) : JoinLiteral(fullRoot, relative);
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (relative.Length > 0 && (!WithoutLiteralPrefix(result).StartsWith(fullRoot, comparison) || !WithoutLiteralPrefix(Path.GetFullPath(result)).StartsWith(fullRoot, comparison)))
            throw new InvalidOperationException("Restore path escapes its destination.");
        for (var parent = Path.GetDirectoryName(result); parent is not null && WithoutLiteralPrefix(parent).Length >= fullRoot.Length; parent = Path.GetDirectoryName(parent))
        {
            if (!plainFolders.Add(parent)) break;
            if (IsLink(parent)) throw new IOException($"Cannot restore through the linked folder {parent}. Choose an ordinary folder as the destination.");
        }
        return result;
    }

    /// <summary>macOS's own links at the top of the disk (/var, /tmp and /etc
    /// lead into /private): every temporary folder is under one, so they are
    /// not a link someone chose (U235: every restore to a temporary folder
    /// failed on macOS).</summary>
    internal static bool IsSystemLink(string path) => OperatingSystem.IsMacOS()
        && path.TrimEnd('/') is "/var" or "/tmp" or "/etc";

    internal static void ValidateRestoreTarget(string target)
    {
        // Check the target AND every existing ancestor before creating staging.
        // Checking only descendants misses a junction chosen as the target.
        for (var path = Path.GetFullPath(target); path is not null; path = Path.GetDirectoryName(path))
            if (IsLink(path)) throw new IOException($"Cannot restore through the linked folder {path}. Choose an ordinary folder as the destination.");
    }

    /// <summary>Whether <paramref name="path"/> is there and is a link other than
    /// macOS's own. One that can't be looked at is not said to be a link: the
    /// restore then says what the system refuses.</summary>
    private static bool IsLink(string path)
    {
        FileAttributes attributes;
        try { attributes = new FileInfo(path).Attributes; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
        return (int)attributes != -1 && (attributes & FileAttributes.ReparsePoint) != 0 && !IsSystemLink(path);
    }

    private static IEnumerable<string> EnumerateRestoreLeaves(string root)
    {
        var pending = new Stack<string>();
        pending.Push(root);
        while (pending.Count > 0)
            foreach (var (entry, attributes) in LiteralEntries(pending.Pop()))
            {
                if ((attributes & FileAttributes.Directory) != 0 && (attributes & FileAttributes.ReparsePoint) == 0) pending.Push(entry);
                else yield return entry;
            }
    }

    internal static void DeleteStagingTree(string root)
    {
#if WINDOWS
        // The restore's folder may be one other accounts can change: a
        // subfolder swapped for a link mid-delete must not lead the
        // deletion elsewhere (U152).
        Platform.Windows.SafeTreeDelete.Delete(root);
#else
        // The same on macOS and Linux (U455).
        if (OperatingSystem.IsWindows()) { if (Directory.Exists(root)) Directory.Delete(root, recursive: true); }
        else Platform.Unix.UnixLinkSafe.DeleteTree(root);
#endif
    }

    internal static void DeleteRestoreStaging(string root, CancellationToken ct = default)
    {
        // Directory.Delete does not recurse through reparse points. The root
        // is a fresh GUID directory created by this operation, never a user target.
        // The operation owns this directory. A slow cleanup is visible and
        // cancellable, and cancellation leaves the remaining copies intact.
        try { FileAccessRetry.Run(() => DeleteStagingTree(root), root, FileWaitReason.Cleanup, ct, directoryCleanup: true); }
        catch (OperationCanceledException ex) when (!ct.IsCancellationRequested)
        {
            throw new IOException($"Cleanup was stopped. Remaining temporary files were kept at {root}.", ex);
        }
    }
    /// <summary>Parse the final <c>{"message_type":"summary"}</c> line
    /// out of restic's <c>--json</c> stream. Restic emits other
    /// message types (status, error, verbose_status) before the
    /// summary; we only care about the LAST line whose
    /// <c>message_type</c> is <c>summary</c>. Returns -1 in every
    /// out param when no summary was found, so callers can cleanly
    /// fall back to coarse estimates.</summary>
    internal static void ParseResticRestoreSummary(
        string capturedOutput,
        out long filesRestored, out long bytesRestored,
        out long totalFiles, out long totalBytes,
        out long errors)
    {
        filesRestored = bytesRestored = totalFiles = totalBytes = errors = -1;
        if (string.IsNullOrEmpty(capturedOutput)) return;
        foreach (var rawLine in capturedOutput.Split('\n'))
        {
            var line = rawLine.TrimEnd('\r').Trim();
            if (line.Length == 0 || line[0] != '{') continue;
            try
            {
                using var doc = System.Text.Json.JsonDocument.Parse(line);
                if (!doc.RootElement.TryGetProperty("message_type", out var t)) continue;
                if (t.GetString() != "summary") continue;
                var root = doc.RootElement;
                if (root.TryGetProperty("files_restored", out var fr)) filesRestored = fr.GetInt64();
                if (root.TryGetProperty("bytes_restored", out var br)) bytesRestored = br.GetInt64();
                if (root.TryGetProperty("total_files", out var tf)) totalFiles = tf.GetInt64();
                if (root.TryGetProperty("total_bytes", out var tb)) totalBytes = tb.GetInt64();
                if (root.TryGetProperty("errors", out var er)) errors = er.GetInt64();
                // Don't break — keep the LAST summary line, restic
                // could in principle emit more than one.
            }
            catch { /* not a summary line, skip */ }
        }
    }

    /// <summary>One line of a restore's <c>--include-file</c>: the exact path,
    /// nothing else. restic reads such a file like an exclude file. It expands
    /// <c>$NAME</c> (<c>$$</c> is a literal <c>$</c>), so a NuGet or Chocolatey
    /// cache file with <c>$</c> in its path matched nothing and a restore check
    /// reported it as not restored (owner's local_c, 27 November 2026). It
    /// trims a line's ends, and <c>*</c>, <c>?</c> and <c>[</c> are wildcards:
    /// each is written as a class that matches only itself. Go's
    /// filepath.Match takes <c>[[]</c> for a literal bracket, also on Windows
    /// where a backslash escapes nothing; a closing bracket outside a class is
    /// already literal. The staging allowlist remains an independent
    /// protection against a pattern that matches more.</summary>
    /// <summary>Whether a path restored is one chosen: named, or inside a
    /// folder named. One look per folder above it, however many are named.</summary>
    internal static Func<string, bool> Chooser(IReadOnlyList<string> includes)
    {
        var set = new HashSet<string>(includes.Select(path => path.TrimEnd('/')), StringComparer.Ordinal);
        if (set.Contains("")) return _ => true;
        return relative =>
        {
            for (var p = relative; ;)
            {
                if (set.Contains(p)) return true;
                var at = p.LastIndexOf('/');
                if (at < 0) return false;
                p = p[..at];
            }
        };
    }

    internal static string ResticIncludeLine(string rel)
    {
        var line = new System.Text.StringBuilder("/", rel.Length + 8);
        for (var i = 0; i < rel.Length; i++)
        {
            var c = rel[i];
            line.Append(c switch
            {
                '$' => "$$",
                '[' => "[[]",
                '*' => "[*]",
                '?' => "[?]",
                // Go's filepath.Match escapes with a backslash, except on Windows.
                '\\' when Path.DirectorySeparatorChar != '\\' => "\\\\",
                // Ends the line whatever is around it: any one character then,
                // and what that takes too much is left out after the restore.
                '\n' => "?",
                // restic takes white space of any kind off the line's end.
                _ when char.IsWhiteSpace(c) && rel.AsSpan(i).IsWhiteSpace() => "[" + c + "]",
                _ => c.ToString(),
            });
        }
        return line.ToString();
    }

    // ---- snapshots: listing and resolution ----

    /// <summary>The snapshot a read works on, with what reading it needs:
    /// this build's restic and the destination's repository. Its
    /// <paramref name="SourcePath"/> is the folder it was backed up from: the
    /// one asked for, or an earlier computer's said to be it (U367).</summary>
    internal sealed record ResolvedSnapshot(string SnapshotId, string Restic, string RepoId, ResticRepository Repository, string SourcePath, string PlanId);

    /// <summary>Every snapshot of this backup's source at this destination,
    /// newest first: the order of the "revision numbers" the window shows.
    /// Shared by <see cref="ListSnapshotsAsync"/> and
    /// <see cref="ResolveSnapshotIdAsync"/> so they agree.</summary>
    private async Task<List<PlanSnapshot>> ListSnapshotsSortedAsync(
        Backup backup, string sourcePath, Destination destination, string storageName,
        CancellationToken ct)
    {
        var (restic, repoId, repository) = await PrepareDirectAsync(backup, destination, storageName,
            checkConnection: true, create: false, ct, null).ConfigureAwait(false);
        return await ListSnapshotsSortedAsync(restic, repoId, repository,
            MakePlanId(backup, sourcePath, destination, storageName), destination, ct).ConfigureAwait(false);
    }

    /// <summary><c>restic snapshots --json --no-lock</c> with the plan's two
    /// labels, without a repository
    /// lock: a list in the window neither waits for nor stops a cleanup
    /// elsewhere, and snapshots never change. Refreshes which snapshot ids are
    /// known to be this plan's.</summary>
    private async Task<List<PlanSnapshot>> ListSnapshotsSortedAsync(string restic, string repoId, ResticRepository repository,
        string planId, Destination destination, CancellationToken ct)
    {
        var everyPlan = await RepositoryListingAsync(restic, repoId, repository, destination, ct).ConfigureAwait(false);
        var tag = "plan:" + planId;
        // restic's ids are 64 hex characters; the window shows a revision
        // number instead. The immutable id carries a selection across
        // retention changes; positions are not stable ids.
        var sorted = everyPlan.Where(s => s.Tags.Contains(tag)).OrderByDescending(s => s.UnixTimeMs).ToList();
        // Every revision listed is remembered (U426: only the newest 128 were,
        // so with hourly backups an older revision was listed again before
        // each folder opened). A few hundred bytes each; the bound only stops
        // a pathological repository from growing it without end.
        if (_snapshotIdentities.Count >= MaximumRememberedSnapshots) _snapshotIdentities.Clear();
        foreach (var key in _snapshotIdentities.Keys.Where(k => k.RepoId == repoId && k.PlanId == planId))
            _snapshotIdentities.TryRemove(key, out _);
        foreach (var snapshot in sorted)
            _snapshotIdentities.TryAdd(new(repoId, planId, repository.Uri, snapshot.Id), 0);
        lock (_snapshotTreeGate)
            foreach (var key in _snapshotTrees.Keys.Where(k => k.RepoId == repoId && k.PlanId == planId &&
                !_snapshotIdentities.ContainsKey(k)).ToArray())
            { _cachedTreeNodeCount -= _snapshotTrees[key].Count; _snapshotTrees.Remove(key); }
        return sorted;
    }

    internal const int MaximumRememberedSnapshots = 1 << 16;

    /// <summary>How long a listing of a repository serves the next ones
    /// (U426): Restore with several sources, a restore check of each source and
    /// each folder of the storage cleanup listed the same repository again, a
    /// new restic each time (on a cloud, 2-4 s). Within this, one listing
    /// serves every plan; one under way serves those asked meanwhile. Never
    /// for the listing a cleanup forgets from (<c>PlanSnapshotsAsync</c>).</summary>
    internal TimeSpan ListingKept { get; set; } = TimeSpan.FromSeconds(15);

    private sealed record RepositoryListing(Lazy<Task<List<PlanSnapshot>>> Listing, DateTime StartedUtc, string? Folder);
    private readonly System.Collections.Concurrent.ConcurrentDictionary<(string RepoId, string Uri), RepositoryListing> _listings = new();

    public void ForgetListings() => _listings.Clear();

    /// <summary>Forgets a repository's listing: Backspace is changing it.</summary>
    private void ForgetListing(string repoId)
    {
        foreach (var key in _listings.Keys.Where(k => k.RepoId == repoId).ToArray()) _listings.TryRemove(key, out _);
    }

    /// <summary>Every snapshot Backspace made in a repository, every plan's:
    /// one <c>restic snapshots --json --no-lock --tag created-by:...</c>,
    /// reused while it is up to date. It is not when Backspace has changed
    /// the repository since (a backup, a forget or a prune started or ended in
    /// this process), when <see cref="ListingKept"/> has passed (another
    /// process, the background service or another computer, may have) or, for
    /// a folder on this computer, as soon as its <c>snapshots</c> folder
    /// differs, whoever changed it. A failed or stopped listing is not kept.</summary>
    private async Task<List<PlanSnapshot>> RepositoryListingAsync(string restic, string repoId, ResticRepository repository,
        Destination destination, CancellationToken ct)
    {
        var key = (repoId, repository.Uri);
        while (true)
        {
            var folder = destination.IsLocalLike ? SnapshotsFolderState(repository.Uri) : null;
            var created = new RepositoryListing(new(() => ListRepositoryAsync(restic, repoId, repository, destination, ct)), DateTime.UtcNow, folder);
            var listing = _listings.AddOrUpdate(key, created, (_, kept) =>
                kept.Listing.IsValueCreated && (kept.Listing.Value.IsFaulted || kept.Listing.Value.IsCanceled)
                || DateTime.UtcNow - kept.StartedUtc > ListingKept || kept.Folder != folder ? created : kept);
            try { return await listing.Listing.Value.WaitAsync(ct).ConfigureAwait(false); }
            catch (Exception ex)
            {
                if (listing.Listing.Value.IsFaulted || listing.Listing.Value.IsCanceled)
                    _listings.TryRemove(KeyValuePair.Create(key, listing));
                // Another caller's listing, stopped with that caller: list
                // again for this one.
                if (ex is OperationCanceledException && !ct.IsCancellationRequested && !ReferenceEquals(listing, created)) continue;
                throw;
            }
        }
    }

    private async Task<List<PlanSnapshot>> ListRepositoryAsync(string restic, string repoId, ResticRepository repository, Destination destination, CancellationToken ct)
    {
        await Task.Yield();
        var asked = DateTime.UtcNow;
        List<PlanSnapshot>? listed = null;
        var command = new ResticCommand(restic, repository, ["snapshots", "--json", "--no-lock"],
            ["--tag", $"created-by:{InstanceTag}"]) { MaximumLine = 64 << 20 };
        var result = await RunReadAsync(command, line =>
        {
            if (!line.StandardError && line.Json.ValueKind == JsonValueKind.Array) listed = ParsePlanSnapshots(line.Json);
        }, ct).ConfigureAwait(false);
        if (result.Cancelled) throw new OperationCanceledException(ct);
        // No repository at this address (exit code 10): nothing was backed up
        // here yet, so no snapshot, and looking creates nothing. A local
        // destination whose folder is missing (a drive not connected) says so
        // instead of showing an empty history.
        if (result.ExitCode == 10 && !(destination.IsLocalLike && !Directory.Exists(repository.Uri)))
            return new();
        if (!result.Succeeded || listed is null)
            throw ResticFailure("The backup engine could not list this backup's snapshots.", result);
        SnapshotListStore.ForOwner().Write(repoId, destination, listed, asked);
        return listed;
    }

    /// <summary>The names and times of a local repository's snapshot files:
    /// one per snapshot, written when it is made and deleted when it is
    /// forgotten, by any process or computer.</summary>
    internal static string SnapshotsFolderState(string repository)
    {
        try
        {
            var folder = new DirectoryInfo(Path.Combine(repository, "snapshots"));
            if (!folder.Exists) return "none";
            var state = new System.Text.StringBuilder();
            foreach (var file in folder.EnumerateFiles().OrderBy(f => f.Name, StringComparer.Ordinal))
                state.Append(file.Name).Append(' ').Append(file.LastWriteTimeUtc.Ticks).Append(' ').Append(file.Length).Append('\n');
            return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(state.ToString())));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return "unreadable " + Guid.NewGuid(); }
    }

    /// <summary>A read for the window (a list of snapshots): restic run
    /// directly, without waiting for the repository's turn (it takes no
    /// lock), its command line and errors in the app's log rather than a
    /// run's.</summary>
    private async Task<ResticResult> RunReadAsync(ResticCommand command, Action<ResticLine>? onLine, CancellationToken ct)
    {
        var result = await ResticRunner.RunAsync(command, onLine, line => _log.Debug("{Line}", line), ct).ConfigureAwait(false);
        try { ResticCommandFinished?.Invoke(command, result); } catch (Exception ex) { _log.Debug(ex, "restic command observer failed"); }
        if (!result.Succeeded && !result.Cancelled) _log.Warning("restic {Command} failed: {Error}", command.Name, result.ErrorText);
        return result;
    }

    /// <summary>Translate a Backspace "revision number" (1 = oldest,
    /// N = newest), or the snapshot id the caller expects, into the snapshot
    /// to read. An id listed for this plan in this process is used without
    /// listing again; any other is checked against a fresh list and never
    /// substituted. Throws <see cref="ArgumentOutOfRangeException"/> if the
    /// revision doesn't exist.</summary>
    internal async Task<ResolvedSnapshot> ResolveSnapshotIdAsync(
        Backup backup, string sourcePath, Destination destination, string storageName,
        int revision, CancellationToken ct, string? expectedSnapshotId = null)
    {
        var (restic, repoId, repository) = await PrepareDirectAsync(backup, destination, storageName,
            checkConnection: false, create: false, ct, null).ConfigureAwait(false);
        var folders = HistoryFolders(backup, sourcePath).Select(folder => (Folder: folder, PlanId: MakePlanId(backup, folder, destination, storageName))).ToList();
        var planId = folders[0].PlanId;
        if (expectedSnapshotId is not null)
            foreach (var (folder, plan) in folders)
                if (_snapshotIdentities.ContainsKey(new(repoId, plan, repository.Uri, expectedSnapshotId)))
                    return new(expectedSnapshotId, restic, repoId, repository, folder, plan);
        await new CloudDestinationPreflight(_secrets).CheckAsync(destination, ct).ConfigureAwait(false);
        var asked = DateTime.UtcNow;
        if (expectedSnapshotId is null)
            return new(PickSnapshotIdForRevision(await ListSnapshotsSortedAsync(restic, repoId, repository, planId, destination, ct).ConfigureAwait(false), revision),
                restic, repoId, repository, sourcePath, planId);
        async Task<ResolvedSnapshot?> FindAsync()
        {
            foreach (var (folder, plan) in folders)
                if ((await ListSnapshotsSortedAsync(restic, repoId, repository, plan, destination, ct).ConfigureAwait(false)).Any(s => s.Id == expectedSnapshotId))
                    return new(expectedSnapshotId, restic, repoId, repository, folder, plan);
            return null;
        }
        var found = await FindAsync().ConfigureAwait(false);
        // Not in a listing kept from a few seconds ago: made since, perhaps by
        // the background service. Only a listing made now can say it is gone.
        if (found is null
            && _listings.TryGetValue((repoId, repository.Uri), out var kept) && kept.StartedUtc < asked)
        {
            ForgetListing(repoId);
            found = await FindAsync().ConfigureAwait(false);
        }
        return found ??
            throw new InvalidOperationException("The selected snapshot is no longer available. Reopen Restore and choose a snapshot; no other version was substituted.");
    }

    /// <summary>Pure helper: pick the snapshot that corresponds to the
    /// caller's "revision number" given a list of snapshots already
    /// sorted newest-first. Highest revision number = newest =
    /// sorted[0]; revision 1 = oldest = sorted[count-1]. Throws when
    /// the revision is out of range so callers don't accidentally
    /// hand a stale revision id to the engine.</summary>
    internal static string PickSnapshotIdForRevision(IReadOnlyList<PlanSnapshot> newestFirstSorted, int revision)
    {
        if (revision < 1 || revision > newestFirstSorted.Count)
            throw new ArgumentOutOfRangeException(nameof(revision),
                $"Revision {revision} doesn't exist; this snapshot chain has {newestFirstSorted.Count} revision(s).");
        return newestFirstSorted[newestFirstSorted.Count - revision].Id;
    }

    /// <summary>
    /// Rotates the master-key encryption password on the repo by
    /// spawning <c>restic.exe key passwd</c> directly (the bundled restic
    /// binary, <see cref="AppPaths.ResticBinary"/>).
    ///
    /// The current password goes into <c>RESTIC_PASSWORD</c> on the
    /// env; the new password is written to a 0700-mode temp file and
    /// fed via <c>--new-password-file</c> so it never appears on
    /// argv. Both temp files are deleted on every code path.
    /// </summary>
    public async Task<(int exitCode, string output)> ChangeStoragePasswordAsync(
        Destination destination, string storageName,
        string oldPassword, string newPassword, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(destination.StoragePasswordRef))
            return (1, "Cannot change the repository password without a saved credential reference. Save the destination first.");
        // restic takes white space off both ends of the new password it is
        // given in a file, and not of the one it is given to open the
        // storage: neither the saved one nor the one written down opened it
        // any more (review, 28 December 2026, U463).
        if (newPassword != newPassword.Trim())
            return (1, "The new password starts or ends with a space. Nothing was changed; choose one without.");
        if (!File.Exists(AppPaths.ResticBinary))
            return (1, "A required backup component is missing. Download the full Backspace release archive " +
                       "and extract its files together. Keep your existing Backspace.config folder.");

        using var maintenance = await ServiceLocator.Maintenance.AcquireAsync("Changing destination password", ct: ct).ConfigureAwait(false);
        using var change = SnapshotReaders.TryBeginChange(destination, storageName, out var inUse);
        if (change is null) return (1, SnapshotReaders.Refusal("Changing the password", inUse));
        var rclone = new RcloneConfigBuilder(_secrets);
        await rclone.EnsureDriveIdentityAsync(destination, ct, ServiceLocator.Config).ConfigureAwait(false);
        var rclonePath = RcloneConfigBuilder.NeedsRcloneRemote(destination)
            ? rclone.MaterialiseDestination(destination, ServiceLocator.Config?.Current?.RcloneOAuthApps) : RcloneConfigBuilder.DefaultPath;
        var resticEnv = ResticUriResolver.Resolve(destination, _secrets, rclonePath);

        // An earlier change that stopped before its new password was saved
        // left the only copy of the one that may open the repository. It is
        // settled first: trying again wrote the newer password over it, and
        // the refusal that followed removed that one too (review, 28 December
        // 2026, U463).
        var pendingRef = destination.StoragePasswordRef + PendingPasswordSuffix;
        if (_secrets.TryGet(pendingRef, out var unfinished) && !string.IsNullOrEmpty(unfinished))
        {
            await RecoverChangedPasswordAsync(AppPaths.ResticBinary, destination, ct).ConfigureAwait(false);
            if (!_secrets.TryGet(pendingRef, out var still) || string.IsNullOrEmpty(still)) oldPassword = unfinished;
            else if (!await StillOpensAsync(destination, oldPassword).ConfigureAwait(false))
                return (1, "An earlier password change did not finish, and neither password opens the storage now. Nothing was changed, and both passwords are kept. Check that the destination can be reached, then try again.");
        }

        // restic --new-password-file <path> reads the new password
        // from that file's first line. On Unix, /tmp is world-readable
        // by default and the file would be created at the user's umask
        // (typically 0644). Set UnixCreateMode at file-create time so
        // the bits are 0600 atomically — no race window where another
        // local user could open and read the password.
        // A change cut short (the process killed during "key passwd") left
        // its password file behind: remove any such leftover first (review,
        // 30 November 2026). Only this exact, Backspace-made name is touched.
        try
        {
            foreach (var stale in Directory.EnumerateFiles(Path.GetTempPath(), "backspace-restic-newpwd-*.txt"))
                if (File.GetLastWriteTimeUtc(stale) < DateTime.UtcNow.AddHours(-1))
                    try { File.Delete(stale); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        var newPwdFile = Path.Combine(Path.GetTempPath(), $"backspace-restic-newpwd-{Guid.NewGuid():N}.txt");
        try
        {
            var pwdFileOpts = new FileStreamOptions
            {
                Mode = FileMode.CreateNew,
                Access = FileAccess.Write,
                Share = FileShare.None,
            };
            if (!OperatingSystem.IsWindows())
                pwdFileOpts.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            await using (var fs = new FileStream(newPwdFile, pwdFileOpts))
            await using (var sw = new StreamWriter(fs))
                await sw.WriteAsync(newPassword.AsMemory(), ct).ConfigureAwait(false);

            // Keep real repository locks intact. Restic remains the final
            // authority for conflicts with external tools or other installs.
            var args = new[] { "key", "passwd", "--retry-lock", "30s", "--new-password-file", newPwdFile };
            var env = BuildResticPasswordChangeEnv(resticEnv, oldPassword);
            ct.ThrowIfCancellationRequested();
            // Once key mutation starts, finish it and save the matching secret
            // under this same exclusive lease. Preserve a durable recovery copy
            // before touching the repository in case final persistence fails.
            var passwordRef = destination.StoragePasswordRef;
            if (!string.IsNullOrEmpty(passwordRef)) _secrets.Set(passwordRef + PendingPasswordSuffix, newPassword);
            var (exit, output) = await SpawnResticAsync(args, env, CancellationToken.None).ConfigureAwait(false);
            if (exit == 0 && !string.IsNullOrEmpty(passwordRef))
            {
                try { _secrets.Set(passwordRef, newPassword); }
                catch (Exception ex)
                {
                    var reason = "The repository password changed but its saved credential could not be updated. The new password is preserved in the encrypted recovery entry. Restart after correcting the configuration folder's write access.";
                    ServiceLocator.Maintenance.BlockUntilRestart(reason);
                    _log.Error(ex, "Could not persist rotated repository password");
                    return (1, reason);
                }
                try { _secrets.Remove(passwordRef + PendingPasswordSuffix); }
                catch (Exception ex) { _log.Debug(ex, "Recovery credential cleanup deferred"); }
            }
            // Refused (wrong old password, repository in use): the repository
            // keeps its password, and the copy of the new one is not needed
            // (owner's question, 2 December 2026). An error after the change
            // was made (the connection lost at its last step) looks the same:
            // the copy, then the only password that opens the repository, goes
            // only once the old one is seen to open it (review, 28 December
            // 2026, U463). Kept, it is tried before the next run.
            else if (exit != 0 && !string.IsNullOrEmpty(passwordRef)
                && (exit == 12 || await StillOpensAsync(destination, oldPassword).ConfigureAwait(false)))
            {
                try { _secrets.Remove(passwordRef + PendingPasswordSuffix); }
                catch (Exception ex) { _log.Debug(ex, "Recovery credential cleanup deferred"); }
            }
            if (exit == 11)
                output += "\nThe repository is in use. Wait for the other operation to finish and try again; its lock was preserved.";
            return (exit, output);
        }
        finally
        {
            try { File.Delete(newPwdFile); } catch { /* best-effort */ }
        }
    }

    public Task<bool> OpensWithAsync(Destination destination, string password) => StillOpensAsync(destination, password);

    /// <summary>Whether this password opens the repository now. "No" also
    /// when it can't be asked.</summary>
    private async Task<bool> StillOpensAsync(Destination destination, string password)
    {
        try
        {
            using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(1));
            var repository = BuildResticRepository(destination, null) with { Password = password };
            return (await RunReadAsync(new ResticCommand(AppPaths.ResticBinary, repository, ["cat", "--no-lock", "config"]), null, limit.Token).ConfigureAwait(false)).Succeeded;
        }
        catch (Exception ex) { _log.Information(ex, "Could not check which password opens {Destination}", destination.Name); return false; }
    }

    /// <summary>The vault entry holding a new storage password while it is being set.</summary>
    internal const string PendingPasswordSuffix = ":pending-rotation";

    /// <summary>A password change that stopped after the repository changed
    /// (the new password not saved: the vault not writable, Backspace or
    /// Windows stopped): every run there failed with "wrong password", and a
    /// restart did not help (owner, 2 December 2026). Before a run, the copy
    /// of the new password is tried; when it opens the repository, it becomes
    /// the destination's password. Otherwise nothing changes.</summary>
    private async Task RecoverChangedPasswordAsync(string restic, Destination destination, CancellationToken ct)
    {
        if (destination.StoragePasswordRef is not { Length: > 0 } reference
            || !_secrets.TryGet(reference + PendingPasswordSuffix, out var pending) || string.IsNullOrEmpty(pending)) return;
        try
        {
            var repository = BuildResticRepository(destination, null) with { Password = pending };
            var opened = await RunReadAsync(new ResticCommand(restic, repository, ["cat", "--no-lock", "config"]), null, ct).ConfigureAwait(false);
            if (opened.Cancelled) throw new OperationCanceledException(ct);
            if (!opened.Succeeded) return;
            _secrets.Set(reference, pending);
            _secrets.Remove(reference + PendingPasswordSuffix);
            _log.Warning("{Destination}: the new storage password from an unfinished change opens the repository; it is now the destination's password", destination.Name);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) { _log.Information(ex, "Could not try the new storage password of an unfinished change for {Destination}", destination.Name); }
    }

    /// <summary>Build the env block restic needs to talk to the repo
    /// without prompting. The user's current password goes into
    /// <c>RESTIC_PASSWORD</c>; everything else (URI-specific cloud
    /// credentials, rclone config path) comes from the resolver.</summary>
    internal static Dictionary<string, string> BuildResticPasswordChangeEnv(ResticEnvironment resticEnv, string oldPassword)
    {
        var env = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["RESTIC_REPOSITORY"] = resticEnv.Uri,
            ["RESTIC_PASSWORD"]   = oldPassword,
        };
        foreach (var line in resticEnv.Env)
        {
            var eq = line.IndexOf('=');
            if (eq <= 0) continue;
            env[line.Substring(0, eq)] = line.Substring(eq + 1);
        }
        return env;
    }

    private static async Task<(int exitCode, string output)> SpawnResticAsync(
        string[] args, IReadOnlyDictionary<string, string> env, CancellationToken ct)
    {
        var psi = new System.Diagnostics.ProcessStartInfo(AppPaths.ResticBinary)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            StandardOutputEncoding = System.Text.Encoding.UTF8,
            StandardErrorEncoding = System.Text.Encoding.UTF8,
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        // As ResticRunner.StartInfo: nothing inherited may choose the
        // repository or its password (review, 30 November 2026).
        foreach (var name in new[] { "RESTIC_PASSWORD", "RESTIC_PASSWORD_FILE", "RESTIC_PASSWORD_COMMAND", "RESTIC_REPOSITORY", "RESTIC_REPOSITORY_FILE" })
            psi.Environment.Remove(name);
        foreach (var (k, v) in env) psi.Environment[k] = v;
        BundledEngineEnvironment.IncludeRclone(psi);

        using var proc = new System.Diagnostics.Process { StartInfo = psi, EnableRaisingEvents = true };
        var buf = new System.Text.StringBuilder();
        var gate = new object();
        proc.OutputDataReceived += (_, e) => { if (e.Data is not null) lock (gate) buf.AppendLine(e.Data); };
        proc.ErrorDataReceived  += (_, e) => { if (e.Data is not null) lock (gate) buf.AppendLine("[err] " + e.Data); };

        proc.Start();
        proc.BeginOutputReadLine();
        proc.BeginErrorReadLine();

        using (ct.Register(() => { try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); } catch { } }))
        {
            await proc.WaitForExitAsync(ct).ConfigureAwait(false);
        }
        return (proc.ExitCode, buf.ToString());
    }

    // ---- internals ----

    /// <summary>Stable repo id for a (Destination, storageName) pair: the
    /// key of Backspace's records about a repository (maintenance.json,
    /// repositories.json).</summary>
    internal static string MakeRepoId(Destination destination, string storageName)
    {
        var name = string.IsNullOrEmpty(storageName) ? "default" : storageName;
        return Slug($"{destination.Id}-{name}");
    }

    /// <summary>A restic id: exactly 64 hex characters (a snapshot's or a
    /// repository's).</summary>
    internal static bool IsValidSnapshotId(string? guid)
    {
        if (string.IsNullOrEmpty(guid) || guid.Length != 64) return false;
        for (int i = 0; i < guid.Length; i++)
        {
            var c = guid[i];
            var isHex = (c >= '0' && c <= '9')
                     || (c >= 'a' && c <= 'f')
                     || (c >= 'A' && c <= 'F');
            if (!isHex) return false;
        }
        return true;
    }

    /// <summary>Stable plan id for a (Backup, sourcePath, Destination,
    /// storageName) quadruple.</summary>
    internal static string MakePlanId(Backup backup, string sourcePath, Destination destination, string storageName)
    {
        var name = string.IsNullOrEmpty(storageName) ? "default" : storageName;
        var sourceTag = ShortHash(sourcePath);
        return Slug($"{backup.Id}-{destination.Id}-{name}-{sourceTag}");
    }

    /// <summary>A check or cleanup found no repository: they never create one.</summary>
    internal const string NoRepositoryMessage =
        "There is no backup at this destination, so there is nothing to check or clean up. A backup creates it. Details: ";

    /// <summary>A repository this computer used is gone from the place the
    /// settings still name: reported, never silently started afresh.</summary>
    internal const string MissingRepositoryMessage =
        "The earlier backups are not on this drive any more (another drive with the same name, or their folder was moved or deleted). " +
        "Backspace has not started a new backup there. Connect the drive that holds them; to start a new backup instead, choose an empty folder in the destination's settings. Details: ";

    /// <summary>The destination as its settings name it: kind, drive name,
    /// folder, and for OneDrive the account's drive. Another drive, folder or
    /// OneDrive account chosen there is a new place, asked again. Not the
    /// sign-in itself: signing in again to the same account must not let a
    /// repository missing there be created afresh (review, 1 December 2026).</summary>
    internal static string RepositorySetting(Destination destination)
        => $"{destination.Kind}|{destination.ExpectedVolumeLabel}|{destination.PathOrSubpath}"
            + (string.IsNullOrEmpty(destination.OneDriveDriveId) ? "" : "|" + destination.OneDriveDriveId)
            // The Dropbox or Google account (U292): another account is a new place.
            + (string.IsNullOrEmpty(destination.CloudAccountId) ? "" : "|account:" + destination.CloudAccountId);

    /// <summary>An external drive found by its name, whatever letter Windows
    /// gives it (ResticUriResolver.ResolveLocal).</summary>
    internal static bool DriveFollowsName(Destination destination)
        => destination.Kind == DestinationKind.ExternalDrive && string.IsNullOrWhiteSpace(destination.ExpectedDriveLetter)
            && !string.IsNullOrWhiteSpace(destination.ExpectedVolumeLabel);

    /// <summary>An interrupted repository setup left keys without a
    /// configuration: setup stops, never repeated or replaced.</summary>
    internal const string UnfinishedSetupMessage =
        "This destination contains encryption keys from an unfinished repository setup. " +
        "Backspace has stopped instead of repeating setup or replacing those files. " +
        "Keep the existing folder for recovery and choose a new empty folder for a new backup. Details: ";

    /// <summary>U045: a repository this backup's password does not open.</summary>
    internal const string AnotherBackupMessage =
        "This folder already holds another backup, made by another copy of Backspace or another program. " +
        "Backspace leaves it untouched. Choose an empty folder for this backup, or a new subfolder of this one. Details: ";

    /// <summary>The options every restic command gets for this repository
    /// (backup, restore, check, prune, stats, forget, snapshots, init): the
    /// backup's bandwidth limits and, for a repository without a password,
    /// <c>--insecure-no-password</c>.</summary>
    internal static List<string> BuildRepoFlagsForBackup(Backup? backup, Destination? destination = null)
    {
        var flags = new List<string>();
        if (backup is not null && backup.BandwidthLimitKBps > 0)
        {
            var rate = backup.BandwidthLimitKBps.ToString(System.Globalization.CultureInfo.InvariantCulture);
            flags.Add("--limit-upload");
            flags.Add(rate);
            flags.Add("--limit-download");
            flags.Add(rate);
        }
        // restic 0.17+ refuses to operate on an empty-password repo
        // unless --insecure-no-password is explicit at EVERY
        // invocation — init, backup, restore, check, prune, the lot.
        // Earlier versions accepted "" silently, which is what
        // Backspace's Encrypted=false destinations have been relying
        // on. Plumb the flag through the repo-level Flags so it
        // reaches every restic command Backspace runs (including
        // init). Tests and the UI
        // copy treat Encrypted=false as "no password" — the empty
        // string was never going to provide real protection, and
        // the explicit flag makes the contract honest at the
        // engine boundary.
        if (destination is not null
            && string.IsNullOrEmpty(destination.StoragePasswordRef)
            && !destination.Encrypted)
        {
            flags.Add("--insecure-no-password");
        }
        // Cloud destinations: we DELIBERATELY do not pin rclone retry
        // knobs here. Code review caught the previous "retries=1 +
        // low-level-retries=1" shape as a silent-failure footgun — a
        // single transient HTTP 503 from a B2/S3 throttle burst
        // (a documented condition that's expected to retry within
        // seconds) would fail the cell on first attempt and the
        // orchestrator's outer cascade would re-run restic from
        // scratch, repeating 99 packs because of one transient on
        // pack 100. Per direction: transient errors should retry
        // forever (with a wall-clock cap that's only reached under
        // genuine problems, never under normal load). Rclone's
        // defaults (3 outer retries + 10 low-level with exponential
        // backoff) handle that already. Two layers:
        //   • rclone (transient, sub-minute): blip → seconds → ok.
        //   • orchestrator cascade + grace period (persistent,
        //     hours/days): network down → Skipped → grace window →
        //     escalate to Failed.
        // Leaving rclone's defaults intact lets each layer do its job.
        return flags;
    }

    /// <summary>Where a plan's exclude file lives: the engine's per-computer
    /// work folder (<see cref="EngineWorkPaths"/>), beside its other files.</summary>
    internal static string ExcludeFilePath(string planId) => Path.Combine(EngineWorkPaths.Root, "filters", planId + ".txt");

    /// <summary>Writes the backup's Filters text, unchanged but for unticked
    /// folders that hold this source (<see cref="PickerExclusions.For"/>), as the plan's
    /// exclude file, which restic reads at the start of each run. Unchanged
    /// contents are not rewritten.</summary>
    internal static string WriteExcludeFile(string planId, string? filtersText, CancellationToken ct = default)
    {
        var path = ExcludeFilePath(planId);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var bytes = new System.Text.UTF8Encoding(false).GetBytes(AccentedNames.InRules(filtersText ?? ""));
        if (File.Exists(path) && FileAccessRetry.Get(() => File.ReadAllBytes(path), path, ct: ct).AsSpan().SequenceEqual(bytes)) return path;
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        File.WriteAllBytes(temporary, bytes);
        try { FileAccessRetry.Run(() => File.Move(temporary, path, overwrite: true), path, ct: ct); }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
        return path;
    }

    /// <summary>Restic-side <c>backup</c> command flags derived from
    /// the user's per-backup toggles. Windows-only flags are guarded
    /// behind <see cref="Services.Platform.PlatformInfo.IsWindows"/>
    /// so a portable Backspace install running on macOS/Linux doesn't
    /// pass them through and trip restic's "unknown flag" error.
    /// </summary>
    /// <param name="ownShadowCopy">False when the backup reads a shadow copy
    /// it was given (<c>--snapshot-map</c>, U382): restic makes none.</param>
    internal static List<string> BuildBackupFlags(Backup backup, bool ownShadowCopy = true)
    {
        // Restic's separate counting walk only feeds its totals: it looks up
        // every file and folder a second time and cost as much CPU as the
        // backup walk on C: (252 s against 110 s without it, U145, 5 November
        // 2026). Backspace lists the source itself in seconds and shows that
        // total instead (BackupLiveProgress). The snapshot is the same.
        var flags = new List<string> { "--no-scan" };
        if (Services.Platform.PlatformInfo.IsWindows)
        {
            if (backup.UseVss && ownShadowCopy)
            {
                flags.Add("--use-fs-snapshot");
                // Windows makes one snapshot at a time, and restic retries
                // while another is being made, until this deadline (2 minutes
                // by default). With several backups starting together (U156)
                // a backup must wait its turn, never fall back to no snapshot.
                flags.Add("-o");
                flags.Add("vss.timeout=" + VssSnapshotGate.ResticTimeout);
            }
            if (backup.ExcludeCloudFiles)
                flags.Add("--exclude-cloud-files");
        }
        // macOS: official restic skips File Provider files kept only in the
        // cloud (SF_DATALESS) with the same flag (U334). Linux has no such files.
        else if (Services.Platform.PlatformInfo.IsMacOS && backup.ExcludeCloudFiles)
            flags.Add("--exclude-cloud-files");
        // Bandwidth throttling. Restic exposes --limit-upload (KiB/s)
        // and --limit-download as global flags accepted either before
        // or after the subcommand. The model field is KB/s, restic
        // wants KiB/s — close enough (≈2.4% delta) to pass the user's
        // number through verbatim rather than confuse them with
        // base-2 conversion. The repository's options carry both
        // limits for every command (BuildRepoFlagsForBackup).
        if (backup.BandwidthLimitKBps > 0)
        {
            flags.Add("--limit-upload");
            // InvariantCulture so a tr-TR or fr-FR system doesn't emit a
            // grouping separator the moment the value crosses 1000 KBps —
            // restic's KiB/s parser rejects "1,024".
            flags.Add(backup.BandwidthLimitKBps.ToString(System.Globalization.CultureInfo.InvariantCulture));
        }
        return flags;
    }

    private static string Slug(string input)
    {
        var chars = new char[input.Length];
        var n = 0;
        foreach (var c in input)
        {
            if (char.IsLetterOrDigit(c) || c == '-' || c == '_') chars[n++] = char.ToLowerInvariant(c);
            else if (c == ' ' || c == '/' || c == '\\' || c == '.') chars[n++] = '-';
            // skip anything else
        }
        var s = new string(chars, 0, n);
        // Collapse runs of '-' and trim
        while (s.Contains("--")) s = s.Replace("--", "-");
        return s.Trim('-');
    }

    private static string ShortHash(string s)
    {
        // 8-char hex of SHA-256, lowercase. Deterministic, collision-
        // safe-enough for "one source path per plan" within a user's
        // own config. Plan IDs collide only if two different source
        // paths hash to the same 32 bits, which doesn't happen in any
        // realistic single-user config.
        using var sha = System.Security.Cryptography.SHA256.Create();
        var bytes = sha.ComputeHash(System.Text.Encoding.UTF8.GetBytes(s ?? ""));
        return Convert.ToHexString(bytes, 0, 4).ToLowerInvariant();
    }
}
