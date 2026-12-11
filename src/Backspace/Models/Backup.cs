using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Serialization;

namespace Backspace.Models;

/// <summary>
/// A backup = one or more source folders + one or more destinations + policy.
///
/// Multi-source semantics: each entry in <see cref="SourcePaths"/>
/// becomes its own (source × destination × storageName) plan, whose id
/// labels its snapshots — see <see cref="Services.ResticEngine.MakePlanId"/>.
/// The orchestrator loops over sources × destinations, so a backup
/// named "computer" with sources
/// <c>[C:\Users\me\Documents, C:\Users\me\Pictures]</c> and one
/// Dropbox destination produces two plans (sharing one restic repo)
/// but one scheduled run. Per-source retention applies correctly
/// because restic's snapshot.tags carry the plan id.
/// </summary>
/// <summary>
/// Which UI mode the user last opened this backup's editor in. Used by
/// the unified BackupCreationWindow to re-open in the same mode the
/// user committed in last time, so Edit doesn't toss them between Easy
/// and Advanced mid-task. Easy = the 3-step wizard; Advanced = the
/// tabbed editor with all the knobs. Default Advanced for backups
/// created before this field existed (their schedule may include
/// Advanced-only settings the Easy mode wouldn't reproduce faithfully).
/// </summary>
public enum BackupEditMode
{
    Advanced = 0,
    Easy = 1,
}

public sealed class Backup : IJsonOnDeserialized
{
    /// <summary>True when any destination is reached over the network
    /// (cloud, S3, a network share or a UNC path). A destination that can't
    /// be found counts as needing it, which is the safe side (U044).</summary>
    public bool NeedsNetwork(System.Collections.Generic.IEnumerable<Destination> destinations) =>
        Targets.Any(t => TargetNeedsNetwork(t, destinations));

    /// <summary>Every destination is reached over the network: with none on
    /// this computer, the backup has nothing to do offline or on a metered
    /// connection (U226).</summary>
    public bool OnlyNetwork(System.Collections.Generic.IEnumerable<Destination> destinations) =>
        Targets.Count > 0 && Targets.All(t => TargetNeedsNetwork(t, destinations));

    public static bool TargetNeedsNetwork(BackupTarget target, System.Collections.Generic.IEnumerable<Destination> destinations) =>
        destinations.FirstOrDefault(d => d.Id == target.DestinationId) is not { } d || DestinationNeedsNetwork(d);

    /// <summary>Cloud, S3, SFTP and network shares (a UNC path) need the network.</summary>
    public static bool DestinationNeedsNetwork(Destination d) => NeedsNetworkOverride?.Invoke(d) ?? (
        d.Kind is not (DestinationKind.LocalFolder or DestinationKind.ExternalDrive)
        || (d.PathOrSubpath ?? "").StartsWith(@"\\", StringComparison.Ordinal));

    /// <summary>A run of only these destinations (TargetKey), the parts a
    /// pause or the network left (U226); null for the whole backup. Never saved.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    internal IReadOnlyCollection<string>? OnlyTargets { get; set; }

    /// <summary>Tests: a folder on this computer treated as a network destination.</summary>
    internal static Func<Destination, bool?>? NeedsNetworkOverride;

    /// <summary>"destination id/storage name": how a waiting destination is named (U226).</summary>
    public static string TargetKey(string destinationId, string? storageName) =>
        destinationId + "/" + (string.IsNullOrEmpty(storageName) ? "default" : storageName).ToLowerInvariant();

    public string Id { get; set; } = Guid.NewGuid().ToString("N");

    /// <summary>Settings saved by a newer version that this one doesn't know,
    /// kept as they are and written back with the rest (U378 audit), so
    /// going back to an older version and forward again loses none.</summary>
    [System.Text.Json.Serialization.JsonExtensionData] public Dictionary<string, System.Text.Json.JsonElement>? UnknownSettings { get; set; }

    /// <summary>Last edit mode used. See <see cref="BackupEditMode"/>.</summary>
    public BackupEditMode LastEditMode { get; set; } = BackupEditMode.Advanced;

