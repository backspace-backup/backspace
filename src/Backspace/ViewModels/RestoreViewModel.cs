using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Backspace.Models;
using Backspace.Services;
using Backspace.Views;
using Backspace.Localization;

namespace Backspace.ViewModels;

/// <summary>
/// Step-by-step wizard. Each step has its own property visibility; navigation is
/// linear with Back/Next, and destructive paths (overwriting the original
/// source) gate on an OVERWRITE-to-confirm dialog before Phase 1 begins.
/// </summary>
public sealed partial class RestoreViewModel : ViewModelBase, IDisposable
{
    // ---- wizard state ----

    public enum Step { PickBackup, PickSource, PickDestination, PickRevision, PickFiles, PickTarget, Progress, Summary, ItemVersions }
    [ObservableProperty] private Step _currentStep = Step.PickBackup;

    // Step 1 — DEAD STATE. The wizard's only entry point is now
    // AppNavigator.PreselectRestoreBackup from a BackupCard's
    // "Restore files" button (the sidebar nav was removed). The
    // PickBackup step renders a defensive "open a backup card to
    // start" empty-state placeholder when SelectedBackup is null
    // (e.g. someone reaches the wizard via a stale shortcut). The
    // Backups collection survives so OnPreselectRequested can resolve
    // the inbound id back to a live model.
    public ObservableCollection<Backup> Backups { get; } = new();
    [ObservableProperty] private Backup? _selectedBackup;

    // Step 1b (only when backup has >1 source).
    // SourcesForBackup is the multi-select pick list — each row carries
    // its own IsSelected flag so the wizard can run a restore for any
    // subset of the backup's sources in one pass. SelectedSourcePath
    // stays around as the "currently in-flight" pointer used by the
    // single-source PickRevision / PickFiles flow; for multi-source
    // restores we drive that pointer programmatically as the loop
    // walks each picked source.
    public ObservableCollection<SourcePickRow> SourcesForBackup { get; } = new();
    [ObservableProperty] private string? _selectedSourcePath;

    /// <summary>
    /// True iff the user picked more than one source on the
    /// PickSource step. The wizard then bypasses per-source revision
    /// + file picking and runs RestoreEngine for each picked source
    /// using the latest revision and every file. Reset in
    /// <see cref="RestartWizard"/>.
    /// </summary>
    [ObservableProperty] private bool _multiSourceMode;

    /// <summary>Paths actually checked on the PickSource step
    /// (multi-select). For single-source backups this is auto-set to
    /// the lone source.</summary>
    public IReadOnlyList<string> CheckedSourcePaths =>
        SourcesForBackup.Where(r => r.IsSelected).Select(r => r.Path).ToList();

    /// <summary>True iff at least one source row is checked — drives
    /// the PickSource step's Next button enable state.</summary>
    public bool HasAnyCheckedSource =>
        SourcesForBackup.Any(r => r.IsSelected);

    /// <summary>
    /// Where "To the original folder where they came from" puts the files, under that choice
    /// on the last step: the folder, or how many folders. What happens to
    /// files already there is said under "Replace files already there"
    /// (U217, owner: help text in the words of what it comments on).
    /// </summary>
    public string OriginalSourceTargetLabel => MultiSourceMode
        ? Tr.Format("Code_Restore_EachOfTheFoldersYou", CheckedSourcePaths.Count)
        : SelectedSourcePath is { } path && SelectedBackup is { } backup
            ? EarlierComputers.OriginalPlace(backup, path, DateTime.UtcNow) : SelectedSourcePath ?? "";

    /// <summary>What "Replace files already there" does, as it is set (U217).</summary>
    public string ReplaceHelp => OverwriteExisting
        ? (TargetOriginalSource
            ? Tr.Get("Code_Restore_AFileAlreadyThereIs")
            : Tr.Get("Code_Restore_AFileAlreadyThereIs2"))
        : Tr.Get("Code_Restore_AFileAlreadyThereStays");

    /// <summary>What "Keep files in their folders" does, as it is set (U217).</summary>
    public string FoldersHelp => PreserveStructure
        ? Tr.Get("Code_Restore_EachFileGoesBackInto")
        : Tr.Get("Code_Restore_EveryFileGoesStraightInto");

    /// <summary>What "Keep the files' permissions" does, as it is set (U217).</summary>
    public string PermissionsHelp => KeepPermissions
        ? Tr.Get("Code_Restore_EachFileGetsBackWho")
        : Tr.Get("Code_Restore_EachFileGetsThePermissions");

    /// <summary>What this restore brings back, above its button (U217).</summary>
    public string RestoreWhatLabel => MultiSourceMode
        ? Tr.Format("Code_Restore_FoldersEachAsBackedUp", CheckedSourcePaths.Count)
        : SelectedRevision is { } revision
            // Files and size once the revision is read whole (it may finish
            // while this step is open), else how many items were ticked.
            ? FileTree?.SelectedFiles is null && _treeChoice is { } choice
                ? Tr.Plural("Code_Restore_ItemsAsBackedUpOn", choice.Paths.Count + choice.BringBack.Count, revision.CreatedUtc.ToLocalTime())
                : Tr.Plural("Code_Restore_FilesAsBackedUpOn", SelectedFilesCount, HumanFormat.Size(SelectedFilesBytes), revision.CreatedUtc.ToLocalTime())
            : "";

    /// <summary>
    /// Re-fire all derived properties that change with multi-source
    /// state: the original-source target label (singular vs N-folders
    /// copy), the wizard step counter (file picking is bypassed in
    /// multi-source so the count contracts), and CanGoBack (PickTarget
    /// rewinds differently depending on mode).
    /// </summary>
    partial void OnMultiSourceModeChanged(bool value)
    {
        OnPropertyChanged(nameof(IsStepPickOneRevision));
        OnPropertyChanged(nameof(IsStepPickRevisionPerSource));
        OnPropertyChanged(nameof(IsScrollableInputStep));
        OnPropertyChanged(nameof(OriginalSourceTargetLabel));
        OnPropertyChanged(nameof(RestoreWhatLabel));
        OnPropertyChanged(nameof(SelectedRevisionIncomplete));
        OnPropertyChanged(nameof(WizardStepLabel));
        OnPropertyChanged(nameof(CanGoBack));
        // Multi-source mode flips the "Next" button labels because
        // the wizard skips PickFiles in multi-source mode.
        OnPropertyChanged(nameof(NextLabelAfterSource));
        OnPropertyChanged(nameof(NextLabelAfterRevision));
    }

    /// <summary>
    /// Re-fire Next-label PropertyChanged whenever the backup shape
    /// changes (different source / destination counts → wizard
    /// skips different steps → buttons should rename). Called from
    /// every place that mutates SourcesForBackup or
    /// DestinationsForBackup.
    /// </summary>
    private void RaiseNextLabelsChanged()
    {
        OnPropertyChanged(nameof(NextLabelAfterSource));
        OnPropertyChanged(nameof(NextLabelAfterDestination));
        OnPropertyChanged(nameof(NextLabelAfterRevision));
        OnPropertyChanged(nameof(NextLabelAfterFiles));
    }
    partial void OnSelectedSourcePathChanged(string? value)
        => OnPropertyChanged(nameof(OriginalSourceTargetLabel));

    // Step 2
    /// <summary>
    /// Per-row VM wrappers for the destination picker. The earlier
    /// pattern bound RadioButton.IsChecked through
    /// <c>$parent[ItemsControl].((vm:RestoreViewModel)DataContext).SelectedDestination</c>
    /// + a RefEq converter, but that chain didn't propagate the
    /// OnPropertyChanged from <see cref="SelectedDestination"/> back
    /// to the per-row binding on Avalonia 11 — clicks DID set the VM
    /// property, the radio dot just never visually updated. The user
    /// reported "Clicking on Which destination to read from doesn't
    /// work at all, it won't select the item."
    ///
    /// Mirroring the working <see cref="SourcePickRow"/> pattern: wrap
    /// each Destination in a row VM with its own
    /// <see cref="DestinationPickRow.IsSelected"/> ObservableProperty
    /// the radio dot binds to directly. Mutual exclusion is enforced
    /// in <see cref="PickDestination"/> by toggling every other row's
    /// flag off.
    /// </summary>
    public ObservableCollection<DestinationPickRow> DestinationPickRows { get; } = new();
    /// <summary>Legacy list — kept for the few internal call sites
    /// (count checks in <c>WizardStepLabel</c> / <c>CanGoBack</c>).
    /// Stays in lockstep with <see cref="DestinationPickRows"/>.</summary>
    public ObservableCollection<Destination> DestinationsForBackup { get; } = new();
    [ObservableProperty] private Destination? _selectedDestination;
    [ObservableProperty] private string _selectedStorageName = "default";

    // Step 3
    public ObservableCollection<RevisionSummary> Revisions { get; } = new();
    [ObservableProperty] private RevisionSummary? _selectedRevision;
    partial void OnSelectedRevisionChanged(RevisionSummary? value)
    {
        RefreshKeepPermissions();
        OnPropertyChanged(nameof(RestoreWhatLabel));
        OnPropertyChanged(nameof(CanContinueFromRevision));
        OnPropertyChanged(nameof(SelectedRevisionIncomplete));
        OnPropertyChanged(nameof(SelectedRevisionIncompleteHelp));
        ReadFilesSoon(value);
        _ = ReadNotReadItemsAsync(value);
    }

    /// <summary>A revision made since 1.23.0 keeps the list of what its
    /// backup could not read in a file of its own (U421): read when the
    /// revision is picked, then shown below the list.</summary>
    private async Task ReadNotReadItemsAsync(RevisionSummary? revision)
    {
        if (revision is not { NotRead: > 0, NotReadSource: { Items: null } } picked) return;
        try { await picked.NotReadItemsAsync(CancellationToken.None); }
        catch (OperationCanceledException) { return; }
        if (SelectedRevision != revision) return;
        OnUiThread(() =>
        {
            OnPropertyChanged(nameof(SelectedRevisionIncompleteHelp));
        });
    }

    // ---- reading a revision's files ahead (U405) ----
    // Reading the files of a revision is restic listing its whole tree: 1.4 s
    // for 20,000 files from a local disk, longer from the cloud, while showing
    // them once read takes under 0.1 s. The revision picked is read as soon as
    // it stays chosen for a moment, so Next usually finds its files ready;
    // Next waits for that same reading rather than starting another.

    private RevisionReading? _filesRead;
    private CancellationTokenSource? _readSoon;
    /// <summary>How long a revision stays chosen before its files are read:
    /// moving through the list with the arrow keys reads none of those passed.</summary>
    internal static TimeSpan ReadAheadDelay { get; set; } = TimeSpan.FromMilliseconds(300);

    private string FilesKey(RevisionSummary revision) => string.Join("|", SelectedBackup?.Id, SelectedDestination?.Id,
        SelectedStorageName, SelectedSourcePath ?? SelectedBackup?.SourcePaths.FirstOrDefault(), revision.SnapshotId ?? "#" + revision.Number);

    private void ReadFilesSoon(RevisionSummary? revision)
    {
        try { _readSoon?.Cancel(); _readSoon?.Dispose(); } catch (ObjectDisposedException) { }
        _readSoon = null;
        if (revision is not { } chosen || MultiSourceMode || CurrentStep != Step.PickRevision
            || SelectedBackup is null || SelectedDestination is null || ShowingSavedRevisions) return;
        var soon = _readSoon = new CancellationTokenSource();
        _ = Dispatcher.UIThread.InvokeAsync(async () =>
        {
            try { await Task.Delay(ReadAheadDelay, soon.Token); }
            catch (OperationCanceledException) { return; }
            if (SelectedRevision == chosen && CurrentStep == Step.PickRevision && !MultiSourceMode)
                ReadFiles(chosen, use: false);
        });
    }

    /// <summary>The reading of the revision's whole tree: the one already
    /// under way or done for it, or a new one. The reading of another
    /// revision is stopped (U405): only one revision's files are shown.</summary>
    private RevisionReading ReadFiles(RevisionSummary revision, bool use)
    {
        var key = FilesKey(revision);
        if (_filesRead is { } read && read.Key == key && !read.Whole.IsCanceled && !read.Whole.IsFaulted)
        {
            read.Used |= use;
            return read;
        }
        StopReading();
        var backup = SelectedBackup!;
        var destination = SelectedDestination!;
        var storage = SelectedStorageName;
        var source = SelectedSourcePath ?? backup.SourcePaths.FirstOrDefault() ?? "";
        return _filesRead = new RevisionReading(key, revision.FileCount, (onNodes, ct) =>
            ServiceLocator.Revisions.ListTreeAsync(backup, source, destination, storage, revision.Number, revision.SnapshotId, onNodes, ct)) { Used = use };
    }

    private void StopReading()
    {
        if (FileTree is { } shown && ReferenceEquals(_filesRead?.Tree, shown)) FileTree = null;
        _filesRead?.Dispose();
        _filesRead = null;
    }

    /// <summary>The chosen revision lacks files its backup couldn't read (U403).</summary>
    public bool SelectedRevisionIncomplete => !MultiSourceMode && SelectedRevision is { IsIncomplete: true };

    /// <summary>What that means, below the list of revisions, and, when an
    /// earlier revision may have what it lacks, that the next step offers it.</summary>
    public string SelectedRevisionIncompleteHelp => SelectedRevision is not { } revision ? ""
        : CanBringBack(revision) ? revision.IncompleteHelp + "\n" + Tr.Get("Code_Restore_MissingPickedNext")
        : revision.IncompleteHelp;

    /// <summary>The revision names what it lacks and has revisions before it
    /// to look in (U403).</summary>
    private bool CanBringBack(RevisionSummary revision) => !MultiSourceMode && revision.NotReadItems.Count > 0
        && Revisions.Any(r => r.Number < revision.Number);

    /// <summary>What is being read now (U461): one thing, ended only by
    /// whoever started it, so a spinner never outlives its reading.</summary>
    public RestoreReading Reading
    {
        get => _reading;
        internal set
        {
            if (!SetProperty(ref _reading, value)) return;
            OnPropertyChanged(nameof(LoadingRevisions));
            OnPropertyChanged(nameof(LoadingFiles));
            OnPropertyChanged(nameof(PreparingChoice));
            OnPropertyChanged(nameof(CanContinueMultiSource));
            OnPropertyChanged(nameof(ShowNoRevisionsHint));
        }
    }
    private RestoreReading _reading;
    private object? _reader;
    public bool LoadingRevisions => Reading == RestoreReading.Revisions;

    private object BeginReading(RestoreReading what)
    {
        var reader = _reader = new object();
        Reading = what;
        return reader;
    }

    private void EndReading(object reader)
    {
        if (!ReferenceEquals(_reader, reader)) return; // another took over
        _reader = null;
        Reading = RestoreReading.None;
    }

    /// <summary>The list of revisions is no longer wanted: its reading stops
    /// and shows nothing any more.</summary>
    private void StopReadingRevisions()
    {
        try { _revisionLoadCts?.Cancel(); } catch { }
        if (LoadingRevisions) { _reader = null; Reading = RestoreReading.None; }
    }

    /// <summary>
    /// Multi-source restore summary — one read-only row per picked
    /// source showing its latest revision's number, age, and size. The
    /// PickRevision step renders this list (instead of the single-
    /// source ListBox picker) when <see cref="MultiSourceMode"/> is
    /// true, so the user always SEES which moment-in-time the wizard
    /// will restore from before clicking forward. Previously multi-
    /// source mode skipped the revision step entirely, jumping
    /// straight to PickTarget — which the user reported as "click
    /// Pick a revision and it goes straight to Step 6, no revision
    /// selection". The user explicitly asked: "Always show revision
    /// even if there is only one (helpful for user to see how old
    /// it is)" — that's what this collection serves.
    /// </summary>
    public ObservableCollection<MultiSourceRevisionRow> MultiSourceRevisions { get; } = new();
    private readonly HashSet<MultiSourceRevisionRow> _watchedRevisionRows = new();

    /// <summary>True iff at least one revision is available to pick. The
    /// view binds the ListBox visibility to this so an empty list doesn't
    /// render a hollow border above the action buttons.</summary>
    public bool HasRevisions => Revisions.Count > 0;
    /// <summary>True iff the revision pane should display the
    /// "no revisions yet" empty-state placeholder — i.e., we finished
    /// loading, no error, and nothing came back. Loading and error
    /// states are surfaced separately above the list.</summary>
    public bool ShowNoRevisionsHint =>
        !LoadingRevisions
        && string.IsNullOrEmpty(LoadError)
        && Revisions.Count == 0;

