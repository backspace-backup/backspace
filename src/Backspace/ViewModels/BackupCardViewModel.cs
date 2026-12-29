using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Backspace.Models;
using Backspace.Services;
using Backspace.Localization;

namespace Backspace.ViewModels;

/// <summary>
/// Standardised "what you need to know about one backup at a glance"
/// view-model. Powers both the unified Backups view (status + actions +
/// live progress) and the Restore wizard's pick-a-backup step (no
/// progress, no actions).
///
/// One VM per backup row. Subscribes to <see cref="BackupProgressService.Updated"/>
/// while a run is in flight and projects per-source progress into the
/// observable bag the UI binds to. Disposed eagerly when the parent
/// list refreshes — see <see cref="Dispose"/>.
/// </summary>
public sealed partial class BackupCardViewModel : ObservableObject, IDisposable
{
    private readonly bool _showActions;
    private readonly bool _showProgress;
    private readonly Action<string>? _progressHandler;
    private readonly Services.WebDav.ISnapshotMountRegistry? _mountRegistry;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(MountActionLabel))]
    [NotifyPropertyChangedFor(nameof(MountTooltip))]
    [NotifyPropertyChangedFor(nameof(CanMountOrUnmount))]
    [NotifyPropertyChangedFor(nameof(MountedLine))]
    [NotifyPropertyChangedFor(nameof(ShowMountLine))]
    private string? _mountedDrive;

    /// <summary>A run you started waits for AC power or an unmetered
    /// connection: "Run now anyway" starts it at once (U226).</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanRunAnyway))]
    private string _runAnywayTip = "";

    public bool CanRunAnyway => RunAnywayTip.Length > 0;

    /// <summary>What the mounted drive shows ("7 Nov 2026 14:30", "3 revisions", U162).</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(MountedLine))]
    private string? _mountedDescription;

    /// <summary>What the mount in progress is doing, from the click until the
    /// drive is ready (U158); null otherwise.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsMounting))]
    [NotifyPropertyChangedFor(nameof(MountActionLabel))]
    [NotifyPropertyChangedFor(nameof(MountTooltip))]
    [NotifyPropertyChangedFor(nameof(CanMountOrUnmount))]
    [NotifyPropertyChangedFor(nameof(ShowMountLine))]
    private string? _mountProgress;

    /// <summary>Why the last mount failed, shown on the card until the next
    /// attempt or until dismissed.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowMountLine))]
    private string? _mountError;

    /// <summary>How far the mount in progress has got, 0-100, when it can be
    /// estimated from the revisions' file counts (U166); null keeps the bar
    /// moving without a percentage.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasMountPercent))]
    [NotifyPropertyChangedFor(nameof(MountPercentValue))]
    [NotifyPropertyChangedFor(nameof(MountPercentLabel))]
    private int? _mountPercent;

    public bool HasMountPercent => MountPercent is not null;
    public double MountPercentValue => MountPercent ?? 0;
    public string MountPercentLabel => MountPercent is { } p ? $"{p}%" : "";

    public bool IsMounting => MountProgress is not null;
    public string MountActionLabel => IsMounting ? Tr.Get("Code_BackupCard_Mounting") : MountedDrive is null ? Tr.Get("Code_BackupCard_Mount") : Tr.Get("Code_BackupCard_Unmount");
    /// <summary>Explorer, Finder or the file manager (U333).</summary>
    internal static string FileManager => Services.Platform.PlatformInfo.IsWindows ? Tr.Get("Code_BackupCard_Explorer") : Services.Platform.PlatformInfo.IsMacOS ? Tr.Get("Code_BackupCard_Finder") : Tr.Get("Code_BackupCard_TheFileManager");
    public string OpenMountedLabel => Services.Platform.PlatformInfo.IsWindows ? Tr.Get("Code_BackupCard_OpenInExplorer") : Services.Platform.PlatformInfo.IsMacOS ? Tr.Get("Code_BackupCard_OpenInFinder") : Tr.Get("Code_BackupCard_OpenFolder");
    public string MountTooltip => IsMounting ? Tr.Format("Code_BackupCard_MountingTheRevisionsYouChose", FileManager)
        : MountedDrive is null
        ? HasRestorableRun ? Tr.Format("Code_BackupCard_ChooseARevisionThenBrowse", FileManager) : NothingToRestoreTooltip
        : Tr.Format("Code_BackupCard_UnmountYourSnapshotsStaySafely", MountedDrive);
    /// <summary>Mount needs something stored; Unmount is always possible,
    /// even while a backup runs (it only adds a new snapshot, U159).</summary>
    public bool CanMountOrUnmount => !IsMounting && (MountedDrive is not null || HasRestorableRun);
    public string MountedLine => MountedDrive is null ? "" : Tr.Format("Code_BackupCard_MountedAsReadOnlyBackspace", MountedDrive, (MountedDescription is { } shows ? $" ({shows})" : ""));
    public bool ShowMountLine => IsMounting || MountedDrive is not null || MountError is not null;

    public string Id { get; }
    public Backup Snapshot { get; private set; }
    private readonly LogStore _logs;
    private readonly Services.BackgroundServiceActivity? _backgroundActivity;
    internal string? BackgroundRunId { get; private set; }
    private string? _lastBackgroundResult;
    [ObservableProperty] private BackupRunStatus _displayedRunStatus;
    [ObservableProperty] private DateTime? _displayedRunEndUtc;

    [ObservableProperty] private string _name = "";
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(RunIconClass))] private string _statusClass = "idle";
    [ObservableProperty] private string _statusLabel = Tr.Get("Code_BackupCard_Idle");
    [ObservableProperty] private string _lastRunLabel = Tr.Get("Code_BackupCard_ReadingHistory");
    [ObservableProperty] private string _nextRunLabel = "";
    [ObservableProperty] private string _verifyLabel = Tr.Get("Code_BackupCard_NoChecksRecorded");
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(HealthTileClass))] private string _verifyClass = "never";
    /// <summary>The Backup health tile's tone: running while a check runs (U197).</summary>
    public string HealthTileClass => ShowsHealthActivity ? "running" : VerifyClass;
    [ObservableProperty] private string _verifyDetails = Tr.Get("Code_BackupCard_TheFirstCheckWillAppear");
    [ObservableProperty] private string _checkScopeLabel = "";
    private IReadOnlyList<BackupCheckEntry> _checkEntries = Array.Empty<BackupCheckEntry>();
    private IReadOnlyList<RunRecord> _checkRuns = Array.Empty<RunRecord>();
    private bool _checkHistoryLoaded;
    private readonly TaskCompletionSource _checkHistoryRead = new(TaskCreationOptions.RunContinuationsAsynchronously);
    /// <summary>Done once the card has read its check history (or failed to):
    /// before that, its Backup health is "loading". The tray menu waits for it.</summary>
    internal Task CheckHistoryRead => _checkHistoryRead.Task;
    private int _checkGeneration;
    private bool _checkHistoryReadFailed;
    /// <summary>A history that could not be read is read again after this (U433).</summary>
    internal static TimeSpan HistoryRetry = TimeSpan.FromSeconds(10);
    private const int FailuresBeforeSaid = 3;
    private int _historyReadFailures;
    /// <summary>The card does not know its last run yet (U433): its history
    /// is still being read, or could not be, and the settings have nothing
    /// recent. It says so; it never says "Never run" for it, and nothing is
    /// flagged as missed or never backed up.</summary>
    private bool _historyUnread;
    internal bool HistoryUnread => _historyUnread;
    /// <summary>
    /// Tone class for the NEXT-row badge. "scheduled" when the backup
    /// has auto-run enabled (accent blue clock); "manual" when only
    /// run-on-demand (gray pause). The card's metadata strip uses this
    /// in lockstep with StatusClass / VerifyClass to drive an icon-led
    /// row design where the user can read "ok / fail / scheduled" at a
    /// glance without parsing the value text.
    /// </summary>
    [ObservableProperty] private string _nextRunClass = "scheduled";
    private CardRun _run;
    /// <summary>A run is registered: going, or queued (<see cref="IsQueued"/>).</summary>
    public bool IsRunning => _run != CardRun.None;

    /// <summary>The one place this card starts, queues or ends a run (U461):
    /// queued and running were set apart, and a check that ended while queued
    /// left "Queued" on a card where nothing ran.</summary>
    internal void SetRun(CardRun run)
    {
        var was = _run;
        if (was == run) return;
        _run = run;
        if (run != CardRun.Queued) QueuedReason = "";
        if (was == CardRun.Queued || run == CardRun.Queued)
        {
            OnPropertyChanged(nameof(IsQueued));
            QueuedChanged(run == CardRun.Queued);
        }
        if (was == CardRun.None || run == CardRun.None)
        {
            OnPropertyChanged(nameof(IsRunning)); OnPropertyChanged(nameof(IsBackingUp));
            RunningChanged(run != CardRun.None);
        }
    }
    /// <summary>What the running operation is: "backup", "check" or
    /// "prune" (a check run through the background service, U183).</summary>
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(IsBackingUp), nameof(RunningLabel))] private string _runningOperation = "backup";
    /// <summary>A backup is running: only then do the progress bar and the
    /// sources' percentages mean something (a check reads the storage).</summary>
    public bool IsBackingUp => IsRunning && RunningOperation == "backup";
    /// <summary>Which check runs now ("Sample test restore (2 of 2)"), U183.</summary>
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(RunningLabel))] private string _runningActivity = "";
    /// <summary>The running check's step ("Reading the data sample · 12 of 64
    /// packs"), its destination, and its share done, -1 unknown (U198).</summary>
    [ObservableProperty] private string _runningActivityStep = "";
    [ObservableProperty] private string _runningActivityWhere = "";
    [ObservableProperty] private double _runningActivityPercent = -1;
    partial void OnRunningOperationChanged(string value) => NotifyCheckState();
    partial void OnRunningActivityChanged(string value) => NotifyCheckState();
    partial void OnRunningActivityStepChanged(string value) => NotifyCheckState();
    partial void OnRunningActivityWhereChanged(string value) => NotifyCheckState();
    partial void OnRunningActivityPercentChanged(double value) => NotifyCheckState();

    /// <summary>A check runs (U197): it shows under Backup health, with its
    /// progress, and Last backup keeps the last backup's result.</summary>
    public bool IsChecking => IsRunning && RunningOperation == "check";
    /// <summary>Last backup says Running: a backup or a cleanup runs, not a check.</summary>
    public bool ShowsRunInLastBackup => IsActuallyRunning && !IsChecking;
    public bool ShowsCheckProgress => IsChecking && !IsQueued || ShowsTestRestore;
    /// <summary>A test restore you started (not a scheduled check) shows like
    /// a check: under Backup health, with its bar and step (U205).</summary>
    public bool ShowsTestRestore => IsVerifying && !IsChecking && _testSession is not null;
    /// <summary>Backup health shows something running: a check or a test restore.</summary>
    public bool ShowsHealthActivity => IsChecking || ShowsTestRestore;
    /// <summary>Stop shows for a run, and for a test restore, which is
    /// stopped here now that Restores doesn't list it (U205).</summary>
    public bool ShowsStop => IsRunning || ShowsTestRestore;

    /// <summary>"Data check (1 of 2) · 7 min" (U197, U221): the check's sizes
    /// are in the hover.</summary>
    public string CheckRunLabel
    {
        get
        {
            if (ShowsTestRestore && _testSession is { } test)
                return Tr.Format("Code_BackupCard_RestoreCheck", (test.IsPaused ? Tr.Get("Code_BackupCard_Paused") : ""), Elapsed(UtcNow() - test.StartedUtc));
            // Short, the reason in the hover, as for Last backup (U203, owner,
            // 12 November 2026: "it should show the reason on hover").
            if (IsQueued) return Tr.Format("Code_BackupCard_Queued", (RunningActivity.Length > 0 ? Tr.Shown(ShortCheckName(RunningActivity)) : Tr.Get("Code_BackupCard_Check")));
            // The check's name alone beside the turning icon: "Data check (1 of
            // 2) · 7 min", never "Checking · Data check" (U197: "check twice").
            var what = RunningActivity.Length > 0 ? Tr.Shown(ShortCheckName(RunningActivity)) : Tr.Get("Code_BackupCard_Checking");
            return RunStartedUtc is { } started ? what + " · " + Elapsed(UtcNow() - started - QueuedTime()) : what;
        }
    }

    /// <summary>"Data check (1 GiB sample) (1 of 2)" → "Data check (1 of 2)":
    /// the card line names the check; its size is in the hover. "(all data)"
    /// stays: it is what kind of data check it is (U221).</summary>
    internal static string ShortCheckName(string activity)
        => System.Text.RegularExpressions.Regex.Replace(activity, @" \((?:[0-9.,]+ ?[KMGT]i?B[^)]*|[0-9.,]+%[^)]*)\)", "");

    /// <summary>The step under the check's bar; with several destinations,
    /// which one.</summary>
    public string CheckStepLine => RunningActivityWhere.Contains(" of ", StringComparison.Ordinal) && RunningActivityStep.Length > 0
        ? RunningActivityWhere + " · " + RunningActivityStep
        : RunningActivityStep;
    public bool CheckProgressKnown => RunningActivityPercent >= 0;
    public double CheckPercent => Math.Max(0, RunningActivityPercent);

    /// <summary>Everything about the running check, on hover (U198).</summary>
    public string CheckTooltip
    {
        get
        {
            var lines = new List<string> { RunningActivity.Length > 0 ? Tr.Shown(RunningActivity) : Tr.Get("Code_BackupCard_ACheck") };
            if (IsQueued && QueuedReason.Length > 0) lines.Add(Tr.Format("Code_BackupCard_Queued2", Tr.Shown(QueuedReason)));
            if (RunningActivityWhere.Length > 0) lines.Add(Tr.Format("Code_BackupCard_On", Tr.Shown(RunningActivityWhere)));
            if (RunningActivityStep.Length > 0) lines.Add(Tr.Shown(RunningActivityStep));
            if (CheckProgressKnown) lines.Add(Tr.Format("Code_BackupCard_AboutOfThisCheckDone", RunningActivityPercent.ToString("0", System.Globalization.CultureInfo.CurrentCulture)));
            // Queued or running, never both; the time is this check's (U288,
            // owner 30 November 2026: "the hover text is completely bogus").
            if (IsQueued) { }
            else if (ShowsTestRestore && _testSession is { } test) lines.Add(Tr.Format("Code_BackupCard_RunningFor", Elapsed(UtcNow() - test.StartedUtc)));
            else if (RunStartedUtc is { } started) lines.Add(Tr.Format("Code_BackupCard_RunningFor", Elapsed(UtcNow() - started - QueuedTime())));
            lines.Add("");
            lines.Add(CheckExplanation(RunningActivity));
            // This check's own latest result, not the tile's.
            if (Snapshot.Checks.Where(c => RunningActivity.StartsWith(c.Title, StringComparison.Ordinal)).OrderByDescending(c => c.Title.Length).FirstOrDefault() is { } check)
                lines.Add(Tr.Format("Code_BackupCard_ItsLatestResult", Tr.Shown(BackupCheckHistory.LatestOf(Snapshot, check, _checkEntries, UtcNow()))));
            return string.Join("\n", lines);
        }
    }

    internal static string CheckExplanation(string activity) =>
        activity.StartsWith("Structure check", StringComparison.Ordinal)
            ? Tr.Get("Code_BackupCard_IsTheBackupCompleteReads")
        : activity.StartsWith("Data check (all data)", StringComparison.Ordinal)
            ? Tr.Get("Code_BackupCard_IsTheStoredDataIntact")
        : activity.StartsWith("Data check", StringComparison.Ordinal)
            ? Tr.Get("Code_BackupCard_IsTheStoredDataIntact2")
        : activity.StartsWith("Restore check", StringComparison.Ordinal)
            ? Tr.Get("Code_BackupCard_CanYourFilesComeBack")
        : Tr.Get("Code_BackupCard_ChecksThisBackupsStoredData");

    private void NotifyCheckState()
    {
        OnPropertyChanged(nameof(IsChecking));
        OnPropertyChanged(nameof(ShowsTestRestore));
        OnPropertyChanged(nameof(ShowsHealthActivity));
        OnPropertyChanged(nameof(ShowsStop));
        OnPropertyChanged(nameof(HealthTileClass));
        OnPropertyChanged(nameof(ShowsRunInLastBackup));
        OnPropertyChanged(nameof(ShowsCheckProgress));
        OnPropertyChanged(nameof(CheckRunLabel));
        OnPropertyChanged(nameof(CheckStepLine));
        OnPropertyChanged(nameof(CheckProgressKnown));
        OnPropertyChanged(nameof(CheckPercent));
        OnPropertyChanged(nameof(CheckTooltip));
    }
    [ObservableProperty] private bool _isVerifying;
    /// <summary>True while the run is registered (IsRunning) but
    /// parked on the orchestrator's per-destination queue waiting
    /// for a sibling backup to free up the storage. The card's
    /// top-right indicator swaps "Running…" for "Queued…" when this
    /// is true so the user can see at a glance which of the two
    /// states the backup is actually in. Set by
    /// <see cref="SetQueuedReason"/>; cleared by it once the gate
    /// releases.</summary>
    public bool IsQueued => _run == CardRun.Queued;
    [ObservableProperty] private double _overallPercent;
    /// <summary>
    /// Phase chip text shown next to the Overall progress bar while
    /// running — "Backing up", "Pruning", "Checking", etc.
    /// Without this, a backup that finished uploading but was still
    /// in its post-pass prune/check phase looked stuck at 100% with
    /// no explanation. Empty when idle, populated by
    /// <see cref="ApplyProgressSnapshot"/>.
    /// </summary>
    [ObservableProperty] private string _currentPhaseLabel = "";
    /// <summary>What the running backup is doing, shown beside its progress
    /// bar and in its tooltip: bytes and files done of the totals found so far,
    /// and the speed (U114, 3 November 2026).</summary>
    [ObservableProperty] private string _progressDetail = "";
    public string ProgressTooltip => (_serviceError is { } unreachable ? unreachable + Tr.Get("Code_BackupCard_LastKnown") : "")
        + Tr.Format("Code_BackupCard_PercentDone", OverallPercent.ToString("0.0", System.Globalization.CultureInfo.CurrentCulture))
        + (WholeDetail.Length > 0 ? Tr.Get("Code_BackupCard_AllSources") + Tr.Shown(WholeDetail).Replace(" · ", "\n") + "\n" : "")
        + (ProgressDetail.Length > 0 ? "\n" + Tr.Shown(ProgressDetail).Replace(" · ", "\n") : "")
        // Why the data uploaded is much less than the changed files backed up (U155).
        + (ProgressDetail.Contains("uploaded", StringComparison.Ordinal) || ProgressDetail.Contains("changed files", StringComparison.Ordinal)
            ? "\n\n" + UploadNote : "");

    internal static string UploadNote => Tr.Get("Code_BackupCard_OnlyDataTheBackupDoesnt");
    partial void OnOverallPercentChanged(double value) => OnPropertyChanged(nameof(ProgressTooltip));
    partial void OnProgressDetailChanged(string value) { OnPropertyChanged(nameof(ProgressTooltip)); OnPropertyChanged(nameof(ProgressCardLine)); }

    /// <summary>The whole backup's progress, with several sources (U315,
    /// owner, 5 December 2026: "the summary progress line should not only talk
    /// about the first source ... There is already a progress bar on top of
    /// each source"): "123 of ~980 GB · about 1d 4h left". Which source runs shows above
    /// it (owner: "we can clearly see above which source is not at 100%");
    /// each source's own figures stay on hover.</summary>
    [ObservableProperty] private string _wholeDetail = "";
    partial void OnWholeDetailChanged(string value) { OnPropertyChanged(nameof(ProgressTooltip)); OnPropertyChanged(nameof(ProgressCardLine)); }

    /// <summary>The card's short form of <see cref="ProgressDetail"/> (U193,
    /// 11 November 2026): the line had grown to two lines with the hover
    /// saying the same. A one-source backup says what one with several sources
    /// says (U324, owner, 5 December 2026: "files processed vs total files, and
    /// size processed vs total size, speed if meaningful ..., time left"; U417,
    /// 19 December 2026): the files checked, the size read of the source's
    /// (or, once known, the changes backed up), the upload's speed while data
    /// is sent, and the time left. The amount uploaded stays on hover.</summary>
    public string ProgressCardLine => Tr.Shown(WholeDetail.Length > 0 ? WholeDetail : CardLine(ProgressDetail));

    internal static string CardLine(string detail)
    {
        var parts = new List<string>();
        foreach (var part in (detail ?? "").Split(" · "))
        {
            // The percentage is beside the bar, the action above it.
            // What a resumed first backup is doing stays on hover (U396, owner,
            // 14 December 2026: the line settled in U315 has no room for it).
            if (part is "Backing up" or Services.BackupLiveProgress.RereadingText
                || (part.EndsWith('%') && double.TryParse(part[..^1], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out _)))
                continue;
            // A bare time ("Preparing the backup · 45s"): the time the run has
            // taken is already beside "Running" above, counted from the same
            // start; two clocks a few seconds apart said the same thing (U259).
            if (System.Text.RegularExpressions.Regex.IsMatch(part, @"^\d+[smhd]( \d+[smh])?$")) continue;
            // "181 MB of new data uploaded, 2.0 MB/s": the speed (U417).
            if (part.Contains("of new data uploaded", StringComparison.Ordinal))
            {
                if (Services.BackupLiveProgress.SpeedOf(part) is { } speed) parts.Add(speed);
                continue;
            }
            var text = part;
            // "453,437 of 600,000+ files checked (120 of ~224 GB)": the size
            // read of the source's, on its own (U417). A size alone ("~164 GB",
            // the source's once the changes are counted, or what was read so
            // far) stays on hover: the changes backed up follow.
            string? size = null;
            if ((text.Contains("files checked (", StringComparison.Ordinal) || text.Contains("files backed up (", StringComparison.Ordinal)) && text.EndsWith(')'))
            {
                var open = text.LastIndexOf(" (", StringComparison.Ordinal);
                var inner = text[(open + 2)..^1];
                if (inner.Contains(" of ", StringComparison.Ordinal)) size = inner;
                text = text[..open];
            }
            // "1.2 of ~25 GB changed files backed up" → "1.2 of ~25 GB of changes backed up".
            if (text.EndsWith(" changed files backed up", StringComparison.Ordinal))
                text = text[..^" changed files backed up".Length] + " of changes backed up";
            if (text.Length > 0) parts.Add(text);
            if (size is not null) parts.Add(size);
        }
        return string.Join(" · ", parts);
    }
    public string OperationPhaseLabel => IsRunning && IsVerifying ? Tr.Get("Code_BackupCard_TestingRestoredFiles") : Tr.Shown(CurrentPhaseLabel);
    partial void OnCurrentPhaseLabelChanged(string value) => OnPropertyChanged(nameof(OperationPhaseLabel));

    /// <summary>
    /// Tooltip shown on the Delete button (and used as the running-state
    /// branch by the per-action tooltip properties below). Empty string
    /// when the backup is idle so Avalonia hides the tooltip altogether
    /// for Delete (the trash icon + "Delete" label is unambiguous on its
    /// own — no idle hover hint is needed).
    /// </summary>
    public string RunningActionTooltip => IsRunning
        ? Tr.Get("Code_BackupCard_ThisBackupIsCurrentlyRunning")
        : "";

    /// <summary>Hover hint for the Edit button. While running, explain
    /// why it's locked. While idle, briefly state what Edit opens — the
    /// previous binding reused <see cref="RunningActionTooltip"/>, which
    /// is empty when idle and rendered as an empty grey rectangle on
    /// hover.</summary>
    public string EditTooltip => IsRunning
        ? Tr.Get("Code_BackupCard_WhileItRunsItsSettings")
        : Tr.Get("Code_BackupCard_EditThisBackupsNameSchedule");

    /// <summary>Hover hint for the Restore Files button. Same idle/running
    /// split as <see cref="EditTooltip"/>.</summary>
    public string RestoreFilesTooltip => IsRunning
        ? RunningActionTooltip
        : !HasRestorableRun ? NothingToRestoreTooltip
        : Tr.Get("Code_BackupCard_RestoreFilesFromAPrevious");

    /// <summary>Whether this backup has stored anything to restore, mount or
    /// browse: an earlier success, or a run in which at least one source
    /// reached a destination. A backup that never ran has nothing yet (U079,
    /// 2 November 2026), and neither does one whose only runs failed:
    /// local_d, whose destination isn't connected, offered Mount and Restore
    /// (4 November 2026).</summary>
    /// <summary>Something is stored: from the settings, the run shown, or the
    /// run history. Not only from the run shown: a card opened while its
    /// backup runs has no run shown yet, and said "No checks yet: nothing
    /// backed up so far" (U287).</summary>
    public bool HasRestorableRun => Snapshot.LastSuccessUtc is not null || _displayedRunStoredSomething || RestorableRuns.Any(Snapshot, _checkRuns)
        // Not known yet is not "nothing stored" (U433): the destination's own list decides.
        || _historyUnread;

    private bool _displayedRunStoredSomething;
    /// <summary>The last completed run's result as the tile showed it, kept
    /// while a new run is under way: the banner judges health by it (U379).</summary>
    private BackupRunStatus _completedRunStatus = BackupRunStatus.NeverRun;

    /// <summary>Mount and Restore files: idle and with something stored.</summary>
    public bool CanUseSnapshots => !IsRunning && HasRestorableRun;

    public static string NothingToRestoreTooltip => Tr.Get("Code_BackupCard_NothingToRestoreYetThis");

    partial void OnDisplayedRunEndUtcChanged(DateTime? value) => RaiseSnapshotAvailability();
    partial void OnDisplayedRunStatusChanged(BackupRunStatus value)
    {
        RaiseSnapshotAvailability();
        // Retry and View logs follow the run shown: told only before it was
        // set, a backup that ended with warnings while the tile was already
        // orange showed neither until something else changed (owner, 2
        // December 2026: "the View logs/retry buttons didn't show up at first").
        OnPropertyChanged(nameof(ShowRunWarnLogs)); OnPropertyChanged(nameof(ShowRunActions));
    }

    private void RaiseSnapshotAvailability()
    {
        OnPropertyChanged(nameof(HasRestorableRun));
        OnPropertyChanged(nameof(CanUseSnapshots));
        OnPropertyChanged(nameof(RestoreFilesTooltip));
        OnPropertyChanged(nameof(MountTooltip));
        OnPropertyChanged(nameof(CanMountOrUnmount));
        OnPropertyChanged(nameof(TestRestoreEnabled));
        OnPropertyChanged(nameof(TestRestoreTooltip));
    }

    /// <summary>Hover hint for the Delete button. Earlier the button bound
    /// to <see cref="RunningActionTooltip"/> directly — empty when idle,
    /// which Avalonia rendered as an empty grey tooltip rectangle on
    /// hover. Same idle/running split as <see cref="EditTooltip"/>: when
    /// running, surface the "stop first" explanation; when idle, briefly
    /// describe what Delete will do so the user has a clear sense of the
    /// destructive scope before they click.</summary>
    public string DeleteTooltip => IsRunning
        ? Tr.Get("Code_BackupCard_RemovingThisBackupWaitsUntil")
        : Tr.Get("Code_BackupCard_RemoveThisBackupAndDelete");

    /// <summary>Negated form of <see cref="IsRunning"/> for XAML bindings
    /// — Avalonia's binding-path parser refuses <c>!IsRunning</c> when
    /// it sits after a complex parent-relative path
    /// (<c>$parent[ItemsControl].((vm:Foo)DataContext).!IsRunning</c>),
    /// which is exactly how the Destinations ItemsControl reaches up to
    /// the card's IsRunning flag. Bind to this instead.</summary>
    public bool CanEditWhileIdle => !IsRunning;

    /// <summary>More stays available while the backup runs (U360, owner 10
    /// December 2026): only Remove backup waits for the run to end.</summary>
    public string MoreActionsTooltip => CanEditWhileIdle ? Tr.Get("Code_BackupCard_EditSettingsChangeTheOrder")
        : Tr.Get("Code_BackupCard_ItsSettingsOpenReadOnly");

    /// <summary>
    /// Populated by the parent <see cref="BackupsViewModel"/> when
    /// another currently-running backup shares one of this card's
    /// destinations — restic serialises writes to a single repository,
    /// so two backups racing on the same target risk corrupting the
    /// snapshot chain. Empty string when there's no conflict (the Run
    /// button is enabled). Surfaced as a tooltip on the disabled Run
    /// button so the user understands WHY they're blocked, instead of
    /// the previous silent-disable behaviour.
    /// </summary>
    [ObservableProperty] private string _runBlockedReason = "";

    /// <summary>True iff Run-now is allowed: the backup itself isn't
    /// running AND no sibling run is holding a destination this backup
    /// also targets. Drives the Run button's IsEnabled gate.</summary>
    public bool CanRunNow => !IsRunning && string.IsNullOrEmpty(RunBlockedReason);

    /// <summary>Tooltip shown on the Run button — the conflict reason
    /// when blocked, otherwise a brief description so a hover on the
    /// idle button explains what it does.</summary>
    public string RunNowTooltip => string.IsNullOrEmpty(RunBlockedReason)
        ? Tr.Get("Code_BackupCard_StartABackupRunNow")
        : RunBlockedReason;

    partial void OnRunBlockedReasonChanged(string value)
    {
        OnPropertyChanged(nameof(CanRunNow));
        OnPropertyChanged(nameof(RunNowTooltip));
        OnPropertyChanged(nameof(RetryRunTooltip));
    }

    /// <summary>A running backup blocks starting a separate check, but
    /// its automatic restore comparison can always be opened to view progress.</summary>
    public bool TestRestoreEnabled => !IsVerifying && !IsRunning && HasRestorableRun;
    /// <summary>"Verify" (U213): this backup's checks now, or another once.
    /// A running test restore is followed and stopped on the card (U205).</summary>
    public string TestRestoreActionLabel => Tr.Get("Code_BackupCard_Verify");
    public string TestRestoreTooltip => IsVerifying
        ? Tr.Get("Code_BackupCard_ARestoreCheckIsRunning")
        : IsRunning
        ? Tr.Get("Code_BackupCard_AvailableOnceThisBackupIs")
        : !HasRestorableRun ? NothingToRestoreTooltip
        : Tr.Get("Code_BackupCard_RunThisBackupsChecksNow");

    /// <summary>Positive-named negation of <see cref="IsRunning"/>. The
    /// per-source SourceLine bindings inside an ItemsControl can't use
    /// <c>!$parent[...].IsRunning</c> — Avalonia's parser doesn't accept
    /// the leading <c>!</c> after a $parent indexer (the user has been
    /// bitten by this before; see the Avalonia binding-negation memory
    /// note). Exposing the negated form as its own observable property
    /// makes the SourceLine "show size after backup ends" binding
    /// trivial.</summary>
    public bool IsIdle => !IsRunning;

    /// <summary>True iff the orchestrator picked up the run AND has
    /// already cleared the destination queue, i.e. the backup is
    /// actually executing backup work (not parked waiting). Drives the
    /// card's top-right "Running…" inline indicator; the alternative
    /// state, <see cref="IsQueued"/>, drives a parallel "Queued…"
    /// indicator. Mutually-exclusive within IsRunning=true.</summary>
    public bool IsActuallyRunning => IsRunning && !IsQueued;

    private void RunningChanged(bool value)
    {
        if (!value) _serviceError = null; // the next run starts with no stale "not responding"
        OnPropertyChanged(nameof(CanEditWhileIdle));
        OnPropertyChanged(nameof(MissedSchedule));
        OnPropertyChanged(nameof(ShowRunWarnLogs)); OnPropertyChanged(nameof(ShowRunActions));
        OnPropertyChanged(nameof(MoreActionsTooltip));
        OnPropertyChanged(nameof(CanUseSnapshots));
        OnPropertyChanged(nameof(RunningActionTooltip));
        OnPropertyChanged(nameof(EditTooltip));
        OnPropertyChanged(nameof(RestoreFilesTooltip));
        OnPropertyChanged(nameof(DeleteTooltip));
        OnPropertyChanged(nameof(TestRestoreEnabled));
        OnPropertyChanged(nameof(TestRestoreTooltip));
        OnPropertyChanged(nameof(CanRetryCheck));
        OnPropertyChanged(nameof(RetryCheckTooltip));
        OnPropertyChanged(nameof(CanRunNow));
        OnPropertyChanged(nameof(IsIdle));
        OnPropertyChanged(nameof(IsActuallyRunning));
        OnPropertyChanged(nameof(OperationPhaseLabel));
        NotifyCheckState();
        if (!value) { RunStartedUtc = null; RunningActivityStep = ""; RunningActivityWhere = ""; RunningActivityPercent = -1; }
        UpdateElapsedTimer();
    }
    private void QueuedChanged(bool value)
    {
        OnPropertyChanged(nameof(LastRunDetail));
        // The time running leaves out the time spent queued (U156).
        if (value) _queuedSinceUtc ??= UtcNow();
        else if (_queuedSinceUtc is { } since)
        {
            _queuedFor += UtcNow() - since;
            _queuedSinceUtc = null;
        }
        OnPropertyChanged(nameof(IsActuallyRunning));
        OnPropertyChanged(nameof(RunningLabel));
        NotifyCheckState();
        UpdateElapsedTimer();
    }

    private DateTime? _queuedSinceUtc;
    private TimeSpan _queuedFor;
    // What the background service reports its worker waited (U156).
    private TimeSpan? _reportedQueued;

    /// <summary>The run's time queued so far: from the background service,
    /// from this window's orchestrator, or as this card saw it.</summary>
    private TimeSpan QueuedTime()
    {
        if (_reportedQueued is { } reported) return reported;
        if (ServiceLocator.Orchestrator.IsRunning(Id)) return ServiceLocator.Orchestrator.QueuedTime(Id);
        return _queuedFor + (_queuedSinceUtc is { } since ? UtcNow() - since : TimeSpan.Zero);
    }

    /// <summary>When the run on screen started: the orchestrator's run or
    /// the background service's activity. Null when nothing runs.</summary>
    [ObservableProperty] private DateTime? _runStartedUtc;
    partial void OnRunStartedUtcChanged(DateTime? value)
    {
        // Another run (or none): its time queued starts from nothing.
        _queuedFor = TimeSpan.Zero;
        _reportedQueued = null;
        _queuedSinceUtc = IsQueued && value is not null ? UtcNow() : null;
        OnPropertyChanged(nameof(RunningLabel));
        UpdateElapsedTimer();
    }

    /// <summary>The clock for the time running; tests hold it still.</summary>
    internal Func<DateTime> UtcNow { get; set; } = () => DateTime.UtcNow;

    /// <summary>"Running · 12 min": how long the run has taken so far, live
    /// (U155, 7 November 2026), for desktop and background runs alike. Time
    /// spent queued, waiting for another backup, doesn't count (U156): the
    /// clock stands still while the card says "Queued: …".</summary>
    public string RunningLabel
    {
        get
        {
            // The service stopped answering: what it last said is in the hover (U264).
            if (_serviceError is not null) return Tr.Get("Code_BackupCard_ServiceNotResponding");
            var what = RunningOperation switch { "check" => Tr.Get("Code_BackupCard_Checking"), "prune" => Tr.Get("Code_BackupCard_CleaningUp"), _ => Tr.Get("Code_BackupCard_Running") };
            if (RunningOperation != "backup" && RunningActivity.Length > 0) what += " · " + Tr.Shown(RunningActivity);
            return RunStartedUtc is { } started ? what + " · " + Elapsed(UtcNow() - started - QueuedTime()) : what;
        }
    }

    /// <summary>"40s", "12m", "1h 5m".</summary>
    internal static string Elapsed(TimeSpan time) => HumanFormat.Rough(time);

    private Avalonia.Threading.DispatcherTimer? _elapsedTimer;

    /// <summary>Refreshes the time running every second, only while the
    /// card shows a run actually going.</summary>
    private void UpdateElapsedTimer()
    {
        // Nothing to start or stop: no trip to the window's thread (a card
        // disposed off it posted one each time, even in a process without a
        // window, where it failed on GitHub's Windows run).
        if (_elapsedTimer is null && (_disposed || !IsActuallyRunning || RunStartedUtc is null)) return;
        if (!Avalonia.Threading.Dispatcher.UIThread.CheckAccess())
        {
            Avalonia.Threading.Dispatcher.UIThread.Post(UpdateElapsedTimer);
            return;
        }
        if (!_disposed && IsActuallyRunning && RunStartedUtc is not null)
        {
            _elapsedTimer ??= new Avalonia.Threading.DispatcherTimer(TimeSpan.FromSeconds(1), Avalonia.Threading.DispatcherPriority.Background,
                (_, _) => { OnPropertyChanged(nameof(RunningLabel)); if (IsChecking) { OnPropertyChanged(nameof(CheckRunLabel)); OnPropertyChanged(nameof(CheckTooltip)); } });
            _elapsedTimer.Start();
        }
        else _elapsedTimer?.Stop();
    }
    partial void OnIsVerifyingChanged(bool value)
    {
        OnPropertyChanged(nameof(CanRetryCheck));
        OnPropertyChanged(nameof(RetryCheckTooltip));
        OnPropertyChanged(nameof(TestRestoreEnabled));
        OnPropertyChanged(nameof(TestRestoreActionLabel));
        OnPropertyChanged(nameof(TestRestoreTooltip));
        OnPropertyChanged(nameof(OperationPhaseLabel));
        FollowTestRestore(value);
    }

    private ActiveRestoreSession? _testSession;

    /// <summary>A test restore you started shows on the card as it runs
    /// (U205): its progress comes from its session.</summary>
    private void FollowTestRestore(bool running)
    {
        Follow(running ? ServiceLocator.ActiveRestores?.RunningTestFor(Id) : null);
        ApplyTestSession();
    }

    private void Follow(ActiveRestoreSession? session)
    {
        if (!ReferenceEquals(session, _testSession))
        {
            if (_testSession is not null) _testSession.PropertyChanged -= OnTestSessionChanged;
            _testSession = session;
            if (session is not null) session.PropertyChanged += OnTestSessionChanged;
        }
    }

    private void OnTestSessionChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e) => ApplyTestSession();

    private void ApplyTestSession()
    {
        if (IsChecking)
        {
            if (_testSession is { } running && RunningActivity.Length > 0) ApplyCheckStep(running);
        }
        else
        {
            if (_testSession is { } s && IsVerifying)
            {
                RunningActivity = s.SourcePath;
                RunningActivityWhere = Destinations.Count == 1 ? Destinations[0].Name : "";
                RunningActivityStep = s.IsPaused || s.IsPausing || s.IsCancelling ? s.StatusLabel
                    : s.IsDownloading ? s.DownloadingLabel
                    : s.IsProgressIndeterminate ? Tr.Get("Code_BackupCard_PreparingTheFilesToRestore") : s.CheckingLabel;
                RunningActivityPercent = s.IsProgressIndeterminate ? -1 : s.PercentComplete * 100;
            }
            else if (!IsRunning)
            {
                RunningActivity = ""; RunningActivityStep = ""; RunningActivityWhere = ""; RunningActivityPercent = -1;
            }
        }
        NotifyCheckState();
    }

    /// <summary>Sources rendered as a scrollable per-row list. The row
    /// shows path + (when running) a thin progress bar.</summary>
    public ObservableCollection<SourceLine> Sources { get; } = new();

    /// <summary>Destinations rendered as small pills with the per-kind
    /// class icon + name. Each pill is clickable — opens the matching
    /// Edit Destination dialog. Backed by a per-pill VM so the icon
    /// can bind directly to the destination's Kind.</summary>
    public ObservableCollection<DestinationPill> Destinations { get; } = new();

    /// <summary>"1 DESTINATION" / "2 DESTINATIONS" — proper plural,
    /// upper-case so the BackupCard view renders it with the same
    /// label-caps style as SOURCES.</summary>
    public string DestinationsCountLabel =>
        Tr.Plural("Code_BackupCard_DESTINATIONS", Destinations.Count);

    /// <summary>"1 SOURCE" / "2 SOURCES" matching the destination
    /// counterpart — replaces the static SOURCES label so a singular
    /// source reads naturally.</summary>
    public string SourcesCountLabel =>
        Tr.Plural("Code_BackupCard_SOURCES", Sources.Count);

    /// <summary>Hover-tooltip text listing every destination on its own
    /// line — surfaced in the card by the consuming view.</summary>
    public string DestinationsTooltip => string.Join(Environment.NewLine, Destinations.Select(d => d.Name));

    /// <summary>Hover-tooltip text listing every source on its own line.</summary>
    public string SourcesTooltip => string.Join(Environment.NewLine, Sources.Select(s => s.Path));

    /// <summary>True iff the consuming view should render the action
    /// strip (Run/Stop/Edit/Test/Delete). False when this VM is used by
    /// the Restore wizard pick-step.</summary>
    public bool ShowActions => _showActions;

    /// <summary>True iff the consuming view should render live progress
    /// bars while a run is in flight. Restore wizard uses false; main
    /// list uses true.</summary>
    public bool ShowProgress => _showProgress;

    /// <param name="showActions">Wire Run / Stop / Edit / Delete / Test buttons.</param>
    /// <param name="showProgress">Subscribe to <see cref="BackupProgressService"/>
    /// and surface per-source live progress.</param>
    public BackupCardViewModel(Backup b, bool showActions, bool showProgress,
        Services.WebDav.ISnapshotMountRegistry? mountRegistry = null, LogStore? logs = null)
    {
        _logs = logs ?? ServiceLocator.Logs;
        Id = b.Id;
        Snapshot = b;
        _mountRegistry = mountRegistry ?? ServiceLocator.SnapshotMounts;
        if (_mountRegistry is not null)
        {
            _mountRegistry.Changed += OnMountChanged;
            MountedDrive = _mountRegistry.GetMountedDrive(Id);
            MountedDescription = _mountRegistry.GetMountedDescription(Id);
            MountProgress = _mountRegistry.GetMountProgress(Id);
            MountPercent = MountProgress is null ? null : _mountRegistry.GetMountPercent(Id);
        }
        _showActions = showActions;
        _showProgress = showProgress;
        Apply(b);
        if (ServiceLocator.Orchestrator.IsRunning(b.Id)) SetRunning();
        _backgroundActivity = ServiceLocator.BackgroundActivity;
        if (_backgroundActivity is not null)
        {
            _backgroundActivity.Changed += OnBackgroundActivity;
            OnBackgroundActivity();
        }

        // If the orchestrator's maintenance gate is currently held
        // (Erase / Wipe / Prune in progress), stamp the
        // RunBlockedReason on this card up-front. Without this, a
        // brand-new card created mid-maintenance (e.g. config change
        // adding a new backup right after the user clicked Erase)
        // would have an empty RunBlockedReason and the Run Now
        // button would be enabled — directly contradicting the
        // global "no backups during maintenance" contract. The
        // BackupsViewModel.OnMaintenanceStateChanged broadcaster
        // already covers cards that exist when maintenance starts;
        // this constructor branch covers cards that come into
        // existence DURING maintenance.
        if (ServiceLocator.Maintenance.IsActive)
        {
            var reason = ServiceLocator.Maintenance.CurrentReason;
            RunBlockedReason = string.IsNullOrEmpty(reason)
                ? Tr.Get("Code_BackupCard_AStorageMaintenanceTaskIs")
                : Tr.Format("Code_BackupCard_AStorageMaintenanceTaskIs2", reason);
        }

        // Note: this VM no longer subscribes to Orchestrator.RunStarted /
        // RunEnded itself. With N cards on screen, the previous per-card
        // subscription meant every event walked N delegates (each doing
        // an `if (backupId != Id) return;` early-return). The hosts —
        // <see cref="BackupsViewModel"/> for the unified list,
        // <see cref="RestoreViewModel"/> for the wizard's pick-step —
        // subscribe ONCE each and route the event to the matching card
        // by id, dropping multicast cost from O(N) to O(1).
        if (showProgress)
        {
            _progressHandler = OnProgressUpdated;
            ServiceLocator.Progress.Updated += _progressHandler;
            ApplyProgressSnapshot();
        }
    }

    /// <summary>"New filter suggestions: Review" (U165): Backspace's updated
    /// recommendations bring changes to a group this backup ticked, and the
    /// backup doesn't take them automatically.</summary>
    [ObservableProperty] private bool _hasFilterSuggestions;

    /// <summary>A computer this one took over (U355, U367): "STUDY-PC's last
    /// backup is kept until 10 June 2027 · about 48 GB of files", with Keep
    /// longer and Stop keeping it; empty when none is kept.</summary>
    [ObservableProperty] private string _earlierComputerLine = "";
    [ObservableProperty] private string _earlierComputerTooltip = "";
    [ObservableProperty] private bool _hasEarlierComputer;
    /// <summary>Two weeks or less before the end: said as a warning.</summary>
    [ObservableProperty] private bool _earlierComputerEndsSoon;

    private void ApplyEarlierComputer(Backup b)
    {
        var now = DateTime.UtcNow;
        if (Services.EarlierComputers.Shown(b, now) is not { } entry)
        {
            HasEarlierComputer = false;
            EarlierComputerLine = EarlierComputerTooltip = "";
            EarlierComputerEndsSoon = false;
            return;
        }
        EarlierComputerLine = Services.EarlierComputers.CardLine(b, entry, now);
        EarlierComputerTooltip = Services.EarlierComputers.AfterwardsText(b, entry, now);
        EarlierComputerEndsSoon = Services.EarlierComputers.EndsSoon(entry, now);
        HasEarlierComputer = true;
    }

    public void Apply(Backup b)
    {
        Snapshot = b;
        Name = b.Name;
        HasFilterSuggestions = Services.RecommendedFilters.HasSuggestions(b);
        ApplyEarlierComputer(b);

        // Sources column. Preserve existing entries by path so the
        // progress-bar binding doesn't flicker on each parent refresh.
        // Fast path: if the source list is identical to what we already
        // show, skip the rebuild entirely. The orchestrator's RunEnded
        // calls Apply(b) then Apply(record) back-to-back; without this
        // a 10-source backup fires 22 CollectionChanged events per run
        // for zero structural change.
        bool sourcesUnchanged =
            Sources.Count == b.SourcePaths.Count
            && SourcesMatch(Sources, b.SourcePaths);
        if (!sourcesUnchanged)
        {
            // Two sources can differ only by case on Linux: two rows.
            var existing = new Dictionary<string, SourceLine>(DownloadsRelocation.PathComparer);
            foreach (var s in Sources) existing.TryAdd(s.Path, s);
            Sources.Clear();
            foreach (var p in b.SourcePaths)
            {
                if (!existing.TryGetValue(p, out var line))
                    line = new SourceLine(p);
                Sources.Add(line);
            }
            OnPropertyChanged(nameof(SourcesTooltip));
            OnPropertyChanged(nameof(SourcesCountLabel));
        }

        // Per-source size labels from the last successful run. Always
        // refreshed (not just on structural change) so a Config.Changed
        // landing AFTER a successful run picks up the new sizes
        // immediately. SourceLine.SizeLabel uses HumanSize formatting
        // — empty string when no size has been captured yet so the
        // BackupCard doesn't render "(0 B)" for never-run backups.
        ApplySourceSizes(b);

        // Destinations column. Each pill carries the class kind so the
        // pill view can bind the per-kind icon, AND the destination id
        // so a click can open the matching Edit Destination dialog.
        // The tooltip is per-pill so hovering shows the actual location
        // (e.g. "Local folder · D:\Backups · Click to edit") instead of
        // the parent card's RunningActionTooltip, which is empty when
        // the backup is idle and rendered as a blank tooltip.
        // Same fast-path-skip as Sources above.
        var desiredPills = new List<DestinationPill>(b.Targets.Count);
        foreach (var t in b.Targets)
        {
            var d = ServiceLocator.Config.Current.Destinations.FirstOrDefault(x => x.Id == t.DestinationId);
            if (d is not null)
                // An external drive as Windows names it (U284): "\Backup\x (My Passport)".
                desiredPills.Add(new DestinationPill(d.Id, d.Name, d.Kind, BuildDestinationTooltip(d), d.ShownLocation));
            else
                desiredPills.Add(new DestinationPill(
                    "", "(missing)", DestinationKind.LocalFolder,
                    Tr.Get("Code_BackupCard_ThisDestinationHasBeenDeleted")));
        }
        if (!DestinationsMatch(Destinations, desiredPills))
        {
            // Carry over any in-flight PercentComplete by destination Id
            // so a Config.Changed-driven rebuild (e.g. tooltip refresh
            // because the underlying Destination's path was edited)
            // doesn't visibly snap the pill back to 0% mid-run before
            // the next progress flush. PercentComplete isn't part of
            // DestinationsMatch — we only rebuild on identity / kind /
            // tooltip changes, none of which invalidate the live
            // percent. Use TryAdd-style insertion so a (theoretically
            // impossible but defensively-handled) duplicate Id doesn't
            // throw — the first occurrence wins, matching the order
            // the user added the targets.
            var priorPct = new Dictionary<string, double>(StringComparer.Ordinal);
            foreach (var p in Destinations)
            {
                if (!string.IsNullOrEmpty(p.Id))
                    priorPct.TryAdd(p.Id, p.PercentComplete);
            }
            Destinations.Clear();
            foreach (var p in desiredPills)
            {
                if (!string.IsNullOrEmpty(p.Id) && priorPct.TryGetValue(p.Id, out var pct))
                    p.PercentComplete = pct;
                Destinations.Add(p);
            }
            OnPropertyChanged(nameof(DestinationsCountLabel));
            OnPropertyChanged(nameof(DestinationsTooltip));
        }

        // Status badges + labels. The status-icon class set drives both
        // the leading PathIcon (check / warn-triangle / x-circle / pause /
        // spinner / empty-circle) AND its colour via styled selectors —
        // single source of truth so renaming a class doesn't desync the
        // glyph from the tone.
        // Config changes (including refreshed cloud credentials) describe the
        // previous completed run. Keep the current Running/Queued state until
        // the orchestrator supplies its terminal RunRecord.
        if (!IsRunning)
        {
            ApplyStoredRunState(b);
        }
        NextRunLabel = ComputerClaim.RestoreOnly ? RestoreOnlyLabel
            : !b.Enabled
            ? Tr.Get("Code_BackupCard_ManualOnlyAutoRunIs")
            : b.Schedule.DescribeNextRun(DateTime.Now);
        NextRunClass = b.Enabled && !ComputerClaim.RestoreOnly ? "scheduled" : "manual";
        ApplyVerifyState(b);
    }

    public void ApplyVerifyState(Backup b, RunRecord? completedRun = null)
    {
        // A config refresh must not replace a known cancellation or failure
        // with the legacy LastVerify success while the disk read is pending.
        // RunAppended already supplies the persisted result; display it now.
        if (completedRun is { EndedUtc: not null } && completedRun.BackupId == Id)
            _checkRuns = _checkRuns.Where(r => r.Id != completedRun.Id).Append(completedRun).ToArray();
        ApplyStoredRunState(b);
        // Without the finished run in hand (the background service's runs),
        // the health waits for the history read below, a second at most:
        // recomputed now from the runs known before, local_c's tile said
        // "failed" (an earlier result) for a second, then "passed" (U291).
        if (completedRun is not null || !_checkHistoryLoaded)
        {
            _checkEntries = BackupCheckHistory.Entries(b, _checkRuns);
            RefreshCheckAge();
        }
        var generation = ++_checkGeneration;
        var logs = _logs;
        _ = Task.Run(() => logs.LoadTimelineByBackupId(Id)).ContinueWith(task =>
        {
            Avalonia.Threading.Dispatcher.UIThread.Post(() =>
            {
                if (_disposed || generation != _checkGeneration) return;
                if (!task.IsCompletedSuccessfully)
                {
                    // Said once in the log, not on every try.
                    if (_historyReadFailures++ == 0)
                        AppLogger.For<BackupCardViewModel>().Warning(task.Exception?.InnerException, "Could not read the history of {Name}; trying again every {Seconds} s", Name, HistoryRetry.TotalSeconds);
                    // A first failure is likely a moment's: the card keeps
                    // saying it reads, or what it knew.
                    _checkHistoryReadFailed = _historyReadFailures >= FailuresBeforeSaid;
                    _ = Task.Delay(HistoryRetry).ContinueWith(_ => Avalonia.Threading.Dispatcher.UIThread.Post(() =>
                    {
                        if (!_disposed && generation == _checkGeneration) ApplyVerifyState(Snapshot);
                    }), TaskScheduler.Default);
                    _checkHistoryRead.TrySetResult();
                    // What was read before stays (U433).
                    if (_checkHistoryLoaded || !_checkHistoryReadFailed) return;
                    ApplyStoredRunState(Snapshot);
                    VerifyLabel = Tr.Get("Code_BackupCard_CheckHistoryCouldNotBe"); VerifyClass = "stale";
                    VerifyIconClass = "stale";
                    VerifyDetails = Tr.Get("Code_BackupCard_TheSavedFilesWerePreserved");
                    return;
                }
                // A live service result may arrive before the history page
                // containing it. A slower disk read must not erase that result.
                _checkRuns = _checkRuns.Concat(task.Result.Where(r => !BackupTiming.InTheFuture(r, DateTime.UtcNow))).GroupBy(r => r.Id).Select(g => g.Last()).ToArray();
                _checkHistoryLoaded = true;
                _checkHistoryReadFailed = false;
                _historyReadFailures = 0;
                ApplyStoredRunState(Snapshot);
                _checkEntries = BackupCheckHistory.Entries(Snapshot, _checkRuns);
                RefreshCheckAge();
                _checkHistoryRead.TrySetResult();
            });
        });
    }

    private void ApplyStoredRunState(Backup saved)
    {
        if (IsRunning && !IsChecking) return;
        var ended = RestorableRuns.SinceErase(saved, _checkRuns).Where(r => r.BackupId == saved.Id && r.Kind == RunKind.Backup
            && r.EndedUtc is not null && r.EndedUtc >= r.StartedUtc
            && r.Status is BackupRunStatus.Success or BackupRunStatus.Warning or BackupRunStatus.Failed or BackupRunStatus.Skipped)
            .OrderByDescending(r => r.StartedUtc).ThenByDescending(r => r.EndedUtc).ToList();
        // A run you stopped is not an outcome (U242): the status is the last
        // completed run's; the card says it was stopped, in neutral words.
        // One reading of each run's state for all of it (U413).
        var latest = ended.FirstOrDefault(r => RunLifecycle.IsOutcome(RunLifecycle.StateOf(r)));
        var stopped = ended.FirstOrDefault(r => RunLifecycle.StateOf(r) != RunState.Interrupted) is { } last
            && RunLifecycle.StateOf(last) == RunState.StoppedByYou
            && (latest is null || last.StartedUtc >= latest.StartedUtc) ? last : null;
        var useHistory = latest is not null && latest.StartedUtc >= (saved.LastRunStartUtc ?? DateTime.MinValue)
            && latest.EndedUtc >= (saved.LastRunEndUtc ?? DateTime.MinValue);
        var status = useHistory ? latest!.Status : saved.LastRunStatus;
        var shownRun = useHistory ? latest : null;
        var end = useHistory ? latest!.EndedUtc : saved.LastRunEndUtc;
        var summary = useHistory ? latest!.Summary : saved.LastRunSummary;
        // Any earlier run that stored something counts, background runs
        // included: the latest run may have failed (U157).
        _displayedRunStoredSomething = end is not null && (status is BackupRunStatus.Success or BackupRunStatus.Warning
            || useHistory && latest!.Cells.Any(c => c.Status is BackupRunStatus.Success or BackupRunStatus.Warning))
            || RestorableRuns.Any(saved, _checkRuns);
        // A run you stopped says nothing about the backup's health (owner, 15
        // November 2026: "we can still show the cell in green"): the tile
        // keeps the last completed run's colour; only the first line's icon
        // says it was stopped.
        _stoppedByYouAt = stopped?.EndedUtc;
        // Within the quiet period, a run skipped because the drive was not
        // plugged in (or the network was away) warns nowhere (B027, U269):
        // the tile shows the last backup that ran, the skip is on hover, and
        // once the period ends the tile turns orange as a skip.
        _quiet = null;
        var now = UtcNow();
        // Counted from the last backup that stored something, from the run
        // history too (U289).
        var stored = _checkRuns.Where(r => r.BackupId == saved.Id && RestorableRuns.StoredSomething(r)).Select(r => r.EndedUtc).Max();
        if (end is { } skippedAt && saved.IsQuietSkip(status, useHistory && latest!.OnlyWaits(), now, stored))
        {
            _quiet = (summary ?? "", skippedAt, saved.SkipGraceEndsAt(stored) ?? now, status == BackupRunStatus.Skipped);
            if (status == BackupRunStatus.Warning) status = BackupRunStatus.Success;
            else if (useHistory && ended.FirstOrDefault(r => r.StartedUtc < latest!.StartedUtc
                && RunLifecycle.DidItsWork(RunLifecycle.StateOf(r))) is { } good)
            {
                (status, end, summary) = (good.Status, good.EndedUtc, good.Summary);
                shownRun = good;
            }
            else if (saved.LastRunStatus is BackupRunStatus.Success or BackupRunStatus.Warning && saved.LastRunEndUtc is { } savedEnd && savedEnd < skippedAt)
                (status, end, summary, shownRun) = (saved.LastRunStatus, savedEnd, saved.LastRunSummary, null);
            else if (saved.LastSuccessUtc is { } success && success < skippedAt)
                (status, end, summary, shownRun) = (BackupRunStatus.Success, success, "Backed up", null);
            else (status, end, summary, shownRun) = (BackupRunStatus.NeverRun, null, null, null);
        }
        // Its history is not read yet (U433): what the settings say counts
        // only when it is recent. They hold no result, or one from long ago,
        // when the background service runs the backups.
        var unread = !_checkHistoryLoaded && (end is { } known ? saved.Enabled && saved.Schedule.Missed(MissedFrom(known), now)
            : status == BackupRunStatus.NeverRun);
        if (unread) (status, end, summary, shownRun, _quiet) = (BackupRunStatus.NeverRun, null, null, null, null);
        var unreadChanged = unread != _historyUnread;
        _historyUnread = unread;
        StatusClass = status switch
        {
            BackupRunStatus.Success => "ok", BackupRunStatus.Warning => "warn", BackupRunStatus.Failed => "fail",
            BackupRunStatus.Skipped => "skipped", BackupRunStatus.Running => "running", _ => "idle",
        };
        // A daily backup last completed 9 days ago is not "OK" (U265): when a
        // scheduled run was missed, the tile is orange and says so on hover.
        // A quiet skip ran at its time: the slots count from it.
        (_missedSlot, _missedQuietUntil) = status is BackupRunStatus.Success or BackupRunStatus.Warning && end is { } completedAt
            ? MissedNow(saved, completedAt, now) : default;
        if (IsMissed) StatusClass = "warn";
        // Never backed up a day after it was made: orange, whatever the grace
        // period (U257, owner 28 November 2026: "zero backup means zero
        // security, unlike a delayed backup within the grace period").
        _neverBackedUp = !unread && NeverBackedUp(saved, status, _displayedRunStoredSomething, now);
        if (_neverBackedUp) StatusClass = "warn";
        // "isn't set up yet" never stands in a green tile (U445).
        if (IsSetupNeeded && StatusClass != "fail") StatusClass = "warn";
        OnPropertyChanged(nameof(MissedSchedule));
        OnPropertyChanged(nameof(ShowRunWarnLogs)); OnPropertyChanged(nameof(ShowRunActions));
        LastCompletedClass = stopped is null ? "" : StatusClass;
        OnPropertyChanged(nameof(RunIconClass));
        StatusLabel = stopped is not null ? Tr.Shown(RunRecord.StoppedByYouReason)
            : unread ? UnreadLabel
            : status == BackupRunStatus.Success ? "OK" : status == BackupRunStatus.NeverRun ? Tr.Get("Code_BackupCard_Idle") : Tr.Shown(status.ToString());
        _lastRun = end is DateTime when ? (NormaliseSuccessSummary(summary, status), when, status) : null;
        // Activity & logs' backup picker says the same (U285).
        if (!string.IsNullOrEmpty(Id))
        {
            Shown[Id] = end is DateTime shownEnd ? (status, shownEnd) : null;
            if (unread) Unread[Id] = true; else Unread.TryRemove(Id, out _);
        }
        _lastRunAgeLabel = LastRunText();
        // The history is read again after every refresh: what a destination
        // still needs stays said (U445).
        LastRunLabel = IsSetupNeeded ? _setupNeeded! : _lastRunAgeLabel;
        _displayedRunId = shownRun?.Id;
        DisplayedRunEndUtc = end;
        DisplayedRunStatus = status;
        _completedRunStatus = status;
        if (unreadChanged) { OnPropertyChanged(nameof(HistoryUnread)); RaiseSnapshotAvailability(); }
    }

    private string UnreadLabel => _checkHistoryReadFailed ? Tr.Get("Code_BackupCard_HistoryCouldNotBeRead") : Tr.Get("Code_BackupCard_ReadingHistory");

    /// <summary>The scheduled time missed since the last completed backup, and
    /// until when it stays quiet (U436, owner: "Obviously i have the grace
    /// period so I don't expect a warning"): within the grace period after the
    /// last backup, a run that never happened (Backspace closed, the computer
    /// off) warns as little as a skipped one. A time the schedule passed over
    /// because of a recent run was not missed.</summary>
    private (DateTime? Slot, DateTime? QuietUntil) MissedNow(Backup saved, DateTime completedAt, DateTime now)
    {
        if (!saved.Enabled) return default;
        // Made while the clock was ahead: counted from the last one before (U463).
        if (completedAt - now > TimeSpan.FromHours(1))
            completedAt = _checkRuns.Where(r => r.BackupId == saved.Id && r.Complete).Max(r => r.EndedUtc) ?? saved.CreatedUtc;
        // The settings' own last run counts when the history has none.
        var ran = BackupTiming.LastComplete(saved, _checkRuns);
        if (saved.LastRunStatus is BackupRunStatus.Success or BackupRunStatus.Warning && saved.LastRunStartUtc is { } savedStart && savedStart - now <= TimeSpan.FromHours(1) && !(ran >= savedStart)
            && !_checkRuns.Any(r => r.BackupId == saved.Id && r.Kind == RunKind.Backup && r.StartedUtc >= savedStart.AddSeconds(-1))) ran = savedStart;
        if (saved.Schedule.MissedSlotUtc(MissedFrom(completedAt), now, ran) is not { } slot) return default;
        // From the last completed backup, not from when this backup was made
        // or its settings changed: only a backup keeps files safe.
        var until = completedAt.AddDays(saved.SkipNotificationGraceDays);
        return (slot, saved.SkipNotificationGraceDays > 0 && now < until ? until : null);
    }

    private DateTime? _missedSlot;
    private DateTime? _missedQuietUntil;

    /// <summary>The backup run the tile shows, opened by its View logs.</summary>
    private string? _displayedRunId;

    /// <summary>The last run each card shows, by backup ID (U285, owner 29
    /// November 2026: "In Activity &amp; Logs, it still says local_c Not backed
    /// up yet. Big issue."). The window's saved settings do not hold run
    /// results when the background service runs the backups: the cards read
    /// them from the run history, and the picker reads them here.</summary>
    internal static readonly System.Collections.Concurrent.ConcurrentDictionary<string, (BackupRunStatus Status, DateTime EndUtc)?> Shown = new();
    /// <summary>The backups whose card is still reading their history (U433).</summary>
    internal static readonly System.Collections.Concurrent.ConcurrentDictionary<string, bool> Unread = new();

    // The last run shown and its label, so the minute timer can redo "3h ago" (U136).
    private (string Summary, DateTime When, BackupRunStatus Status)? _lastRun;
    private string? _lastRunAgeLabel;
    private string? _lastRunHover;

    /// <summary>"15m ago · 27.4 MB uploaded"; the counts and duration are on
    /// hover (U160, 7 November 2026).</summary>
    private string LastRunText()
    {
        string completed;
        if (_lastRun is not { } last)
        {
            _lastRunHover = null;
            completed = _historyUnread ? UnreadLabel : _quiet is null ? Tr.Get("Code_BackupCard_NeverRun") : Tr.Get("Code_BackupCard_NotBackedUpYet");
        }
        else
        {
            var (label, hover) = LastRunLine.For(last.Summary, last.Status, last.When);
            _lastRunHover = hover;
            completed = label;
        }
        if (_missedSlot is { } quietSlot && _missedQuietUntil is { } quietUntil)
            _lastRunHover = Tr.Format("Code_BackupCard_QuietMissedRun", When(quietSlot), When(quietUntil), Days(Snapshot.SkipNotificationGraceDays))
                + (_lastRunHover is { Length: > 0 } m ? "\n\n" + m : "");
        else if (_missedSlot is { } slot && _lastRun is not null)
            _lastRunHover = Tr.Format("Code_BackupCard_NoBackupSinceTheScheduled", When(_lastRun.Value.When), When(slot), Tr.Shown(Snapshot.Schedule.DescribePeriod()).ToLowerInvariant(), (_lastRunHover is { Length: > 0 } h ? "\n\n" + h : ""));
        // The quiet skip, first on hover (U269): what was skipped, and until when it stays quiet.
        if (_quiet is { } quiet)
            _lastRunHover = (quiet.Skipped ? Tr.Get("Code_BackupCard_Skipped") : Tr.Get("Code_BackupCard_SomeDestinationsWaited")) + When(quiet.At) + ": " + Tr.Shown(quiet.Summary).TrimEnd('.')
                + Tr.Get("Code_BackupCard_NotFlaggedUntil") + When(quiet.Until) + Tr.Get("Code_BackupCard_SkippedRunsStayQuietFor") + Days(Snapshot.SkipNotificationGraceDays)
                + Tr.Get("Code_BackupCard_AfterTheLastBackupThis")
                + (_lastRunHover is { Length: > 0 } q ? "\n\n" + q : "");
        // First on hover (U257): nothing is protected yet, whatever was skipped.
        if (_neverBackedUp)
            _lastRunHover = Tr.Format("Code_BackupCard_NotBackedUpYetThis", When(Snapshot.CreatedUtc), (_lastRunHover is { Length: > 0 } n ? "\n\n" + n : ""));
        static string Days(int days) => Tr.Plural("Code_BackupCard_Days", days);
        // Day and month names in the window's language (P011); unchanged in English.
        static string When(DateTime utc) => utc.ToLocalTime().ToString("ddd d MMM, HH:mm", System.Globalization.CultureInfo.CurrentUICulture.TwoLetterISOLanguageName == "en" ? System.Globalization.CultureInfo.CurrentCulture : Tr.NamesCulture);
        if (_stoppedByYouAt is not { } stoppedAt) { LastCompletedLabel = ""; return completed; }
        // U242: "Stopped by you · 3 min ago", the last completed run under it
        // with its own icon ("3 h ago · 27.4 MB uploaded").
        LastCompletedLabel = _lastRun is null ? Tr.Get("Code_BackupCard_NoBackupCompletedYet") : completed;
        _lastRunHover = null;
        return Tr.Shown(RunRecord.StoppedByYouReason) + " · " + HumanFormat.Ago(stoppedAt);
    }

    private DateTime? _stoppedByYouAt;
    private bool IsMissed => _missedSlot is not null && _missedQuietUntil is null;
    private bool _neverBackedUp;

    /// <summary>How long a new backup may go without its first backup before
    /// its tile turns orange (U257): time to start it, or for its first
    /// scheduled run.</summary>
    internal static readonly TimeSpan FirstBackupDue = TimeSpan.FromHours(24);

    /// <summary>An automatic backup that has stored nothing a day after it was
    /// made, however its runs were skipped (U257).</summary>
    internal static bool NeverBackedUp(Backup saved, BackupRunStatus shown, bool storedSomething, DateTime nowUtc)
        => saved.Enabled && !storedSomething && shown is BackupRunStatus.NeverRun or BackupRunStatus.Skipped
           && nowUtc - saved.CreatedUtc >= FirstBackupDue;

    /// <summary>Never backed up a day after it was made (U257); not while it runs.</summary>
    internal bool NotBackedUpYet => _neverBackedUp && !ReplacedByRun;
    /// <summary>The Last backup tile shows a run under way instead of the
    /// last result. A check runs under Backup health and leaves the tile, so
    /// what the tile warns about still stands (U436: with a check started, the
    /// banner said "All 3 backups are healthy" over two orange tiles).</summary>
    private bool ReplacedByRun => IsRunning && !IsChecking;
    /// <summary>The run shown quietly (U269): its summary, when it ended, when
    /// the quiet period ends, and whether it was skipped (or only waited).</summary>
    private (string Summary, DateTime At, DateTime Until, bool Skipped)? _quiet;
    /// <summary>A quiet skip ran at its time: missed slots count from it.</summary>
    private DateTime MissedFrom(DateTime completedUtc) => _quiet is { } q && q.At > completedUtc ? q.At : completedUtc;
    /// <summary>The latest run is skipped but shown quietly (U269).</summary>
    internal bool QuietSkip => _quiet is not null;
    /// <summary>A scheduled time passed without a run (U265); not while it runs or waits its turn.</summary>
    internal bool MissedSchedule => IsMissed && !ReplacedByRun;

    /// <summary>What the Backups tab's banner reads from this card (U258).</summary>
    // A run you stopped is activity too: "Last activity: never" read wrong after one (U344).
    internal CardHealth Health => new(VerifyClass, DisplayedRunStatus, DisplayedRunEndUtc ?? Snapshot.LastRunEndUtc ?? _stoppedByYouAt, MissedSchedule, NotBackedUpYet, _checksPending,
        // Started, stored a source, but cut short (U344): not "hasn't run yet".
        FirstBackupUnfinished: _displayedRunStoredSomething && !RestorableRuns.FirstBackupDone(Snapshot, _checkRuns),
        CompletedStatus: DisplayedRunStatus == BackupRunStatus.Running ? _completedRunStatus : null, HistoryUnread: _historyUnread, NoDestination: HasNoDestination);

    /// <summary>A check has not passed yet (U283).</summary>
    private bool _checksPending;

    /// <summary>When the first backup that stored something ended (U283):
    /// the day every check should have passed by counts from it.</summary>
    /// <summary>When the first backup ran to its end: one cut short after a
    /// source (by you, an update, Quit) is no first backup (U321, U344).</summary>
    private DateTime? FirstBackupUtc() => _checkRuns
        .Where(r => r.Complete && !r.NotRecorded)
        .Select(r => r.EndedUtc).Min();

    /// <summary>Under "Stopped by you": the last completed run (U242).</summary>
    [ObservableProperty] private string _lastCompletedLabel = "";

    /// <summary>Under "… stopped by you" in Checks: the last completed check (U242).</summary>
    [ObservableProperty] private string _checkCompletedLabel = "";
    /// <summary>The icon of that line: the completed check's tone.</summary>
    [ObservableProperty] private string _checkCompletedClass = "";
    /// <summary>The health line's icon: the tone, or "stopped" for a check you stopped (U242).</summary>
    [ObservableProperty] private string _verifyIconClass = "never";
    /// <summary>The last backup line's icon: the status, or "stopped" for a run you stopped (U242).</summary>
    public string RunIconClass => _stoppedByYouAt is not null && StatusClass != "running" ? "stopped" : StatusClass;
    /// <summary>The icon of the last completed run's line under "Stopped by you".</summary>
    [ObservableProperty] private string _lastCompletedClass = "";

    /// <summary>Redoes the labels that read the clock, every minute (U136,
    /// 4 November 2026): the card said "1h ago" for a backup finished three
    /// hours before, while its health line, already redone, said "3h ago";
    /// and "Today 20:00" stayed after 20:00 had passed. A label showing
    /// something else (running, queued, stopping, an error) is left alone.</summary>
    /// <summary>Another computer backs up from these settings (U306).</summary>
    internal const string RestoreOnlyLabel = "none, this computer only restores";

    public void RefreshTimes()
    {
        if ((!IsRunning || IsChecking) && _lastRunAgeLabel is not null && LastRunLabel == _lastRunAgeLabel)
            LastRunLabel = _lastRunAgeLabel = LastRunText();
        if (Snapshot.Enabled && !ComputerClaim.RestoreOnly) NextRunLabel = Snapshot.Schedule.DescribeNextRun(DateTime.Now);
        // A scheduled time passing without a run turns the tile orange within the
        // hour, also while the window stays open (U265).
        if (!IsRunning && _lastRun is { } last && (last.Status is BackupRunStatus.Success or BackupRunStatus.Warning)
            && MissedNow(Snapshot, last.When, UtcNow()) != (_missedSlot, _missedQuietUntil))
            ApplyStoredRunState(Snapshot);
        // The quiet period ending turns a skip orange in an open window too (U269).
        else if (!IsRunning && _quiet is { } quiet && UtcNow() >= quiet.Until)
            ApplyStoredRunState(Snapshot);
        // So does the first day passing without a backup (U257).
        else if (!IsRunning && !_neverBackedUp && NeverBackedUp(Snapshot, DisplayedRunStatus, _displayedRunStoredSomething, UtcNow()))
            ApplyStoredRunState(Snapshot);
    }

    public void RefreshCheckAge()
    {
        if (_checkHistoryReadFailed && !_checkHistoryLoaded) return;
        // Checks wait for the first backup to run to its end (U321, U344).
        var firstBackupDone = RestorableRuns.FirstBackupDone(Snapshot, _checkRuns);
        var state = BackupCheckHistory.State(Snapshot, _checkEntries, DateTime.UtcNow, nothingStored: !HasRestorableRun,
            quietSkip: _quiet is { Skipped: true } || _missedQuietUntil is not null, firstBackupUtc: FirstBackupUtc(), firstBackupDone: firstBackupDone);
        // A check that waits for its drive says so calmly (U174); within
        // the quiet period, with every check passed, it says nothing (U289,
        // owner 30 November 2026: "Within grace period if we have at least one
        // successful backup and set of checks, i don't want to see a warning").
        // A check skipped because its destination was away is no warning
        // either while every check has passed and none is overdue: the hover
        // says it waits.
        // Not before the first backup has run to its end: checks wait for it
        // and don't run, so none waits for a destination either (U344, owner
        // 8 December 2026: "the health checks show a warning waiting for the
        // Destination even though backup never completed fully").
        if (firstBackupDone && ServiceLocator.Config?.Current is { } config && CheckOverdue.For(Snapshot, _checkRuns, config.Destinations) is { Count: > 0 } waiting)
            state = state.Tone == "ok"
                ? state with { Details = CheckOverdue.State(Snapshot, waiting).Details + "\n\n" + state.Details }
                : CheckOverdue.Shown(state, Snapshot, waiting);
        state = BackupCheckHistory.WithStopByYou(state, Snapshot.Id, _checkRuns);
        // A fresh card has not yet ruled out a newer failure in saved history.
        // Known warnings can be shown immediately, but success must wait. So
        // must a check that seems not to have run: no result was read yet (U447).
        if (!_checkHistoryLoaded && (state.Tone is "ok" or "never" || state.Tone == "stale" && _checkEntries.Count == 0 && state.Standing != CheckStanding.None))
        {
            VerifyLabel = Tr.Get("Code_BackupCard_ReadingCheckHistory"); VerifyClass = "loading"; VerifyIconClass = "loading"; CheckCompletedClass = "";
            CheckScopeLabel = ""; CheckCompletedLabel = ""; VerifyDetails = Tr.Get("Code_BackupCard_CheckingTheSavedResultsBefore");
            return;
        }
        FailedCheck = state.Tone == "fail" ? state.Failed : null;
        var pendingChanged = _checksPending != state.Pending;
        _checksPending = state.Pending;
        _checkState = state;
        VerifyLabel = state.Label; VerifyClass = state.Tone;
        VerifyIconClass = state.StoppedByYou ? "stopped" : state.Tone;
        CheckScopeLabel = state.Scope; VerifyDetails = state.Details;
        CheckCompletedLabel = state.Completed; CheckCompletedClass = state.CompletedTone;
        // The banner's health reads it: with the tone unchanged, it was
        // not told (review, 30 November 2026).
        if (pendingChanged) OnPropertyChanged(nameof(ChecksPending));
    }

    /// <summary>Some check has not yet passed once since the first backup (U283).</summary>
    public bool ChecksPending => _checksPending;

    /// <param name="startedUtc">When the run started, if known (the
    /// background service's activity); otherwise the orchestrator's run, or
    /// the time already shown, or now.</param>
    public void SetRunning(DateTime? startedUtc = null, string operation = "backup")
    {
        RunningOperation = operation;
        LastCompletedLabel = "";
        RunStartedUtc = startedUtc
            ?? (ServiceLocator.Orchestrator.TryGetRunningInfo(Id, out var started) ? started : (DateTime?)null)
            ?? (IsRunning ? RunStartedUtc : null)
            ?? DateTime.UtcNow;
        OnPropertyChanged(nameof(RunningLabel));
        var wasChecking = IsChecking;
        SetRun(CardRun.Running);
        // A check shows under Backup health (U197): Last backup keeps the
        // last backup's result, read again with the history (the backup
        // before it may have just ended, in the same background job).
        if (operation == "check")
        {
            if (!wasChecking) ApplyVerifyState(Snapshot);
            return;
        }
        DisplayedRunStatus = BackupRunStatus.Running;
        StatusClass = "running";
        StatusLabel = Tr.Get("Code_BackupCard_Running");
        LastRunLabel = Tr.Get("Code_BackupCard_Running2");
    }

    /// <summary>Flip the inline label to a "Queued: {reason}" message
    /// while the orchestrator waits for a shared destination to free
    /// up. Called from <see cref="BackupsViewModel"/>'s
    /// RunQueuedReasonChanged handler. Empty reason flips back to
    /// "Running…" — that's the orchestrator signalling that the
    /// destination gate was just acquired and the run is now actually
    /// executing. Also flips <see cref="IsQueued"/> so the card's
    /// top-right indicator can swap "Running…" for "Queued…" — the
    /// user explicitly asked for the indicator to differentiate
    /// "actually running" from "waiting in line".</summary>
    public void SetQueuedReason(string reason)
    {
        if (!IsRunning) return; // shouldn't happen — orchestrator only fires after RunStarted
        var queued = !string.IsNullOrEmpty(reason);
        SetRun(queued ? CardRun.Queued : CardRun.Running);
        QueuedReason = queued ? reason : "";
        // The card says just "Queued"; why is on hover (7 November 2026).
        // A check says it under Backup health (U197).
        if (!IsChecking) LastRunLabel = queued ? Tr.Get("Code_BackupCard_Queued3") : Tr.Get("Code_BackupCard_Running2");
    }

    /// <summary>A run that waited for its conditions and was stopped before
    /// it started (U226): the card shows its last result again.</summary>
    public void EndQueuedWait()
    {
        RunningActivity = "";
        SetRun(CardRun.None);
        ApplyStoredRunState(Snapshot);
        ApplyVerifyState(Snapshot);
    }

    /// <summary>Why a queued run waits ("waiting for local_c (same destination)").</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(LastRunDetail), nameof(CheckRunLabel))]
    private string _queuedReason = "";

    /// <summary>The status line's hover text: for a queued run, why it waits
    /// and that it starts by itself; otherwise the line itself.</summary>
    public string LastRunDetail => IsRunning && _serviceError is { } unreachable
        ? unreachable + (IsQueued && QueuedReason.Length > 0 ? Tr.Format("Code_BackupCard_LastKnownQueued", Tr.Shown(QueuedReason)) : "")
        : IsQueued && QueuedReason.Length > 0
        ? Tr.Format("Code_BackupCard_Queued2", Tr.Shown(QueuedReason))
        : LastRunLabel == _lastRunAgeLabel && _lastRunHover is { } hover ? hover
        : LastRunLabel;

    partial void OnLastRunLabelChanged(string value) => OnPropertyChanged(nameof(LastRunDetail));

    /// <summary>Set while the background service cannot be reached during this card's run.</summary>
    private string? _serviceError;

    private void ApplySourceSizes(Backup b)
    {
        foreach (var line in Sources)
        {
            // The size this run counted stays until the run ends: a settings
            // change meanwhile put the last backup's size back (S85 on
            // GitHub, 12 December 2026).
            if (IsRunning && line.ShowsCounted) continue;
            if (b.SourceLastSizeBytes.TryGetValue(line.Path, out var bytes) && bytes > 0) line.ShowMeasured(bytes);
            // A backup the background service ran keeps its size there.
            else if (ServiceMeasuredSizes.For(b.Id, line.Path) is > 0 and var measured) line.ShowMeasured(measured);
            else line.ShowEstimate(SourceSizeRules.For(b, line.Path));
        }
    }

    public void Apply(RunRecord r)
    {
        if (r.BackupId != Id || r.EndedUtc is null || r.EndedUtc < r.StartedUtc
            || r.Status is BackupRunStatus.Running or BackupRunStatus.NeverRun) return;
        _checkRuns = _checkRuns.Where(previous => previous.Id != r.Id).Append(r).ToArray();
        SetRun(CardRun.None);
        ApplyStoredRunState(Snapshot);
        OverallPercent = 0;
        WholeDetail = "";
        // Clear the phase chip alongside the bars so a finished run
        // doesn't leave a stale "Pruning…" pill flashing the moment a
        // new run kicks off (the IsRunning gate hides it post-run, but
        // the next ApplyProgressSnapshot would briefly re-surface the
        // old phase before the orchestrator emits its first marker).
        CurrentPhaseLabel = "";
        foreach (var s in Sources) { s.PercentComplete = 0; s.IsRunning = false; s.Detail = ""; s.ShowsCounted = false; }
        // The counted size gives way to the one this run saved, if any.
        ApplySourceSizes(Snapshot);
        foreach (var d in Destinations) d.PercentComplete = 0;
        // The backup's checks may already have started (U183).
        if (_progressHandler is not null) ApplyCheckActivity(ServiceLocator.Progress.Snapshot(Id));
    }

    /// <summary>Coalesce multiple progress-event bursts into one
    /// dispatcher Post. Engine stdout can emit hundreds of lines/sec
    /// during a large backup; without this guard each line would queue
    /// its own ApplyProgressSnapshot call, each cloning the whole
    /// BackupProgress dictionary. The flag is reset INSIDE the
    /// dispatched lambda so any line that arrives after the snapshot
    /// read still triggers a fresh post.</summary>
    private int _snapshotApplyPending;

    private void OnProgressUpdated(string backupId)
    {
        if (backupId != Id) return;
        if (_disposed) return;
        // Progress events fire on the engine's stdout pump thread; the
        // VM's observable mutations need the UI thread. Skip the post
        // if one is already queued — the latest snapshot will be read
        // when it dispatches anyway.
        if (System.Threading.Interlocked.CompareExchange(ref _snapshotApplyPending, 1, 0) != 0)
            return;
        Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            System.Threading.Volatile.Write(ref _snapshotApplyPending, 0);
            ApplyProgressSnapshot();
        });
    }

    private void ApplyProgressSnapshot()
    {
        // A dispatcher Post scheduled BEFORE Dispose may run AFTER it.
        // Mutating Sources / Destinations on a disposed card visibly
        // resets percent on parent cards that re-create with the same
        // Id later (BackupsViewModel diffs by Id, so a deleted+
        // recreated backup with the same name lands here). Cheap
        // guard, no-op when alive.
        if (_disposed) return;
        if (BackgroundRunId is not null && !ServiceLocator.Orchestrator.IsRunning(Id)) return;
        var snap = ServiceLocator.Progress.Snapshot(Id);
        ApplyCheckActivity(snap);
        if (snap is null)
        {
            OverallPercent = 0;
            CurrentPhaseLabel = "";
            ProgressDetail = "";
            WholeDetail = "";
            var counted = Sources.Any(x => x.ShowsCounted);
            foreach (var s in Sources) { s.PercentComplete = 0; s.IsRunning = false; s.Detail = ""; s.ShowsCounted = false; }
            if (counted) ApplySourceSizes(Snapshot);
            foreach (var d in Destinations) d.PercentComplete = 0;
            return;
        }
        OverallPercent = snap.OverallPercent;
        WholeDetail = Sources.Count < 2 ? "" : snap.Whole;
        foreach (var s in Sources)
        {
            if (snap.Sources.TryGetValue(s.Path, out var sp))
            {
                s.PercentComplete = sp.PercentComplete;
                s.IsRunning = sp.IsRunning;
                s.Detail = sp.Detail;
                s.ShowCounted(sp.Detail);
            }
        }
        // Per-destination progress for the pill bar fill. Match by
        // Name (the same key the orchestrator passes to
        // ReportCellStarted), and leave pills not yet seen at 0%.
        foreach (var d in Destinations)
        {
            d.PercentComplete = snap.Destinations.TryGetValue(d.Name, out var dp)
                ? dp.PercentComplete
                : 0;
        }
        // Phase chip: take the first running cell's phase (most
        // common case is all cells in lockstep, but if they're not
        // we surface the loudest one). Empty when no cell is live —
        // typically the brief gap between cells.
        var livePhase = snap.Sources.Values
            .SelectMany(s => s.Cells.Values)
            .FirstOrDefault(c => c.IsRunning && !string.IsNullOrEmpty(c.Phase))
            ?.Phase ?? "";
        CurrentPhaseLabel = livePhase;
        ProgressDetail = RunningDetail();
    }

    /// <summary>The running source's progress. With several sources it says
    /// which one (U315, owner, 5 December 2026: "92 of 141 GB" on a backup of
    /// C: and D: read as the whole backup, though D: alone holds 839 GB): its
    /// counts and sizes are that source's.</summary>
    private string RunningDetail()
    {
        var running = Sources.FirstOrDefault(s => s.IsRunning && s.Detail.Length > 0);
        if (running is null) return "";
        return Sources.Count < 2 ? running.Detail : SourceLabel(running.Path, Sources.IndexOf(running), Sources.Count) + " · " + running.Detail;
    }

    internal static string SourceLabel(string path, int index, int count) => Tr.Format("Code_BackupCard_SourceOf", ShortPath(path), index + 1, count);

    /// <summary>A drive as it is ("C:\"); a long folder path by its last folder
    /// ("…\Photos"), so the line stays readable.</summary>
    internal static string ShortPath(string path)
    {
        if (path.Length <= 24) return path;
        var name = System.IO.Path.GetFileName(path.TrimEnd('\\', '/'));
        return name.Length == 0 ? path : "…" + System.IO.Path.DirectorySeparatorChar + name;
    }

    /// <summary>A check run in this app (scheduled, or after a backup): the
    /// card says "Checking · {check}" while it runs, then shows its stored
    /// state again. The background service's runs come through its activity.</summary>
    /// <summary>A restore check run in this app: its step follows the
    /// session as it changes, as the orchestrator reports it once a second
    /// (U331: the card still said "Preparing the files to restore" while the
    /// files downloaded).</summary>
    private void ApplyCheckStep(ActiveRestoreSession s)
    {
        if (BackgroundRunId is not null || !s.IsRunning) return;
        var known = !s.IsProgressIndeterminate && s.TotalBytes > 0;
        RunningActivityStep = s.IsDownloading ? s.DownloadingLabel
            : known ? s.CheckingLabel
            : Tr.Get("Code_BackupCard_PreparingTheFilesToRestore");
        RunningActivityPercent = known ? s.PercentComplete * 100 : -1;
    }

    private void ApplyCheckActivity(BackupProgressService.BackupProgress? snap)
    {
        if (BackgroundRunId is not null) return;
        var activity = snap?.Activity ?? "";
        if (activity.Length > 0)
        {
            if (!IsRunning || RunningOperation == "check")
            {
                if (!IsRunning) SetRunning(operation: "check");
                RunningActivity = activity;
                RunningActivityStep = snap!.ActivityStep;
                RunningActivityWhere = snap.ActivityWhere;
                RunningActivityPercent = snap.ActivityPercent;
                if (ServiceLocator.ActiveRestores?.RunningTestFor(Id) is { } test) { Follow(test); ApplyCheckStep(test); }
            }
        }
        else if (IsRunning && RunningOperation == "check" && !ServiceLocator.Orchestrator.IsRunning(Id))
        {
            SetRun(CardRun.None);
            RunningActivity = "";
            RunningOperation = "backup";
            ApplyStoredRunState(Snapshot);
        }
    }

    /// <summary>Volatile so the read in <see cref="OnProgressUpdated"/>
    /// (which fires on the runner's stdout pump thread, not the UI
    /// thread) is guaranteed to observe the write from
    /// <see cref="Dispose"/> on weak memory models like ARM64 — without
    /// the keyword the JIT could re-order or cache, leaving the pump
    /// thread posting to a defunct VM after Dispose ran.</summary>
    private volatile bool _disposed;

    private void OnBackgroundActivity() => Avalonia.Threading.Dispatcher.UIThread.Post(() =>
    {
        if (!_disposed && _backgroundActivity is not null)
            ApplyBackgroundActivity(Services.ServiceActivity.ForBackup(_backgroundActivity.Current, Id), _backgroundActivity.Error);
    });

    internal void ApplyBackgroundActivity(Services.ServiceActivity.Snapshot? activity, string? error)
    {
        if (_disposed || ServiceLocator.Orchestrator.IsRunning(Id)) return;
        // The service reports one run at a time. When it has moved on to
        // another run (another backup's), this card's run is over even
        // though its end was never seen: local_d failed in half a second
        // while Backspace opened, the service went straight on to
        // local_dropbox, and local_d's card said Running… (U128, 4 November
        // 2026). Its result comes from the service's history.
        if (BackgroundRunId is { } ours && activity is not null && error is null && activity.RunId != ours)
        {
            BackgroundRunId = null;
            _awaitingBackgroundResult = true;
            ShowLatestBackgroundResult();
            RefreshServiceHistory();
        }
        if (activity?.BackupId != Id) return;
        if (ServiceRunPhases.MayBeGoing(activity.State))
        {
            BackgroundRunId = activity.RunId;
            _awaitingBackgroundResult = false; // of the run before: this one brings its own
            // A backup's checks run once its own work is over, in the same
            // job: the card then says which check runs, not the backup's 100%.
            SetRunning(activity.StartedUtc, activity.Operation is "check" or "prune" ? activity.Operation
                : string.IsNullOrEmpty(activity.Progress?.Activity) ? "backup" : "check");
            RunningActivity = activity.Progress?.Activity ?? "";
            RunningActivityStep = activity.Progress?.ActivityStep ?? "";
            RunningActivityWhere = activity.Progress?.ActivityWhere ?? "";
            RunningActivityPercent = activity.Progress?.ActivityPercent ?? -1;
            _reportedQueued = TimeSpan.FromSeconds(activity.Progress?.QueuedSeconds ?? 0);
            SetQueuedReason(activity.Progress?.Queued ?? "");
            if (ServiceRunPhases.Parse(activity.State) == ServiceRunPhase.Stopping)
            {
                if (IsChecking) RunningActivityStep = Tr.Get("Code_BackupCard_StoppingTheCheck");
                else LastRunLabel = Tr.Get("Code_BackupCard_StoppingBackgroundBackup");
            }
            // Short on the card, the whole story on hover, both saying the same
            // thing (U264: the long message was cut off while the hover said
            // "Queued: waiting for local_c").
            _serviceError = error;
            if (error is not null) LastRunLabel = Tr.Get("Code_BackupCard_ServiceNotResponding");
            OnPropertyChanged(nameof(LastRunDetail)); OnPropertyChanged(nameof(RunningLabel)); OnPropertyChanged(nameof(ProgressTooltip));
            var progress = activity.Progress;
            OverallPercent = progress?.Percent ?? 0;
            WholeDetail = Sources.Count < 2 ? "" : progress?.Whole ?? "";
            foreach (var source in Sources)
            {
                var match = progress?.Sources.FirstOrDefault(s => string.Equals(s.Path, source.Path, DownloadsRelocation.PathComparison));
                source.PercentComplete = match?.Percent ?? 0; source.IsRunning = match?.Running ?? false; source.Detail = match?.Detail ?? "";
                source.ShowCounted(source.Detail);
            }
            foreach (var destination in Destinations)
                destination.PercentComplete = progress?.Destinations.FirstOrDefault(d => string.Equals(d.Name, destination.Name, StringComparison.OrdinalIgnoreCase))?.Percent ?? 0;
            CurrentPhaseLabel = progress?.Sources.FirstOrDefault(s => s.Running && s.Phase.Length > 0)?.Phase ?? "";
            ProgressDetail = RunningDetail();
            return;
        }
        if (error is not null || activity.RunId == _lastBackgroundResult) return;
        BackgroundRunId = null;
        var result = activity.Progress?.Result;
        if (result is not null) Apply(result);
        // A worker that ended well without a record of its own had nothing
        // to do (a check or cleanup of a backup with nothing stored yet,
        // U257): only one that failed, never started or was cut short
        // without its record is shown as ending without a result (U431).
        else if (ServiceRunPhases.EndedWithoutResult(activity.State))
            Apply(new RunRecord { Id = activity.RunId!, BackupId = Id, BackupName = Snapshot.Name,
                Kind = activity.Operation == "check" ? RunKind.Check : activity.Operation == "prune" ? RunKind.Prune : RunKind.Backup,
                StartedUtc = activity.StartedUtc!.Value, EndedUtc = DateTime.UtcNow, Status = BackupRunStatus.Failed,
                Summary = Tr.Get("Code_BackupCard_TheBackgroundOperationEndedWithout") });
        // Nothing to show of its own: the card stops saying Running at once
        // and shows the latest result it has (the Windows run on GitHub
        // caught the card still Running, U431).
        else
        {
            _awaitingBackgroundResult = true;
            ShowLatestBackgroundResult();
        }
        _lastBackgroundResult = activity.RunId;
        RefreshServiceHistory();
        ApplyVerifyState(Snapshot, result);
    }

    /// <summary>Off the window's thread: it lists the service's folders (U433).</summary>
    private void RefreshServiceHistory()
    {
        var logs = _logs;
        _ = Task.Run(() => logs.RefreshBackgroundHistory(Id));
    }

    private bool _awaitingBackgroundResult;

    /// <summary>Shows the latest finished run in this backup's history, or
    /// the saved state when the service's history hasn't arrived yet.</summary>
    private void ShowLatestBackgroundResult()
    {
        // Not in within a moment, or unreadable: OnBackgroundHistoryRefreshed
        // brings it. The window never waits for it (U433).
        List<RunRecord>? read = null;
        try { read = _logs.HistoryByBackupIdIfReady(Id); }
        catch (Exception ex) { AppLogger.For<BackupCardViewModel>().Warning(ex, "Could not read the latest run of {Name}", Name); }
        var latest = (read ?? new()).Where(r => r.EndedUtc is not null && r.Status is not (BackupRunStatus.Running or BackupRunStatus.NeverRun))
            .OrderBy(r => r.EndedUtc).LastOrDefault();
        // The run just measured its sources: show those sizes, not the estimate.
        ServiceMeasuredSizes.Invalidate();
        foreach (var line in Sources)
            if (!Snapshot.SourceLastSizeBytes.ContainsKey(line.Path) && ServiceMeasuredSizes.For(Id, line.Path) is > 0 and var measured)
                line.ShowMeasured(measured);
        if (latest is not null) { Apply(latest); _awaitingBackgroundResult = false; return; }
        SetRun(CardRun.None);
        OverallPercent = 0;
        ApplyStoredRunState(Snapshot);
    }

    /// <summary>The service's history for this backup was read again.</summary>
    internal void OnBackgroundHistoryRefreshed()
    {
        if (_awaitingBackgroundResult && BackgroundRunId is null && !ServiceLocator.Orchestrator.IsRunning(Id)) ShowLatestBackgroundResult();
    }

    public void Dispose()
    {
        _disposed = true;
        UpdateElapsedTimer();
        if (_backgroundActivity is not null) _backgroundActivity.Changed -= OnBackgroundActivity;
        if (_mountRegistry is not null) _mountRegistry.Changed -= OnMountChanged;
        if (_progressHandler is not null)
            ServiceLocator.Progress.Updated -= _progressHandler;
        // A test restore's session outlives the card: it kept the card alive
        // and updating (review, 30 November 2026).
        if (_testSession is not null) { _testSession.PropertyChanged -= OnTestSessionChanged; _testSession = null; }
    }

    /// <summary>
    /// Bound to the destination pill's Click. Opens the matching
    /// Destination editor by raising an event the parent
    /// BackupsViewModel handles (cards don't open windows themselves
    /// because they're hosted inside DataTemplates and have no direct
    /// access to a parent Window). Parameter is the destination id;
    /// parent VM resolves the actual model + opens the editor.
    /// </summary>
    [RelayCommand]
    private async Task EditDestination(string destinationId)
    {
        if (string.IsNullOrEmpty(destinationId)) return;
        var handler = EditDestinationRequested;
        if (handler is null) return;
        await handler(destinationId);
    }

    /// <summary>True iff the last run finished in a state worth
    /// drawing the user's attention to. Drives the inline "View logs"
    /// pill on the card header — clicking it jumps to Activity &amp;
    /// logs preselected on this backup so the user can see WHY without
    /// hunting. The user reported: "Would be good if there is an
    /// error/warning to add a View logs button/pill next to the backup
    /// name so users can click and be sent straight to the relevant
    /// logs."</summary>
    public bool HasAttentionStatus =>
        string.Equals(StatusClass, "warn", StringComparison.OrdinalIgnoreCase)
        || string.Equals(StatusClass, "fail", StringComparison.OrdinalIgnoreCase);

    partial void OnStatusClassChanged(string value)
    {
        OnPropertyChanged(nameof(HasAttentionStatus));
        OnPropertyChanged(nameof(ShowRunWarnLogs)); OnPropertyChanged(nameof(ShowRunActions));
        OnPropertyChanged(nameof(ShowRunFailLogs));
    }

    // "View logs" only where the log explains what the tile says (U265, owner
    // 28 November 2026: "Why does it show a View logs button under 9 days ago?
    // ... my instance says Backup health Restore check failed - 4h ago and
    // there is no View logs button below ... Make sure the view logs button
    // shows up nicely where really appropriate only").

    /// <summary>The last run finished with warnings: its log says which. Not
    /// for a missed schedule, which no log explains.</summary>
    public bool ShowRunWarnLogs => StatusClass == "warn" && DisplayedRunStatus == BackupRunStatus.Warning;
    /// <summary>The last run failed: its log says why.</summary>
    public bool ShowRunFailLogs => StatusClass == "fail";
    /// <summary>Retry and View logs under Last backup (U281).</summary>
    public bool ShowRunActions => ShowRunWarnLogs || ShowRunFailLogs;
    /// <summary>A check failed: its own log says why.</summary>
    public bool ShowCheckLogs => VerifyClass == "fail";

    partial void OnVerifyClassChanged(string value) => OnPropertyChanged(nameof(ShowCheckLogs));

    /// <summary>The failed check the Backup health tile shows (U281): Retry
    /// runs it again, View logs opens its run.</summary>
    public BackupCheckEntry? FailedCheck
    {
        get => _failedCheck;
        private set
        {
            if (!SetProperty(ref _failedCheck, value)) return;
            OnPropertyChanged(nameof(CanRetryCheck));
            OnPropertyChanged(nameof(RetryCheckTooltip));
        }
    }
    private BackupCheckEntry? _failedCheck;

    // Retry beside each View logs (U281, owner 28 November 2026: "there should
    // always be an easy Retry button when View logs show up so people know
    // what to do").

    /// <summary>Retry under Last backup runs the backup again: as Run now.</summary>
    public string RetryRunTooltip => string.IsNullOrEmpty(RunBlockedReason) ? Tr.Get("Code_BackupCard_RunThisBackupAgainNow") : RunBlockedReason;
    /// <summary>Retry under Backup health runs the failed check again; not
    /// while the backup or one of its checks runs.</summary>
    public bool CanRetryCheck => !IsVerifying && !IsRunning && FailedCheck is not null;
    public string RetryCheckTooltip => IsVerifying || IsRunning
        ? Tr.Get("Code_BackupCard_AvailableOnceThisBackupIs")
        : FailedCheck is { } failed ? Tr.Format("Code_BackupCard_RunTheAgainNow", BackupCheckHistory.DepthName(failed.Depth).ToLowerInvariant()) : "";

    /// <summary>The failed check's own run in Activity &amp; logs, not the
    /// backup's latest run; the backup's logs when that run isn't known.</summary>
    [RelayCommand]
    private void ViewCheckLogs()
    {
        var failed = FailedCheck is { RunId.Length: > 0 } shown ? shown
            : _checkEntries.Where(e => e.Status == BackupRunStatus.Failed && !string.IsNullOrEmpty(e.RunId))
                .OrderByDescending(e => e.When).FirstOrDefault();
        if (failed is not null) AppNavigator.OpenRun(Id, failed.RunId);
        else OpenBackupLogs();
    }

    /// <summary>Navigate to Activity &amp; logs and pre-select this
    /// backup so the most recent run's persisted log opens
    /// automatically. Mirrors the click-to-logs handler in
    /// <see cref="BackupOrchestrator.SendAlertsAsync"/>'s toast
    /// action.</summary>
    [RelayCommand]
    private void ViewLogs()
    {
        if (string.IsNullOrEmpty(Id)) return;
        // The run the tile shows, not the backup's latest run: a restore
        // check that ran after a backup with warnings opened instead (owner,
        // 2 December 2026: "it takes me to the restore check log instead of
        // the backup log").
        if (_displayedRunId is { Length: > 0 } shown) { AppNavigator.OpenRun(Id, shown); return; }
        OpenBackupLogs();
    }

    /// <summary>Activity &amp; logs on this backup, its most recent run selected.</summary>
    private void OpenBackupLogs()
    {
        AppNavigator.Go(NavItem.Logs);
        try
        {
            if (Avalonia.Application.Current?.ApplicationLifetime
                is Avalonia.Controls.ApplicationLifetimes.IClassicDesktopStyleApplicationLifetime l
                && l.MainWindow?.DataContext is MainWindowViewModel vm)
            {
                vm.Logs.SelectBackupById(Id);
            }
        }
        catch (Exception ex) { AppLogger.For<BackupCardViewModel>().Warning(ex, "ViewLogs handler threw for {Id}", Id); }
    }

    /// <summary>True iff the host is Windows AND the WebDAV-mount
    /// registry is alive. Bound to the IsVisible of the "Mount in
    /// Explorer" button so it disappears on macOS / Linux entirely
    /// rather than rendering a disabled action with no obvious
    /// reason.</summary>
    public bool CanMountSnapshot => _mountRegistry is not null;

    private void OnMountChanged(string backupId)
    {
        if (backupId != Id || _disposed) return;
        Avalonia.Threading.Dispatcher.UIThread.Post(RefreshMount);
    }

    private void RefreshMount()
    {
        if (_disposed || _mountRegistry is null) return;
        MountedDrive = _mountRegistry.GetMountedDrive(Id);
        MountedDescription = _mountRegistry.GetMountedDescription(Id);
        // Keep "Starting" from the click until the registry reports.
        var progress = _mountRegistry.GetMountProgress(Id);
        MountProgress = progress ?? (_mountClicked ? MountProgress : null);
        MountPercent = progress is null ? null : _mountRegistry.GetMountPercent(Id);
    }

    private bool _mountClicked;

    /// <summary>Asks which revisions to mount (U162): the picker window, wired
    /// by the backups page. Null (tests, a card shown elsewhere) mounts the
    /// latest revision; a null answer means the person cancelled.</summary>
    public Func<Task<Services.WebDav.MountSelection?>>? ChooseMountRevisions { get; set; }

    /// <summary>Mount the chosen revisions of this backup as a Windows drive,
    /// then open Explorer at it; Unmount when mounted. The picker comes first
    /// (U162); from then on the card says "Mounting…" with what it is doing,
    /// then "Mounted as Z:" with Open in Explorer; a failure is shown on the
    /// card (U158).</summary>
    [RelayCommand]
    private async Task MountInExplorer()
    {
        var registry = _mountRegistry;
        if (registry is null) return; // not Windows; the button is hidden anyway
        MountError = null;
        try
        {
            if (registry.GetMountedDrive(Id) is not null)
            {
                await registry.UnmountAsync(Id);
                return;
            }
            var choose = ChooseMountRevisions;
            if (choose is null) { _mountClicked = true; MountProgress = Tr.Get("Code_BackupCard_Starting"); }
            if (!await VaultGate.EnsureReadableAsync(Tr.Get("Code_BackupCard_BackspaceNeedsYourSavedPasswords")).ConfigureAwait(true)) return;
            Services.WebDav.MountSelection? selection = null;
            if (choose is not null && (selection = await choose().ConfigureAwait(true)) is null)
                return; // cancelled in the picker
            _mountClicked = true;
            MountProgress = Tr.Get("Code_BackupCard_Starting");
            var result = selection is null
                ? await registry.MountForAsync(Snapshot).ConfigureAwait(true)
                : await registry.MountForAsync(Snapshot, selection).ConfigureAwait(true);
            if (!result.Succeeded && !_disposed) MountError = Tr.Format("Code_BackupCard_CouldntMount", Tr.Shown(result.Message));
        }
        catch (OperationCanceledException) { /* Cancel on the card */ }
        catch (Exception ex)
        {
            // The mount path crosses several can-throw seams (the engine,
            // the destination, the WinFsp driver). Never an async-void crash.
            AppLogger.For<BackupCardViewModel>().Error(ex, "MountInExplorer threw for {Name}", Snapshot.Name);
            if (!_disposed) MountError = Tr.Format("Code_BackupCard_CouldntMount", Tr.Shown(ex.Message));
        }
        finally
        {
            _mountClicked = false;
            if (Avalonia.Threading.Dispatcher.UIThread.CheckAccess()) RefreshMount();
            else OnMountChanged(Id);
        }
    }

    [RelayCommand]
    private void OpenMountedDrive() => _mountRegistry?.OpenInExplorer(Id);

    [RelayCommand]
    private void CancelMount() => _mountRegistry?.CancelPending();

    [RelayCommand]
    private void DismissMountError() => MountError = null;

    /// <summary>
    /// Wired by the parent BackupsViewModel at construction. Raised
    /// when the user clicks a destination pill on this card; the
    /// handler opens the Edit Destination dialog and persists changes.
    /// </summary>
    public Func<string, Task>? EditDestinationRequested { get; set; }

    /// <summary>Compose the per-pill hover tooltip: a friendly kind
    /// label + the actual location + a click hint. The location string
    /// varies by kind: a folder path for local-like destinations, the
    /// cloud sub-path for OAuth destinations, and bucket/region for S3.
    /// Earlier the pill bound to the parent card's RunningActionTooltip,
    /// which is empty when the backup isn't running, so hovering on the
    /// pill while idle showed an empty grey rectangle.</summary>
    private static string BuildDestinationTooltip(Destination d)
    {
        var kind = d.Kind switch
        {
            DestinationKind.LocalFolder       => Tr.Get("Code_BackupCard_LocalFolder"),
            DestinationKind.ExternalDrive     => Tr.Get("Code_BackupCard_ExternalDrive"),
            DestinationKind.NetworkShare      => Tr.Get("Code_BackupCard_NetworkShare"),
            DestinationKind.DropboxAppScoped  => Tr.Get("Code_BackupCard_DropboxAppScoped"),
            DestinationKind.DropboxFullAccess => Tr.Get("Code_BackupCard_DropboxFullAccess"),
            DestinationKind.OneDrivePersonal  => Tr.Get("Code_BackupCard_OneDrivePersonal"),
            DestinationKind.OneDriveBusiness  => Tr.Get("Code_BackupCard_OneDriveBusiness"),
            DestinationKind.GoogleDrive       => Tr.Get("Code_BackupCard_GoogleDrive"),
            DestinationKind.S3Compatible      => "S3-compatible",
            _ => d.Kind.ToString(),
        };
        string location;
        if (d.Kind == DestinationKind.S3Compatible)
        {
            var bucket = string.IsNullOrWhiteSpace(d.S3Bucket) ? Tr.Get("Code_BackupCard_NoBucket") : d.S3Bucket;
            var endpoint = string.IsNullOrWhiteSpace(d.S3Endpoint) ? "" : $" @ {d.S3Address}";
            var sub = string.IsNullOrWhiteSpace(d.PathOrSubpath) ? "" : $"/{d.PathOrSubpath.TrimStart('/')}";
            location = $"{bucket}{sub}{endpoint}";
        }
        else
        {
            location = string.IsNullOrWhiteSpace(d.PathOrSubpath) ? Tr.Get("Code_BackupCard_NoLocationSet") : d.ShownLocation;
        }
        return Tr.Format("Code_BackupCard_ClickToEditThisDestination", d.Name, kind, location);
    }

    /// <summary>True iff the existing SourceLine collection's paths
    /// sequence-equal the new source list (case-insensitive). Hot-path
    /// short-circuit for the common case where Apply(b) is called with
    /// the same backup snapshot.</summary>
    private static bool SourcesMatch(
        IReadOnlyList<SourceLine> existing,
        IReadOnlyList<string> desired)
    {
        for (int i = 0; i < existing.Count; i++)
            if (!string.Equals(existing[i].Path, desired[i], DownloadsRelocation.PathComparison))
                return false;
        return true;
    }

    /// <summary>True iff the existing destination pills sequence-equal
    /// the desired set on every visible field. DestinationPill is
    /// immutable so a field-by-field equality check is sufficient — no
    /// need to compare ToolTip text since it's derived from kind +
    /// location.</summary>
    private static bool DestinationsMatch(
        IReadOnlyList<DestinationPill> existing,
        IReadOnlyList<DestinationPill> desired)
    {
        if (existing.Count != desired.Count) return false;
        for (int i = 0; i < existing.Count; i++)
        {
            var a = existing[i];
            var b = desired[i];
            if (!string.Equals(a.Id, b.Id, StringComparison.Ordinal)) return false;
            if (!string.Equals(a.Name, b.Name, StringComparison.Ordinal)) return false;
            if (!string.Equals(a.DisplayLabel, b.DisplayLabel, StringComparison.Ordinal)) return false;
            if (a.Kind != b.Kind) return false;
            if (!string.Equals(a.Tooltip, b.Tooltip, StringComparison.Ordinal)) return false;
        }
        return true;
    }

    // HumanAgo lived here as a private static until code-review flagged
    // three duplicate copies across the VM layer; promoted to
    // HumanFormat.Ago. Call sites above were updated in lockstep.

    /// <summary>
    /// Display-time rewrite of a stored RunRecord summary. New
    /// successful no-op runs get "Completed in Xs" from
    /// <see cref="BackupOrchestrator.BuildSummary"/>, but the
    /// persisted history.json still holds the older bare "in Xs"
    /// shape — rendering that as "LAST in 4s · 7d ago" reads as a
    /// missing-verb sentence. The user reported: "I am still seeing
    /// LAST in 4s — 7d ago (no Completed), make sure the changes
    /// were applied everywhere relevant." This catches up old
    /// records at render time so they look the same as new ones.
    /// Only applies to Success runs; Skipped / Warning / Failed
    /// already have descriptive prefixes ("Manually skipped after",
    /// "5 errors · in", etc.).
    /// </summary>
    private static string NormaliseSuccessSummary(string? raw, BackupRunStatus status)
    {
        var s = raw is null ? "—" : RunSummaryWording.ForDisplay(raw, status);
        if (status != BackupRunStatus.Success) return s;
        // Bare "in 4s" / "in 1h 12m" / "in 1m 12s" with no leading
        // descriptive parts → prepend "Completed". The regex
        // requires a digit immediately after "in " so we don't
        // accidentally rewrite something like "in case of …" — the
        // duration pattern always starts with a number.
        // Other shapes ("1.2 GB uploaded · in 5s", "Manually skipped
        // after 2s", etc.) pass through unchanged because they
        // already read fine.
        if (NormaliseSuccessRx.IsMatch(s))
            return "Completed " + s;
        return s;
    }

    private static readonly System.Text.RegularExpressions.Regex NormaliseSuccessRx =
        new(@"^in \d", System.Text.RegularExpressions.RegexOptions.Compiled);

    /// <summary>One row in the Sources column. Observable so the
    /// per-source percent / running flag drive a live progress bar
    /// behind the path label.</summary>
    public sealed partial class SourceLine : ObservableObject
    {
        public string Path { get; }
        [ObservableProperty] private double _percentComplete;
        [ObservableProperty] private bool _isRunning;
        [ObservableProperty] private string _detail = "";
        /// <summary>Short, human-formatted size of the source from the
        /// last successful run ("1.2 GB", "84 MB", …). Empty until the
        /// first successful backup populates the per-source size cache
        /// in <see cref="Backup.SourceLastSizeBytes"/>; rendered in
        /// parentheses next to the path on the BackupCard.</summary>
        [ObservableProperty] private string _sizeLabel = "";
        [ObservableProperty] private string _sizeTooltip = "";
        public bool HasSize => !string.IsNullOrEmpty(SizeLabel);
        partial void OnSizeLabelChanged(string value) =>
            OnPropertyChanged(nameof(HasSize));
        public SourceLine(string path) { Path = path; }

        private bool _measured;
        private bool _estimating;
        /// <summary>Shows the size the running backup counted.</summary>
        public bool ShowsCounted { get; set; }

        public void ShowMeasured(long bytes)
        {
            _measured = true;
            SizeLabel = BackupLiveProgress.Bytes(bytes);
            SizeTooltip = Tr.Get("Code_BackupCard_SizeMeasuredByTheLast");
        }

        /// <summary>While a backup runs, the size it counted, once its count is
        /// complete: the last backup's size next to a different total on the
        /// progress line read as a contradiction (U141, 5 November 2026: "179 GB"
        /// on the source, "172 / 190 GB" below it).</summary>
        public void ShowCounted(string detail)
        {
            if (BackupLiveProgress.CountedTotal(detail) is not { } total || total == SizeLabel) return;
            _measured = true;
            ShowsCounted = true;
            SizeLabel = total;
            SizeTooltip = Tr.Get("Code_BackupCard_SizeCountedByTheBackup");
        }

        /// <summary>Before a first successful backup, shows the size of the
        /// files this backup will hold: its exclusion rules applied, files
        /// kept only in the cloud left out (U123). Replaced by the measured
        /// size once a backup has run (U106). The probe is shared and cached,
        /// so each folder is read at most once per session and set of rules.</summary>
        public void ShowEstimate(SourceSizeRules rules)
        {
            _measured = false;
            _wantedRules = rules;
            if (ServiceLocator.SizeProbe is not { } probe) return;
            if (probe.TryGetCached(Path, rules) is { } cached) { ApplyEstimate(cached); return; }
            if (_estimating) return;
            _estimating = true;
            _ = Task.Run(async () =>
            {
                SourceSizeResult? result = null;
                try { result = await probe.GetOrComputeAsync(Path, CancellationToken.None, rules: rules); }
                catch (Exception) { }
                Avalonia.Threading.Dispatcher.UIThread.Post(() =>
                {
                    _estimating = false;
                    // Rules changed while this one was measured: the request
                    // made meanwhile was dropped and the size shown was for
                    // the old rules (review, 30 November 2026).
                    if (_wantedRules is { } wanted && wanted != rules) { ShowEstimate(wanted); return; }
                    if (result is { } measured) ApplyEstimate(measured);
                });
            });
        }

        private SourceSizeRules? _wantedRules;

        private void ApplyEstimate(SourceSizeResult result)
        {
            if (_measured || !result.Completed || result.Bytes <= 0) return;
            // "~178 GB" and "178+ GB", as on the progress line (U133, 4 November
            // 2026: "about 178.04 GB" next to "30 / ~178 GB").
            var size = BackupLiveProgress.Bytes(result.Bytes);
            (SizeLabel, SizeTooltip) = result.Approximate
                ? ($"~{size}", Tr.Get("Code_BackupCard_SpaceUsedOnTheWhole"))
                : result.Truncated
                    ? ($"{size[..size.LastIndexOf(' ')]}+ {size[(size.LastIndexOf(' ') + 1)..]}", Tr.Get("Code_BackupCard_AtLeastThisMuchReading"))
                    : ($"~{size}", Tr.Get("Code_BackupCard_EstimatedBeforeTheFirstBackup"));
            if (result.UnreadableNote is { } note) SizeTooltip += Environment.NewLine + note;
            if (result.CloudOnlyNote is { } cloud) SizeTooltip += Environment.NewLine + cloud;
        }
    }

    /// <summary>One pill in the Destinations column. Identity fields
    /// (Id, Name, Kind, Tooltip) are immutable — only the live progress
    /// fill (<see cref="PercentComplete"/>) mutates. Pills are replaced
    /// wholesale by <see cref="Apply(Backspace.Models.Backup)"/> only
    /// when the structural set changes (different destinations, ids,
    /// kinds); otherwise the existing pills are kept so their progress
    /// state survives a Config.Changed-driven refresh that didn't
    /// actually touch the destinations list. <see cref="IsClickable"/>
    /// is false for "(missing)" pills (the underlying destination was
    /// deleted from config), so the view can disable the button
    /// instead of letting the click silently no-op.
    /// </summary>
    public sealed partial class DestinationPill : ObservableObject
    {
        public string Id { get; }
        public string Name { get; }
        public DestinationKind Kind { get; }
        public string Tooltip { get; }
        public string DisplayLabel { get; }
        public bool IsClickable => !string.IsNullOrEmpty(Id);

        /// <summary>0..100 — drives the per-pill progress fill so the
        /// user can see at a glance which destination is lagging in a
        /// multi-destination run. Updated from the
        /// <see cref="BackupProgressService"/> snapshot's
        /// <see cref="BackupProgressService.BackupProgress.Destinations"/>
        /// dictionary keyed by destination Name.</summary>
        [ObservableProperty] private double _percentComplete;

        public DestinationPill(string id, string name, DestinationKind kind, string tooltip, string? location = null)
        {
            Id = id; Name = name; Kind = kind; Tooltip = tooltip;
            DisplayLabel = (kind is DestinationKind.LocalFolder or DestinationKind.ExternalDrive or DestinationKind.NetworkShare)
                && !string.IsNullOrWhiteSpace(location) ? location : name;
        }
    }
}