    /// <summary>
    /// User-facing display name. Free-form text — the user can set
    /// this to anything (including spaces and punctuation) up to
    /// <see cref="MaxNameLength"/> chars. Filesystem-embedded usages
    /// (repo / log directory names, scheduled-task names) sanitise
    /// independently via <c>AppPaths.Sanitize</c>; the snapshot id
    /// (per-storage tag passed to restic) is derived from <see cref="SnapshotIdSeed"/>
    /// (locked at first save) so a rename here doesn't fork the
    /// snapshot chain. The user reported that the prior regex-locked
    /// shape was replacing spaces with underscores on every save
    /// when they renamed; that normalisation was wrong for a
    /// purely-display field.
    /// </summary>
    public string Name { get; set; } = "";

    /// <summary>
    /// Hard cap on <see cref="Name"/> length. 255 matches the typical
    /// filesystem max-segment length on Windows / macOS / Linux —
    /// even though we sanitise into a derived path, keeping the user
    /// input under the same cap means the on-screen text never
    /// exceeds what could survive a round-trip into a directory name.
    /// </summary>
    public const int MaxNameLength = 255;

    /// <summary>
    /// Immutable seed for the engine's plan/snapshot id. Set ONCE at
    /// backup creation from the initial name (sanitised) and never
    /// updated thereafter, so a rename of <see cref="Name"/> doesn't
    /// silently fork a new snapshot chain on the storage and orphan
    /// every prior revision. Restic groups snapshots by tag, so
    /// keeping the tag (= plan id derived from this seed) stable
    /// across renames preserves history.
    /// <para>
    /// Empty string is the legacy/migration value: backups created
    /// before this field existed have no seed, and the engine
    /// falls back to the current Name for those — preserving their
    /// existing chain. The first edit of a legacy backup populates
    /// this field from the then-current Name so subsequent renames
    /// are safe.
    /// </para>
    /// </summary>
    public string SnapshotIdSeed { get; set; } = "";

    /// <summary>
    /// Returns true iff <paramref name="name"/> is acceptable as a
    /// display Name: non-empty after trimming and within
    /// <see cref="MaxNameLength"/> chars. The legacy regex
    /// (<c>^[A-Za-z0-9_-]+$</c>) was relaxed when the Name became
    /// purely-display — filesystem and snapshot-id consumers do their
    /// own sanitisation downstream.
    /// </summary>
    public static bool IsValidName(string? name) =>
        !string.IsNullOrWhiteSpace(name) && name.Trim().Length <= MaxNameLength;

    /// <summary>
    /// Coerce an arbitrary string into a valid Backup.Name: whitespace
    /// becomes '_', non-letter / non-digit / non-(_-) characters are
    /// dropped, leading/trailing '_' or '-' trimmed, empty result falls
    /// back to "my-backup". Idempotent for already-valid names.
    /// Use this anywhere <see cref="Name"/> is set from outside the
    /// regex-enforcing UI editor.
    /// </summary>
    public static string SanitizeName(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "my-backup";
        var chars = new System.Text.StringBuilder(raw.Length);
        foreach (var ch in raw.Trim())
        {
            if (char.IsLetterOrDigit(ch)) chars.Append(ch);
            else if (ch == '-' || ch == '_') chars.Append(ch);
            else if (char.IsWhiteSpace(ch)) chars.Append('_');
            // anything else is dropped silently
        }
        var clean = chars.ToString().Trim('_', '-');
        return clean.Length == 0 ? "my-backup" : clean;
    }

    /// <summary>
    /// Absolute paths to back up. At least one is required; the editor UI
    /// enforces that. Order matters only cosmetically (the list displays
    /// and iterates in this order). Each path becomes its own
    /// plan id (<c>&lt;backup-id&gt;-&lt;dest-id&gt;-&lt;storage&gt;-&lt;hash(source)&gt;</c>),
    /// so renaming the backup keeps history while adding a source
    /// starts a fresh plan beside the existing ones.
    /// </summary>
    public List<string> SourcePaths { get; set; } = new();

    public List<BackupTarget> Targets { get; set; } = new();

    public string FiltersText { get; set; } = "";

    /// <summary>Recommended exclusions the person chose not to add or remove
    /// when Backspace's lists changed (U057). Not suggested again.</summary>
    public List<string> IgnoredRecommendationChanges { get; set; } = new();

    /// <summary>Whether changes to Backspace's recommended lists reach this
    /// backup's ticked groups by themselves (U165): applied when settings
    /// load, by the app and by the background service, hidden suggestions
    /// excepted. On for a backup set up only through Easy mode; opening
    /// Advanced mode from Easy turns it off, and Advanced > Filters >
    /// Recommended can turn it on again. Off: the card offers the changes
    /// as "New filter suggestions" and nothing changes until the person
    /// accepts them.</summary>
    public bool AutoApplyRecommendations { get; set; }