    // Step 4: the revision's tree, ticked and searched (U405).
    [ObservableProperty] private RestoreTree? _fileTree;
    public bool LoadingFiles => Reading == RestoreReading.Files;
    /// <summary>Next waits for the rest of the revision to be read, to know
    /// exactly what the ticks cover.</summary>
    public bool PreparingChoice => Reading == RestoreReading.Choice;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(RestoreWhatLabel))] private int _selectedFilesCount;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(RestoreWhatLabel))] private long _selectedFilesBytes;
    /// <summary>What the ticks came to when Next was pressed.</summary>
    private TreeChoice? _treeChoice;
    public bool HasFileSelection => FileTree?.HasSelection == true;

    partial void OnFileTreeChanged(RestoreTree? oldValue, RestoreTree? newValue)
    {
        if (oldValue is not null) oldValue.SelectionChanged -= OnTreeSelectionChanged;
        if (newValue is not null) newValue.SelectionChanged += OnTreeSelectionChanged;
        OnTreeSelectionChanged();
    }

    private void OnTreeSelectionChanged()
    {
        SelectedFilesCount = FileTree?.SelectedFiles ?? 0;
        SelectedFilesBytes = FileTree?.SelectedBytes ?? 0;
        OnPropertyChanged(nameof(HasFileSelection));
        OnPropertyChanged(nameof(RestoreWhatLabel));
    }

    // Step 5
    [ObservableProperty] private bool _targetOriginalSource = true;

    /// <summary>Positive-named mirror of <see cref="TargetOriginalSource"/>,
    /// read One-Way by the second radio of the "target" group and by the
    /// "different folder" field enables. Deliberately get-only: the
    /// radios write to the VM through check-only handlers in
    /// RestoreView.axaml.cs. Two-way radio bindings here ping-ponged
    /// forever under RadioButtonGroupManager while templates applied
    /// (every uncheck wrote back and flipped the source, which
    /// re-flipped the sibling) and hung the visual suite at 100% CPU.</summary>
    public bool TargetDifferentFolder => !TargetOriginalSource;

    partial void OnTargetOriginalSourceChanged(bool value)
    {
        OnPropertyChanged(nameof(TargetDifferentFolder));
        OnPropertyChanged(nameof(ReplaceHelp));
        RefreshKeepPermissions();
    }

    /// <summary>"Keep the files' permissions" (U217, owner go-ahead, 13
    /// November 2026): the saved access lists of the files, or those of the
    /// folder they land in, as files copied there would get. Ticked when
    /// restoring to their original place on the computer that backed them up;
    /// unticked elsewhere, where the saved lists may name accounts that don't
    /// exist. Run as you, you own what you restore either way.</summary>
    [ObservableProperty, NotifyPropertyChangedFor(nameof(PermissionsHelp))] private bool _keepPermissions = true;
    private bool _keepPermissionsChosen;

    partial void OnKeepPermissionsChanged(bool value) { if (!_settingKeepPermissions) _keepPermissionsChosen = true; }
    private bool _settingKeepPermissions;

    /// <summary>The default unless the person chose: the original place, on the computer that made the backup.</summary>
    internal static bool KeepPermissionsByDefault(bool originalPlace, string? snapshotHost) =>
        originalPlace && (string.IsNullOrEmpty(snapshotHost) || string.Equals(snapshotHost, Environment.MachineName, StringComparison.OrdinalIgnoreCase));

    private void RefreshKeepPermissions()
    {
        if (_keepPermissionsChosen) return;
        _settingKeepPermissions = true;
        try { KeepPermissions = KeepPermissionsByDefault(TargetOriginalSource, SelectedRevision?.Hostname); }
        finally { _settingKeepPermissions = false; }
    }

    /// <summary>Whether Backspace, run as you, may restore everything to this
    /// folder: the system checks its access and nothing is created (U217).</summary>
    internal static bool CanWriteInto(string target) => RestoreAccess.Closed(target) is null;

    internal static string CannotWriteMessage(string folder) =>
        Tr.Format(OperatingSystem.IsWindows() ? "Code_Restore_BackspaceCantWriteToYour" : "Code_Restore_BackspaceCantWriteToYourUnix", folder);

    [ObservableProperty] private string _customTargetPath = "";
    [ObservableProperty, NotifyPropertyChangedFor(nameof(FoldersHelp))] private bool _preserveStructure = true;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(ReplaceHelp))]
    private bool _overwriteExisting = true;
    [ObservableProperty] private int _threads = 4;

    // Step 6 (progress)
    [ObservableProperty] private int _totalFiles;
    [ObservableProperty] private int _restoredCount;
    [ObservableProperty] private int _failedCount;
    [ObservableProperty] private int _inFlightCount;
    [ObservableProperty] private string _progressLog = "";
    private int _run; // a RestoreRun; Cancel may come from another thread
    internal RestoreRun Run => (RestoreRun)Volatile.Read(ref _run);
    public bool IsRunning => Run != RestoreRun.None;

    /// <summary>The one place the restore under way changes its state (U461).
    /// False, and nothing changes, when it can't: a cancel once its files are
    /// being kept, for one.</summary>
    internal bool MoveRun(RestoreRun to)
    {
        while (true)
        {
            var from = Run;
            if (!RestoreRuns.Allowed(from, to)) return false;
            if (Interlocked.CompareExchange(ref _run, (int)to, (int)from) != (int)from) continue;
            if (from == RestoreRun.None || to == RestoreRun.None) RunningChanged(to != RestoreRun.None);
            else OnRestoreControlChanged();
            return true;
        }
    }

    // Step 7 (summary)
    [ObservableProperty] private bool _anyFailures;
    [ObservableProperty] private string _summaryLine = "";
    [ObservableProperty] private string _summaryHeading = Tr.Get("Code_Restore_RestoreComplete");
    [ObservableProperty] private string _summaryDetails = "";
    /// <summary>Shown in its own box above the details (U460).</summary>
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasSummaryWarning))] private string _summaryWarning = "";
    public bool HasSummaryWarning => SummaryWarning.Length > 0;

    // Internal
    private CancellationTokenSource? _cts;
    private RestoreControl? _control;
    public string PauseLabel => _control?.State == RestoreControlState.Paused ? Tr.Get("Code_Restore_Resume") : _control?.State == RestoreControlState.Pausing ? Tr.Get("Code_Restore_Pausing") : Tr.Get("Code_Restore_Pause");
    public bool CanTogglePause => Run == RestoreRun.Running && _control?.State is RestoreControlState.Running or RestoreControlState.Paused;
    public bool CanCancelRestore => Run == RestoreRun.Running;
    public bool IsRestorePaused => _control?.State == RestoreControlState.Paused;
    public string CancelLabel => Run == RestoreRun.Cancelling ? Tr.Get("Code_Restore_Cancelling") : Tr.Get("Code_Restore_Cancel");
    public string RestoreProgressExplanation => IsRestorePaused
        ? Tr.Get("Code_Restore_TheTransferIsPausedResume")
        : Tr.Get("Code_Restore_BackspaceIsRestoringYourSelection");
    public string RestorePhaseLabel => Run == RestoreRun.Cancelling ? Tr.Get("Code_Restore_Cancelling") : Run == RestoreRun.Keeping ? Tr.Get("Code_Restore_Finishing") : _control?.State switch
    {
        RestoreControlState.Paused => Tr.Get("Code_Restore_Paused"),
        RestoreControlState.Pausing => Tr.Get("Code_Restore_Pausing"),
        RestoreControlState.Finishing => Tr.Get("Code_Restore_Finishing"),
        _ when _revisionsToSearch > 0 => Tr.Format("Code_Restore_LookingInEarlier", _revisionsSearched, _revisionsToSearch, _currentRequest?.Revision ?? 0),
        _ => Tr.Get("Code_Restore_Restoring"),
    };
    /// <summary>While what the revision lacks is looked for in earlier ones
    /// (U403): how many were looked in, of how many.</summary>
    private int _revisionsSearched, _revisionsToSearch;
    private RestoreRequest? _currentRequest;
    private RestoreOutcome? _currentOutcome;

    /// <summary>
    /// Wall-clock instant the user committed to the current restore
    /// (the moment <c>NextFromTargetCommand</c> kicks off the run).
    /// Used to populate the persisted <see cref="RunRecord.StartedUtc"/>
    /// when we drop a Restore-kind entry into the per-backup history
    /// at end-of-run, so the LogsView's RUN dropdown can interleave
    /// restore activity with backup runs by start time.
    /// </summary>
    private DateTime _restoreRunStartedUtc;

    /// <summary>
    /// In-flight RunRecord shared between the synthetic Running
    /// entry registered via <see cref="RunActivityTracker"/> and the
    /// final persisted record handed to <see cref="LogStore.AppendRun"/>.
    /// Re-using the same Id means the dropdown row the user clicked
    /// while the run was in flight stays the same row after the run
    /// completes — Avalonia's ComboBox SelectedItem keeps tracking
    /// it across the synth → persisted swap.
    /// </summary>
    private RunRecord? _inFlightRunRecord;

    /// <summary>
    /// Per-listing cancellation source for the revision step's
    /// background load. A rapid Back→Next sequence used to leave the
    /// previous listing in flight; both completions then raced to
    /// populate <see cref="Revisions"/> / <see cref="MultiSourceRevisions"/>,
    /// occasionally producing duplicate rows or stomping a freshly-
    /// picked SelectedRevision back to "latest". Cancelled and
    /// replaced inside <see cref="EnterAfterDestinationAsync"/> and
    /// in <see cref="Back"/>; the loaders honour the token by
    /// short-circuiting before mutating bound collections.
    /// </summary>
    private CancellationTokenSource? _revisionLoadCts;

    /// <summary>Coalesces a flurry of Config.Changed firings into a
    /// single Refresh on the UI thread.</summary>
    private readonly UiThreadDebouncer _refreshDebouncer;

    public RestoreViewModel()
    {
        _refreshDebouncer = new UiThreadDebouncer(Refresh);
        Refresh();
        // The Restore wizard's only entry point is the per-backup
        // "Restore files" button on a BackupCard, which fires
        // AppNavigator.PreselectRestoreBackup. Step 1 (PickBackup)
        // is now an empty-state placeholder shown when the user
        // somehow lands here without a preselect (defensive).
        AppNavigator.RestorePreselectRequested += OnPreselectRequested;
        ServiceLocator.Config.Changed += OnConfigChanged;
        Threads = ServiceLocator.Config.Current.Restore.DefaultThreads;
        PreserveStructure = ServiceLocator.Config.Current.Restore.PreserveStructureByDefault;
        OverwriteExisting = ServiceLocator.Config.Current.Restore.OverwriteByDefault;
        // Default the safe-restore target to a /restore subfolder beside
        // the app exe — always writable, easy to find, never collides
        // with anything the user cares about.
        CustomTargetPath = SafeRestoreTargetRoot();

        // Auto-raise HasRevisions / ShowNoRevisionsHint whenever the
        // backing collections change. The XAML ListBox.IsVisible binds
        // to HasRevisions; without this hook, any code path that
        // mutates Revisions without manually calling
        // OnPropertyChanged(nameof(HasRevisions)) leaves the picker
        // INVISIBLE even though the data populated. That reproduced
        // the user's 2026-06-12 report ("Bring Files back doesn't
        // even offer to pick the revision") — the S14 screenshot
        // captures the bug: full 5-row collection, blank surface,
        // no rows. Hooking CollectionChanged makes the notification
        // automatic so a future loader can't reintroduce the bug
        // by forgetting the manual raise.
        Revisions.CollectionChanged += (_, _) =>
        {
            OnPropertyChanged(nameof(HasRevisions));
            OnPropertyChanged(nameof(ShowNoRevisionsHint));
        };
        MultiSourceRevisions.CollectionChanged += (_, _) =>
        {
            foreach (var row in _watchedRevisionRows.Where(r => !MultiSourceRevisions.Contains(r)).ToArray())
            { row.PropertyChanged -= OnMultiSourceRevisionChanged; _watchedRevisionRows.Remove(row); }
            foreach (var row in MultiSourceRevisions.Where(r => _watchedRevisionRows.Add(r)))
                row.PropertyChanged += OnMultiSourceRevisionChanged;
            OnPropertyChanged(nameof(HasMultiSourceRevisions));
            OnPropertyChanged(nameof(CanContinueMultiSource));
        };
    }

    private void OnMultiSourceRevisionChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
        => OnPropertyChanged(nameof(CanContinueMultiSource));

    private void OnPreselectRequested(Backup b)
    {
        if (IsStepProgressOrSummary) return;
        // Run the whole sequence on the UI thread. The await chain
        // inside NextFromBackupAsync touches ObservableProperty setters
        // and Avalonia visual state — must not run on a thread-pool
        // thread. InvokeAsync schedules the async lambda on the
        // dispatcher and the continuation after each await stays on
        // the UI thread (the dispatcher's sync context is captured).
        // We discard the returned task; exceptions surface via the
        // try/catch inside.
        _ = Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(async () =>
        {
            try
            {
                var match = Backups.FirstOrDefault(x => x.Id == b.Id);
                if (match is null) return;
                SelectedBackup = match;
                // The user reached Restore by clicking "Restore files"
                // on a specific backup card — step 1 (pick a backup)
                // is already satisfied. Auto-advance into the next
                // applicable step (PickSource for multi-source,
                // PickDestination for multi-dest, otherwise
                // PickRevision). NextFromBackupCommand runs the same
                // gates the explicit Next button uses (running-backup
                // notice, never-run notice), so the wizard stays on
                // step 1 with the right error surface if there's
                // nothing to restore.
                await NextFromBackupCommand.ExecuteAsync(null);
            }
            catch (Exception ex)
            {
                AppLogger.For<RestoreViewModel>().Warning(ex,
                    "Auto-advance from preselect threw for {Backup}", b.Name);
            }
        });
    }

    private void OnConfigChanged(object? sender, EventArgs e)
    {
        _refreshDebouncer.Schedule();
        // Verbose may have just toggled — re-materialize the bound
        // ProgressLog so the change applies retroactively to whatever
        // is on screen instead of only to lines that arrive afterwards.
        // Hot-path safe: ProgressLog flushes are debounced, so this
        // single materialization on a config event is negligible.
        if (Dispatcher.UIThread.CheckAccess())
            ProgressLog = MaterializeProgressLog();
        else
            Dispatcher.UIThread.Post(() => ProgressLog = MaterializeProgressLog());
    }

    public void Dispose()
    {
        foreach (var row in _watchedRevisionRows) row.PropertyChanged -= OnMultiSourceRevisionChanged;
        _watchedRevisionRows.Clear();
        _disposed = true;
        AppNavigator.RestorePreselectRequested -= OnPreselectRequested;
        ServiceLocator.Config.Changed -= OnConfigChanged;
        // Cancel-and-dispose the live restore CTS (if any). Without this
        // a navigate-away-during-restore leaked the CTS — every restore
        // also leaked the prior CTS because Run/RetryAll reassigned
        // _cts without disposing.
        try { _cts?.Cancel(); } catch { }
        try { _cts?.Dispose(); } catch { }
        _cts = null;
        // Same cancel-and-dispose pattern for the revision-listing CTS
        // (separate lifetime from the restore-run CTS — listings happen
        // pre-restore and shouldn't keep the wizard alive past Dispose).
        try { _revisionLoadCts?.Cancel(); } catch { }
        try { _revisionLoadCts?.Dispose(); } catch { }
        _revisionLoadCts = null;
        try { _readSoon?.Cancel(); } catch { }
        StopReading();
        _refreshDebouncer.Dispose();
    }

    public void Refresh()
    {
        Backups.Clear();
        foreach (var b in BackupOrder.Of(ServiceLocator.Config.Current))
        {
            Backups.Add(b);
        }
        OnPropertyChanged(nameof(HasAnyBackup));

        // If the backup the wizard was working with has been deleted
        // (or every backup was), tear the wizard back to step 1. Without
        // this the user could be stuck on "pick revision" for a backup
        // that no longer exists, with nothing in the list and the
        // sidebar showing "0 backups" — visually broken state.
        if (SelectedBackup is not null && !Backups.Any(b => b.Id == SelectedBackup.Id))
        {
            SelectedBackup = null;
            SelectedDestination = null;
            SelectedSourcePath = null;
            SelectedRevision = null;
            StopReadingRevisions();
            Revisions.Clear();
            StopReading();
            CurrentStep = Step.PickBackup;
            OnPropertyChanged(nameof(HasRevisions));
            OnPropertyChanged(nameof(ShowNoRevisionsHint));
        }

        // If exactly one backup is configured, pre-pick it. Saves the
        // user a click on "the only obvious option" — this view's job
        // is to get them to a restore, not to make them re-prove that
        // there's only one backup. Don't override an explicit
        // selection if the user's already on step 1+ for some reason.
        if (Backups.Count == 1 && SelectedBackup is null)
            SelectedBackup = Backups[0];
    }

    /// <summary>
    /// Path the shell-extension verb passed in (absolute path, as Windows
    /// gave it to us). Drives the matching-backup lookup; not used for
    /// filtering — see <see cref="ShellLaunchFilterPath"/> for the value
    /// that's actually applied to the file list.
    /// </summary>
    [ObservableProperty] private string? _shellLaunchPath;

    /// <summary>
    /// The right-clicked item, below its source: the file tree opens on it.
    /// Set by <see cref="HandleShellLaunchPath"/>, cleared by Start over.
    /// </summary>
    [ObservableProperty] private string? _shellLaunchFilterPath;

    /// <summary>True iff the wizard was opened via the shell-extension
    /// path. Drives a banner at the top of step PickRevision: "You're
    /// restoring an older version of {file}".</summary>
    public bool IsShellLaunchMode => !string.IsNullOrEmpty(ShellLaunchPath);

    partial void OnShellLaunchPathChanged(string? value) => OnPropertyChanged(nameof(IsShellLaunchMode));

    /// <summary>
    /// Entry point for the right-click "Restore an older version" verb.
    /// Picks the most-specific configured backup whose source contains
    /// <paramref name="path"/>, advances the wizard past the picks the
    /// user can already make for them, and pre-filters the file picker
    /// to just that path so they see exactly the file they right-clicked.
    /// </summary>
    public void HandleShellLaunchPath(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            ShellLaunchPath = null;
            return;
        }

        ShellLaunchPath = path = Services.AccentedNames.AsListed(path);

        // Find the matching backup + source. Most-specific source wins
        // (longest source-path prefix match).
        var match = FindMatchingBackupSource(path);
        if (match is null)
        {
            // No backup includes this path — leave the user on step 1
            // with a banner. We can't auto-pick, but the message
            // explains why.
            ItemVersions = null; // An earlier item's, left from before.
            CurrentStep = Step.PickBackup;
            PickBackupNoticeText = Tr.Format("Code_Restore_NoBackupKeepsOlderVersions", path);
            return;
        }

        ShellLaunchPath = path = Services.AccentedNames.Below(match.Value.SourcePath, path);
        SelectedBackup = match.Value.Backup;
        SelectedSourcePath = match.Value.SourcePath;
        // The item's own versions, where to put the one picked (U351).
        ItemVersions = new ItemVersionsViewModel(path, match.Value.Backup, match.Value.SourcePath, RunItemVersionAsync);
        CurrentStep = Step.ItemVersions;
        _ = ItemVersions.LoadAsync();
    }

    /// <summary>The right-click entry's view of one file or folder (U351).</summary>
    [ObservableProperty] private ItemVersionsViewModel? _itemVersions;
    partial void OnItemVersionsChanged(ItemVersionsViewModel? oldValue, ItemVersionsViewModel? newValue) => oldValue?.StopReading();

    public bool IsStepItemVersions => CurrentStep == Step.ItemVersions;

    /// <summary>The page's title: the right-click entry is about one item.</summary>
    public string PageTitle => IsStepItemVersions || (IsStepProgressOrSummary && ItemVersions is not null)
        ? Tr.Get("Code_Restore_RestoreAnOlderVersion") : Tr.Get("Code_Restore_BringFilesBack");
    public string PageSubtitle => IsStepItemVersions || (IsStepProgressOrSummary && ItemVersions is not null)
        ? Tr.Get("Code_Restore_PickTheVersionYouNeed")
        : Tr.Get("Code_Restore_ChooseABackupADate");

    /// <summary>Browse every file of the item's backup instead, in the full
    /// wizard (the files of that backup, with the item's path as a filter).</summary>
    [RelayCommand]
    private void BrowseWholeBackup()
    {
        if (ItemVersions is not { } item) return;
        ItemVersions = null;
        ShellLaunchFilterPath = item.RelativePath.Length == 0 ? null : MakeRelativeUnderSource(item.SourcePath, item.ItemPath);
        TargetOriginalSource = false;
        CustomTargetPath = SafeRestoreTargetRoot();
        _ = EnterDestinationPickerAsync();
    }

    /// <summary>Restores the version picked in <see cref="ItemVersions"/>:
    /// beside the current item under a new name, in its place, or into
    /// another folder (U351).</summary>
    private async Task RunItemVersionAsync(ItemVersionsViewModel item)
    {
        if (item.SelectedVersion is not { } version || item.SelectedDestination is not { } destination) return;
        var owner = OwnerWindow();
        var storage = item.Backup.Targets.FirstOrDefault(t => t.DestinationId == destination.Id)?.StorageName ?? "default";
        var includes = new[] { item.RelativePath };
        var files = item.IsFolder || item.RelativePath.Length == 0 ? Array.Empty<string>() : includes;
        SelectedBackup = item.Backup;
        SelectedSourcePath = item.SourcePath;
        SelectedDestination = destination;
        SelectedStorageName = storage;
        SelectedRevision = version.Revision;

        string target;
        string? finalPath = null;
        var parent = Path.GetDirectoryName(item.ItemPath) ?? item.ItemPath;
        switch (item.Choice)
        {
            case ItemPlacementChoice.Replace:
                target = item.SourcePath;
                if (owner is not null && !await DestructiveConfirmWindow.ShowConfirmAsync(owner,
                        item.IsFolder ? Tr.Format("Code_Restore_RestoreInPlace", item.ItemName) : Tr.Format("Code_Restore_Replace", item.ItemName),
                        item.ReplaceHelp, item.IsFolder ? Tr.Get("Code_Restore_RestoreInPlace2") : Tr.Get("Code_Restore_Replace2")))
                    return;
                break;
            case ItemPlacementChoice.Elsewhere:
                var folder = item.OtherFolder.Trim();
                finalPath = ItemVersionsViewModel.FreePath(folder, item.PlaceName, item.IsFolder);
                target = folder;
                break;
            default:
                finalPath = ItemVersionsViewModel.FreePath(parent, item.BesideName, item.IsFolder);
                target = parent;
                break;
        }
        // In place, the item's own folder counts, not the source's: that is
        // C:\ for a backup of the whole drive (U442).
        if (RestoreAccess.Closed(target, finalPath is null ? includes : null, item.IsFolder) is { } closed)
        {
            if (owner is not null) await DestructiveConfirmWindow.ShowInfoAsync(owner, Tr.Get("Code_Restore_BackspaceCantWriteThere"), CannotWriteMessage(closed));
            return;
        }
        // A copy comes out in a folder of its own beside where it goes, then
        // takes its name there: nothing already there is touched.
        var staging = finalPath is null ? null : ItemPlacement.StagingFor(finalPath);
        await RunRequestAsync(new RestoreRequest
        {
            Control = StartRestoreControl(),
            CancelOperation = CancelRun,
            SessionOwner = this,
            Backup = item.Backup,
            SourcePath = item.SourcePath,
            Destination = destination,
            StorageName = storage,
            Revision = version.Revision.Number,
            SnapshotId = version.Revision.SnapshotId,
            Files = files,
            IncludePatterns = includes,
            TargetPath = staging ?? target,
            Overwrite = true,
            PreserveStructure = true,
            Threads = Threads,
            FolderPermissions = !KeepPermissions,
        }, staging is null ? null : outcome =>
        {
            try
            {
                if (outcome.TerminalStatus is RestoreTerminalStatus.Success or RestoreTerminalStatus.Warning)
                    outcome.PlacedAs = ItemPlacement.Place(staging, item.RelativePath, finalPath!);
            }
            finally { ItemPlacement.Remove(staging); }
            return Task.CompletedTask;
        });
    }

    /// <summary>
    /// Default "restore to a different folder" location for both manual
    /// and shell-launched flows: a <c>restore</c> subfolder beside the
    /// app exe. Always-writable, easy to find, and won't accidentally
    /// overwrite source data.
    /// </summary>
    public static string SafeRestoreTargetRoot()
    {
        try
        {
            var exeDir = Path.GetDirectoryName(Environment.ProcessPath
                ?? System.Reflection.Assembly.GetExecutingAssembly().Location);
            if (!string.IsNullOrWhiteSpace(exeDir))
                return Path.Combine(exeDir, "restore");
        }
        catch { /* fall through */ }
        // Recovered user files are not disposable scratch. Even if the process
        // path is unavailable, keep the fallback beside the portable data.
        return Path.Combine(AppPaths.ConfigRoot, "restore");
    }

    private static (Backup Backup, string SourcePath)? FindMatchingBackupSource(string path)
    {
        var pathFull = SafeFullPath(path);
        if (pathFull is null) return null;
        // On a Mac, a source's accents may be saved another way than its folder lists them.
        static string Written(string p) => Services.AccentedNames.Joined ? Services.AccentedNames.OneWay(p) : p;
        pathFull = Written(pathFull);

        (Backup, string)? best = null;
        int bestLen = -1;
        foreach (var b in ServiceLocator.Config.Current.Backups)
        {
            foreach (var s in b.SourcePaths)
            {
                var srcFull = SafeFullPath(s);
                if (srcFull is null) continue;
                srcFull = Written(srcFull);
                if (!IsPathUnder(pathFull, srcFull)) continue;
                if (srcFull.Length > bestLen)
                {
                    best = (b, s);
                    bestLen = srcFull.Length;
                }
            }
        }
        return best;
    }

    private static string? SafeFullPath(string p)
    {
        try { return Path.GetFullPath(p).TrimEnd('\\', '/'); } catch { return null; }
    }

    private static bool IsPathUnder(string candidate, string root)
    {
        if (string.Equals(candidate, root, DownloadsRelocation.PathComparison)) return true;
        return candidate.StartsWith(root + Path.DirectorySeparatorChar, DownloadsRelocation.PathComparison)
            || candidate.StartsWith(root + Path.AltDirectorySeparatorChar, DownloadsRelocation.PathComparison);
    }

    private static string MakeRelativeUnderSource(string sourcePath, string filePath)
    {
        var src = SafeFullPath(sourcePath);
        var file = SafeFullPath(filePath);
        if (src is null || file is null) return filePath;
        if (file.StartsWith(src, StringComparison.OrdinalIgnoreCase))
            return file.Substring(src.Length).TrimStart('\\', '/');
        return filePath;
    }

    /// <summary>True when there is at least one configured backup to restore from.</summary>
    public bool HasAnyBackup => Backups.Count > 0;

    /// <summary>
    /// Inline notice shown above the Next button on the Pick-backup step.
    /// Surfaces the reason the user's Next click didn't move them on —
    /// no selection, the backup never ran, the backup is currently in
    /// flight, etc. Cleared whenever the user picks a different backup.
    /// Earlier the Next button silently no-op'd in these cases, which
    /// looked broken.
    /// </summary>
    [ObservableProperty] private string _pickBackupNoticeText = "";

    partial void OnSelectedBackupChanged(Backup? value)
    {
        PickBackupNoticeText = "";
    }

    /// <summary>Jumps the shell to the Backups page so the user can configure one.</summary>
    [RelayCommand]
    private void GoToBackups() => AppNavigator.Go(NavItem.Backups);

    // ---- transitions ----

    [RelayCommand]
    private async Task NextFromBackupAsync()
    {
        if (SelectedBackup is null)
        {
            PickBackupNoticeText = Tr.Get("Code_Restore_PickABackupFirstBy");
            return;
        }
        // The saved passwords open the backup's storage (U153).
        if (!await VaultGate.EnsureReadableAsync(Tr.Get("Code_Restore_BackspaceNeedsYourSavedPasswords"))) return;

        // Don't try to restore from a backup that's currently writing
        // snapshots — the snapshot list is in flux, and the user almost
        // always wants the LAST FULLY-COMMITTED revision rather than a
        // half-finished one. Tell them what to do instead.
        if (ServiceLocator.Orchestrator.IsRunning(SelectedBackup.Id))
        {
            PickBackupNoticeText =
                Tr.Format("Code_Restore_IsRunningABackupRight", SelectedBackup.Name);
            return;
        }

        // Surface "this backup has nothing to restore from yet" up-front
        // rather than waiting for the destination/revision steps to
        // come back empty. NeverRun is the obvious case; a status of
        // Failed with no successful run also has no usable snapshots.
        // Same rule as the backup card's Restore, Mount and Test restore (U079).
        // Runs made by the background service count too (U157).
        var selected = SelectedBackup;
        if (!await Task.Run(() => RestorableRuns.Any(selected, ServiceLocator.Logs)))
        {
            PickBackupNoticeText =
                Tr.Format("Code_Restore_HasntCompletedASuccessfulRun", SelectedBackup.Name);
            return;
        }
        PickBackupNoticeText = "";

        // Multi-source backups need the user to pick which source(s)
        // they want to restore from — each source is its own restic
        // repo with its own revision timeline. The picker is checkbox-
        // based so the user can select more than one in a single pass;
        // every row defaults to checked (the common case is "restore
        // everything from this backup at the latest revision"). Single-
        // source skips straight through to destination selection.
        if (!ReferenceEquals(SelectedBackup, selected)) return;
        SourcesForBackup.Clear();
        foreach (var s in SelectedBackup.SourcePaths)
            SourcesForBackup.Add(new SourcePickRow(s, this, isSelected: true));
        // A computer this one took over: its folders no longer backed up, while
        // they are kept (U367). Not ticked: they are another computer's. One
        // said to be a folder here is in that folder's own revisions.
        foreach (var folder in EarlierComputers.RestorableOldFolders(selected, DateTime.UtcNow).Where(f => !SourcesForBackup.Any(r => r.Path == f.Path)))
            SourcesForBackup.Add(new SourcePickRow(folder.Path, this, isSelected: false)
            {
                Note = Tr.Format("Code_Restore_SFolderNotOnThis", folder.From.Computer,
                    Tr.Format("Code_Restore_KeptUntil", folder.From.KeepUntilUtc.ToLocalTime())),
            });
        OnPropertyChanged(nameof(HasAnyCheckedSource));
        // Source count just changed → Next labels may differ.
        RaiseNextLabelsChanged();

        if (SourcesForBackup.Count > 1)
        {
            SelectedSourcePath = null;
            MultiSourceMode = false;
            CurrentStep = Step.PickSource;
            return;
        }

        // Single source: pick it implicitly and continue.
        SelectedSourcePath = SourcesForBackup.FirstOrDefault()?.Path;
        MultiSourceMode = false;
        await EnterDestinationPickerAsync();
    }

    /// <summary>Called by <see cref="SourcePickRow"/> whenever a
    /// checkbox toggles. Re-fires the dependent properties so the
    /// PickSource step's Next button updates its enable state and
    /// the multi-source target label reflects the current count.</summary>
    public void OnSourcePickRowToggled()
    {
        OnPropertyChanged(nameof(CanContinueMultiSource));
        OnPropertyChanged(nameof(HasAnyCheckedSource));
        OnPropertyChanged(nameof(OriginalSourceTargetLabel));
    }

    [RelayCommand]
    private async Task NextFromSourceAsync()
    {
        if (SelectedBackup is null) return;
        var picked = CheckedSourcePaths;
        if (picked.Count == 0) return;
        if (picked.Count == 1)
        {
            // Same path as a single-source backup: pick implicitly,
            // walk the revision + file picker.
            SelectedSourcePath = picked[0];
            MultiSourceMode = false;
            await EnterDestinationPickerAsync();
            return;
        }

        // Multi-source: skip per-source revision + file picking.
        // The wizard restores the latest revision of every checked
        // source, all files, into the chosen target. The per-source
        // SelectedSourcePath gets set during the run loop in
        // NextFromTargetAsync.
        MultiSourceMode = true;
        SelectedSourcePath = picked[0];
        await EnterDestinationPickerAsync();
    }

    /// <summary>
    /// After source is chosen (either implicitly for single-source or
    /// explicitly in step PickSource), populate destination list and
    /// either short-circuit (single destination) or show the picker.
    /// </summary>
    private Task EnterDestinationPickerAsync()
    {
        if (SelectedBackup is null) return Task.CompletedTask;

        DestinationsForBackup.Clear();
        DestinationPickRows.Clear();
        foreach (var t in SelectedBackup.Targets)
        {
            var d = ServiceLocator.Config.Current.Destinations.FirstOrDefault(x => x.Id == t.DestinationId);
            if (d is not null)
            {
                DestinationsForBackup.Add(d);
                DestinationPickRows.Add(new DestinationPickRow(d, isSelected: false));
            }
        }
        // Backup shape changed → Next-button labels may flip.
        RaiseNextLabelsChanged();

        if (DestinationsForBackup.Count == 1)
        {
            SelectedDestination = DestinationsForBackup[0];
            DestinationPickRows[0].IsSelected = true;
            SelectedStorageName = SelectedBackup.Targets[0].StorageName;
            // Revision listing fires on the dispatcher inside
            // EnterAfterDestinationAsync — no await needed; CurrentStep
            // flips synchronously so the user sees the spinner pane
            // immediately.
            EnterAfterDestinationAsync();
        }
        else
        {
            CurrentStep = Step.PickDestination;
        }
        return Task.CompletedTask;
    }

    [RelayCommand]
    private void NextFromDestination()
    {
        if (SelectedBackup is null || SelectedDestination is null) return;
        var target = SelectedBackup.Targets.FirstOrDefault(t => t.DestinationId == SelectedDestination.Id);
        SelectedStorageName = target?.StorageName ?? "default";
        EnterAfterDestinationAsync();
    }

    /// <summary>
    /// Pick a destination from the PickDestination step's row list.
    /// Each row's Button is bound to this command with the row's
    /// <see cref="DestinationPickRow"/> as <c>CommandParameter</c>.
    /// We update the per-row <see cref="DestinationPickRow.IsSelected"/>
    /// directly (so the radio dot animates) AND mirror the choice
    /// into the legacy <see cref="SelectedDestination"/> property
    /// the rest of the wizard reads. Earlier the radio dot was bound
    /// through a parent-relative RefEq chain that didn't propagate
    /// SelectedDestination's PropertyChanged back to the row — a
    /// real interaction test
    /// (<c>InteractionDestinationClickTests</c>) catches that
    /// regression now.
    /// </summary>
    [RelayCommand]
    private void PickDestination(DestinationPickRow? row)
    {
        if (row is null) return;
        foreach (var r in DestinationPickRows)
            r.IsSelected = ReferenceEquals(r, row);
        SelectedDestination = row.Destination;
    }

    /// <summary>
    /// Branch after a destination is chosen. Both single-source and
    /// multi-source modes now route through PickRevision so the user
    /// always sees what they're about to restore (and how old it is)
    /// — the user explicitly asked: "Always show revision even if
    /// there is only one (helpful for user to see how old it is)".
    ///
    /// In single-source mode, PickRevision is a picker (the user can
    /// choose any historical revision to restore). In multi-source
    /// mode, it's a read-only summary listing each picked source's
    /// latest revision; PickFiles is bypassed (the wizard restores
    /// every file of each source's latest revision in one pass).
    ///
    /// CurrentStep advances IMMEDIATELY (not after the listing
    /// completes) so the user sees the new step with its loading
    /// spinner instead of staring at a disabled "Next" button while
    /// the engine binary spawns and lists the storage. The user reported:
    /// "After I click pick a revision, the button gets disabled and
    /// it takes a while to go to the next step." The fix is to flip
    /// the order: navigate first, load second.
    /// </summary>
    private void EnterAfterDestinationAsync()
    {
        // Set the loading flag eagerly so the spinner is visible the
        // instant the user lands on the revision step (the actual
        // load runs on the dispatcher below and would otherwise have
        // a brief gap where the step is shown but Loading=false).
        StopReadingRevisions();
        LoadError = null; // of the list read before
        var reader = BeginReading(RestoreReading.Revisions);
        if (MultiSourceMode)
        {
            MultiSourceRevisions.Clear();
            OnPropertyChanged(nameof(HasMultiSourceRevisions));
        }
        else
        {
            Revisions.Clear();
            OnPropertyChanged(nameof(HasRevisions));
            OnPropertyChanged(nameof(ShowNoRevisionsHint));
        }

        CurrentStep = Step.PickRevision;

        // Cancel any previous in-flight revision listing — a rapid
        // Back→Next sequence used to leave the prior load racing the
        // new one against the same Revisions collection. Capture the
        // token BEFORE dispatching so the loader sees this exact
        // session's cancellation, not a later one's.
        try { _revisionLoadCts?.Cancel(); _revisionLoadCts?.Dispose(); } catch { }
        _revisionLoadCts = new CancellationTokenSource();
        var ct = _revisionLoadCts.Token;

        // Fire-and-forget the listing. Exceptions are caught inside
        // each loader and surfaced via LoadError; the dispatcher
        // posts the work back to the UI thread.
        _ = Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(async () =>
        {
            try
            {
                if (!await EnsureDestinationReadyAsync(ct)) return;
                if (MultiSourceMode) await LoadMultiSourceLatestRevisionsAsync(ct);
                else                 await LoadRevisionsAsync(ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // Lost before (U461): the page said Loading for ever.
                AppLogger.For<RestoreViewModel>().Warning(ex, "The revisions could not be read");
                if (!ct.IsCancellationRequested) LoadError = Tr.Format("Code_Restore_SomethingWentWrongWhileReading", Tr.Shown(ex.Message));
            }
            finally { EndReading(reader); }
        });
    }

    /// <summary>Test seam: the destination window asking for what is
    /// missing; returns the destination as saved, or null when closed.</summary>
    internal static Func<Destination, string, Task<Destination?>>? FinishDestinationOverride { get; set; }

    /// <summary>A destination without its sign-in or its backups' password
    /// on this computer (settings brought back without their saved
    /// passwords, or saved passwords started over: U355) opens to ask for
    /// them before anything is read, instead of failing to list.</summary>
    private async Task<bool> EnsureDestinationReadyAsync(CancellationToken ct)
    {
        if (SelectedDestination is not { } destination) return false;
        if (DestinationReadiness.Steps(destination, ServiceLocator.Secrets) is not { } steps) return true;
        var notice = Tr.Format("Code_Restore_ToRestoreFromFirstThen", destination.Name, steps);
        var saved = await OpenDestinationAsync(destination, notice);
        if (ct.IsCancellationRequested) return false;
        if (saved is not null) SelectedDestination = saved;
        if ((saved ?? destination) is var now && DestinationReadiness.Steps(now, ServiceLocator.Secrets) is { } left)
        {
            LoadError = Tr.Format("Code_Restore_IsntSetUpOnThis", now.Name, left);
            return false;
        }
        return true;
    }

    /// <summary>Opens a destination with a note of what it needs, and keeps
    /// what was saved there; null when it was closed.</summary>
    internal static async Task<Destination?> OpenDestinationAsync(Destination destination, string notice)
    {
        Destination? saved;
        if (FinishDestinationOverride is { } finish) saved = await finish(destination, notice);
        else
        {
            if (OwnerWindow() is not { } owner) return null;
            var dlg = new Backspace.Views.DestinationEditorWindow(destination, isNew: false);
            if (dlg.DataContext is DestinationEditorViewModel editor) editor.SetupNotice = notice;
            saved = await dlg.ShowDialog<Destination?>(owner);
        }
        if (saved is not null)
            await ServiceLocator.Config.UpdateAsync(cfg =>
            {
                var idx = cfg.Destinations.FindIndex(x => x.Id == saved.Id);
                if (idx >= 0) cfg.Destinations[idx] = saved;
            });
        return saved;
    }

    // ---- a destination that can't be read (U367) ----

    /// <summary>Why <see cref="LoadError"/> is shown, when it is about reading
    /// the destination: gives its button and what that does.</summary>
    [ObservableProperty, NotifyPropertyChangedFor(nameof(LoadErrorAction))] private DestinationTrouble? _loadTrouble;
    public string? LoadErrorAction => LoadTrouble?.ActionLabel;
    /// <summary>What to do again once the destination can be read.</summary>
    private Func<Task>? _readAgain;

    /// <summary>How often a destination that is away is looked for again: its
    /// drive plugged in, the network back.</summary>
    internal static TimeSpan LookAgainEvery { get; set; } = TimeSpan.FromSeconds(3);

    private void ShowTrouble(DestinationTrouble trouble, DateTime? savedAsOf, Func<Task> again)
    {
        LoadError = savedAsOf is { } asOf ? trouble.WithSavedList(asOf) : trouble.Reason;
        LoadTrouble = trouble;
        _readAgain = again;
        if (trouble.Away && SelectedDestination is { } destination) _ = ReadWhenBackAsync(trouble, destination);
    }

    /// <summary>Nobody has to press Try again after plugging the drive in or
    /// connecting the network: what is missing is known without reaching the
    /// destination, so it is watched while this is on screen.</summary>
    private async Task ReadWhenBackAsync(DestinationTrouble trouble, Destination destination)
    {
        if (await Task.Run(() => DestinationTrouble.Missing(destination)) is null) return; // away for another reason: asked again only by hand
        while (ReferenceEquals(LoadTrouble, trouble) && !_disposed)
        {
            await Task.Delay(LookAgainEvery);
            if (!ReferenceEquals(LoadTrouble, trouble) || CurrentStep != Step.PickRevision) return;
            if (await Task.Run(() => DestinationTrouble.Missing(destination)) is not null) continue;
            if (ReferenceEquals(LoadTrouble, trouble) && CurrentStep == Step.PickRevision) await FixLoadErrorAsync();
            return;
        }
    }
    private bool _disposed;

    /// <summary>The button beside the reason: reads again, after signing in
    /// or changing the destination when that is what it needs.</summary>
    [RelayCommand]
    private async Task FixLoadErrorAsync()
    {
        if (LoadTrouble is not { } trouble || SelectedDestination is not { } destination) return;
        if (trouble.Action != TroubleAction.TryAgain)
        {
            if (await OpenDestinationAsync(destination, trouble.Reason) is not { } saved) return;
            SelectedDestination = saved;
        }
        if (_readAgain is { } again) await again();
    }

    /// <summary>
    /// Populate <see cref="MultiSourceRevisions"/> with each picked
    /// source's latest revision summary. Runs every source's revision
    /// listing in sequence (restic's list command is per-repo, not
    /// per-storage globally) and takes the head of each. A source
    /// with no revisions yet lands as a row with null
    /// <see cref="MultiSourceRevisionRow.RevisionNumber"/> so the UI
    /// can render "no revisions yet" rather than dropping the row —
    /// the user still wants to see that source was considered.
    /// </summary>
    private async Task LoadMultiSourceLatestRevisionsAsync(CancellationToken ct)
    {
        var backup = SelectedBackup;
        var destination = SelectedDestination;
        var storageName = SelectedStorageName;
        var sources = CheckedSourcePaths.ToArray();
        if (backup is null || destination is null || ct.IsCancellationRequested) return;
        var reader = BeginReading(RestoreReading.Revisions);
        LoadError = null;
        LoadTrouble = null;
        MultiSourceRevisions.Clear();
        OnPropertyChanged(nameof(HasMultiSourceRevisions));
        try
        {
            // What the destination held when it was last reached, at once
            // (U367); the list it gives now replaces it.
            var saved = await Task.Run(() => sources.Select(path => ServiceLocator.Revisions.SavedHistoryOf(backup, path, destination, storageName)).ToArray(), ct);
            if (ct.IsCancellationRequested) return;
            var asOf = saved.Where(s => s is { Revisions.Count: > 0 }).Select(s => (DateTime?)s!.AsOfUtc).Max();
            if (asOf is not null)
                for (var i = 0; i < sources.Length; i++)
                    MultiSourceRevisions.Add(NewRow(sources[i], saved[i]?.Revisions ?? []));
            OnPropertyChanged(nameof(HasMultiSourceRevisions));
            var trouble = await Task.Run(() => DestinationTrouble.Known(destination), ct);
            for (var i = 0; i < sources.Length; i++)
            {
                if (ct.IsCancellationRequested) return;
                var path = sources[i];
                MultiSourceRevisionRow row;
                if (trouble is { Away: true }) // The same for every source: not waited for again.
                {
                    if (asOf is not null) break;
                    row = MultiSourceRevisionRow.Failed(path);
                }
                else
                    try
                    {
                        var list = await ServiceLocator.Revisions.ListHistoryAsync(
                            backup, path, destination, storageName, ct);
                        if (ct.IsCancellationRequested) return;
                        row = NewRow(path, list);
                    }
                    catch (OperationCanceledException) { return; }
                    catch (Exception ex)
                    {
                        if (ct.IsCancellationRequested) return;
                        // A failed read does not establish that no snapshots
                        // exist. Keep the source visible and block advancement.
                        AppLogger.For<RestoreViewModel>().Warning(ex,
                            "Multi-source latest-revision lookup failed for {Source}", path);
                        trouble = await Task.Run(() => DestinationTrouble.Of(destination, ex, _ => Tr.Get("Code_Restore_CouldntReadSnapshotsForEvery")), ct);
                        if (trouble.Away && asOf is not null) break;
                        row = MultiSourceRevisionRow.Failed(path);
                    }
                if (i >= MultiSourceRevisions.Count) { MultiSourceRevisions.Add(row); continue; }
                // The revision picked while the list was read stays picked.
                var shown = MultiSourceRevisions[i];
                if (shown.SelectedRevision is { SnapshotId: { } picked } && picked != shown.AvailableRevisions[0].SnapshotId
                    && row.AvailableRevisions.FirstOrDefault(r => r.SnapshotId == picked) is { Number: > 0 } still)
                    row.SelectedRevision = still;
                MultiSourceRevisions[i] = row;
            }
            OnPropertyChanged(nameof(HasMultiSourceRevisions));
            Func<Task> again = () => LoadMultiSourceLatestRevisionsAsync(ct);
            if (trouble is not null) ShowTrouble(trouble, trouble.Away ? asOf : null, again);
            else if (MultiSourceRevisions.Any(r => !r.HasRevisions))
                LoadError = Tr.Get("Code_Restore_SomeSelectedFoldersHaveNo");
        }
        catch (OperationCanceledException) { }
        finally
        {
            EndReading(reader);
        }
    }

    private MultiSourceRevisionRow NewRow(string path, IReadOnlyList<RevisionSummary> revisions)
        => new(path, revisions) { KeptNote = SelectedBackup is { } backup ? EarlierComputers.KeptNote(backup, path, revisions, DateTime.UtcNow) : null };

    /// <summary>True iff at least one multi-source row was populated —
    /// drives the multi-source list visibility on the PickRevision
    /// step. False before the load fires or when every source's
    /// listing failed.</summary>
    public bool HasMultiSourceRevisions => MultiSourceRevisions.Count > 0;

    public bool CanContinueMultiSource
    {
        get
        {
            if (LoadingRevisions || !string.IsNullOrEmpty(LoadError)) return false;
            var sources = CheckedSourcePaths;
            return sources.Count > 0 && MultiSourceRevisions.Count == sources.Count
                && sources.All(path => MultiSourceRevisions.Count(r => r.SourcePath == path
                    && !r.LoadFailed && r.SelectedRevision is { } selected
                    && r.AvailableRevisions.Contains(selected)) == 1);
        }
    }

    [RelayCommand]
    private async Task NextFromRevisionAsync()
    {
        // In multi-source mode the revision step is a read-only
        // summary, not a picker — there's no SelectedRevision and
        // file picking is bypassed (every file of each source's
        // latest revision is restored). Skip straight to PickTarget.
        if (MultiSourceMode)
        {
            if (!CanContinueMultiSource) return;
            CurrentStep = Step.PickTarget;
            return;
        }
        if (SelectedRevision is null || ShowingSavedRevisions) return;
        if (await LoadFilesAsync()) CurrentStep = Step.PickFiles;
    }

    [RelayCommand]
    private async Task NextFromFilesAsync()
    {
        if (FileTree is not { HasSelection: true } tree || PreparingChoice) return;
        var reader = BeginReading(RestoreReading.Choice);
        try
        {
            if (await tree.ChooseAsync() is not { } choice || FileTree != tree || CurrentStep != Step.PickFiles) return;
            if (choice.Paths.Count == 0 && choice.BringBack.Count == 0) return;
            _treeChoice = choice;
            SelectedFilesCount = choice.Files ?? 0;
            SelectedFilesBytes = choice.Bytes ?? 0;
            OnPropertyChanged(nameof(RestoreWhatLabel));
            CurrentStep = Step.PickTarget;
        }
        finally { EndReading(reader); }
    }

    [RelayCommand]
    private async Task NextFromTargetAsync()
    {
        if (SelectedBackup is null || SelectedDestination is null) return;
        // Single-source mode: needs a picked revision. Multi-source
        // mode resolves latest revision per source at run time so
        // SelectedRevision can be null here.
        if (!MultiSourceMode && SelectedRevision is null) return;

        if (MultiSourceMode)
        {
            await RunMultiSourceRestoreAsync();
            return;
        }

        // Snapshot EVERY input the restore depends on BEFORE any await.
        // The OVERWRITE dialog can sit on screen for an arbitrary amount
        // of time, during which Config.Changed -> Refresh could rebuild
        // SelectedBackup/SelectedDestination, and AllFiles could be
        // cleared (which empties the live SelectedPaths projection).
        // Resolving any of these AFTER the await would mix the user's
        // chosen revision with state from a later refresh — wrong files,
        // wrong destination, or NRE on a cleared SelectedRevision.
        var capturedBackup = SelectedBackup;
        var capturedDestination = SelectedDestination;
        var capturedRevision = SelectedRevision!.Value;
        var capturedRevisionNumber = capturedRevision.Number;
        var capturedSourcePath = SelectedSourcePath ?? capturedBackup.SourcePaths.FirstOrDefault() ?? "";
        var capturedStorageName = SelectedStorageName;
        // What the ticks came to (U405): a ticked folder is one path, ""
        // the whole source; what the revision lacks comes from earlier ones.
        if (_treeChoice is not { } choice) return;
        var capturedIncludePatterns = choice.Paths.Select(path => path.Length == 0 ? "" : "/" + path).ToList();
        var capturedFiles = new List<string>();
        var capturedOverwrite = OverwriteExisting;
        var capturedPreserveStructure = PreserveStructure;
        // What the revision lacks, ticked to look for in earlier ones (U403).
        var capturedBringBack = choice.BringBack;
        var capturedEarlier = capturedBringBack.Count > 0 ? Revisions.ToList() : new List<RevisionSummary>();
        var capturedThreads = Threads;
        var capturedRetryDelays = ServiceLocator.Config.Current.Restore.RetryDelaysSeconds;

        var target = TargetOriginalSource
            ? EarlierComputers.OriginalPlace(capturedBackup, capturedSourcePath, DateTime.UtcNow)
            : (CustomTargetPath?.Trim() ?? "");
        if (string.IsNullOrWhiteSpace(target))
        {
            ResetProgressLog(Tr.Get("Code_Restore_PickATargetFolderFirst"));
            return;
        }

        // A folder you can't write to is said before anything starts (U217).
        if (RestoreAccess.Closed(target, capturedPreserveStructure ? [.. choice.Paths, .. capturedBringBack] : null, replaces: capturedOverwrite) is { } closed)
        {
            if (OwnerWindow() is { } blocked) await DestructiveConfirmWindow.ShowInfoAsync(blocked, Tr.Get("Code_Restore_BackspaceCantWriteThere"), CannotWriteMessage(closed));
            else ResetProgressLog(CannotWriteMessage(closed) + "\n");
            return;
        }

        // Type-OK gate when restoring onto the original source — same
        // confirm shape used for backup delete + destination wipe so
        // the user has one mental model for "this is destructive".
        if (TargetOriginalSource && capturedOverwrite)
        {
            var owner = OwnerWindow();
            if (owner is null) return;
            // Type-to-confirm uses the single token "OK" (case-insensitive)
            // app-wide. Subtitle calls out the irreversible effect; the
            // gating word is the same one used everywhere else so users
            // don't have to remember per-destructive-action keywords.
            var dlg = new DestructiveConfirmWindow(
                title: Tr.Get("Code_Restore_RestoreWillOverwriteOriginalFiles"),
                subtitle:
                    Tr.Format("Code_Restore_FilesUnderWillBeReplaced", target, capturedRevisionNumber),
                confirmString: "OK",
                caseInsensitive: true);
            var ok = await dlg.ShowDialog<bool>(owner);
            if (!ok) return;
        }

        await RunRequestAsync(new RestoreRequest
        {
            Control = StartRestoreControl(),
            CancelOperation = CancelRun,
            SessionOwner = this,
            Backup = capturedBackup,
            SourcePath = capturedSourcePath,
            Destination = capturedDestination,
            StorageName = capturedStorageName,
            Revision = capturedRevisionNumber,
            SnapshotId = capturedRevision.SnapshotId,
            Files = capturedFiles,
            IncludePatterns = capturedIncludePatterns,
            TargetPath = target,
            Overwrite = capturedOverwrite,
            PreserveStructure = capturedPreserveStructure,
            Threads = capturedThreads,
            RetryDelaysSeconds = capturedRetryDelays,
            FolderPermissions = !KeepPermissions,
            BringBack = capturedBringBack,
            EarlierRevisions = capturedEarlier,
        });
    }

    /// <summary>Runs one restore with its progress, log and summary. After a
    /// restore that came out in a folder of its own, <paramref name="place"/>
    /// puts it where it belongs (the right-click entry's copy beside the
    /// current one, U351).</summary>
    private async Task RunRequestAsync(RestoreRequest request, Func<RestoreOutcome, Task>? place = null)
    {
        _currentRequest = request;
        (_revisionsSearched, _revisionsToSearch) = (0, 0);
        TotalFiles = _currentRequest.Files.Count;
        RestoredCount = 0;
        FailedCount = 0;
        InFlightCount = 0;
        // What a restore of several sources counted before this one.
        (_msBaselineTotal, _msBaselineRestored, _msBaselineFailed) = (0, 0, 0);
        ResetProgressLog();
        SummaryDetails = "";
        CurrentStep = Step.Progress;

        // Dispose any prior CTS before reassigning. Each restore-then-
        // retry cycle previously leaked the prior CancellationTokenSource
        // (and its WaitHandle).
        try { _cts?.Dispose(); } catch { }
        _cts = new CancellationTokenSource();
        _restoreRunStartedUtc = DateTime.UtcNow;
        BeginInFlightRestoreRun();
        MoveRun(RestoreRun.Running);
        var engine = new RestoreEngine(ServiceLocator.Config, ServiceLocator.Engine, ServiceLocator.Secrets);
        engine.Log += OnEngineLog;
        engine.Progress += OnEngineProgress;
        engine.StagingChanged += OnEngineStaging;
        // FileFailed / FileRestored engine events removed in 2026-06-12
        // restore-stack refactor.
        IDisposable? restoreLease = null;
        try
        {
            restoreLease = await ServiceLocator.Maintenance.AcquireReadAsync(_cts.Token, CancelRun);
            _currentRequest.MaintenanceLeaseHeld = true;
            _currentOutcome = await engine.RunAsync(_currentRequest, _cts.Token);
        }
        catch (OperationCanceledException) { /* user cancelled */ }
        catch (ArgumentException ex)
        {
            // Most commonly: zero files in the request — possible if the
            // user clears the selection between PickFiles and Confirm via
            // a race that bypassed CanExecute. Surface as a real failure
            // so the Summary screen renders "Restore couldn't run" rather
            // than the neutral "completed" treatment a null outcome gets.
            AppLogger.For<RestoreViewModel>().Warning(ex,
                "Restore aborted before start: {Message}", ex.Message);
            ProgressLog = (ProgressLog ?? "") + $"[restore] aborted: {ex.Message}\n";
            _currentOutcome = null;
            // Show a non-modal error so the user can see WHY they landed
            // on the Summary with no restored files.
            // Not waited for: the page stayed on its progress until it was
            // closed (U463).
            ServiceLocator.Notifier.Tell(Tr.Get("Code_Restore_RestoreCouldntStart"), ex.Message, NotificationSeverity.Failure);
        }
        catch (Exception ex)
        {
            // Defensive: anything else (engine crash, IO error) lands
            // here. Without this catch the unhandled exception silently
            // resets the wizard state and the user sees "Summary"
            // with no indication of failure.
            AppLogger.For<RestoreViewModel>().Error(ex,
                "Restore failed with unexpected exception");
            ProgressLog = (ProgressLog ?? "") + $"[restore] failed: {ex.Message}\n";
            _currentOutcome = null;
            ServiceLocator.Notifier.Tell(Tr.Get("Code_Restore_RestoreFailed"),
                Tr.Format("Code_Restore_SeeActivityLogsForDetails", Tr.Shown(ex.Message)), NotificationSeverity.Failure);
        }
        finally
        {
            engine.Log -= OnEngineLog;
            engine.Progress -= OnEngineProgress;
            engine.StagingChanged -= OnEngineStaging;
            OnEngineStaging(null);
            // FileFailed / FileRestored unsubscribe removed.
            await FinishRestoreControlAsync();
            restoreLease?.Dispose();
            if (place is not null)
            {
                try { await place(_currentOutcome ?? new RestoreOutcome { TerminalStatus = RestoreTerminalStatus.Error }); }
                catch (Exception ex)
                {
                    AppLogger.For<RestoreViewModel>().Warning(ex, "Putting the restored version in place failed");
                    _currentOutcome ??= new RestoreOutcome();
                    _currentOutcome.TerminalStatus = RestoreTerminalStatus.Error;
                    _currentOutcome.ErrorMessage = ex.Message;
                }
            }
            MoveRun(RestoreRun.None);
        }

        await ShowResultAsync();
    }

    /// <summary>
    /// Multi-source restore loop. For each checked source: resolves
    /// the latest revision via the RevisionBrowser, lists every file
    /// in that revision, builds a per-source RestoreRequest, and
    /// runs RestoreEngine sequentially. Restored files are written
    /// under the user's chosen target preserving each source's
    /// directory structure (the only sensible default — without
    /// PreserveStructure two sources containing similarly-named
    /// files would clobber each other).
    /// <para>
    /// "Restore to the original source" means each source restores
    /// in place; "different folder" means a `&lt;target&gt;\&lt;source-slug&gt;`
    /// subdir per source so the trees don't collide. The OVERWRITE
    /// gate fires once for the multi-source restore as a whole when
    /// any source is restoring in-place.
    /// </para>
    /// </summary>
    private async Task RunMultiSourceRestoreAsync()
    {
        if (SelectedBackup is null || SelectedDestination is null) return;
        if (!CanContinueMultiSource)
        {
            CurrentStep = Step.PickRevision;
            LoadError = Tr.Get("Code_Restore_ChooseASnapshotForEvery");
            return;
        }

        // Snapshot every input BEFORE the OVERWRITE dialog (which can
        // sit on screen indefinitely) and BEFORE the loop begins.
        // Includes TargetOriginalSource — the loop's per-source target
        // formula reads it, and we don't want a Config.Changed-driven
        // refresh or a wayward UI tick to flip the choice mid-loop and
        // restore half the sources to one path, half to another.
        var capturedBackup = SelectedBackup;
        var capturedDestination = SelectedDestination;
        var capturedStorageName = SelectedStorageName;
        var capturedOverwrite = OverwriteExisting;
        var capturedThreads = Threads;
        var capturedRetryDelays = ServiceLocator.Config.Current.Restore.RetryDelaysSeconds;
        var capturedTargetOriginalSource = TargetOriginalSource;
        var capturedPreserveStructure = PreserveStructure;
        var perSourcePick = MultiSourceRevisions
            .Where(r => r.SelectedRevision is not null)
            .ToDictionary(r => r.SourcePath, r => r.SelectedRevision!.Value);
        // Sources whose revision's gaps are to be filled from earlier ones (U403).
        var bringBackSources = MultiSourceRevisions.Where(r => r.BringBackMissing && r.CanBringBack)
            .Select(r => r.SourcePath).ToHashSet();
        var pickedSources = CheckedSourcePaths;
        if (pickedSources.Count == 0) return;
        var targetRoot = capturedTargetOriginalSource ? null : (CustomTargetPath?.Trim() ?? "");
        if (!capturedTargetOriginalSource && string.IsNullOrWhiteSpace(targetRoot))
        {
            ResetProgressLog(Tr.Get("Code_Restore_PickATargetFolderFirst"));
            return;
        }
        // As for one source: said before anything is restored.
        if ((capturedTargetOriginalSource ? pickedSources.Select(s => EarlierComputers.OriginalPlace(capturedBackup, s, DateTime.UtcNow)) : [targetRoot!])
            .Select(place => RestoreAccess.Closed(place)).FirstOrDefault(place => place is not null) is { } closed)
        {
            if (OwnerWindow() is { } blocked) await DestructiveConfirmWindow.ShowInfoAsync(blocked, Tr.Get("Code_Restore_BackspaceCantWriteThere"), CannotWriteMessage(closed));
            else ResetProgressLog(CannotWriteMessage(closed) + "\n");
            return;
        }
        if (capturedTargetOriginalSource && capturedOverwrite)
        {
            var owner = OwnerWindow();
            if (owner is null) return;
            var dlg = new DestructiveConfirmWindow(
                title: Tr.Format("Code_Restore_RestoreWillOverwriteSourceFolders", pickedSources.Count),
                subtitle:
                    Tr.Get("Code_Restore_EachSourceYouTickedWill"),
                confirmString: "OK",
                caseInsensitive: true);
            var ok = await dlg.ShowDialog<bool>(owner);
            if (!ok) return;
        }

        // Reset progress UI + transition to Progress step.
        TotalFiles = 0;
        RestoredCount = 0;
        FailedCount = 0;
        InFlightCount = 0;
        ResetProgressLog();
        SummaryDetails = "";
        // Reset multi-source baselines so OnEngineProgress doesn't
        // inherit counters from a previous wizard pass. They climb
        // monotonically as iterations finish (see end of loop body).
        _msBaselineTotal = 0;
        _msBaselineRestored = 0;
        _msBaselineFailed = 0;
        CurrentStep = Step.Progress;

        try { _cts?.Dispose(); } catch { }
        _cts = new CancellationTokenSource();
        _restoreRunStartedUtc = DateTime.UtcNow;
        BeginInFlightRestoreRun();
        MoveRun(RestoreRun.Running);
        StartRestoreControl();
        var engine = new RestoreEngine(ServiceLocator.Config, ServiceLocator.Engine, ServiceLocator.Secrets);
        engine.Log += OnEngineLog;
        engine.Progress += OnEngineProgress;
        engine.StagingChanged += OnEngineStaging;
        // FileFailed / FileRestored engine events removed in 2026-06-12
        // restore-stack refactor.

        RestoreOutcome? lastOutcome = null;
        var sourceOutcomes = new List<RestoreOutcome>();
        var sourceErrors = new List<string>();
        var readingErrors = new List<string>(); // the destination's own, without the source's path
        IDisposable? restoreLease = null;
        try
        {
            restoreLease = await ServiceLocator.Maintenance.AcquireReadAsync(_cts.Token, CancelRun);
            // Snapshot the per-source revision picks the user made in
            // the wizard's PickRevision step. The user can pick any
            // revision per source (previously hard-coded to "latest"
            // — fixed 2026-06-12 after the user complaint that
            // multi-source restore should let them pick the revision
            // for EACH source).
            foreach (var src in pickedSources)
            {
                if (_cts.Token.IsCancellationRequested) break;
                // One source's failure undoes the whole restore at the end:
                // restoring the others meanwhile only did work, sometimes
                // over originals, to be undone (review, 30 November 2026).
                if (_control!.RollbackRequired)
                {
                    sourceErrors.Add(Tr.Get("Code_Restore_TheRemainingSourcesWereNot"));
                    break;
                }
                _control!.ContinueNextBatch();
                await _control.WaitWhilePausedAsync(_cts.Token);
                SelectedSourcePath = src;
                AppendProgressLine($"=== Source: {src} ===");
                // Never silently choose a revision the user did not see.
                if (!perSourcePick.TryGetValue(src, out var picked))
                {
                    sourceErrors.Add(Tr.Format("Code_Restore_NoSnapshotWasSelectedReturn", src));
                    continue;
                }
                IReadOnlyList<RevisionSummary> revs;
                try
                {
                    revs = await ServiceLocator.Revisions.ListHistoryAsync(
                        capturedBackup, src, capturedDestination, capturedStorageName, _cts.Token);
                }
                catch (OperationCanceledException) { break; }
                catch (Exception ex)
                {
                    AppendProgressLine($"[error] couldn't list revisions for {src}: {ex.Message}");
                    readingErrors.Add(ex.Message);
                    sourceErrors.Add($"{src}: {ex.Message}");
                    continue;
                }
                if (revs.Count == 0)
                {
                    AppendProgressLine($"[skip] no snapshots at this destination for {src}");
                    sourceErrors.Add(Tr.Format("Code_Restore_NoSnapshotsFound", src));
                    continue;
                }
                var pickedNumber = picked.Number;
                var latest = revs.FirstOrDefault(r => picked.SnapshotId is not null
                    ? r.SnapshotId == picked.SnapshotId : r.Number == pickedNumber);
                if (latest.Number == 0 && pickedNumber != 0)
                {
                    sourceErrors.Add(Tr.Format("Code_Restore_SelectedRevisionNoLongerExists", src, pickedNumber));
                    continue;
                }
                AppendProgressLine($"  using revision #{latest.Number} from {latest.CreatedUtc.ToLocalTime():yyyy-MM-dd HH:mm}");

                // List every file in the picked revision so we can
                // populate the RestoreRequest. Without an explicit
                // file list the engine doesn't know what to write to
                // disk.
                IReadOnlyList<RevisionFile> files;
                try
                {
                    files = await ServiceLocator.Revisions.ListFilesAsync(
                        capturedBackup, src, capturedDestination, capturedStorageName, latest.Number, _cts.Token, latest.SnapshotId);
                }
                catch (OperationCanceledException) { break; }
                catch (Exception ex)
                {
                    AppendProgressLine($"[error] couldn't list files in revision {latest.Number} for {src}: {ex.Message}");
                    readingErrors.Add(ex.Message);
                    sourceErrors.Add($"{src}: {ex.Message}");
                    continue;
                }
                TotalFiles += files.Count;
                // What this revision lacks, to look for in earlier ones (U403).
                var bringBack = bringBackSources.Contains(src)
                    ? RestoreEngine.MissingFrom(files.Select(f => f.Path), await latest.NotReadItemsAsync(_cts.Token)) : Array.Empty<string>();
                (_revisionsSearched, _revisionsToSearch) = (0, 0);

                // Per-source target. Original-source mode → write back
                // to the source path. Custom-target mode → put each
                // source under its own subfolder under the chosen
                // root so two sources don't clobber each other's tree.
                var perSourceTarget = capturedTargetOriginalSource
                    ? EarlierComputers.OriginalPlace(capturedBackup, src, DateTime.UtcNow)
                    : System.IO.Path.Combine(targetRoot!, MultiSourceSubfolderName(src));

                _currentRequest = new RestoreRequest
                {
                    Control = _control,
                    CancelOperation = CancelRun,
                    MaintenanceLeaseHeld = true,
                    SessionOwner = this,
                    Backup = capturedBackup,
                    SourcePath = src,
                    Destination = capturedDestination,
                    StorageName = capturedStorageName,
                    Revision = latest.Number,
                    SnapshotId = latest.SnapshotId,
                    // Complete source: retain empty folders as well as files.
                    // The engine supplies final counts from actual output.
                    IncludePatterns = new[] { "" },
                    TargetPath = perSourceTarget,
                    Overwrite = capturedOverwrite,
                    FolderPermissions = !KeepPermissions,
                    // Honour the user's "Preserve directory structure"
                    // toggle from the Target step. Earlier this was
                    // hard-coded to true and the UI checkbox was
                    // silently ignored in multi-source mode. With per-
                    // source target subdirs the toggle is still
                    // meaningful — false flattens each source's tree
                    // under its own subfolder, which some users want
                    // for a quick "give me everything in one place".
                    PreserveStructure = capturedPreserveStructure,
                    Threads = capturedThreads,
                    RetryDelaysSeconds = capturedRetryDelays,
                    BringBack = bringBack,
                    EarlierRevisions = bringBack.Count > 0 ? revs : Array.Empty<RevisionSummary>(),
                };
                try
                {
                    lastOutcome = await engine.RunAsync(_currentRequest, _cts.Token);
                    // Named with their source: two may have a file of the same name.
                    for (var i = 0; i < lastOutcome.OlderCopies.Count; i++) lastOutcome.OlderCopies[i] = lastOutcome.OlderCopies[i] with { Source = src };
                    for (var i = 0; i < lastOutcome.NotBroughtBack.Count; i++) lastOutcome.NotBroughtBack[i] = lastOutcome.NotBroughtBack[i] with { Source = src };
                    sourceOutcomes.Add(lastOutcome);
                }
                catch (OperationCanceledException) { break; }
                catch (Exception ex)
                {
                    AppendProgressLine($"[error] restore for {src} threw: {ex.Message}");
                    lastOutcome = null;
                    sourceErrors.Add($"{src}: {ex.Message}");
                }

                // Roll the per-iteration outcome into the multi-source
                // baselines. The next iteration's engine progress
                // events fire with a fresh outcome (counts reset to 0
                // inside the engine), so without this the displayed
                // counters would visibly snap back to whatever the new
                // source's first chunk reports — losing every prior
                // source's contribution.
                //
                // Total uses the SAME pre-flight files.Count that drove
                // the running counter at the top of this loop (and that
                // the engine itself initialised s.Total to). Using
                // lastOutcome.Files.Count here would diverge if the
                // engine dropped any files — TotalFiles would visibly
                // jump backwards on iteration boundaries.
                if (lastOutcome is not null)
                {
                    _msBaselineTotal += files.Count + lastOutcome.BringBackAsked;
                    _msBaselineRestored += lastOutcome.RestoredCount;
                    _msBaselineFailed += lastOutcome.FailedCount;
                }
            }
            var restored = sourceOutcomes.Sum(o => o.RestoredCount);
            var problem = sourceErrors.Count > 0 || sourceOutcomes.Any(o => o.TerminalStatus != RestoreTerminalStatus.Success);
            _currentOutcome = new RestoreOutcome
            {
                TargetPath = targetRoot ?? string.Join("; ", pickedSources),
                TotalFiles = sourceOutcomes.Sum(o => o.TotalFiles),
                RestoredCount = restored,
                FailedCount = sourceOutcomes.Sum(o => o.FailedCount),
                TotalBytes = sourceOutcomes.Sum(o => o.TotalBytes),
                BytesRestored = sourceOutcomes.Sum(o => o.BytesRestored),
                BringBackAsked = sourceOutcomes.Sum(o => o.BringBackAsked),
                BroughtBack = sourceOutcomes.Sum(o => o.BroughtBack),
                OlderCopies = sourceOutcomes.SelectMany(o => o.OlderCopies).ToList(),
                NotBroughtBack = sourceOutcomes.SelectMany(o => o.NotBroughtBack).ToList(),
                TerminalStatus = _cts.IsCancellationRequested ? RestoreTerminalStatus.Cancelled :
                    problem ? (restored > 0 ? RestoreTerminalStatus.Warning : RestoreTerminalStatus.Error) :
                    sourceOutcomes.Count == 0 ? RestoreTerminalStatus.Error : RestoreTerminalStatus.Success,
                Diagnostics = string.Join('\n', readingErrors.Concat(sourceOutcomes.Select(o => o.Diagnostics))),
                ErrorMessage = string.Join("; ", sourceErrors.Concat(sourceOutcomes
                    .Where(o => !string.IsNullOrWhiteSpace(o.ErrorMessage)).Select(o => o.ErrorMessage!))),
            };
        }
        // Cancelled while waiting for maintenance or while paused between
        // sources: escaped the command, and the wizard stayed on its
        // progress step with no result (review, 30 November 2026).
        catch (OperationCanceledException) { /* user cancelled */ }
        // Anything else ended the app and left no result (review, 1 December 2026).
        catch (Exception ex)
        {
            AppLogger.For<RestoreViewModel>().Error(ex, "The restore of several sources could not continue");
            AppendProgressLine("[restore] could not continue: " + ex.Message);
            _currentOutcome = new RestoreOutcome
            {
                TargetPath = targetRoot ?? string.Join("; ", pickedSources),
                TerminalStatus = RestoreTerminalStatus.Error,
                ErrorMessage = ex.Message,
            };
        }
        finally
        {
            engine.Log -= OnEngineLog;
            engine.Progress -= OnEngineProgress;
            engine.StagingChanged -= OnEngineStaging;
            OnEngineStaging(null);
            // FileFailed / FileRestored unsubscribe removed.
            await FinishRestoreControlAsync();
            restoreLease?.Dispose();
            MoveRun(RestoreRun.None);
        }

        await ShowResultAsync();
    }

    /// <summary>
    /// Filesystem-safe subfolder name for a multi-source restore so
    /// "C:\Users\…\Documents" and "C:\Users\…\Pictures" don't collide
    /// when restored under the same custom target. Uses the leaf
    /// directory name + a 6-char hash of the full path so two
    /// "Documents" folders from different drives stay distinct.
    /// </summary>
    private static string MultiSourceSubfolderName(string sourcePath)
    {
        try
        {
            var leaf = new System.IO.DirectoryInfo(sourcePath.TrimEnd('\\', '/')).Name;
            if (string.IsNullOrEmpty(leaf)) leaf = "source";
            var hashBytes = System.Security.Cryptography.SHA1.HashData(
                System.Text.Encoding.UTF8.GetBytes(sourcePath));
            var hash = Convert.ToHexString(hashBytes, 0, 3).ToLowerInvariant();
            // Strip filesystem-illegal chars from leaf as a precaution.
            foreach (var ch in System.IO.Path.GetInvalidFileNameChars())
                leaf = leaf.Replace(ch, '_');
            return $"{leaf}-{hash}";
        }
        catch
        {
            return "source-" + Math.Abs(sourcePath.GetHashCode()).ToString("x");
        }
    }

    [RelayCommand]
    private void Cancel()
    {
        CancelRun();
    }

    /// <summary>Cancel, from here or wherever this restore is listed. Too late
    /// once its files are being kept: the window said the restore was complete
    /// and its record that it was stopped (U461).</summary>
    private void CancelRun()
    {
        if (!MoveRun(RestoreRun.Cancelling)) return;
        try { _cts?.Cancel(); } catch { }
    }

    [RelayCommand]
    private void TogglePause()
    {
        if (!CanTogglePause) return;
        try { if (IsRestorePaused) _control!.Resume(); else _control!.Pause(); }
        catch (Exception ex) { AppendProgressLine("Could not change pause state: " + ex.Message); }
    }

    private RestoreControl StartRestoreControl()
    {
        if (_control is not null) _control.Changed -= OnRestoreControlChanged;
        _control = new RestoreControl();
        _currentOutcome = null;
        _control.Changed += OnRestoreControlChanged;
        OnRestoreControlChanged();
        return _control;
    }

    private void OnRestoreControlChanged() => Dispatcher.UIThread.Post(() =>
    {
        OnPropertyChanged(nameof(PauseLabel)); OnPropertyChanged(nameof(CanTogglePause));
        OnPropertyChanged(nameof(IsRestorePaused)); OnPropertyChanged(nameof(RestorePhaseLabel));
        OnPropertyChanged(nameof(CancelLabel)); OnPropertyChanged(nameof(CanCancelRestore));
        OnPropertyChanged(nameof(RestoreProgressExplanation));
    });

    private void RunningChanged(bool value)
    {
        OnPropertyChanged(nameof(IsRunning));
        if (!value) StagingFolder = null;
        OnPropertyChanged(nameof(HasStagingFolder));
        OpenStagingFolderCommand.NotifyCanExecuteChanged();
        OnRestoreControlChanged();
    }

    private async Task FinishRestoreControlAsync()
    {
        if (_control is null) return;
        try
        {
            // From here the files stay (or go, once cancelled): decided once.
            MoveRun(RestoreRun.Keeping);
            var cancelled = Run == RestoreRun.Cancelling || _cts?.IsCancellationRequested == true || _currentOutcome?.TerminalStatus == RestoreTerminalStatus.Cancelled;
            await Task.Run(() => _control.Complete(cancelled));
            if (cancelled || _control.RollbackRequired)
            {
                RestoredCount = 0;
                _currentOutcome ??= new RestoreOutcome { TotalFiles = TotalFiles, TargetPath = _currentRequest?.TargetPath ?? "" };
                if (_currentOutcome is not null)
                {
                    _currentOutcome.RestoredCount = 0; _currentOutcome.BytesRestored = 0;
                    _currentOutcome.FailedCount = _currentOutcome.TotalFiles;
                    if (_control.RollbackRequired && !cancelled)
                    {
                        _currentOutcome.TerminalStatus = RestoreTerminalStatus.Error;
                        _currentOutcome.ErrorMessage ??= Tr.Get("Code_Restore_RestoreCouldNotFinishFiles");
                    }
                    if (cancelled && _currentOutcome.TerminalStatus != RestoreTerminalStatus.Error)
                    {
                        _currentOutcome.TerminalStatus = RestoreTerminalStatus.Cancelled;
                        _currentOutcome.ErrorMessage = Tr.Get("Code_Restore_RestoreCancelledItsOutputWas");
                    }
                }
            }
        }
        catch (Exception ex)
        {
            AppendProgressLine(ex.Message);
            _currentOutcome ??= new RestoreOutcome();
            _currentOutcome.TerminalStatus = RestoreTerminalStatus.Error; _currentOutcome.ErrorMessage = ex.Message;
        }
        finally { _control.Changed -= OnRestoreControlChanged; }
    }

    [RelayCommand]
    private void Back()
    {
        // Going back from PickRevision (or any step that triggered a
        // revision listing) means the user is no longer interested in
        // that listing's result — cancel any in-flight load so a
        // late completion can't stomp the destination/source picker
        // they're rewinding into.
        StopReadingRevisions();

        CurrentStep = CurrentStep switch
        {
            Step.PickSource      => Step.PickBackup,
            Step.PickDestination => SourcesForBackup.Count > 1 ? Step.PickSource : Step.PickBackup,
            // From PickRevision, rewind past whichever steps were skipped
            // forward: if destination was auto-picked (1 target) and
            // source was auto-picked (1 source), we go all the way back
            // to PickBackup; otherwise to the most-recent picker shown.
            Step.PickRevision    => DestinationsForBackup.Count > 1
                                        ? Step.PickDestination
                                        : SourcesForBackup.Count > 1
                                            ? Step.PickSource
                                            : Step.PickBackup,
            Step.PickFiles       => Step.PickRevision,
            // Both modes route through PickRevision now (single-source:
            // a picker; multi-source: a read-only latest-revision
            // summary). Single-source goes via PickFiles; multi-source
            // skips PickFiles and so rewinds straight to PickRevision.
            Step.PickTarget      => MultiSourceMode
                                        ? Step.PickRevision
                                        : Step.PickFiles,
            _                    => CurrentStep,
        };
    }

    [RelayCommand]
    private void StartOver()
    {
        var backup = SelectedBackup;
        ShellLaunchFilterPath = null;
        if (!IsStepProgressOrSummary) RestartWizard();
        AppNavigator.Go(NavItem.Restore);
        if (backup is not null) AppNavigator.PreselectRestoreBackup(backup);
    }

    /// <summary>
    /// Public restart used by the nav layer: clicking "Restore files"
    /// in the sidebar (or programmatic nav from a card) should always
    /// land on step 1 with no stale prior selections, even if a
    /// previous wizard session left mid-flow.
    /// </summary>
    public void RestartWizard()
    {
        SelectedBackup = null;
        SelectedDestination = null;
        SelectedRevision = null;
        SelectedSourcePath = null;
        SourcesForBackup.Clear();
        MultiSourceMode = false;
        StopReadingRevisions();
        StopReading();
        _treeChoice = null;
        SelectedFilesCount = 0;
        SelectedFilesBytes = 0;
        ResetProgressLog();
        SummaryDetails = "";
        ShellLaunchPath = null;
        ShellLaunchFilterPath = null;
        ItemVersions = null;
        _currentOutcome = null;
        _currentRequest = null;
        CurrentStep = Step.PickBackup;
    }

    [RelayCommand]
    private async Task BrowseCustomTargetAsync()
    {
        var owner = OwnerWindow();
        if (owner is null) return;
        var picks = await owner.StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = Tr.Get("Code_Restore_PickAFolderToRestore"),
            AllowMultiple = false,
        });
        if (picks?.Count > 0)
        {
            var p = picks[0].TryGetLocalPath();
            if (!string.IsNullOrEmpty(p)) CustomTargetPath = p;
        }
    }

    [RelayCommand]
    private void OpenTargetFolder()
    {
        if (_currentOutcome is null) return;
        try
        {
            using var _ = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = _currentOutcome.PlacedAs is { } placed ? Path.GetDirectoryName(placed) : _currentOutcome.TargetPath,
                UseShellExecute = true,
            });
        }
        catch (Exception ex)
        {
            AppLogger.For<RestoreViewModel>().Warning(ex,
                "Open target folder failed for {Path}", _currentOutcome.TargetPath);
        }
    }

    // ---- file list helpers ----

    /// <summary>Ticks everything: with a search typed, everything it found,
    /// and what the revision lacks, which then comes from earlier revisions
    /// (U403, owner 16 December 2026: "'Select all' doesn't tick them either").</summary>
    [RelayCommand]
    private void SelectAll() => FileTree?.TickAll();

    [RelayCommand]
    private void ClearSelection() => FileTree?.UntickAll();

    // ---- loaders ----

    [ObservableProperty] private string? _loadError;

    partial void OnLoadErrorChanged(string? value)
    {
        // Every error has its own button, or none.
        LoadTrouble = null;
        OnPropertyChanged(nameof(CanContinueMultiSource));
        OnPropertyChanged(nameof(ShowNoRevisionsHint));
    }

    /// <summary>The revisions shown are those the destination held when it was
    /// last reached: it is being read, or away. Next waits for its own list,
    /// as nothing can be restored without it (U367).</summary>
    [ObservableProperty, NotifyPropertyChangedFor(nameof(CanContinueFromRevision))] private bool _showingSavedRevisions;
    public bool CanContinueFromRevision => SelectedRevision is not null && !ShowingSavedRevisions;
    /// <summary>When an earlier computer's revisions in the list end (U367).</summary>
    [ObservableProperty] private string? _keptNote;

    private async Task LoadRevisionsAsync(CancellationToken ct = default)
    {
        if (SelectedBackup is null || SelectedDestination is null || ct.IsCancellationRequested) return;
        var source = SelectedSourcePath ?? SelectedBackup.SourcePaths.FirstOrDefault();
        if (string.IsNullOrEmpty(source))
        {
            LoadError = Tr.Get("Code_Restore_ThisBackupHasNoSource");
            return;
        }
        // The revision picked before stays picked when the list is read again
        // (a change in the settings while the wizard is open).
        var previousSelection = SelectedRevision;
        var (backup, destination, storage) = (SelectedBackup, SelectedDestination, SelectedStorageName);
        var reader = BeginReading(RestoreReading.Revisions);
        LoadError = null;
        LoadTrouble = null;
        Revisions.Clear();
        OnPropertyChanged(nameof(HasRevisions));
        OnPropertyChanged(nameof(ShowNoRevisionsHint));
        try
        {
            // What the destination held when it was last reached, at once
            // (U367): it may take a while to answer, or not be there.
            var saved = await Task.Run(() => ServiceLocator.Revisions.SavedHistoryOf(backup, source, destination, storage), ct);
            if (ct.IsCancellationRequested) return;
            string? chosenHere = null;
            ShowingSavedRevisions = saved is { Revisions.Count: > 0 };
            if (ShowingSavedRevisions)
            {
                ShowRevisions(backup, source, saved!.Revisions, previousSelection, saved: true);
                chosenHere = previousSelection is null ? SelectedRevision?.SnapshotId : null;
            }
            Func<Task> again = () => LoadRevisionsAsync(ct);
            if (await Task.Run(() => DestinationTrouble.Known(destination), ct) is { } away)
            {
                if (!ct.IsCancellationRequested) ShowTrouble(away, ShowingSavedRevisions ? saved!.AsOfUtc : null, again);
                return;
            }
            IReadOnlyList<RevisionSummary> list;
            try { list = await ServiceLocator.Revisions.ListHistoryAsync(backup, source, destination, storage, ct); }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                AppLogger.For<RestoreViewModel>().Warning(ex, "Listing the revisions of {Source} at {Destination} failed", source, destination.Name);
                var trouble = await Task.Run(() => DestinationTrouble.Of(destination, ex, text => Tr.Format("Code_Restore_SomethingWentWrongWhileReading", text)), ct);
                if (!ct.IsCancellationRequested) ShowTrouble(trouble, ShowingSavedRevisions ? saved!.AsOfUtc : null, again);
                return;
            }
            // If the user clicked Back (or re-navigated through the
            // destination step) while this listing was in flight,
            // bail before touching the bound collections — a successor
            // load is already running against a clean Revisions list
            // and we'd otherwise stomp its in-progress data.
            if (ct.IsCancellationRequested) return;
            // One picked meanwhile stays picked; the newest shown first gives
            // way to one made since.
            var keep = !ShowingSavedRevisions ? previousSelection
                : SelectedRevision is { } now && now.SnapshotId != chosenHere ? now : previousSelection;
            ShowingSavedRevisions = false;
            ShowRevisions(backup, source, list, keep, saved: false);
            // The same revision may be picked as before: its files were not
            // read ahead from the saved list.
            ReadFilesSoon(SelectedRevision);
            // No LoadError on an empty result: the empty-state text ("no
            // revisions yet") says more than a callout that implies a fault.
        }
        catch (OperationCanceledException) { return; }
        finally
        {
            EndReading(reader);
            OnPropertyChanged(nameof(HasRevisions));
            OnPropertyChanged(nameof(ShowNoRevisionsHint));
        }
    }

    /// <summary>Shows a list of revisions, <paramref name="previous"/> picked
    /// when it is still there, else the newest. Never another one in place of
    /// a pick that is gone: that is said instead. An empty list picks none (the
    /// default of a struct would look like a pick to Next).</summary>
    private void ShowRevisions(Backup backup, string source, IReadOnlyList<RevisionSummary> list, RevisionSummary? previous, bool saved)
    {
        if (!Revisions.SequenceEqual(list))
        {
            // The list control forgets its pick when it is refilled: picked
            // again below, which is a change only from none.
            SelectedRevision = null;
            Revisions.Clear();
            foreach (var r in list) Revisions.Add(r);
        }
        KeptNote = EarlierComputers.KeptNote(backup, source, list, DateTime.UtcNow);
        OnPropertyChanged(nameof(HasRevisions));
        if (Revisions.Count == 0) { SelectedRevision = null; return; }
        var match = previous is { } picked
            ? Revisions.FirstOrDefault(r => picked.SnapshotId is not null ? r.SnapshotId == picked.SnapshotId : r.Number == picked.Number)
            : Revisions[0];
        SelectedRevision = match.Number > 0 ? match : null;
        if (SelectedRevision is null && !saved) LoadError = Tr.Get("Code_Restore_TheSnapshotYouSelectedIs");
    }

    /// <summary>Shows these entries as the chosen revision's tree, already
    /// read whole (a test, a screenshot).</summary>
    internal RestoreTree ShowTree(IEnumerable<RevisionTreeNode> nodes, IReadOnlyList<string>? notSaved = null)
    {
        var revision = SelectedRevision ?? new RevisionSummary(1, DateTime.UtcNow, 0, 0);
        StopReading();
        var reading = _filesRead = new RevisionReading(FilesKey(revision), nodes.ToList()) { Used = true };
        var tree = reading.Tree = new RestoreTree(revision.Number, reading, notSaved ?? Array.Empty<string>(),
            (_, _) => Task.FromResult<IReadOnlyList<RevisionDirEntry>>(Array.Empty<RevisionDirEntry>()));
        _ = tree.StartAsync();
        FileTree = tree;
        OpenOnShellItem(tree);
        return tree;
    }

    /// <summary>Opened for one item (a right-click's "browse the whole
    /// backup"): the tree opens on it, selected.</summary>
    private void OpenOnShellItem(RestoreTree tree)
    {
        if (!string.IsNullOrWhiteSpace(ShellLaunchFilterPath)) _ = tree.RevealAsync(ShellLaunchFilterPath);
    }

    /// <summary>Opens the revision's tree: its top level at once, its whole
    /// tree read meanwhile (U405). Going back to the revisions and returning
    /// to the same one finds the tree as it was left, ticks included.</summary>
    private async Task<bool> LoadFilesAsync()
    {
        if (SelectedBackup is null || SelectedDestination is null || SelectedRevision is null) return false;
        var backup = SelectedBackup;
        var destination = SelectedDestination;
        var revision = SelectedRevision.Value;
        var storage = SelectedStorageName;
        var step = CurrentStep;
        var source = SelectedSourcePath ?? SelectedBackup.SourcePaths.FirstOrDefault();
        if (string.IsNullOrEmpty(source))
        {
            LoadError = Tr.Get("Code_Restore_ThisBackupHasNoSource");
            return false;
        }
        var reader = BeginReading(RestoreReading.Files);
        LoadError = null;
        _treeChoice = null;
        try
        {
            var reading = ReadFiles(revision, use: true);
            // What it lacks, read first when the revision keeps it in a file (U421).
            if (revision.NotRead > 0) await revision.NotReadItemsAsync(CancellationToken.None);
            var tree = reading.Tree ??= new RestoreTree(revision.Number, reading,
                CanBringBack(revision) ? revision.NotReadItems : Array.Empty<string>(),
                (folder, ct) => ServiceLocator.Revisions.ListFolderAsync(backup, source, destination, storage,
                    revision.Number, revision.SnapshotId, folder, ct),
                ex => ExplainReading(destination, ex));
            var shown = await tree.StartAsync();
            if (SelectedBackup != backup || SelectedDestination != destination ||
                SelectedRevision != revision || SelectedStorageName != storage ||
                (SelectedSourcePath ?? SelectedBackup?.SourcePaths.FirstOrDefault()) != source || CurrentStep != step) return false;
            if (!shown)
            {
                if (tree.Trouble is { } trouble) ShowTrouble(trouble, null, NextFromRevisionAsync);
                else LoadError = tree.LoadError;
                reading.Tree = null;
                tree.Dispose();
                return false;
            }
            FileTree = tree;
            OpenOnShellItem(tree);
            return true;
        }
        catch (Exception ex)
        {
            AppLogger.For<RestoreViewModel>().Warning(ex, "Reading the files of a revision at {Destination} failed", destination.Name);
            ShowTrouble(await Task.Run(() => ExplainReading(destination, ex)), null, NextFromRevisionAsync);
            return false;
        }
        finally { EndReading(reader); }
    }

    private static DestinationTrouble ExplainReading(Destination destination, Exception ex)
        => DestinationTrouble.Of(destination, ex, text => Tr.Format("Code_Restore_SomethingWentWrongWhileReading2", text));

    /// <summary>Reads the revision's files again after the reading stopped
    /// short (the drive unplugged, the network gone); what was ticked stays
    /// ticked.</summary>
    [RelayCommand]
    private async Task ReadFilesAgainAsync()
    {
        if (FileTree is not { } tree || SelectedRevision is not { } revision || SelectedDestination is not { } destination) return;
        if ((tree.ReadTrouble ?? tree.Trouble) is { Action: not TroubleAction.TryAgain } trouble)
        {
            if (await OpenDestinationAsync(destination, trouble.Reason) is not { } saved) return;
            SelectedDestination = destination = saved;
        }
        // Still away: what was opened and ticked stays on screen, with the reason.
        if (await Task.Run(() => DestinationTrouble.Missing(destination)) is not null) return;
        if (FileTree != tree || CurrentStep != Step.PickFiles) return;
        var ticks = tree.Ticks.Save();
        StopReading();
        if (!await LoadFilesAsync() || FileTree is not { } fresh) { CurrentStep = Step.PickRevision; return; }
        fresh.Ticks.PutBack(ticks);
    }

    // ---- engine callbacks (marshaled to UI thread) ----

    private void OnEngineLog(string line) =>
        Dispatcher.UIThread.Post(() =>
        {
            // ALWAYS append every line to the raw buffer — verbose is
            // a DISPLAY filter, not a recording filter, so the
            // persisted .log file (written from this same buffer)
            // captures the full restic output regardless of the
            // setting. Materialization to the bound ProgressLog
            // applies the filter (see ScheduleProgressLogFlush).
            AppendProgressLine(line);
        });

    // ---- ProgressLog buffer ----
    // Earlier the code did `ProgressLog += line + "\n"` per line plus a
    // mid-string slice for trim. That's O(n²) over the run and slices
    // mid-line on truncation (the surviving leading "line" is a partial
    // fragment). The buffer below holds the live text in a StringBuilder
    // and rebuilds the bound string only on a 150ms debounce — same
    // pattern as LogsViewModel.LiveTail. Trim drops the oldest chunk
    // aligned to the next newline so the head of the buffer always
    // starts at a complete line.
    private const int ProgressLogHardCap = 400_000;
    private const int ProgressLogKeepAfterTrim = 200_000;
    private static readonly TimeSpan ProgressLogFlushInterval = TimeSpan.FromMilliseconds(150);
    private readonly System.Text.StringBuilder _progressLogBuffer = new(capacity: 64 * 1024);
    private bool _progressLogFlushScheduled;

    /// <summary>
    /// Append a line to the restore progress log, marshaling to the UI
    /// thread if necessary. Adds a trailing newline if the caller's
    /// text doesn't already end with one. Triggers a debounced flush
    /// of <see cref="ProgressLog"/> so the bound TextBox doesn't
    /// re-render once per line on a verbose restore (5–10k lines/sec).
    /// </summary>
    private void AppendProgressLine(string text)
    {
        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(() => AppendProgressLine(text));
            return;
        }
        _progressLogBuffer.Append(text);
        if (text.Length == 0 || text[^1] != '\n') _progressLogBuffer.Append('\n');
        TrimProgressLogIfNeeded();
        ScheduleProgressLogFlush();
    }

    // ---- test seams (internal so tests can drive the buffer
    // synchronously without waiting on the 150ms debounced flush) ----
    internal void AppendProgressLineForTesting(string text) => AppendProgressLine(text);
    internal string ProgressLogBufferSnapshot() => _progressLogBuffer.ToString();
    internal int ProgressLogBufferLength => _progressLogBuffer.Length;

    /// <summary>Reset the progress log to <paramref name="initial"/>
    /// (defaults to empty). Synchronous — clears the SB and flips the
    /// bound property in one go so the next OnEngineLog starts from a
    /// clean state. Replaces the previous <c>ProgressLog = ""</c>
    /// pattern that left the buffer out of sync with the bound
    /// string.</summary>
    private void ResetProgressLog(string initial = "")
    {
        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(() => ResetProgressLog(initial));
            return;
        }
        _progressLogBuffer.Clear();
        if (!string.IsNullOrEmpty(initial)) _progressLogBuffer.Append(initial);
        _progressLogFlushScheduled = false;
        ProgressLog = MaterializeProgressLog();
    }

    /// <summary>Materialize the bound <see cref="ProgressLog"/> from
    /// the raw <see cref="_progressLogBuffer"/> applying the verbose
    /// filter. Verbose off → DEBUG/TRACE lines stripped from display
    /// only; the buffer (and any persistence path that reads it)
    /// stays untouched.</summary>
    private string MaterializeProgressLog() =>
        VerboseLogFilter.FilterForDisplay(_progressLogBuffer.ToString());

    private void TrimProgressLogIfNeeded()
    {
        if (_progressLogBuffer.Length <= ProgressLogHardCap) return;
        var dropFrom = _progressLogBuffer.Length - ProgressLogKeepAfterTrim;
        // Snap the trim point forward to the next '\n' so the head of
        // the survivor buffer is always a complete line, never a
        // half-truncated fragment. Cap the search at +2 KB so a
        // pathological no-newline blob doesn't scan the whole buffer.
        var snap = -1;
        var ceiling = System.Math.Min(_progressLogBuffer.Length, dropFrom + 2048);
        for (int i = dropFrom; i < ceiling; i++)
        {
            if (_progressLogBuffer[i] == '\n') { snap = i + 1; break; }
        }
        _progressLogBuffer.Remove(0, snap > 0 ? snap : dropFrom);
    }

    private void ScheduleProgressLogFlush()
    {
        if (_progressLogFlushScheduled) return;
        _progressLogFlushScheduled = true;
        _ = System.Threading.Tasks.Task.Delay(ProgressLogFlushInterval).ContinueWith(_ =>
            Dispatcher.UIThread.Post(() =>
            {
                _progressLogFlushScheduled = false;
                // Materialise once per flush, not once per line.
                // The verbose filter is applied here so the bound
                // string hides DEBUG/TRACE while the underlying
                // buffer keeps every line for persistence.
                ProgressLog = MaterializeProgressLog();
            }));
    }

    /// <summary>Test-friendly facade preserved for back-compat with
    /// existing tests: returns true iff <paramref name="line"/> would
    /// be visible in the bound <see cref="ProgressLog"/> at the
    /// current verbose-logging setting. Delegates to
    /// <see cref="VerboseLogFilter"/> which is now the single source
    /// of truth (used by both this view and LogsViewModel).</summary>
    internal static bool ShouldShowRestoreLogLine(string line) =>
        VerboseLogFilter.ShouldShow(line);

    /// <summary>Multi-source baselines: counts contributed by sources
    /// already finished in the current run loop. The engine emits
    /// per-iteration snapshots (its RestoreOutcome is rebuilt fresh
    /// each call), so without these baselines a multi-source run
    /// would visibly RESET the counters every time the loop moved to
    /// the next source. <see cref="RunMultiSourceRestoreAsync"/>
    /// increments these between iterations; single-source flows leave
    /// them at zero and the assignment below is a no-op.</summary>
    private int _msBaselineTotal;
    private int _msBaselineRestored;
    private int _msBaselineFailed;

    /// <summary>Temporary folder inside the target where restored files arrive
    /// until the restore finishes (U154). Null before it exists and once the
    /// restore has finished with it.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasStagingFolder))]
    [NotifyCanExecuteChangedFor(nameof(OpenStagingFolderCommand))]
    private string? _stagingFolder;
    public bool HasStagingFolder => IsRunning && !string.IsNullOrEmpty(StagingFolder);

    // Posted in order, so a late "created" never outlives the "finished".
    private void OnEngineStaging(string? path) =>
        Dispatcher.UIThread.Post(() => StagingFolder = path is not null && !IsRunning ? null : path);

    [RelayCommand(CanExecute = nameof(HasStagingFolder))]
    private void OpenStagingFolder()
    {
        if (StagingFolder is { } folder) FolderLauncher.Open(folder);
    }

    private void OnEngineProgress(RestoreProgressSnapshot s)
    {
        // Read now, not when the window handles it: a source's last progress,
        // handled after the source ended, was added to a baseline that already
        // held that source, and the result said one file too many (E85). Once
        // the restore has ended, only its result counts.
        var (total, restored, failed) = (_msBaselineTotal, _msBaselineRestored, _msBaselineFailed);
        Dispatcher.UIThread.Post(() =>
        {
            if (!IsRunning) return;
            TotalFiles    = total    + s.Total;
            RestoredCount = restored + s.Restored;
            FailedCount   = failed   + s.Failed;
            InFlightCount = s.InFlight;
            if ((_revisionsSearched, _revisionsToSearch) != (s.RevisionsSearched, s.RevisionsToSearch))
            {
                (_revisionsSearched, _revisionsToSearch) = (s.RevisionsSearched, s.RevisionsToSearch);
                OnPropertyChanged(nameof(RestorePhaseLabel));
            }
        });
    }

    // restic's restore reports overall results rather than a reliable
    // per-file failure list. Show that result directly; never fabricate file rows.

    // ---- misc ----

    /// <summary>
    /// Stamp a <see cref="RunRecord"/> for the just-finished restore
    /// (or test-restore) and append it to the backup's history. Lands
    /// the record in the same per-backup history.json the LogsView
    /// reads for backup runs, so the RUN dropdown interleaves
    /// activity by start time. Writes the buffered ProgressLog to a
    /// real file under the per-backup logs dir so the
    /// "Selected run" pane has something to load.
    /// </summary>
    private Task PersistRestoreRunRecordAsync(RunKind kind)
    {
        if (SelectedBackup is not { } backup) return Task.CompletedTask;
        var endedUtc = DateTime.UtcNow;
        var startedUtc = _restoreRunStartedUtc;
        var status = ClassifyRestoreStatus();
        var summary = BuildPersistedSummaryLine();
        var id = _inFlightRunRecord?.Id ?? Guid.NewGuid().ToString("N");
        // From the live StringBuilder, not the bound ProgressLog property:
        // the latter is updated by a 150 ms debounced flush, so a fast restore
        // could finish before its last lines were there.
        var log = _progressLogBuffer.ToString();
        return Task.Run(() => PersistRestoreRunRecord(kind, backup, id, startedUtc, endedUtc, status, summary, log));
    }

    private static void PersistRestoreRunRecord(RunKind kind, Backup backup, string id, DateTime startedUtc, DateTime endedUtc,
        BackupRunStatus status, string summary, string log)
    {
        try
        {
            // Per-run log file. Mirrors the per-backup-cell layout:
            // <EngineLogsRoot>/<backup id>/<timestamp>-<kind>.log
            // The LogsView's "Selected run" pane reads this path.
            string? logPath = null;
            try
            {
                var dir = AppPaths.LogDirForBackup(backup);
                System.IO.Directory.CreateDirectory(dir);
                var kindTag = kind == RunKind.TestRestore ? "test-restore" : "restore";
                logPath = LogStore.NewTranscriptPath(dir, kindTag, startedUtc);
                System.IO.File.WriteAllText(logPath, log);
            }
            catch (Exception ex)
            {
                AppLogger.For<RestoreViewModel>().Warning(ex,
                    "Failed to persist {Kind} log file for {Backup}", kind, backup.Name);
            }

            var rec = new RunRecord
            {
                // Re-use the in-flight record's Id when one exists so
                // the persisted entry IS the same row in the LogsView
                // RUN dropdown the user clicked while the run was in
                // flight — clicking it during the run and after the
                // run lands on the same item. See BackupVerifier for
                // the symmetrical pattern.
                Id         = id,
                BackupId   = backup.Id,
                BackupName = backup.Name,
                Kind       = kind,
                StartedUtc = startedUtc,
                EndedUtc   = endedUtc,
                Status     = status,
                Summary    = summary,
                LogPath    = logPath ?? "",
            };
            ServiceLocator.Logs.AppendRun(rec);
        }
        catch (Exception ex)
        {
            AppLogger.For<RestoreViewModel>().Warning(ex,
                "Failed to persist {Kind} RunRecord for {Backup}", kind, backup.Name);
        }
    }

    /// <summary>
    /// Register a synthetic "Running" RunRecord with
    /// <see cref="RunActivityTracker"/> so the LogsView's RUN dropdown
    /// surfaces this restore as a Running entry while it's in flight.
    /// Mirrors what the orchestrator does for backup runs and what
    /// <see cref="BackupVerifier.VerifyAsync"/> does for test-restore
    /// drills. Caller MUST pair this with <see cref="EndInFlightRestoreRun"/>
    /// in a finally block; otherwise a phantom "Running" entry persists
    /// in the dropdown forever.
    /// </summary>
    private void BeginInFlightRestoreRun()
    {
        if (SelectedBackup is null) { _inFlightRunRecord = null; return; }
        // Both steps wrapped in try/catch so a failure here can NEVER
        // bubble up into the restore run start path. The three call
        // sites all sit BEFORE `IsRunning = true` and the engine
        // event subscriptions; a throw out of Begin would leak the
        // wizard into a half-armed state (engine.Log etc. never
        // wired, finally never reached). Registration with the
        // tracker is purely cosmetic UI plumbing — if it fails,
        // the run can still proceed without a "Running" row in the
        // LogsView dropdown. Errors are logged so they're visible
        // in support reports.
        try
        {
            _inFlightRunRecord = new RunRecord
            {
                BackupId   = SelectedBackup.Id,
                BackupName = SelectedBackup.Name,
                Kind       = RunKind.Restore,
                StartedUtc = _restoreRunStartedUtc,
                Status     = BackupRunStatus.Running,
                Summary    = "Running…",
            };
            ServiceLocator.Activity.Register(_inFlightRunRecord);
        }
        catch (Exception ex)
        {
            AppLogger.For<RestoreViewModel>().Warning(ex,
                "BeginInFlightRestoreRun threw — restore proceeds without a Running entry in the dropdown");
            _inFlightRunRecord = null;
        }
    }

    /// <summary>Unregister the in-flight record from the tracker. The
    /// field stays non-null so <see cref="PersistRestoreRunRecordAsync"/>
    /// can re-use its Id for ID continuity in the dropdown.</summary>
    private static void EndInFlightRestoreRun(RunRecord? running)
    {
        if (running is null) return;
        try { ServiceLocator.Activity.Unregister(running.Id); }
        catch { /* tracker mutations should never break the wizard */ }
    }

    /// <summary>How the restore ended: the one answer its summary and its
    /// record both give (U461).</summary>
    private RestoreTerminalStatus EndedAs => _currentOutcome?.TerminalStatus ??
        (_cts?.IsCancellationRequested == true ? RestoreTerminalStatus.Cancelled : RestoreTerminalStatus.Error);

    private BackupRunStatus ClassifyRestoreStatus()
    {
        // Map RestoreTerminalStatus → BackupRunStatus. Same semantics
        // restic itself reports — Success = clean exit, Warning =
        // exit 1 with some files restored, Error = catastrophic, etc.
        return EndedAs switch
        {
            RestoreTerminalStatus.Success   => BackupRunStatus.Success,
            RestoreTerminalStatus.Warning   => BackupRunStatus.Warning,
            RestoreTerminalStatus.Error     => BackupRunStatus.Failed,
            RestoreTerminalStatus.Cancelled => BackupRunStatus.Skipped,
            _ => BackupRunStatus.Skipped,
        };
    }

    private string BuildPersistedSummaryLine()
    {
        if (_currentOutcome is null) return "no files restored";
        var ok = _currentOutcome.RestoredCount;
        var fail = _currentOutcome.FailedCount;
        var dur  = (DateTime.UtcNow - _restoreRunStartedUtc).TotalSeconds;
        var durText = dur < 60 ? $"in {dur:F0}s" : $"in {dur / 60:F1}m";
        var older = _currentOutcome.TerminalStatus is RestoreTerminalStatus.Warning && _currentOutcome.OlderCopies.Count is > 0 and var count
            ? $"{count:N0} older than expected · " : "";
        return fail == 0
            ? $"{ok:N0} restored · {older}{durText}"
            : $"{ok:N0} restored · {fail:N0} not restored · {older}{durText}";
    }

    /// <summary>The result is shown at once; its log and record are saved
    /// behind it, as saving can wait for another program or a busy disk, and
    /// the run stays listed as running until its record is there.</summary>
    private async Task ShowResultAsync()
    {
        var running = _inFlightRunRecord;
        try
        {
            BuildSummary(await FailureAsync());
            var saved = PersistRestoreRunRecordAsync(RunKind.Restore);
            CurrentStep = Step.Summary;
            // Its page stays for as long as the window: the revision's whole
            // list stayed with it, 200 MB for a million files (U463). Only a
            // restore that failed goes back to it.
            if (RestoreTrouble is null) StopReading();
            await saved;
        }
        finally { EndInFlightRestoreRun(running); }
    }

    // ---- a restore that failed (U367) ----

    /// <summary>Why the restore failed and the button to go on with: back to
    /// the last step before it, with everything chosen as it was. Null after
    /// one that restored something, or was cancelled.</summary>
    [ObservableProperty, NotifyPropertyChangedFor(nameof(RetryLabel), nameof(CanRetryRestore))] private DestinationTrouble? _restoreTrouble;
    public string? RetryLabel => RestoreTrouble?.ActionLabel;
    public bool CanRetryRestore => RestoreTrouble is not null;

    private async Task<DestinationTrouble?> FailureAsync()
    {
        var outcome = _currentOutcome;
        if (EndedAs != RestoreTerminalStatus.Error) return null;
        var text = outcome?.ErrorMessage ?? "";
        var again = new DestinationTrouble(text, TroubleAction.TryAgain, Away: false);
        if ((_currentRequest is { } request && !MultiSourceMode ? request.Destination : SelectedDestination) is not { } destination) return again;
        // What restic said, without the lines about the folder restored into:
        // that may be what couldn't be reached, not the destination.
        var said = WithoutLinesAbout(text + "\n" + outcome?.Diagnostics, outcome?.TargetPath ?? "");
        return await Task.Run(() => string.IsNullOrWhiteSpace(said)
            ? DestinationTrouble.Missing(destination) ?? again
            : DestinationTrouble.Of(destination, new InvalidOperationException(said), _ => text));
    }

    /// <summary>restic writes paths in its JSON lines with doubled backslashes;
    /// several places restored into are separated by "; ".</summary>
    internal static string WithoutLinesAbout(string output, string places)
    {
        var folders = places.Split("; ", StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return string.Join('\n', output.Split('\n').Where(line => !folders.Any(folder =>
            line.Replace(@"\\", @"\").Contains(folder, DownloadsRelocation.PathComparison)))).Trim();
    }

    [RelayCommand]
    private async Task RetryRestoreAsync()
    {
        if (RestoreTrouble is not { } trouble || CurrentStep != Step.Summary) return;
        if (ItemVersions is { } item && !MultiSourceMode)
        {
            CurrentStep = Step.ItemVersions;
            await item.LoadAgainAsync(trouble);
            return;
        }
        if (trouble.Action != TroubleAction.TryAgain && SelectedDestination is { } destination)
        {
            if (await OpenDestinationAsync(destination, trouble.Reason) is not { } saved || CurrentStep != Step.Summary) return;
            SelectedDestination = saved;
        }
        CurrentStep = Step.PickTarget;
    }

    internal void BuildSummary(DestinationTrouble? trouble)
    {
        RestoreTrouble = trouble;
        var status = EndedAs;
        SummaryHeading = status switch
        {
            RestoreTerminalStatus.Success => Tr.Get("Code_Restore_RestoreComplete"),
            RestoreTerminalStatus.Warning => Tr.Get("Code_Restore_RestoreNeedsAttention"),
            RestoreTerminalStatus.Cancelled => Tr.Get("Code_Restore_RestoreCancelled"),
            _ => Tr.Get("Code_Restore_RestoreFailed"),
        };
        AnyFailures = status != RestoreTerminalStatus.Success;
        SummaryWarning = status is RestoreTerminalStatus.Success or RestoreTerminalStatus.Warning && _currentOutcome is { } result
            ? BringBackWarning(result) : "";
        if (_currentOutcome is null)
        {
            SummaryLine = Tr.Get("Code_Restore_NoCompletedRestoreResultSee");
            SummaryDetails = status == RestoreTerminalStatus.Cancelled
                ? Tr.Get("Code_Restore_TheRestoreWasCancelledBefore")
                : trouble is { Reason.Length: > 0 } ? trouble.Reason : Tr.Get("Code_Restore_BackspaceCouldNotConfirmA");
            return;
        }
        TotalFiles = _currentOutcome.TotalFiles;
        RestoredCount = _currentOutcome.RestoredCount;
        FailedCount = _currentOutcome.FailedCount;
        SummaryLine = _currentOutcome.PlacedAs is { } placed
            ? Tr.Format("Code_Restore_RestoredAsIn", Path.GetFileName(placed), Path.GetDirectoryName(placed))
            : Tr.Format("Code_Restore_RestoredNotRestoredInto", RestoredCount, FailedCount, _currentOutcome.TargetPath);
        // The log beside it keeps the exact error.
        SummaryDetails = !string.IsNullOrWhiteSpace(trouble?.Reason) ? trouble.Reason
            : !string.IsNullOrWhiteSpace(_currentOutcome.ErrorMessage)
            ? _currentOutcome.ErrorMessage
            : status switch
            {
                RestoreTerminalStatus.Success => Tr.Get("Code_Restore_TheRestoreFinishedSuccessfullyOpen"),
                // The warning above it names what is wrong.
                RestoreTerminalStatus.Warning when SummaryWarning.Length > 0 => "",
                RestoreTerminalStatus.Warning => Tr.Get("Code_Restore_SomeSelectedFilesWereNot"),
                RestoreTerminalStatus.Cancelled => Tr.Get("Code_Restore_TheRestoreWasCancelledFiles"),
                _ => Tr.Get("Code_Restore_TheRestoreStoppedBecauseOf"),
            };
        if (_currentOutcome.BringBackAsked > 0)
            SummaryDetails += (SummaryDetails.Length > 0 ? "\n" : "") + (MultiSourceMode
                ? Tr.Format("Code_Restore_BroughtBackSummaryMany", _currentOutcome.BroughtBack, _currentOutcome.BringBackAsked)
                : Tr.Format("Code_Restore_BroughtBackSummary", _currentOutcome.BroughtBack,
                    _currentOutcome.BringBackAsked, _currentOutcome.RevisionNumber));
        if (!string.IsNullOrWhiteSpace(_currentOutcome.ErrorMessage))
            AppendProgressLine($"[restore] {_currentOutcome.ErrorMessage}");
        // The summary is a finished result, not another streaming frame. Make
        // its final explanation visible immediately rather than waiting for
        // the log's normal 150 ms batching timer.
        ProgressLog = MaterializeProgressLog();
    }

    /// <summary>What came back from an older revision than the person would
    /// expect, and what did not come back and why, eight of each by name (U460);
    /// "" when there is neither. The log names them all.</summary>
    internal static string BringBackWarning(RestoreOutcome outcome)
    {
        const int Named = 8;
        static string Name(string path, string? source)
        {
            var separator = source is null ? Path.DirectorySeparatorChar : source.Contains('\\') ? '\\' : '/';
            path = path.Replace('/', separator);
            return source is null ? path : source.TrimEnd('/', '\\') + separator + path;
        }
        var lines = new List<string>();
        void Add<T>(string title, IReadOnlyList<T> items, Func<T, string> line)
        {
            if (items.Count == 0) return;
            if (lines.Count > 0) lines.Add("");
            lines.Add(Tr.Get(title));
            lines.AddRange(items.Take(Named).Select(line));
            if (items.Count > Named) lines.Add(Tr.Format("Code_Restore_AndMoreNotRead", items.Count - Named));
        }
        Add("Code_Restore_OlderCopies", outcome.OlderCopies, c =>
            Tr.Format("Code_Restore_OlderCopy", Name(c.Path, c.Source), c.Revision, c.CreatedUtc.ToLocalTime(), c.Newer));
        Add("Code_Restore_NotBroughtBack", outcome.NotBroughtBack, c => Tr.Format("Code_Restore_NotBroughtBackItem", Name(c.Path, c.Source), c.Reason switch
        {
            NotBackReason.NotFound => Tr.Get("Code_Restore_NotBackNotFound"),
            NotBackReason.Unreadable => Tr.Get("Code_Restore_NotBackUnreadable"),
            NotBackReason.AlreadyThere => Tr.Get("Code_Restore_NotBackAlreadyThere"),
            NotBackReason.Refused => Tr.Format("Code_Restore_NotBackRefused", Tr.Shown(c.Detail)),
            _ => Tr.Format("Code_Restore_NotBackStopped", Tr.Shown(c.Detail)),
        }));
        return string.Join("\n", lines);
    }

    private static Avalonia.Controls.Window? OwnerWindow()
    {
        if (Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime l)
            return l.MainWindow;
        return null;
    }

    public bool IsStepPickBackup       => CurrentStep == Step.PickBackup;
    public bool IsStepPickSource       => CurrentStep == Step.PickSource;
    public bool IsStepPickDestination  => CurrentStep == Step.PickDestination;
    public bool IsStepPickRevision     => CurrentStep == Step.PickRevision;
    /// <summary>Picking one source's revision: its own layout, outside the
    /// page's ScrollViewer, so the list scrolls by itself and Next stays in
    /// view (U405).</summary>
    public bool IsStepPickOneRevision  => CurrentStep == Step.PickRevision && !MultiSourceMode;
    /// <summary>The summary of each source's revision, when restoring several.</summary>
    public bool IsStepPickRevisionPerSource => CurrentStep == Step.PickRevision && MultiSourceMode;
    public bool IsStepPickFiles        => CurrentStep == Step.PickFiles;
    public bool IsStepPickTarget       => CurrentStep == Step.PickTarget;
    public bool IsStepProgress         => CurrentStep == Step.Progress;
    public bool IsStepSummary          => CurrentStep == Step.Summary;

    /// <summary>True iff we're on the Progress OR Summary step. Both
    /// share the same dark-terminal layout; Summary just swaps the
    /// title + bottom action buttons. Bound by the outer Restore-
    /// progress Grid's IsVisible so the terminal stays on screen
    /// after the run finishes — the user reported "when the restore
    /// completes, don't hide the console". </summary>
    public bool IsStepProgressOrSummary => CurrentStep is Step.Progress or Step.Summary;

    /// <summary>True iff the wizard is on a step that should live
    /// INSIDE the outer ScrollViewer (the calm input steps that
    /// scale with content). Progress / Summary / PickFiles each
    /// host their own internal scroll surface — the files list and
    /// the terminal would otherwise drag the whole page along when
    /// they grow. The user reported this for both: bottom buttons
    /// scrolling off-screen and "the file selector list … should
    /// resize dynamically to accommodate". Bound by the input-
    /// steps ScrollViewer's IsVisible.</summary>
    public bool IsScrollableInputStep =>
        CurrentStep is Step.PickBackup or Step.PickSource or Step.PickDestination
                    or Step.PickTarget or Step.Summary or Step.ItemVersions
        || IsStepPickRevisionPerSource;

    /// <summary>
    /// Wizard step counter. Computes the effective ordered list of
    /// USER-VISIBLE steps and reports "STEP 3 OF 5" so users know how
    /// far in they are. Hidden during Progress/Summary which aren't
    /// input steps.
    ///
    /// PickBackup is deliberately excluded from the count: it's a
    /// defensive empty-state placeholder — the only entry point into
    /// the wizard is the per-backup "Restore files" button on a
    /// BackupCard, which auto-advances past PickBackup. Counting it
    /// produced the off-by-one bug the user just hit ("starts with
    /// Step 2 even though we got rid of Step 1").
    ///
    /// PickRevision and PickFiles are also skipped in multi-source
    /// mode — the wizard restores latest revision + every file per
    /// picked source — so the count contracts to "Step N of 3" or
    /// similar, mirroring exactly what the user actually sees.
    /// </summary>
    public string WizardStepLabel
    {
        get
        {
            var ordered = new List<Step>();
            if (SourcesForBackup.Count > 1) ordered.Add(Step.PickSource);
            if (DestinationsForBackup.Count > 1) ordered.Add(Step.PickDestination);
            ordered.Add(Step.PickRevision);
            // In multi-source mode the wizard restores all files of
            // every picked source — file picking is bypassed.
            if (!MultiSourceMode) ordered.Add(Step.PickFiles);
            ordered.Add(Step.PickTarget);
            var idx = ordered.IndexOf(CurrentStep);
            if (idx < 0) return "";
            return Tr.Format("Code_Restore_STEPOF", idx + 1, ordered.Count);
        }
    }

    /// <summary>True on input steps (PickSource → PickTarget); false on
    /// PickBackup (empty-state placeholder) and Progress/Summary (where
    /// a step counter would be misleading).</summary>
    public bool ShowWizardStepIndicator =>
        CurrentStep is Step.PickSource or Step.PickDestination
                    or Step.PickRevision or Step.PickFiles or Step.PickTarget;

    // -----------------------------------------------------------------
    // Dynamic "Next: …" button labels per from-step. The wizard skips
    // PickDestination when the backup has only one destination, and
    // skips PickFiles in multi-source mode — so a hard-coded "Next:
    // pick destination" lies when the user lands on PickRevision
    // instead. Each button binds to the property for its from-step,
    // which inspects the backup shape and names the step the user
    // will ACTUALLY land on.
    // -----------------------------------------------------------------

    public string NextLabelAfterSource =>
        DestinationsForBackup.Count > 1
            ? Tr.Get("Code_Restore_NextPickDestination")
            : MultiSourceMode
                ? Tr.Get("Code_Restore_NextPickARevision")          // multi-source goes to PickRevision (summary)
                : Tr.Get("Code_Restore_NextPickARevision");          // single-source also lands on PickRevision

    public string NextLabelAfterDestination =>
        Tr.Get("Code_Restore_NextPickARevision");

    public string NextLabelAfterRevision =>
        MultiSourceMode
            ? Tr.Get("Code_Restore_NextWhereToRestore")             // multi-source skips PickFiles
            : Tr.Get("Code_Restore_NextPickFilesToRestore");

    public string NextLabelAfterFiles =>
        Tr.Get("Code_Restore_NextWhereToRestore");

    /// <summary>
    /// True iff the current step has a previous USER-VISIBLE step to
    /// rewind to. Drives the visibility of the per-step Back buttons —
    /// without this the wizard rendered a Back button on its first
    /// visible step that, when clicked, would dead-end on PickBackup
    /// (the empty-state placeholder reachable only through the
    /// Backups page). Mirrors the rewind switch in <see cref="Back"/>:
    /// Back is hidden iff that switch would land on PickBackup.
    /// </summary>
    public bool CanGoBack => CurrentStep switch
    {
        // PickSource is always the first visible step when shown — no
        // earlier user-visible step exists.
        Step.PickSource      => false,
        // PickDestination has a Back target only if PickSource is also
        // visible (multi-source backup).
        Step.PickDestination => SourcesForBackup.Count > 1,
        // PickRevision rewinds to whichever picker came last.
        Step.PickRevision    => DestinationsForBackup.Count > 1
                                    || SourcesForBackup.Count > 1,
        Step.PickFiles       => true,
        // PickTarget always has a previous visible step: in single-
        // source mode it rewinds to PickFiles, in multi-source mode
        // to PickRevision (the new summary view).
        Step.PickTarget      => true,
        _ => false,
    };

    partial void OnCurrentStepChanged(Step value)
    {
        OnPropertyChanged(nameof(IsStepPickBackup));
        OnPropertyChanged(nameof(IsStepPickSource));
        OnPropertyChanged(nameof(IsStepPickDestination));
        OnPropertyChanged(nameof(IsStepPickRevision));
        OnPropertyChanged(nameof(IsStepPickOneRevision));
        OnPropertyChanged(nameof(IsStepPickRevisionPerSource));
        OnPropertyChanged(nameof(IsStepPickFiles));
        OnPropertyChanged(nameof(IsStepPickTarget));
        OnPropertyChanged(nameof(IsStepProgress));
        OnPropertyChanged(nameof(IsStepSummary));
        OnPropertyChanged(nameof(IsStepItemVersions));
        OnPropertyChanged(nameof(PageTitle));
        OnPropertyChanged(nameof(PageSubtitle));
        OnPropertyChanged(nameof(IsStepProgressOrSummary));
        OnPropertyChanged(nameof(IsScrollableInputStep));
        OnPropertyChanged(nameof(WizardStepLabel));
        OnPropertyChanged(nameof(ShowWizardStepIndicator));
        OnPropertyChanged(nameof(CanGoBack));

        // When the wizard enters Progress, signal global live activity
        // so a LogsViewModel listening on Activity & Logs can flip its
        // unified pane into Live mode (otherwise the restore output
        // would be invisible there because the dropdowns are pinned
        // to past backup runs). The user reported: "Restore logs
        // should show up in Activity & Logs."
        // Pass the backup name so the Logs view can switch its
        // dropdown to that backup before flipping into Live mode —
        // see BackupVerifier.VerifyAsync for the symmetrical signal.
        if (value == Step.Progress)
            AppNavigator.SignalLiveActivity(SelectedBackup?.Name);
    }

}

/// <summary>
/// One row in the multi-source revision step: a picked source plus
/// the full list of revisions available for it, with the user's
/// current pick exposed as a two-way property. The wizard's
/// restore loop reads <see cref="SelectedRevision"/> to know which
/// revision number to restore for this source.
/// </summary>
public sealed partial class MultiSourceRevisionRow : ObservableObject
{
    public string SourcePath { get; }
    public string SourceName => Path.GetFileName(SourcePath.TrimEnd('\\', '/')) is { Length: > 0 } name
        ? name : SourcePath;
    public bool LoadFailed { get; }

    /// <summary>All revisions available for this source, newest
    /// first (matches the data layer's ordering). Empty when the
    /// source has no revisions yet — the picker collapses to a
    /// "no revisions yet" label in that case.</summary>
    public IReadOnlyList<Backspace.Services.RevisionSummary> AvailableRevisions { get; }

    /// <summary>The user's pick for THIS source. Defaults to the
    /// latest revision; the user can change it via the per-row
    /// ComboBox in the wizard. Null only when
    /// <see cref="AvailableRevisions"/> is empty.</summary>
    [ObservableProperty]
    private Backspace.Services.RevisionSummary? _selectedRevision;

    /// <summary>True iff the row has at least one revision to
    /// pick — drives the per-row picker visibility (single dot for
    /// the no-revisions case).</summary>
    public bool HasRevisions => AvailableRevisions.Count > 0;

    /// <summary>True iff the row has MORE THAN one revision — drives
    /// the per-row ComboBox visibility (one-revision rows render a
    /// static label since there's no choice to make).</summary>
    public bool HasMultipleRevisions => AvailableRevisions.Count > 1;

    /// <summary>"#7 · 2026-04-30 14:21" / "no revisions yet" — the
    /// short label shown next to the source path. Updates when
    /// <see cref="SelectedRevision"/> changes.</summary>
    public string VerdictLabel =>
        LoadFailed ? Tr.Get("Code_Restore_CouldntReadSnapshots") : SelectedRevision is { } r
            ? $"#{r.Number} · {r.CreatedUtc.ToLocalTime():yyyy-MM-dd HH:mm}"
            : Tr.Get("Code_Restore_NoRevisionsYet");

    partial void OnSelectedRevisionChanged(Backspace.Services.RevisionSummary? value)
    {
        OnPropertyChanged(nameof(VerdictLabel));
        OnPropertyChanged(nameof(CanBringBack));
        OnPropertyChanged(nameof(BringBackLabel));
        if (!CanBringBack) BringBackMissing = false;
        _ = ReadNotReadItemsAsync(value);
    }

    /// <summary>The list of what the revision lacks, when it keeps it in a
    /// file of its own (U421): read when the revision is picked.</summary>
    private async System.Threading.Tasks.Task ReadNotReadItemsAsync(Backspace.Services.RevisionSummary? revision)
    {
        if (revision is not { NotRead: > 0, NotReadSource: { Items: null } } picked) return;
        try { await picked.NotReadItemsAsync(System.Threading.CancellationToken.None); }
        catch (OperationCanceledException) { return; }
        if (SelectedRevision != revision) return;
        Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            OnPropertyChanged(nameof(CanBringBack));
            OnPropertyChanged(nameof(BringBackLabel));
            if (!CanBringBack) BringBackMissing = false;
        });
    }

    /// <summary>How many items the revision lacks: its list once read, and
    /// until then the count its record keeps, so the offer shows at once
    /// (U421); the list itself is read before the restore uses it.</summary>
    private static int NotReadCount(Backspace.Services.RevisionSummary r) =>
        r.NotReadItems.Count > 0 ? r.NotReadItems.Count : r.NotReadSource is { Items: null } ? r.NotRead : 0;

    /// <summary>The picked revision names what its backup couldn't read and
    /// has earlier revisions to look in (U403, owner 16 December 2026: "what
    /// is the flow if user does want to choose to restore missing files from
    /// earlier revisions? It should be made simple").</summary>
    public bool CanBringBack => SelectedRevision is { } r && NotReadCount(r) > 0
        && AvailableRevisions.Any(x => x.Number < r.Number);
    /// <summary>Ticked: what the revision lacks is restored too, each from
    /// the newest earlier revision that has it. Never by default.</summary>
    [ObservableProperty] private bool _bringBackMissing;
    public string BringBackLabel => SelectedRevision is { } r && NotReadCount(r) is > 0 and var count
        ? Tr.Plural("Code_Restore_SourceBringBack", count) : "";

    public MultiSourceRevisionRow(string sourcePath,
        IReadOnlyList<Backspace.Services.RevisionSummary> availableRevisions, bool loadFailed = false)
    {
        SourcePath = sourcePath;
        LoadFailed = loadFailed;
        AvailableRevisions = availableRevisions;
        _selectedRevision = availableRevisions.Count > 0 ? availableRevisions[0] : null;
    }

    /// <summary>A successful listing that returned no snapshots.</summary>
    public static MultiSourceRevisionRow Empty(string sourcePath)
        => new(sourcePath, Array.Empty<Backspace.Services.RevisionSummary>());

    /// <summary>When an earlier computer's revisions in the list end (U367).</summary>
    public string? KeptNote { get; init; }
    public bool HasKeptNote => KeptNote is not null;

    public static MultiSourceRevisionRow Failed(string sourcePath)
        => new(sourcePath, Array.Empty<Backspace.Services.RevisionSummary>(), loadFailed: true);
}

/// <summary>
/// Multi-select row for the PickSource step. Each backup source
/// becomes one row with its own IsSelected flag; the wizard uses
/// the set of checked rows to drive single- or multi-source restore
/// flows. Notifies the parent VM on toggle so the Next button's
/// enable state and the multi-source banner can recompute.
/// </summary>
public sealed partial class SourcePickRow : ObservableObject
{
    private readonly RestoreViewModel _parent;
    public string Path { get; }

    [ObservableProperty] private bool _isSelected;

    /// <summary>Said under the folder: an earlier computer's folder (U367).</summary>
    public string? Note { get; init; }
    public bool HasNote => !string.IsNullOrEmpty(Note);

    public SourcePickRow(string path, RestoreViewModel parent, bool isSelected = true)
    {
        Path = path;
        _parent = parent;
        _isSelected = isSelected;
    }

    partial void OnIsSelectedChanged(bool value) => _parent.OnSourcePickRowToggled();
}

/// <summary>
/// Wraps a <see cref="Destination"/> for the Restore wizard's
/// PickDestination radio-group picker. Mirrors <see cref="SourcePickRow"/>:
/// a row VM lets each RadioButton bind its IsChecked directly to
/// the row's own <see cref="IsSelected"/> ObservableProperty, which
/// reliably notifies on change. The earlier
/// <c>$parent[ItemsControl].DataContext.SelectedDestination</c> +
/// RefEq pattern silently failed to update the radio dot when
/// SelectedDestination changed — see
/// <c>InteractionDestinationClickTests</c> for the regression
/// guard.
/// </summary>
public sealed partial class DestinationPickRow : ObservableObject
{
    public Destination Destination { get; }
    [ObservableProperty] private bool _isSelected;

    public DestinationPickRow(Destination destination, bool isSelected = false)
    {
        Destination = destination;
        _isSelected = isSelected;
    }
}