    // ---- common options (surfaced up front in the UI) ----

    /// <summary>
    /// 0 means "auto" — the runner picks a good value per destination kind
    /// (1 for Local / External / Network, 4 for cloud/S3). Any non-zero
    /// value is treated as a user-chosen global override that applies to
    /// every target in the fan-out. Per-target granularity still lives on
    /// <see cref="BackupTarget.ThreadsOverride"/>.
    /// </summary>
    public int Threads { get; set; } = 0;

    /// <summary>Volume Shadow Copy — defaults on so backups of system
    /// drives capture open files (Outlook PSTs, locked databases,
    /// running browser profiles). Windows-only; the flag is harmless
    /// on Unix where restic ignores it. Auto-elevation through
    /// <see cref="Services.VssElevationCoordinator"/> handles the UAC
    /// dance for users running the GUI unelevated.</summary>
    public bool UseVss { get; set; } = true;

    /// <summary>Explicit acceptance of incomplete locked-file coverage when
    /// Windows snapshots cannot be used. Older disabled configurations need
    /// acknowledgement before their next run; they are never silently accepted.</summary>
    public bool VssDisabledAcknowledged { get; set; }

    /// <summary>
    /// Skip cloud-only / "online-only" placeholder files (OneDrive
    /// Files-On-Demand, Dropbox cloud-only, iCloud optimised storage)
    /// instead of downloading them on the fly during backup.
    /// Defaults <c>true</c> because the alternative — silently pulling
    /// gigabytes of cloud content onto the local disk every backup —
    /// is a worse default for almost every user. Off when the user
    /// genuinely wants to mirror Dropbox / OneDrive into a second
    /// destination (then the files get materialised at backup time so
    /// restic can read their contents).
    /// </summary>
    public bool ExcludeCloudFiles { get; set; } = true;

    /// <summary>
    /// Keep policy as a list of "interval:age" pairs — e.g.
    /// "0:700 30:365 7:90 1:14" reads as "keep all snapshots
    /// up to 700 days old, then thin to one every 30 days back
    /// to 365 days, one every 7 days back to 90, one a day back
    /// to 14". 0 in the interval slot means exhaustive. The
    /// migrator parses this same shape from imported Duplicacy
    /// configs; the engine maps it onto restic's keep options
    /// (<see cref="Services.KeepPolicyRules"/>, U172).
    /// </summary>
    public string KeepPolicy { get; set; } = "0:365 30:90 7:30 1:7";

    /// <summary>
    /// Cadence for the prune (forget + repack) pass.
    /// • <c>null</c> = run inline after every backup (the cheap default
    ///   for small repos).
    /// • non-null = independent cadence; a separate OS-scheduler task
    ///   fires at the configured frequency and runs prune for this
    ///   backup. Inline post-backup prune is then suppressed.
    /// Power users typically graduate from inline to weekly off-hours
    /// once the repo grows past the point where prune is longer than
    /// the backup itself.
    /// </summary>
    public BackupSchedule? PruneSchedule { get; set; }

    /// <summary>The backup's checks, one entry per check, each with its own
    /// frequency and conditions (U179, 10 November 2026). Settings saved
    /// before then have none: <see cref="IJsonOnDeserialized.OnDeserialized"/>
    /// converts their single check into entries.</summary>
    public List<BackupCheck> Checks { get => _checks ??= new(); set => _checks = value; }
    private List<BackupCheck>? _checks;

    // ---- the single check of settings saved before U179 ----
    // Read, converted into Checks and never written again. Both the app and
    // the background service's strict reader must still load them.

    [JsonPropertyName("checkSchedule"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public BackupSchedule? LegacyCheckSchedule { get; set; }
    [JsonPropertyName("checkRestoreFiles"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool LegacyCheckRestoreFiles { get; set; }
    [JsonPropertyName("restoreCheckOptions"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Services.TestRestoreOptions? LegacyRestoreCheckOptions { get; set; }

    void IJsonOnDeserialized.OnDeserialized()
    {
        if (_checks is null)
        {
            _checks = BackupCheck.FromLegacy(LegacyCheckSchedule, CheckReadDataSample, LegacyCheckRestoreFiles, LegacyRestoreCheckOptions);
            CheckReadDataSample = false;
        }
        LegacyCheckSchedule = null; LegacyCheckRestoreFiles = false; LegacyRestoreCheckOptions = null;
    }

    /// <summary>What the engine reads to decide whether to check right after a
    /// backup: null makes it run a check inside the backup. Checks are entries
    /// the orchestrator runs (U179), so this is never null for a saved backup.
    /// Engine compatibility only, until the engine stops reading it (U175);
    /// tests of that engine path may still set it to null.</summary>
    [JsonIgnore]
    public BackupSchedule? CheckSchedule { get; set; } = ChecksRunSeparately;
    internal static readonly BackupSchedule ChecksRunSeparately = new() { Frequency = ScheduleFrequency.Monthly };

    /// <summary>Set on the copy of a backup given to the engine for one check:
    /// true for a data sample or a full data read, false for a structure check.
    /// Also the old "read a sample of stored data" setting, read once and
    /// converted (U179); never written for a saved backup.</summary>
    [JsonPropertyName("checkReadDataSample"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool CheckReadDataSample { get; set; }

    /// <summary>The data the engine reads for one check, at most: the data
    /// sample's limit, or <see cref="long.MaxValue"/> for a full data read.
    /// Set on the engine's copy only (U179); null for the engine's own limit
    /// (1% of the stored data, up to 1 GiB).</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public long? DataCheckLimitBytes { get; set; }

    /// <summary>The check's name in its log ("Data check (1 GiB sample)"):
    /// set on the engine's copy only, never saved (U233).</summary>
    [JsonIgnore]
    public string? CheckTitle { get; set; }

    /// <summary>Stop if the network becomes metered mid-run (watchdog): the
    /// backup's and its checks' and cleanup's runs.</summary>
    public bool AbortOnMeteredNetwork { get; set; } = true;

    /// <summary>Don't start on a metered connection: the backup's network
    /// destinations, its checks and cleanup wait for an unmetered one. Set
    /// with <see cref="AbortOnMeteredNetwork"/> as one setting, "Run only
    /// while on an unmetered connection" (U226).</summary>
    public bool WaitForUnmeteredNetwork { get; set; } = true;

    // ---- advanced options (collapsed by default in the UI) ----

    /// <summary>Average chunk size in bytes. Dead in the restic
    /// engine path — restic owns chunk sizing through its
    /// own --pack-size knob; the field stays in the model for
    /// backwards-compatible config-file load only.</summary>
    public int? ChunkSize { get; set; }

    /// <summary>Max chunk size in bytes.</summary>
    public int? MaxChunkSize { get; set; }

    /// <summary>Min chunk size in bytes.</summary>
    public int? MinChunkSize { get; set; }

    /// <summary>Bandwidth cap in KB/s (0 = unlimited). Surfaces as -limit-rate.</summary>
    public int BandwidthLimitKBps { get; set; } = 0;

    /// <summary>Removed (U171): free-text engine arguments, never passed to
    /// the engine since 1.0. Settings that still hold the field are read and
    /// it is discarded: the background service refuses unknown fields, and
    /// it never runs arbitrary engine arguments as Windows. Never written.</summary>
    [JsonPropertyName("extraBackupArgs")]
    public string? RemovedExtraBackupArgs { set { } }

    // ---- schedule ----

    public BackupSchedule Schedule { get; set; } = new();

    // ---- monitoring ----

    /// <summary>Healthchecks.io check slug/UUID assigned to this backup. Null if none.</summary>
    public string? HealthcheckId { get; set; }
    /// <summary>Exact ping URL returned by the management API, including self-hosted endpoints.</summary>
    public string? HealthcheckPingUrl { get; set; }
    /// <summary>Every integration of the Healthchecks.io project (its email
    /// included) is on for this backup's check (U210).</summary>
    public bool HealthcheckChannelsAssigned { get; set; }
    /// <summary>Ping address of the Healthchecks.io check for this backup's
    /// checks (U211); null when there is none.</summary>
    public string? HealthcheckChecksPingUrl { get; set; }

    public bool Enabled { get; set; } = true;

    public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;
    public DateTime? LastRunStartUtc { get; set; }
    public DateTime? LastRunEndUtc { get; set; }
    public BackupRunStatus LastRunStatus { get; set; } = BackupRunStatus.NeverRun;
    public string? LastRunSummary { get; set; }

    /// <summary>
    /// Wall-clock UTC of the last run whose status was Success or
    /// Warning. Drives the "tolerable-skip grace period" reference
    /// clock: a run that ends Skipped (drive offline, NAS unreachable)
    /// stays orange until <see cref="SkipNotificationGraceDays"/> have
    /// elapsed since this timestamp — at which point the run is
    /// followed by a warning notification so the user notices something's
    /// wrong rather than tuning out the orange.
    ///
    /// Null = never succeeded. New backups start with this as null;
    /// the grace clock uses <see cref="CreatedUtc"/> as the fallback
    /// reference, so a brand-new backup that never works gets the
    /// same grace window as a once-working one.
    ///
    /// Updated by the orchestrator when a run finishes Success or
    /// Warning. Reset of the grace period (auto on success or manual
    /// via the "I'll be away" button) flows through this field plus
    /// <see cref="SkipNotificationGraceResetUtc"/>.
    /// </summary>
    public DateTime? LastSuccessUtc { get; set; }

    /// <summary>
    /// How many days of consecutive Skipped runs the orchestrator
    /// tolerates before warning about the next Skipped run. The stored
    /// status remains Skipped. Per-backup because backups have
    /// different urgency: a daily photo-backup probably wants a tight
    /// 1-2 day window, a weekly cold-storage probably wants a month.
    /// Default 7 covers the common case of "user travels for the
    /// weekend"; users can dial up or down per backup in Easy Mode.
    ///
    /// 0 = no grace (Skipped notifications are immediately eligible).
    /// </summary>
    public int SkipNotificationGraceDays { get; set; } = 7;

    /// <summary>
    /// Manual "restart the grace period" timestamp — set when the user
    /// clicks "Reset grace period" in Easy Mode before a known absence
    /// ("away 2 weeks, my grace is only 7 days"). The effective grace
    /// reference is <c>max(LastSuccessUtc, SkipNotificationGraceResetUtc, CreatedUtc)</c>
    /// so a manual reset extends the window without faking a success
    /// (which would corrupt run-history accounting).
    ///
    /// Null = never manually reset; the natural last-success clock
    /// applies. Auto-cleared (logically) the next time a real success
    /// updates <see cref="LastSuccessUtc"/> past this timestamp.
    /// </summary>
    public DateTime? SkipNotificationGraceResetUtc { get; set; }

    /// <summary>
    /// Wall-clock UTC of the most recent notification the orchestrator
    /// fired for this backup, regardless of severity. Used together
    /// with <see cref="LastNotifiedStatus"/> by the daily-cap path so
    /// a status TRANSITION (Success→Failed) always breaks through the
    /// 24h dedupe — code-review caught the previous "single timestamp,
    /// any severity" shape silently suppressing a Failed toast at 17:00
    /// after a Success at 09:00.
    /// </summary>
    public DateTime? LastNotificationFiredUtc { get; set; }

    /// <summary>
    /// The <see cref="BackupRunStatus"/> recorded at the same moment
    /// as <see cref="LastNotificationFiredUtc"/>. The daily-cap path
    /// suppresses only when the NEW status equals this (or is "less
    /// severe" — a Success notification after a previously-suppressed
    /// Failed should still break through, because that's the "we're
    /// back" signal). Null = never notified; treat as "any new status
    /// is a transition" so the first ever notification always fires.
    /// </summary>
    public BackupRunStatus? LastNotifiedStatus { get; set; }

    /// <summary>
    /// Per-source bytes-on-disk reported by the engine after the last
    /// successful run (restic's summary "Added to the repository: X bytes"
    /// folded into a per-source figure by the orchestrator),
    /// keyed by source path. Surfaced inline next to each source on the
    /// BackupCard so the user can see at a glance which paths are big.
    /// Cleared when a source is removed from <see cref="SourcePaths"/>;
    /// stale entries for paths the user removed don't render anywhere.
    /// </summary>
    public Dictionary<string, long> SourceLastSizeBytes { get; set; } = new();

    /// <summary>Computers this backup ran on before this one took it over,
    /// and how long their backups are kept (U355, U367).</summary>
    public List<EarlierComputer> EarlierComputers { get; set; } = new();

    // ---- verify (test-restore drill) ----

    /// <summary>
    /// When the last completed restore comparison ran, manually or
    /// automatically. Null = no completed comparison. The card combines
    /// this with saved repository checks and the configured check cadence.
    /// </summary>
    public DateTime? LastVerifyUtc { get; set; }

    /// <summary>
    /// True if the last drill restored every sampled file successfully
    /// AND every byte-comparable file matched its source. Null = never
    /// verified. False = drill detected a problem; the user should
    /// re-run and inspect <see cref="LastVerifySummary"/>.
    /// </summary>
    public bool? LastVerifyPass { get; set; }

    /// <summary>
    /// One-line user-facing summary of the last drill outcome —
    /// "Restored 10 of 10 files, all byte-identical" or
    /// "2 of 10 files failed: …". Surfaced in the Dashboard tile.
    /// </summary>
    public string? LastVerifySummary { get; set; }
    public bool LastVerifyWasSample { get; set; }

    // ---- grace-period helpers (tolerable-skip handling) ----

    /// <summary>
    /// Reference timestamp the grace-period clock starts from. The
    /// effective "we last knew this backup was healthy" moment is the
    /// latest of: last successful run, manual grace reset, and
    /// CreatedUtc as a fallback for never-run backups. Computed
    /// rather than persisted so a stale field can't desync from the
    /// three real timestamps.
    /// </summary>
    [JsonIgnore]
    public DateTime SkipGraceReferenceUtc
    {
        get
        {
            var t = CreatedUtc;
            if (LastSuccessUtc is { } s && s > t) t = s;
            if (SkipNotificationGraceResetUtc is { } r && r > t) t = r;
            return t;
        }
    }

    /// <summary>
    /// True iff a Skipped run AT <paramref name="nowUtc"/> should stay
    /// quiet (grace active) before warning notifications become eligible. Pure
    /// function of model state; tested independently of the
    /// orchestrator. <see cref="SkipNotificationGraceDays"/> of 0
    /// disables grace entirely (every Skipped is eligible for notification).
    /// </summary>
    public bool IsWithinSkipGrace(DateTime nowUtc)
    {
        if (SkipNotificationGraceDays <= 0) return false;
        var elapsed = nowUtc - SkipGraceReferenceUtc;
        return elapsed.TotalDays < SkipNotificationGraceDays;
    }

    /// <summary>The last run stored everything it could reach and only its
    /// network destinations waited (RunRecord.OnlyNetworkWaits). Read from
    /// the run history for the tray; never saved.</summary>
    [JsonIgnore]
    public bool LastRunOnlyNetworkWaits { get; set; }

    /// <summary>When the quiet period for skipped runs ends; null without one.</summary>
    [JsonIgnore]
    public DateTime? SkipGraceEndsUtc => SkipNotificationGraceDays <= 0 ? null : SkipGraceReferenceUtc.AddDays(SkipNotificationGraceDays);

    /// <summary>
    /// A run skipped for a cause the quiet period tolerates (a drive not
    /// plugged in, no network, on battery), or one whose network
    /// destinations waited for the network, within that period: nothing
    /// warns about it, neither a notification nor the card, the Backups
    /// banner or the tray (B027, owner's original notes: "a grace period
    /// number of days selector setting to ignore skipped backups"; U269,
    /// 27 November 2026: "The goal was to not annoy user with warnings if
    /// an external drive is not plugged in (up until the grace period)").
    /// Afterwards it warns as a skip, never as a failure (B029).
    /// </summary>
    public bool IsQuietSkip(BackupRunStatus status, bool onlyNetworkWaits, DateTime nowUtc)
        => (status == BackupRunStatus.Skipped || status == BackupRunStatus.Warning && onlyNetworkWaits) && IsWithinSkipGrace(nowUtc);

    /// <summary>As <see cref="IsQuietSkip(BackupRunStatus, bool, DateTime)"/>,
    /// counting from <paramref name="knownSuccessUtc"/> too: the window's copy
    /// of the settings has no run results when the background service runs
    /// the backups, so the period counted from the backup's creation and a
    /// skip after yesterday's success warned (U289).</summary>
    public bool IsQuietSkip(BackupRunStatus status, bool onlyNetworkWaits, DateTime nowUtc, DateTime? knownSuccessUtc)
        => (status == BackupRunStatus.Skipped || status == BackupRunStatus.Warning && onlyNetworkWaits)
        && SkipNotificationGraceDays > 0 && nowUtc < SkipGraceEndsAt(knownSuccessUtc);

    /// <summary>When the quiet period ends, counting from <paramref name="knownSuccessUtc"/> too.</summary>
    public DateTime? SkipGraceEndsAt(DateTime? knownSuccessUtc)
        => SkipNotificationGraceDays <= 0 ? null
        : (knownSuccessUtc is { } s && s > SkipGraceReferenceUtc ? s : SkipGraceReferenceUtc).AddDays(SkipNotificationGraceDays);

    /// <summary>
    /// Both editors always offer grace configuration, including before
    /// the first skipped run and after a window expires. The timestamp
    /// is retained for callers of the original visibility predicate;
    /// only notification suppression uses <see cref="IsWithinSkipGrace"/>.
    /// </summary>
    public bool ShouldShowGraceBlock(DateTime nowUtc) => true;

    /// <summary>
    /// True iff the orchestrator must suppress a notification for
    /// <paramref name="newStatus"/>. Cap suppresses only when the
    /// new status is the SAME as the last notified status AND we
    /// fired within the last 24h. Status TRANSITIONS — Success→Failed,
    /// Failed→Skipped, Skipped→Failed, etc. — always break through
    /// so the user sees state changes (the original "single
    /// timestamp, any severity" cap silently swallowed a Failed
    /// notification at 17:00 after a Success at 09:00; code-review
    /// flagged it as a real silent-failure footgun).
    /// </summary>
    /// <summary>Scheduled to run more than once a day: every few hours.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool RunsSeveralTimesADay => Schedule switch
    {
        { Frequency: ScheduleFrequency.Hourly, HourlyInterval: > 0 and < 24 } => true,
        { Frequency: ScheduleFrequency.Custom, CustomUnit: ScheduleUnit.Hours, CustomEvery: > 0 and < 24 } => true,
        _ => false,
    };

    public bool IsWithinNotificationDailyCap(DateTime nowUtc, BackupRunStatus newStatus, TimeZoneInfo? zone = null)
    {
        if (LastNotificationFiredUtc is not { } last) return false;
        // First fire of a NEW status always breaks through; cap only
        // kicks in for repeats of the same status within 24h.
        // Upgrade scenario: pre-LastNotifiedStatus build left
        // LastNotificationFiredUtc populated but the status field
        // null. ROUND-3 attempted to handle this by treating null
        // as "cap active for 24h" — but that REINTRODUCED the
        // original silent-failed-after-success footgun for upgrades
        // (a Success notification pre-upgrade silenced a Failed
        // notification 2h after upgrade). Round-4 reverses: when
        // LastNotifiedStatus is null we don't know what the prior
        // severity was, so we BREAK THROUGH. The worst case is one
        // duplicate toast on the first post-upgrade run — strictly
        // less bad than swallowing a real Failed transition.
        if (LastNotifiedStatus is not BackupRunStatus prev) return false;
        if (prev != newStatus) return false;
        // Only a backup that runs several times a day is held to one message
        // per result per day. A daily, weekly or rarer backup tells you of
        // every run: any daily cap (24 hours, then a calendar day) swallowed
        // a daily run sooner or later, when it ended earlier than the day
        // before or the day before ran past midnight (owner, 8 and 9
        // December 2026).
        if (!RunsSeveralTimesADay) return false;
        // One per calendar day where the computer is.
        zone ??= TimeZoneInfo.Local;
        var today = TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(nowUtc, DateTimeKind.Utc), zone).Date;
        var thatDay = TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(last, DateTimeKind.Utc), zone).Date;
        return today == thatDay && (nowUtc - last).TotalHours < 24;
    }
}

public sealed class BackupTarget
{
    /// <summary>FK into AppConfig.Destinations by Destination.Id.</summary>
    public string DestinationId { get; set; } = "";

    /// <summary>
    /// Storage label that distinguishes targets when one backup
    /// fans out to several destinations. Defaults to "default";
    /// the engine layer maps (DestinationId, StorageName) onto a
    /// single repo id, so two targets pointing at the
    /// same Destination with different StorageNames produce two
    /// distinct repo chains. Imported from the equivalent "name"
    /// field in legacy yaml storage[] arrays.
    /// </summary>
    public string StorageName { get; set; } = "default";

    /// <summary>Per-target thread override. Null = inherit Backup.Threads.</summary>
    public int? ThreadsOverride { get; set; }
}

public enum BackupRunStatus
{
    NeverRun,
    Running,
    Success,
    Skipped,
    Warning,
    Failed,
}
