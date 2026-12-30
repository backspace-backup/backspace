using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Backspace.Models;
using Backspace.Services;
using Backspace.Views;
using Backspace.Localization;

namespace Backspace.ViewModels;

/// <summary>
/// Backups view-model — also the post-merge home of what used to be the
/// separate Dashboard tab. The two views were redundant (same content,
/// different layouts), so the user-facing model is now: one tab,
/// "Backups", showing every configured backup as a standardised card
/// (see <see cref="BackupCardViewModel"/>) with status, sources,
/// destinations, last/next run, verify state, action buttons, and a
/// live progress bar while running.
///
/// Health-banner aggregation that previously lived in DashboardViewModel
/// has moved here so the at-a-glance "everything's fine / a backup
/// failed" cue stays one click off the sidebar root.
/// </summary>
public sealed partial class BackupsViewModel : ViewModelBase, IDisposable
{
    private static Serilog.ILogger _log => AppLogger.For<BackupsViewModel>();

    public ObservableCollection<BackupCardViewModel> Cards { get; } = new();
    internal Func<Avalonia.Controls.Window?>? TestRestoreOwner { get; set; }
    [ObservableProperty] private bool _isEmpty;

    // ---- cards or list (U445) ----

    /// <summary>The same backups as <see cref="Cards"/>, one row each.</summary>
    public BackupListViewModel List { get; }

    private bool _isList;
    /// <summary>The list shows instead of the cards; remembered for the next start.</summary>
    public bool IsList
    {
        get => _isList;
        set
        {
            if (_isList == value) return;
            _isList = value;
            List.Active = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(IsCards));
            _ = RememberLayoutAsync(value ? BackupsLayout.List : BackupsLayout.Cards);
        }
    }
    public bool IsCards { get => !IsList; set => IsList = !value; }

    private static async Task RememberLayoutAsync(BackupsLayout layout)
    {
        try { await ServiceLocator.Config.UpdateAsync(cfg => cfg.Preferences.BackupsLayout = layout); }
        catch (Exception ex) { _log.Warning(ex, "Could not save how Backups shows them"); }
    }
    /// <summary>The saved-passwords banner (U153).</summary>
    public VaultBannerViewModel Vault { get; } = new();

    /// <summary>Another computer backs up from these settings (U306): this
    /// one only restores, and says so at the top of Backups.</summary>
    [ObservableProperty] private bool _isRestoreOnly;
    [ObservableProperty] private string _restoreOnlyDetail = "";

    private void RefreshComputer()
    {
        var other = ComputerClaim.OtherComputer();
        IsRestoreOnly = other is not null;
        RestoreOnlyDetail = other is null ? "" : Tr.Format("Code_Backups_BacksUpFromTheseSettings", other);
    }

    private void OnComputerChanged() => Avalonia.Threading.Dispatcher.UIThread.Post(() => { RefreshComputer(); Refresh(); });

    /// <summary>The banner's "Make this my computer".</summary>
    [RelayCommand]
    private async Task MakeThisMyComputer()
    {
        if (Owner() is not { } owner) return;
        if (await Views.OtherComputerFlow.AskAsync(owner, atStart: false) == Views.OtherComputerFlow.Outcome.TookOverWithChangedFolders)
            await ApproveChangesInFlowAsync();
        RefreshComputer();
        Refresh();
    }

    /// <summary>"Get my backups back" (U355): settings brought back from the
    /// copy kept with the backups, then the choice between getting files back
    /// only and backing up from here.</summary>
    [RelayCommand]
    private async Task GetMyBackupsBack()
    {
        if (Owner() is not { } owner) return;
        if (!await new Views.RecoverSettingsWindow(ServiceLocator.Config.Current).AskAsync(owner)) return;
        RefreshComputer();
        Refresh();
        if (await Views.OtherComputerFlow.AskAsync(owner, atStart: false) == Views.OtherComputerFlow.Outcome.TookOverWithChangedFolders)
            await ApproveChangesInFlowAsync();
        RefreshComputer();
        Refresh();
    }

    /// <summary>While this computer only restores, backups don't run or
    /// change from here; says why, once per attempt.</summary>
    private async Task<bool> RefusedOnThisComputerAsync()
    {
        if (ComputerClaim.OtherComputer() is not { } other) return false;
        if ((TestRestoreOwner?.Invoke() ?? Owner()) is { } owner)
            await DestructiveConfirmWindow.ShowInfoAsync(owner, Tr.Get("Code_Backups_ThisComputerOnlyRestores"),
                Tr.Format("Code_Backups_BacksUpFromTheseSettings2", other));
        return true;
    }

    /// <summary>"1 Backup" / "2 Backups" — proper singular/plural,
    /// rendered as a section-title rather than the previous dim
    /// throwaway. Recomputed on every Refresh.</summary>
    public string BackupsCountLabel =>
        Tr.Plural("Code_Backups_Backups", Cards.Count);

    /// <summary>
    /// Singular / plural word ("Backup" / "Backups") to pair with
    /// <see cref="Cards"/>.Count in the toolbar's count display. The
    /// count display now shows the figure in large accent type with
    /// the word as a small caps label next to it, so the figure and
    /// word need to bind separately rather than as one
    /// <see cref="BackupsCountLabel"/> string.
    /// </summary>
    public string BackupsCountWord => Tr.Plural("Code_Backups_CountWord", Cards.Count);

    // ---- health summary banner (was on Dashboard) ----
    [ObservableProperty] private bool _hasHealthBanner;
    /// <summary>Drives the sidebar warning badge: an enabled backup asks for
    /// VSS but Backspace has no administrator access, or access needs one
    /// more approval. Its flyout explains and offers the fix (U027).</summary>
    [ObservableProperty] private bool _needsAdministratorAccess;
    private BackgroundBackupViewModel? _administratorAccess;
    private BackgroundBackupViewModel AdministratorAccess => _administratorAccess ??= new BackgroundBackupViewModel();
    /// <summary>Headline summarises status COUNTS (e.g. "1 backup
    /// needs attention", "Everything looks good") — never names a
    /// specific backup. The user-facing rule: backup names appear
    /// EXACTLY ONCE in the banner, and only as clickable
    /// jump-to-backup pills below the headline.</summary>
    [ObservableProperty] private string _healthHeadline = "";
    /// <summary>Sub-line: last-activity timestamp + ok-count when
    /// there is one (e.g. "Last activity 1h ago · 1 ok"). Calm, dim,
    /// typographic — not a clickable affordance.</summary>
    [ObservableProperty] private string _healthDetail = "";
    [ObservableProperty] private string _healthClass = "ok"; // ok | warn | fail | idle

    /// <summary>Backups whose last run is in a noteworthy state (failed,
    /// warning, skipped). Surfaced as click-to-jump chips inside the
    /// health banner so a user with many backups can find the one that
    /// needs attention without scanning the list. Empty when every
    /// backup is healthy or the banner is in the "everything's fine"
    /// state.</summary>
    public ObservableCollection<HealthBackupReference> AffectedBackups { get; } = new();

    /// <summary>One entry per noteworthy backup in the health banner.
    /// Carries the id so a click can locate the matching card +
    /// scroll-into-view, and the StatusClass so the chip's leading
    /// glyph matches the card's leading glyph (visual continuity —
    /// "the warning chip in the banner is the same glyph as the
    /// warning icon on the card it points at").</summary>
    public sealed record HealthBackupReference
    {
        public string Id { get; }
        public string Name { get; }
        public string StatusClass { get; }
        // Carried by each pill so its button needs no ancestor lookup. A
        // failed $parent binding leaves Avalonia's button disabled.
        public IRelayCommand<string> Jump { get; }
        /// <summary>Why this backup is in the banner (U199), on hover.</summary>
        public string Reason { get; }
        public string Tooltip { get; }
        public HealthBackupReference(string id, string name, string statusClass, IRelayCommand<string> jump, string reason = "")
        { Id = id; Name = name; StatusClass = statusClass; Jump = jump; Reason = reason; Tooltip = reason.Length > 0 ? Tr.Format("Code_Backups_ClickToJumpToThis", reason) : Tr.Get("Code_Backups_ClickToJumpToThis2"); }
    }

    /// <summary>Coalesces a flurry of Config.Changed firings (e.g. add a
    /// backup → apply schedule fires Config.Changed twice within ~5ms)
    /// into a single Refresh on the UI thread. Without this, the
    /// second-and-later events do redundant work and can clobber a
    /// scroll position the user just set.</summary>
    private readonly UiThreadDebouncer _refreshDebouncer;
    private readonly Avalonia.Threading.DispatcherTimer _checkAgeTimer = new() { Interval = TimeSpan.FromMinutes(1) };
    private readonly Avalonia.Threading.DispatcherTimer _serviceHistoryTimer = new() { Interval = TimeSpan.FromSeconds(3) };

    private readonly LogStore _logs;
    public BackupsViewModel() : this(ServiceLocator.Logs) { }
    internal BackupsViewModel(BackgroundBackupViewModel administratorAccess) : this(ServiceLocator.Logs, administratorAccess) { }
    internal BackupsViewModel(LogStore logs, BackgroundBackupViewModel? administratorAccess = null)
    {
        _logs = logs;
        _administratorAccess = administratorAccess;
        // Allowing or removing access in Settings updates the badge too.
        AdministratorAccess.PropertyChanged += OnAdministratorAccessChanged;
        _refreshDebouncer = new UiThreadDebouncer(Refresh);
        List = new BackupListViewModel(Cards, RunSeveralAsync);
        _isList = ServiceLocator.Config.Current.Preferences.BackupsLayout == BackupsLayout.List;
        List.Active = _isList;
        _applyDebouncer = new UiThreadDebouncer(() => _ = ApproveChangesInFlowAsync(), 1500);
        _applyRetry.Tick += OnApplyRetry;
        // Changes saved while Backspace was closed, or not yet applied, go through on start.
        if (OperatingSystem.IsWindows()) _applyDebouncer.Schedule();
        Refresh();
        RefreshComputer();
        ComputerClaim.Changed += OnComputerChanged;
        ServiceLocator.Config.Changed += OnConfigChanged;
        ServiceLocator.Orchestrator.RunStarted += OnRunStarted;
        ServiceLocator.Orchestrator.RunEnded += OnRunEnded;
        ServiceLocator.Orchestrator.RunQueuedReasonChanged += OnRunQueuedReasonChanged;
        ServiceLocator.Maintenance.MaintenanceStateChanged += OnMaintenanceStateChanged;
        ServiceLocator.ActiveRestores.Changed += OnTestRestoresChanged;
        _logs.RunAppended += OnCheckHistoryChanged;
        _logs.HistoryRefreshed += OnHistoryRefreshed;
        _checkAgeTimer.Tick += OnCheckAgeTick;
        _checkAgeTimer.Start();
        _serviceHistoryTimer.Tick += OnServiceHistoryTick;
        _serviceHistoryTimer.Start();
        _ = RefreshAdministratorAccessAsync();
        DesktopRunMarker.Released += OnCutShortRunsReleased;
        // Runs queued before Backspace last closed (U226).
        // Backups you started, cut short by a restart, join them (U316).
        Avalonia.Threading.Dispatcher.UIThread.Post(() => { QueueCutShortRuns(); _ = ResumeQueuedRunsAsync(); }, Avalonia.Threading.DispatcherPriority.Background);
    }

    /// <summary>A run you started waits for its conditions here (U226): the
    /// pages are kept while it does, although no window shows them. Let go
    /// of, their Stop button no longer reached it (review, 30 December 2026,
    /// U463). A run the background service does for you counts from its start:
    /// unplugged later, it waits here too, and pages made meanwhile took it up
    /// a second time.</summary>
    internal bool RunsWaitHere => !_conditionWaits.IsEmpty || Volatile.Read(ref _runsFollowed) > 0;
    private int _runsFollowed;

    /// <summary>Whether a run you started waits, or was cut short, from before
    /// Backspace last closed. A start in the tray looks: only the pages take
    /// it up again, and they came with the window (U463).</summary>
    internal static bool RunsWaitToResume()
    {
        QueueCutShortRuns();
        return QueuedManualRuns.Load().Count > 0;
    }

    /// <summary>True when one approval (Windows' prompt, or the password
    /// prompt on macOS and Linux) would fix something: access is off, or
    /// setup, removal or the latest changes are unfinished.</summary>
    private async Task<bool> AdministratorAccessActionableAsync()
    {
        try { await AdministratorAccess.RefreshAsync(); }
        catch (Exception ex) { _log.Debug(ex, "Administrator access status unavailable"); return false; }
        return AdministratorAccess.HasAction && AdministratorAccess.StatusClass == "warn";
    }

    /// <summary>With administrator access on, the Windows service runs
    /// the settings it was last given (the macOS and Linux one reads them as
    /// they are saved, U332). Apply saved changes to it right away,
    /// without a Windows prompt (U043, 31 October 2026): in the flow that
    /// made the change and after any other saved change. A run in progress
    /// delays it; Backspace tries again a minute later. Never turns access on.</summary>
    internal async Task ApproveChangesInFlowAsync()
    {
        if (!OperatingSystem.IsWindows()) return;
        try
        {
            await AdministratorAccess.ApplyPendingChangesAsync();
            await AdministratorAccess.RefreshAsync();
            if (AdministratorAccess.ChangesPending && AdministratorAccess.LastQuietResult == QuietApplyResult.Busy)
                OnUiThread(() => _applyRetry.Start());
            else OnUiThread(() => _applyRetry.Stop());
        }
        catch (Exception ex) { _log.Warning(ex, "Could not apply the latest changes"); }
        await RefreshAdministratorAccessAsync();
    }

    private async Task RefreshAdministratorAccessAsync()
    {
        // The settings may be saved from a worker thread: the access card's
        // properties are bound, so they are only ever set on the UI thread
        // (review, 30 November 2026).
        if (!Avalonia.Threading.Dispatcher.UIThread.CheckAccess())
        {
            await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(RefreshAdministratorAccessAsync);
            return;
        }
        if (!await AdministratorAccessActionableAsync()) { OnUiThread(() => NeedsAdministratorAccess = false); return; }
        OnUiThread(UpdateNeedsAdministratorAccess);
    }

    private void UpdateNeedsAdministratorAccess()
    {
        // Any backup with VSS, automatic or not: Run now goes through the service too (U171).
        var wanted = ServiceLocator.Config.Current.Backups.Any(b => b.UseVss);
        NeedsAdministratorAccess = !AdministratorAccess.IsBusy
            && AdministratorAccess.HasAction && AdministratorAccess.StatusClass == "warn"
            && (wanted || !AdministratorAccess.CanOffer || AdministratorAccess.Lost);
    }

    private void OnAdministratorAccessChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(BackgroundBackupViewModel.StatusClass) or nameof(BackgroundBackupViewModel.HasAction)
            or nameof(BackgroundBackupViewModel.IsOn) or nameof(BackgroundBackupViewModel.IsBusy))
            OnUiThread(UpdateNeedsAdministratorAccess);
    }

    /// <summary>The sidebar badge's button: its flyout already explains, so
    /// this goes straight to Windows' prompt. Cancelling that prompt is not
    /// an error; a real failure shows its reason.</summary>
    [RelayCommand]
    private async Task AllowAdministratorAccess()
    {
        if (!await AdministratorAccessActionableAsync()) return;
        await AdministratorAccess.ApplyCommand.ExecuteAsync(null);
        if (!string.IsNullOrEmpty(AdministratorAccess.Error) && !AdministratorAccess.LastApplyCancelled && Owner() is { } owner)
            await new Views.DestructiveConfirmWindow(Tr.Get("Code_Backups_AdministratorAccessWasNotTurned"), AdministratorAccess.Error, "").ShowDialog(owner);
        await RefreshAdministratorAccessAsync();
    }

    private void OnServiceHistoryTick(object? sender, EventArgs e)
    {
        // Off the window's thread: listing and reading the history files
        // waited on Windows' shadow copies and froze the window (U296).
        var ids = Cards.Select(c => c.Id).ToArray();
        _ = Task.Run(() => _logs.CheckForChanges(ids));
    }

    private void OnCheckAgeTick(object? sender, EventArgs e)
    {
        LocalZone.Current(); // times shown follow the computer to another time zone (U463)
        foreach (var card in Cards) { card.RefreshCheckAge(); card.RefreshTimes(); }
    }
    private void OnCardCheckStateChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(BackupCardViewModel.VerifyClass) or nameof(BackupCardViewModel.DisplayedRunStatus)
            or nameof(BackupCardViewModel.DisplayedRunEndUtc) or nameof(BackupCardViewModel.MissedSchedule)
            or nameof(BackupCardViewModel.ChecksPending) or nameof(BackupCardViewModel.HistoryUnread)) RecomputeHealth(ServiceLocator.Config.Current);
    }
    private void OnCheckHistoryChanged(RunRecord record) => OnUiThread(() =>
    {
        var card = Cards.FirstOrDefault(c => c.Id == record.BackupId);
        if (card is not null) card.ApplyVerifyState(card.Snapshot, record);
    });

    private void OnHistoryRefreshed(string backupId) => OnUiThread(() =>
    {
        var card = Cards.FirstOrDefault(c => c.Id == backupId);
        if (card is null) return;
        card.ApplyVerifyState(card.Snapshot);
        card.OnBackgroundHistoryRefreshed();
    });

    private void OnConfigChanged(object? sender, EventArgs e)
    {
        _refreshDebouncer.Schedule();
        _ = RefreshAdministratorAccessAsync();
        // Any saved change (a pause, a setting) reaches the service too.
        if (OperatingSystem.IsWindows()) _applyDebouncer.Schedule();
    }

    private readonly UiThreadDebouncer _applyDebouncer;
    private readonly Avalonia.Threading.DispatcherTimer _applyRetry = new() { Interval = TimeSpan.FromMinutes(1) };
    private void OnApplyRetry(object? sender, EventArgs e) { _applyRetry.Stop(); _ = ApproveChangesInFlowAsync(); }
    private void OnTestRestoresChanged() => OnUiThread(() =>
    {
        foreach (var card in Cards)
            card.IsVerifying = ServiceLocator.ActiveRestores.RunningTestFor(card.Id) is not null;
    });

    private bool _disposed;

    public void Dispose()
    {
        _disposed = true;
        Vault.Dispose();
        ComputerClaim.Changed -= OnComputerChanged;
        DesktopRunMarker.Released -= OnCutShortRunsReleased;
        AdministratorAccess.PropertyChanged -= OnAdministratorAccessChanged;
        ServiceLocator.Config.Changed -= OnConfigChanged;
        ServiceLocator.Orchestrator.RunStarted -= OnRunStarted;
        ServiceLocator.Orchestrator.RunEnded -= OnRunEnded;
        ServiceLocator.Orchestrator.RunQueuedReasonChanged -= OnRunQueuedReasonChanged;
        ServiceLocator.Maintenance.MaintenanceStateChanged -= OnMaintenanceStateChanged;
        ServiceLocator.ActiveRestores.Changed -= OnTestRestoresChanged;
        _logs.RunAppended -= OnCheckHistoryChanged;
        _logs.HistoryRefreshed -= OnHistoryRefreshed;
        _checkAgeTimer.Stop();
        _checkAgeTimer.Tick -= OnCheckAgeTick;
        _serviceHistoryTimer.Stop();
        _serviceHistoryTimer.Tick -= OnServiceHistoryTick;
        _refreshDebouncer.Dispose();
        _applyDebouncer.Dispose();
        _applyRetry.Stop();
        _applyRetry.Tick -= OnApplyRetry;
        List.Dispose();
        foreach (var c in Cards) { c.PropertyChanged -= OnCardCheckStateChanged; c.Dispose(); }
        Cards.Clear();
    }

    private void OnRunStarted(string backupId) =>
        OnUiThread(() =>
        {
            Cards.FirstOrDefault(c => c.Id == backupId)?.SetRunning();
            // A run starting may make peer cards' Run buttons need to
            // disable (shared-destination conflict). Recompute reasons
            // for every card so the user sees a tooltip-bearing disable
            // instead of the previous silent cross-card lockout.
            RecomputeRunConflicts();
        });

    /// <summary>
    /// On a run ending we mutate just the matching card and re-aggregate
    /// the health banner — full Refresh() would dispose+recreate every
    /// other card on the page, losing scroll position and resetting
    /// per-card subscriptions for backups that didn't even run. Health-
    /// banner aggregation uses each card's displayed result, including newer
    /// service history that is deliberately not written into desktop settings.
    /// </summary>
    private void OnRunEnded(string backupId, RunRecord record) =>
        OnUiThread(() =>
        {
            var card = Cards.FirstOrDefault(c => c.Id == backupId);
            if (card is not null)
            {
                // Pull a fresh Backup snapshot from config so the card's
                // header (LastRunLabel, NextRunLabel, etc.) is rebuilt
                // from the post-run state, then layer the run-specific
                // status from the RunRecord on top.
                var fresh = ServiceLocator.Config.Current.Backups
                    .FirstOrDefault(b => b.Id == backupId);
                if (fresh is not null) card.Apply(fresh);
                card.Apply(record);
                LookAtSetupAgain(card);
            }
            RecomputeHealth(ServiceLocator.Config.Current);
            // A run ending may unblock peer cards whose Run buttons
            // were disabled by a destination collision. Re-derive
            // every card's RunBlockedReason from the now-shrunk set
            // of in-flight backups.
            RecomputeRunConflicts();
        });

    /// <summary>
    /// Routes the orchestrator's "this backup is queued waiting for
    /// destination X" signal to the matching card so its inline label
    /// flips to "Queued — …". Called with an empty reason once the
    /// gate is acquired so the label flips back to "Running…".
    /// </summary>
    private void OnRunQueuedReasonChanged(string backupId, string reason) =>
        OnUiThread(() => Cards.FirstOrDefault(c => c.Id == backupId)?.SetQueuedReason(reason));

    /// <summary>
    /// Mirror the global maintenance state into every card's
    /// RunBlockedReason so the Run Now / Test restore buttons grey
    /// out while an Erase / Wipe / Prune is in flight. The user
    /// reported: "ensure that NO backup or restore at all can run …
    /// while one of these sensitive operations is in progress."
    /// On release, RecomputeRunConflicts re-derives the per-card
    /// reasons from the current set of in-flight runs (which is
    /// empty by definition just after maintenance released — the
    /// coordinator cancelled them on entry).
    /// </summary>
    private void OnMaintenanceStateChanged(bool active, string reason) =>
        OnUiThread(() =>
        {
            if (active)
            {
                var msg = string.IsNullOrEmpty(reason)
                    ? Tr.Get("Code_Backups_AStorageMaintenanceTaskIs")
                    : Tr.Format("Code_Backups_AStorageMaintenanceTaskIs2", reason);
                foreach (var c in Cards) c.RunBlockedReason = msg;
            }
            else
            {
                RecomputeRunConflicts();
            }
        });

    /// <summary>
    /// Diff-based refresh: keeps existing card instances for backups
    /// still present in the config, removes cards for backups deleted,
    /// inserts cards for new backups, and reorders to match
    /// <see cref="BackupOrder"/> (alphabetical until the person moves one). The previous implementation tore down ALL
    /// cards on every config change — losing scroll position, resetting
    /// per-card subscriptions, and producing a visible flicker on a list
    /// of N backups when only one had changed.
    ///
    /// Card identity is by Backup.Id (not name) so a rename keeps the
    /// same instance (and its progress/run subscriptions) rather than
    /// disposing+recreating.
    /// </summary>
    public void Refresh()
    {
        _ = EarlierComputers.RemindAsync();
        var cfg = ServiceLocator.Config.Current;
        var desired = BackupOrder.Of(cfg);
        var existing = Cards.ToDictionary(c => c.Id);

        // Step 1: remove cards whose backup is no longer in config.
        // Walk in reverse so RemoveAt indices stay valid.
        var keep = new HashSet<string>(desired.Select(b => b.Id));
        for (int i = Cards.Count - 1; i >= 0; i--)
        {
            if (!keep.Contains(Cards[i].Id))
            {
                Cards[i].PropertyChanged -= OnCardCheckStateChanged;
                Cards[i].Dispose();
                Cards.RemoveAt(i);
            }
        }

        // Step 2: insert / update / move to match the desired order.
        for (int i = 0; i < desired.Count; i++)
        {
            var b = desired[i];
            if (existing.TryGetValue(b.Id, out var card))
            {
                // Update in place — preserves the card's event
                // subscriptions and its visual state (e.g. expanded
                // progress bars).
                card.Apply(b);
                LookAtSetupAgain(card);
                var currentIndex = Cards.IndexOf(card);
                if (currentIndex != i) Cards.Move(currentIndex, i);
            }
            else
            {
                var fresh = new BackupCardViewModel(b, showActions: true, showProgress: true, logs: _logs);
                fresh.PropertyChanged += OnCardCheckStateChanged;
                // A destination on the card opens the backup's own
                // destinations step, where an existing destination is picked
                // or edited (U147), not a form for one destination.
                fresh.EditDestinationRequested = _ => EditBackupAsync(fresh, atDestinations: true);
                fresh.ChooseMountRevisions = () => ChooseMountRevisionsAsync(fresh);
                Cards.Insert(i, fresh);
            }
        }

        IsEmpty = Cards.Count == 0;
        OnPropertyChanged(nameof(BackupsCountLabel));
        OnPropertyChanged(nameof(BackupsCountWord));
        RecomputeHealth(cfg);
        RecomputeRunConflicts();
        OnTestRestoresChanged();
        List.Update();
    }

    /// <summary>
    /// Clears every card's <see cref="BackupCardViewModel.RunBlockedReason"/>
    /// for shared-destination conflicts. Earlier this method gated
    /// the Run button when another backup was using the same storage,
    /// but the orchestrator now serialises shared-destination runs at
    /// the per-(DestId, Storage) named-semaphore layer, so a
    /// concurrent click is safe — it just queues. The user
    /// explicitly asked for this: "If a backup is running, it should
    /// be possible to Run now another one (right now it can be
    /// disabled if a common storage is used), simply queue it."
    ///
    /// Once the orchestrator picks up the queued run, it fires
    /// RunQueuedReasonChanged with a "waiting for «X»" message that
    /// flips the card's inline label to "Queued — …" — the user gets
    /// the queueing context EX POST instead of having the button
    /// pre-disabled. The maintenance gate (Erase / Wipe / Prune)
    /// still sets RunBlockedReason via OnMaintenanceStateChanged
    /// because those operations genuinely can't overlap with backups.
    /// </summary>
    private void RecomputeRunConflicts()
    {
        // Maintenance state, if active, has already stamped its own
        // RunBlockedReason via OnMaintenanceStateChanged — don't
        // clobber it here. Otherwise: a recompute happens on every
        // RunStarted / RunEnded, and we don't want to clear a
        // maintenance gate just because a backup happened to start
        // or end.
        if (ServiceLocator.Maintenance.IsActive) return;

        foreach (var c in Cards)
        {
            // Idle and no-maintenance: nothing blocks the Run button.
            // Shared-destination contention is now handled at the
            // orchestrator level (queueing), not the UI level.
            c.RunBlockedReason = "";
        }
    }

    private void RecomputeHealth(Models.AppConfig cfg)
    {
        // Shared with the tray menu (U258), so both say the same.
        var health = BackupHealthSummary.Compute(cfg.Backups, b => Health(b), DateTime.UtcNow);
        var affected = health.Affected.Select(a => new HealthBackupReference(a.Backup.Id, a.Backup.Name, a.Tone, JumpToBackupCommand, a.Reason)).ToArray();
        // Left as they are when nothing changed: each card calls this several
        // times per refresh, and rebuilding ten buttons 31 times held the
        // window for 0.65 s (review, 29 December 2026, U463).
        if (!affected.SequenceEqual(AffectedBackups))
        {
            AffectedBackups.Clear();
            foreach (var a in affected) AffectedBackups.Add(a);
        }
        HealthClass = health.Class;
        HealthHeadline = health.Headline;
        HealthDetail = health.Detail;
        HasHealthBanner = !string.IsNullOrEmpty(HealthHeadline);
    }

    private CardHealth Health(Backup b) => Cards.FirstOrDefault(c => c.Id == b.Id) is { } card
        ? card.Health
        : new(null, b.LastRunStatus, b.LastRunEndUtc, false, NoDestination: b.Targets.Count == 0);

    /// <summary>Raised by a click on an AffectedBackups chip — the view
    /// listens and scrolls the matching BackupCard into view. Routed
    /// through an event (not a command) so the view can do scrolling /
    /// flash-highlight which is purely a UI concern.</summary>
    public event Action<string>? JumpToBackupRequested;

    [RelayCommand]
    private void JumpToBackup(string backupId)
    {
        if (string.IsNullOrEmpty(backupId)) return;
        JumpToBackupRequested?.Invoke(backupId);
    }

    // HumanAgo promoted to HumanFormat.Ago — see BackupCardViewModel.

    [RelayCommand]
    private async Task AddNew()
    {
        if (await RefusedOnThisComputerAsync()) return;
        var owner = Owner();
        if (owner is null) return;

        // Unified creation flow: opens BackupCreationWindow (Easy mode by
        // default) for new users; the user can flip to Advanced from the
        // window's top-right toggle and we'll preserve the partial state
        // across modes. For first-backup empty-state, the title/copy
        // adjusts via the CreationContext.IsFirstBackup flag.
        var dlg = new BackupCreationWindow(isFirstBackup: Cards.Count == 0);
        var result = await dlg.ShowDialog<Backup?>(owner);
        if (result is not null)
        {
            // Upsert: the Easy-mode wizard persists itself before
            // returning (so the orchestrator's RunBackupAsync has a
            // canonical config entry to read). For Advanced mode, this
            // is the first time the backup hits config. FindIndex+
            // replace handles both with one path.
            await ServiceLocator.Config.SaveBackupEditAsync(result);
            // With access already on, approve before registering the
            // schedule, so it isn't reported as waiting for approval (U043).
            await ApproveChangesInFlowAsync();
            ApplyScheduleIfPossible(result);
            // Shown in the list whatever its filters were (U445).
            if (IsList) Avalonia.Threading.Dispatcher.UIThread.Post(() => JumpToBackupRequested?.Invoke(result.Id), Avalonia.Threading.DispatcherPriority.Background);
            _log.Information("Backup created: name={Name} sources={SourceCount} targets={TargetCount} enabled={Enabled} runAfterSave={RunAfterSave}",
                result.Name, result.SourcePaths.Count, result.Targets.Count, result.Enabled, dlg.RunAfterSave);
            // The person chose about administrator access while creating the
            // backup; turn it on now that the backup is saved, before the
            // first run, so that run can include files in use.
            var accessError = dlg.AdministratorAccessError;
            if (dlg.AdministratorAccessToApply is { } access) accessError ??= await access.ApplyIfChosenAsync(result.UseVss);
            if (accessError is not null)
                await new DestructiveConfirmWindow(Tr.Get("Code_Backups_AdministratorAccessWasNotTurned"),
                    Tr.Format("Code_Backups_YourBackupWasSavedFiles", accessError), "").ShowDialog(owner);
            await RefreshAdministratorAccessAsync();
            if (dlg.RunAfterSave) FireBackgroundRun(result);
        }
        else
        {
            _log.Debug("Backup creation cancelled");
        }
    }

    [RelayCommand]
    private Task Edit(BackupCardViewModel card) => EditBackupAsync(card, atDestinations: false);

    /// <summary>More > Move up / Move down (U304): the order of Backups,
    /// which is also the order backups waiting for the same destination start
    /// in (U303).</summary>
    [RelayCommand]
    private Task MoveUp(BackupCardViewModel card) => MoveAsync(card, -1);

    [RelayCommand]
    private Task MoveDown(BackupCardViewModel card) => MoveAsync(card, +1);

    /// <summary>Whether the card can move one place up (-1) or down (+1).</summary>
    internal bool CanMove(BackupCardViewModel card, int delta)
    {
        var i = Cards.IndexOf(card);
        var j = i + Math.Sign(delta);
        return i >= 0 && j >= 0 && j < Cards.Count;
    }

    private async Task MoveAsync(BackupCardViewModel card, int delta)
    {
        if (card is null || await RefusedOnThisComputerAsync()) return;
        var moved = false;
        await ServiceLocator.Config.UpdateAsync(cfg => moved = BackupOrder.Move(cfg, card.Id, delta));
        if (!moved) return;
        _log.Information("Backup moved {Direction}: {Name}", delta < 0 ? "up" : "down", card.Name);
        Refresh();
        await ApproveChangesInFlowAsync();
    }

    /// <summary>The card's "New filter suggestions: Review" (U165): the
    /// editor opens at Filters > Recommended, where each suggestion shows
    /// what it changes in this backup.</summary>
    [RelayCommand]
    private Task ReviewFilterSuggestions(BackupCardViewModel card) => EditBackupAsync(card, atDestinations: false, atFilterSuggestions: true);

    /// <summary>The card's Keep longer (U355): the earlier computer's backups
    /// are kept <see cref="EarlierComputers.KeepMonths"/> more months.</summary>
    [RelayCommand]
    private async Task KeepEarlierComputerLonger(BackupCardViewModel card)
    {
        if (card is null || await RefusedOnThisComputerAsync()) return;
        await ServiceLocator.Config.UpdateAsync(cfg =>
        {
            if (cfg.Backups.FirstOrDefault(b => b.Id == card.Id) is { } backup) EarlierComputers.KeepLonger(backup, DateTime.UtcNow);
        });
        _log.Information("The earlier computer's backups of {Name} are kept longer", card.Name);
        Refresh();
        await ApproveChangesInFlowAsync();
    }

    /// <summary>The card's Stop keeping it (U355, U367), after saying what it does.</summary>
    [RelayCommand]
    private async Task StopKeepingEarlierComputer(BackupCardViewModel card)
    {
        if (card is null || await RefusedOnThisComputerAsync()) return;
        var backup = ServiceLocator.Config.Current.Backups.FirstOrDefault(b => b.Id == card.Id);
        if (backup is null || EarlierComputers.Shown(backup, DateTime.UtcNow) is not { } entry) return;
        if ((TestRestoreOwner?.Invoke() ?? Owner()) is not { } owner) return;
        if (!await (StopKeepingConfirmOverride?.Invoke() ?? DestructiveConfirmWindow.ShowConfirmAsync(owner, Tr.Format("Code_Backups_StopKeepingSLastBackup", entry.Computer),
                EarlierComputers.StopKeepingText(backup, entry, DateTime.UtcNow),
                confirmLabel: Tr.Get("Code_Backups_StopKeepingIt"), cancelLabel: Tr.Get("Code_Backups_KeepIt"))))
            return;
        await ServiceLocator.Config.UpdateAsync(cfg =>
        {
            if (cfg.Backups.FirstOrDefault(b => b.Id == card.Id) is { } b) EarlierComputers.StopKeeping(b, DateTime.UtcNow);
        });
        _log.Information("The earlier computer's backups of {Name} are no longer kept", card.Name);
        Refresh();
        await ApproveChangesInFlowAsync();
    }

    /// <summary>Test seam: the answer to Stop keeping it's question.</summary>
    internal static Func<Task<bool>>? StopKeepingConfirmOverride { get; set; }

    private async Task EditBackupAsync(BackupCardViewModel card, bool atDestinations, bool atFilterSuggestions = false)
    {
        if (card is null || await RefusedOnThisComputerAsync()) return;
        var owner = TestRestoreOwner?.Invoke() ?? Owner();
        if (owner is null) return;
        var b = card.Snapshot;

        // Reuse the same unified creation window for editing — it
        // detects "edit" mode by being constructed with a non-null
        // existing backup and opens in the mode the user last used for
        // that backup (Backup.LastEditMode).
        // The settings are held while the window can change them, so no
        // backup, check or cleanup of this backup starts meanwhile, here, in
        // the background service or from the command line; while one runs,
        // the window shows them read-only (U361, U362). Released once the
        // save below is done: a run that waited then reads the saved settings.
        using var session = new BackupEditSession(b.Id);
        try { session.TryTake(); }
        catch (Exception ex) { _log.Warning(ex, "Could not check whether {Name} runs; its settings open read-only", b.Name); }
        var dlg = new BackupCreationWindow(b)
        {
            StartAtDestinations = atDestinations, StartAtFilterSuggestions = atFilterSuggestions,
            EditSession = session, StopRun = () => CancelRunCommand.ExecuteAsync(card),
        };
        var result = await dlg.ShowDialog<Backup?>(owner);
        if (result is not null && !session.Holds)
        {
            _log.Warning("Edit of {Name} not saved: the settings were not held for editing", b.Name);
            return;
        }
        if (result is not null)
        {
            await ServiceLocator.Config.SaveBackupEditAsync(result);
            await ApproveChangesInFlowAsync();
            ApplyScheduleIfPossible(result);
            _log.Information("Backup edited: name={Name}", result.Name);
            if (dlg.RunAfterSave) FireBackgroundRun(result);
        }
    }

    [RelayCommand]
    private async Task Delete(BackupCardViewModel card)
    {
        if (card is null || await RefusedOnThisComputerAsync()) return;
        var owner = Owner();
        if (owner is null) return;
        var b = card.Snapshot;
        var ok = await RemovalConfirmation(b).ShowDialog<bool>(owner);
        if (!ok) return;

        BackupRemoval.Outcome? outcome = null;
        try
        {
            await ErasingProgressWindow.RunAsync(owner, Tr.Format("Code_Backups_Removing", b.Name),
                async (progress, percent, ct) => outcome = await ServiceLocator.Removals.RemoveAsync(b, progress, percent, ct));
        }
        catch (Exception ex)
        {
            _log.Warning(ex, "Removing {Name} did not finish", b.Name);
            await DestructiveConfirmWindow.ShowInfoAsync(owner, Tr.Get("Code_Backups_TheBackupCouldNotBe"),
                Tr.Format("Code_Backups_AnythingNotYetDeletedIs", Tr.Shown(ex.Message)));
            return;
        }
        _log.Information("Backup removed: {Name} erased={Erased} deferred={Deferred}", b.Name,
            outcome?.Erased.Count ?? 0, outcome?.Deferred.Count ?? 0);
        await ApproveChangesInFlowAsync();
        if (outcome is { Deferred.Count: > 0 })
        {
            var (title, detail) = DeferredRemovalNotice(b.Name, outcome.Deferred);
            await DestructiveConfirmWindow.ShowInfoAsync(owner, title, detail);
        }
    }

    /// <summary>Removing a backup deletes what it stored, so nothing is left
    /// behind that Backspace can no longer show or clean up (U029).</summary>
    internal static DestructiveConfirmWindow RemovalConfirmation(Backup b)
    {
        var places = string.Join(", ", b.Targets
            .Select(t => ServiceLocator.Config.Current.Destinations.FirstOrDefault(d => d.Id == t.DestinationId)?.Name)
            .Where(n => n is not null).Distinct().Select(n => $"«{n}»"));
        return new DestructiveConfirmWindow(
            title: Tr.Format("Code_Backups_Remove", b.Name),
            subtitle:
                Tr.Format("Code_Backups_ItStopsRunningAndEvery", (places.Length > 0 ? Tr.Format("Code_Backups_At", places) : "")),
            confirmString: "OK",
            caseInsensitive: true);
    }

    internal static (string Title, string Detail) DeferredRemovalNotice(string name, IReadOnlyList<string> deferred) =>
        (Tr.Format("Code_Backups_WasRemoved", name),
         Tr.Format("Code_Backups_ItsCopiesAtCouldntBe", string.Join(", ", deferred.Select(n => $"«{n}»"))));

    /// <summary>
    /// Run-now is shared by every card via the parent VM. Async
    /// <see cref="RelayCommandAttribute"/> defaults to
    /// <c>AllowConcurrentExecutions = false</c>, which means while ONE
    /// card's run is awaiting inside this command, the framework
    /// disables the bound button on every OTHER card too — without a
    /// tooltip, without a reason. The user just sees a dead button.
    /// Setting concurrent-allowed restores per-card independence: each
    /// invocation runs its own task, the orchestrator's per-backup
    /// semaphore (<see cref="BackupOrchestrator.RunBackupAsync"/>) still
    /// protects against double-running the SAME backup, and the
    /// destination-conflict guard below surfaces a readable reason
    /// rather than a silent disable when two backups would collide on a
    /// shared destination.
    /// </summary>
    [RelayCommand(AllowConcurrentExecutions = true)]
    private async Task RunNow(BackupCardViewModel card)
    {
        if (card is null || await RefusedOnThisComputerAsync()) return;
        // Already waiting for its conditions: start it now, never queue it twice (U226).
        if (_conditionWaits.ContainsKey(card.Id)) { RunNowAnyway(card); return; }
        // The saved passwords must be open on this computer (U153): a new
        // computer asks for their password here, once.
        if (!await VaultGate.EnsureReadableAsync(Tr.Get("Code_Backups_BackspaceNeedsYourSavedPasswords"))) return;
        if (!await DestinationsReadyAsync(card, [])) return;
        // Its conditions not met: ask (U226).
        if (await ConditionsChoiceAsync(card, checks: null) is not { } decision) return;
        // Said in the log, so a run nobody remembers starting can be traced (U379).
        _log.Information("Backup of {Name} started by hand on the Backups page", card.Name);
        await StartBackupAsync(card, decision);
    }

    /// <summary>Run now for each backup selected in the list (U445). What must
    /// be asked is asked first, one question at a time and once for all of
    /// them; then all start, and those sharing a destination wait their turn.</summary>
    /// <returns>Those started, or waiting for their conditions.</returns>
    internal async Task<IReadOnlyCollection<BackupCardViewModel>> RunSeveralAsync(IReadOnlyList<BackupCardViewModel> cards)
    {
        if (cards.Count == 0) return [];
        if (await RefusedOnThisComputerAsync()) return [];
        if (!await VaultGate.EnsureReadableAsync(Tr.Get("Code_Backups_BackspaceNeedsYourSavedPasswords"))) return [];
        var ready = new List<BackupCardViewModel>();
        var asked = new HashSet<string>(StringComparer.Ordinal);
        foreach (var card in cards)
            if (await DestinationsReadyAsync(card, asked, goOn: true)) ready.Add(card);
        if (ready.Count == 0) return [];
        var config = ServiceLocator.Config.Current;
        var each = ready.Select(c => ManualRunConditions.Assess(config.Backups.FirstOrDefault(b => b.Id == c.Id) ?? c.Snapshot, config.Destinations)).ToList();
        var decision = ManualRunConditions.Decision.None;
        if (each.Any(a => a.Unmet.Count > 0))
        {
            var held = each.Where(a => a.Unmet.Count > 0).ToList();
            var all = new ManualRunConditions.Assessment(held.SelectMany(a => a.Unmet).Distinct().ToList(), held.All(a => a.LocalAlsoRuns),
                held.SelectMany(a => a.NetworkDestinations).Distinct().ToList()) 
            {
                Backups = held.Count, Others = each.Count - held.Count,
                BackupsWaitingFor = held.SelectMany(a => a.Unmet).Distinct().ToDictionary(c => c, c => Named(a => a.Unmet.Contains(c))),
            };
            string Named(Func<ManualRunConditions.Assessment, bool> which) => string.Join(", ", ready.Zip(each).Where(x => which(x.Second)).Select(x => x.First.Name));
            var names = Named(a => a.Unmet.Count > 0);
            if (await ManualRunConditions.AskAsync(names, false, all, TestRestoreOwner?.Invoke() ?? Owner()) is not { } answer) return [];
            decision = answer;
        }
        // One started meanwhile (its schedule's time came) is left alone.
        foreach (var card in ready.Where(c => c.CanRunNow))
        {
            _log.Information("Backup of {Name} started by hand on the Backups page, with others", card.Name);
            _ = StartWhenAllowedAsync(card, decision);
        }
        return ready;

        async Task StartWhenAllowedAsync(BackupCardViewModel card, ManualRunConditions.Decision chosen)
        {
            try { if (await UntilAllowedAsync(card, chosen, checks: null) is { } allowed) await StartBackupAsync(card, allowed); }
            catch (Exception ex) { _log.Error(ex, "Run-now threw for {Name}", card.Snapshot.Name); }
        }
    }

    /// <summary>Whether a backup's destinations can take it now; what is
    /// missing is asked for.</summary>
    /// <param name="asked">Destinations already opened for setup: not again.</param>
    /// <param name="goOn">Goes on once the setup it opened is done.</param>
    private async Task<bool> DestinationsReadyAsync(BackupCardViewModel card, HashSet<string> asked, bool goOn = false)
    {
        // A destination without its sign-in or storage password (one added by
        // a script, for example) opens for setup instead of failing (U082).
        // With the background service set up, it runs this backup: a network
        // share also needs the sign-in the service uses (U171).
        var serviceRuns = DestinationEditorViewModel.BackgroundServiceActive();
        foreach (var target in card.Snapshot.Targets)
        {
            Destination? Now() => ServiceLocator.Config.Current.Destinations.FirstOrDefault(d => d.Id == target.DestinationId);
            string? Missing() => Now() is { } d ? DestinationReadiness.Problem(d, ServiceLocator.Secrets, serviceRuns) : null;
            if (Now() is not { } destination || Missing() is not { } notReady) continue;
            card.NeedsSetup(notReady);
            if (asked.Add(destination.Id)) await EditDestinationByIdAsync(destination.Id, Tr.Format("Code_Backups_ToBackUpToFirst", destination.Name, DestinationReadiness.Steps(destination, ServiceLocator.Secrets, serviceRuns)));
            if (!goOn || Missing() is not null) return false;
            card.IsSetUp();
        }
        return await DriveConfirmation.ConfirmAsync(card.Snapshot, Owner());
    }

    /// <summary>A backup that said "Needs setup" says so until its
    /// destinations are ready, whatever else changed meanwhile (U445).</summary>
    private static void LookAtSetupAgain(BackupCardViewModel card)
    {
        if (!card.WasNotSetUp) return;
        var serviceRuns = DestinationEditorViewModel.BackgroundServiceActive();
        var problem = card.Snapshot.Targets.Select(t => ServiceLocator.Config.Current.Destinations.FirstOrDefault(d => d.Id == t.DestinationId))
            .OfType<Destination>().Select(d => DestinationReadiness.Problem(d, ServiceLocator.Secrets, serviceRuns)).FirstOrDefault(p => p is not null);
        if (problem is null) card.IsSetUp(); else card.NeedsSetup(problem);
    }

    /// <summary>A backup you started, its conditions decided (U226).</summary>
    private Task StartBackupAsync(BackupCardViewModel card, ManualRunConditions.Decision decision) =>
        RunFollowingConditionsAsync(card, null, decision, async (ct, waived, only) =>
        {
            // Null: the background service ran it and the card follows its activity.
            // "Queued: …" while the background service can't start it yet (U156).
            var before = DateTime.UtcNow;
            var record = await DesktopBackupRun.RunAsync(card.Snapshot, ct,
                reason => OnUiThread(() => ShowServiceQueued(card.Id, reason)), waived.Waived, only);
            if (record is not null) card.Apply(record);
            return record ?? await Task.Run(() => LatestRun(card.Id, before));
        });

    /// <summary>The backup's run saved since <paramref name="since"/>, for one the background service ran.</summary>
    private static RunRecord? LatestRun(string backupId, DateTime since)
    {
        try { return ServiceLocator.Logs.LoadHistoryByBackupId(backupId).Where(r => r.StartedUtc >= since.AddSeconds(-5)).MaxBy(r => r.StartedUtc); }
        catch (Exception) { return null; }
    }

    /// <summary>
    /// Runs a backup or checks you started, following the conditions you did
    /// not ignore (U226, owner, 13 November 2026): unplugged mid-run, it
    /// stops; a metered connection mid-run pauses its cloud part. Either way
    /// Backspace says so in a notification you can click to continue anyway
    /// (until the run ends); otherwise it waits on its card and runs again by
    /// itself once the condition is met. A backup only sends what changed.
    /// After a metered pause, only the parts it left run again: what was done
    /// is kept (U226).
    /// </summary>
    /// <param name="run">Runs it with the conditions you ignored, and only
    /// these destinations (Backup.TargetKey) when not null.</param>
    internal async Task RunFollowingConditionsAsync(BackupCardViewModel card, IReadOnlyList<BackupCheck>? checks,
        ManualRunConditions.Decision decision, Func<CancellationToken, ManualRunConditions.Decision, IReadOnlyList<string>?, Task<RunRecord?>> run)
    {
        Interlocked.Increment(ref _runsFollowed);
        try { await FollowConditionsAsync(card, checks, decision, run); }
        finally { Interlocked.Decrement(ref _runsFollowed); }
    }

    private async Task FollowConditionsAsync(BackupCardViewModel card, IReadOnlyList<BackupCheck>? checks,
        ManualRunConditions.Decision decision, Func<CancellationToken, ManualRunConditions.Decision, IReadOnlyList<string>?, Task<RunRecord?>> run)
    {
        var what = checks is null ? Tr.Get("Code_Backups_WhatBackup") : checks.Count == 1 ? Tr.Shown(checks[0].Title).ToLowerInvariant() : Tr.Get("Code_Backups_WhatChecks");
        IReadOnlyList<string>? only = null;
        while (true)
        {
            card.SetRunning(operation: checks is null ? "backup" : "check");
            using var watching = new CancellationTokenSource();
            var stoppedOnBattery = false;
            var backup = ServiceLocator.Config.Current.Backups.FirstOrDefault(b => b.Id == card.Id) ?? card.Snapshot;
            var acOnly =
                (checks is null ? backup.Schedule.SkipOnBattery
                    : checks.Any(c => ScheduleConditions.OnlyOnAcPower(new SchedulePlan(backup, Services.Platform.ScheduledTaskKind.Check, c.Schedule ?? backup.Schedule, c))));
            using var stop = new CancellationTokenSource();
            using var starting = checks is null ? Startable(card.Id, stop) : null;
            var watch = !decision.WaiveBattery && acOnly
                ? Task.Run(async () =>
                {
                    try
                    {
                        // Stops once on battery for a while: a brief switch doesn't (U312).
                        await ManualRunConditions.UntilOnBatteryAsync(
                            () => _log.Information("Plugged in again: the {What} of {Name}, started by you, carries on", what, backup.Name),
                            watching.Token);
                        stoppedOnBattery = true;
                        _log.Information("Stopping the {What} of {Name}, started by you: the computer is on battery", what, backup.Name);
                        if (checks is null)
                            await OnUiThreadAsync(() => StopForConditionAsync(card, Tr.Get("Code_Backups_StoppedTheComputerIsOn")));
                        else stop.Cancel();
                    }
                    catch (OperationCanceledException) { }
                })
                : Task.CompletedTask;
            RunRecord? record = null;
            try { record = await run(stop.Token, decision, only); }
            catch (OperationCanceledException) { }
            catch (Exception ex) { _log.Error(ex, "Run-now threw for {Name}", card.Snapshot.Name); }
            finally
            {
                watching.Cancel();
                await watch;
            }
            // What paused it, if anything: unplugged, or its cloud part met a metered connection.
            var meteredParts = decision.WaiveMetered || record is null ? [] : MeteredParts(record);
            var meteredPause = meteredParts.Count > 0;
            if (!stoppedOnBattery && !meteredPause) return;
            // What was done is kept; only the parts the connection held back run again.
            if (!stoppedOnBattery) only = meteredParts.Select(c => Backup.TargetKey(c.DestinationId!, c.StorageName)).Distinct().ToList();
            var condition = stoppedOnBattery ? ManualRunConditions.Condition.Battery : ManualRunConditions.Condition.Metered;
            using var anyway = new CancellationTokenSource();
            var continueAnyway = false;
            _ = NotifyPausedAsync(card, backup.Name, what, condition, () => AppNavigator.OpenWindowThen(async () =>
            {
                // async void: anything thrown here would end the app. In the
                // tray there was no window to ask in, and it did (U463).
                try
                {
                    if ((TestRestoreOwner?.Invoke() ?? Owner()) is not { } owner) return;
                    if (!await DestructiveConfirmWindow.ShowConfirmAsync(owner,
                        condition == ManualRunConditions.Condition.Battery ? Tr.Format("Code_Backups_ContinueTheOfOnBattery", what, backup.Name) : Tr.Format("Code_Backups_UseTheMeteredConnectionFor", backup.Name),
                        condition == ManualRunConditions.Condition.Battery
                            ? Tr.Get("Code_Backups_ItRunsNowAndIsnt")
                            : Tr.Get("Code_Backups_ItsCloudPartRunsNow"),
                        condition == ManualRunConditions.Condition.Battery ? Tr.Get("Code_Backups_ContinueOnBattery") : Tr.Get("Code_Backups_UseTheMeteredConnection"),
                        Tr.Get("Code_Backups_KeepWaiting"))) return;
                    continueAnyway = true;
                    try { anyway.Cancel(); } catch (ObjectDisposedException) { }
                }
                catch (Exception ex) { _log.Warning(ex, "Could not ask whether {Name} goes on", backup.Name); }
            }));
            if (await WaitForConditionsAsync(card, decision, () => continueAnyway || anyway.IsCancellationRequested ? []
                    : condition == ManualRunConditions.Condition.Battery ? (ManualRunConditions.OnBattery() ? [condition] : [])
                    : (ManualRunConditions.Metered() ? [condition] : []), checks) is not { } next)
                return;
            decision = next;
            if (continueAnyway)
                decision = condition == ManualRunConditions.Condition.Battery ? decision with { WaiveBattery = true } : decision with { WaiveMetered = true };
        }
    }

    /// <summary>A run you started paused for a condition: said in a notification
    /// you can click to continue anyway (U226).</summary>
    private static Task NotifyPausedAsync(BackupCardViewModel card, string name, string what, ManualRunConditions.Condition condition, Action onClick)
    {
        try
        {
            return ServiceLocator.Notifier.NotifyAsync(
                condition == ManualRunConditions.Condition.Battery ? Tr.Format("Code_Backups_PausedOnBattery", name) : Tr.Format("Code_Backups_PausedMeteredConnection", name),
                condition == ManualRunConditions.Condition.Battery
                    ? Tr.Format("Code_Backups_TheYouStartedStoppedWhen", what)
                    : Tr.Format("Code_Backups_TheCloudPartOfThe", what),
                NotificationSeverity.Warning, onClick);
        }
        catch (Exception) { return Task.CompletedTask; }
    }

    /// <summary>Backups you started, by backup, until they end.</summary>
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, CancellationTokenSource> _starts = new();

    private IDisposable Startable(string backupId, CancellationTokenSource stop)
    {
        _starts[backupId] = stop;
        return new Ended(() => _starts.TryRemove(new(backupId, stop)));
    }

    private sealed class Ended(Action then) : IDisposable { public void Dispose() => then(); }

    /// <summary>Gives up a backup you started that still waits for the
    /// background service to take it: the service doesn't know it yet, so Stop
    /// did nothing and it ran later anyway (review, 30 December 2026, U463).
    /// One that runs in the window, or whose checks do, is stopped by the
    /// orchestrator, which notes why.</summary>
    private bool GiveUpStart(BackupCardViewModel card)
    {
        if (ServiceLocator.Orchestrator.IsRunning(card.Id) || ServiceLocator.Orchestrator.ChecksAfterBackupRunning(card.Id) || !_starts.TryGetValue(card.Id, out var start)) return false;
        try { start.Cancel(); } catch (ObjectDisposedException) { return false; }
        if (card.BackgroundRunId is null) card.EndQueuedWait();
        return true;
    }

    /// <summary>Stops a run its conditions no longer allow, saying why (U226).</summary>
    private async Task StopForConditionAsync(BackupCardViewModel card, string reason)
    {
        if (card.BackgroundRunId is string backgroundRun && ServiceLocator.BackgroundActivity is { } activity)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            try { await activity.CancelAsync(backgroundRun, timeout.Token); }
            catch (Exception ex) { _log.Warning(ex, "The background run of {Name} could not be stopped for its conditions", card.Snapshot.Name); }
            return;
        }
        if (GiveUpStart(card)) return;
        ServiceLocator.Orchestrator.CancelRun(card.Id, reason);
        await Task.CompletedTask;
    }

    private static Task OnUiThreadAsync(Func<Task> action) =>
        Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(action);
    private static Task<T> OnUiThreadAsync<T>(Func<Task<T>> action) =>
        Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(action);

    /// <summary>Backups that already have a stop-watchdog armed. Guards
    /// against duplicate Stop clicks stacking N watchdog tasks (each
    /// would race on TryRemove inside ForceFinaliseRun; the loser arms
    /// fire harmlessly but waste CPU + log noise + risk double-
    /// AppendRun if the registry race window is wider than expected).
    /// Cleared inside the watchdog task so a SECOND legitimate Stop
    /// after a finished+restarted run can re-arm.</summary>
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte>
        _stopWatchdogArmed = new();

    [RelayCommand]
    private async Task CancelRun(BackupCardViewModel card)
    {
        if (card is null) return;
        _log.Information("Backup of {Name} stopped by hand on the Backups page", card.Name);
        var gaveUp = !_conditionWaits.ContainsKey(card.Id) && GiveUpStart(card);
        if (card.BackgroundRunId is string backgroundRun && ServiceLocator.BackgroundActivity is { } activity)
        {
            try
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
                await activity.CancelAsync(backgroundRun, timeout.Token);
                card.LastRunLabel = Tr.Get("Code_Backups_StoppingBackgroundBackup");
            }
            catch (Exception ex)
            {
                _log.Warning(ex, "The background stop request could not be confirmed");
                card.LastRunLabel = Tr.Get("Code_Backups_TheStopRequestCouldNot");
            }
            return;
        }
        if (gaveUp) return;
        // Stamp the cancel reason so the run's final Summary reads
        // "Manually skipped · skipped in 1m 12s" instead of the
        // previous generic "Skipped in 1m 12s" / "drive unplugged or
        // network gone" line that was wrong for the manual case.
        // A run waiting for its conditions (U226): the wait ends, nothing runs.
        if (_conditionWaits.TryGetValue(card.Id, out var waiting)) { try { waiting.Stop.Cancel(); } catch (ObjectDisposedException) { } return; }
        // Checks started with Verify (U213).
        if (_verifications.TryGetValue(card.Id, out var verifying)) { StopsByYou.Mark(card.Id); try { verifying.Cancel(); } catch (ObjectDisposedException) { } return; }
        // A test restore the schedule started (U205: Stop is on the card now).
        if (ServiceLocator.ActiveRestores.RunningTestFor(card.Id) is { } testRestore && !ServiceLocator.Orchestrator.IsRunning(card.Id)) { testRestore.CancelByYou(); return; }
        ServiceLocator.Orchestrator.CancelRun(card.Id, RunRecord.StoppedByYouReason);
        // Hard-cancel safety net (user-reported 2026-04-29: a run that
        // failed silently in init left the card stuck on "Running…" with
        // Stop doing nothing for 7+ minutes). The cooperative cancel
        // path above signals the CTS, but if the run thread is wedged
        // somewhere non-cancellable (a stuck the engine binary wait, a
        // disk-IO blocked finally) the natural finally never fires and
        // the registry stays populated forever. After 30 seconds, force-
        // finalise: the orchestrator synthesises a Skipped RunRecord,
        // fires RunEnded, and clears the registry — the card flips back
        // to idle and the user can try again. Not sooner: restic gets 3 s
        // after Ctrl+Break, then is ended with what it started, and a
        // stop that ends normally a little later (a busy GitHub Windows
        // machine, 14 December 2026, or a shadow copy being deleted) was
        // recorded as stuck.
        // Only one watchdog per backup at a time — repeated Stop clicks
        // shouldn't stack tasks.
        var backupId = card.Id;
        if (!_stopWatchdogArmed.TryAdd(backupId, 1)) return;
        _ = Task.Run(async () =>
        {
            try
            {
                try
                {
                    await ServiceLocator.Orchestrator.WaitForRunCompletionAsync(
                        backupId, StopWatchdog, CancellationToken.None);
                }
                catch { /* swallow — the force path below handles "still running" */ }
                if (ServiceLocator.Orchestrator.IsRunning(backupId))
                {
                    ServiceLocator.Orchestrator.ForceFinaliseRun(
                        backupId,
                        Tr.Get("Code_Backups_YouAskedToStopThis"));
                }
            }
            finally
            {
                _stopWatchdogArmed.TryRemove(backupId, out _);
            }
        });
    }

    /// <summary>How long Stop waits for a run to end before recording it as
    /// stuck (<see cref="BackupOrchestrator.ForceFinaliseRun"/>).</summary>
    internal static TimeSpan StopWatchdog = TimeSpan.FromSeconds(30);

    [RelayCommand]
    private Task ShowActivityHistory(BackupCardViewModel card) => ShowHistoryAsync(card, false, true);
    private async Task ShowHistoryAsync(BackupCardViewModel card, bool checks, bool all = false)
    {
        var owner = TestRestoreOwner?.Invoke() ?? Owner();
        if (owner is null || card is null) return;
        try
        {
            var snapshot = card.Snapshot;
            var history = await Task.Run(() => new BackupHistoryViewModel(snapshot, _logs.LoadTimelineByBackupId(snapshot.Id), checks));
            // The filter's own value: the list shows it in the chosen language.
            if (all) history.SelectedFilter = "All activity";
            IReadOnlyList<RunRecord> Latest()
            {
                var latest = _logs.LoadTimelineByBackupId(snapshot.Id);
                history.Prepare(latest);
                return latest;
            }
            void Updated(string id)
            {
                // Read off the window's thread; what the list shows stays when it can't be read.
                if (id == card.Id) _ = Task.Run(() =>
                {
                    try { var latest = Latest(); OnUiThread(() => history.UpdateRuns(latest)); }
                    catch (Exception ex) { _log.Warning(ex, "Could not read the history of {Name} again", card.Name); }
                });
            }
            _logs.HistoryRefreshed += Updated;
            // What runs now heads the list, as the card shows it (U216).
            void Live()
            {
                var started = card.RunStartedUtc is { } at ? Tr.Format("Code_Backups_StartedAt", at.ToLocalTime().ToString("HH:mm")) : "";
                if (card.ShowsHealthActivity)
                    history.SetLive(card.RunningActivity.Length > 0 ? Tr.Shown(BackupCardViewModel.ShortCheckName(card.RunningActivity)) : card.ShowsTestRestore ? Tr.Get("Code_Backups_RestoreCheck") : Tr.Get("Code_Backups_Check"),
                        Tr.Format("Code_Backups_FollowItAsItHappens", started));
                else if (card.IsRunning)
                    history.SetLive(card.IsQueued ? Tr.Get("Code_Backups_BackupQueued") : Tr.Get("Code_Backups_Backup"), Tr.Format("Code_Backups_FollowItAsItHappens", started));
                else history.SetLive(null, "");
            }
            void CardChanged(object? s, System.ComponentModel.PropertyChangedEventArgs e)
            {
                if (e.PropertyName is nameof(BackupCardViewModel.IsRunning) or nameof(BackupCardViewModel.ShowsHealthActivity)
                    or nameof(BackupCardViewModel.RunningActivity))
                    OnUiThread(Live);
            }
            card.PropertyChanged += CardChanged;
            try
            {
                // Close the race between the first disk read and subscription.
                history.UpdateRuns(await Task.Run(Latest));
                Live();
                await new BackupHistoryWindow { DataContext = history }.ShowDialog(owner);
            }
            finally { _logs.HistoryRefreshed -= Updated; card.PropertyChanged -= CardChanged; }
        }
        catch (Exception ex) { await DestructiveConfirmWindow.ShowInfoAsync(owner, Tr.Get("Code_Backups_CouldNotOpenHistory"), ex.Message); }
    }

    [RelayCommand]
    private async Task TestRestore(BackupCardViewModel card)
    {
        if (card is null) return;
        var owner = TestRestoreOwner?.Invoke() ?? Owner();
        if (owner is null) return;
        if (ServiceLocator.TestRestores.FindRunning(card.Id) is not null)
        {
            await DestructiveConfirmWindow.ShowInfoAsync(owner, Tr.Get("Code_Backups_ARestoreCheckIsRunning"), Tr.Get("Code_Backups_ThisBackupsRestoreCheckIs"));
            return;
        }
        if (!await VaultGate.EnsureReadableAsync(Tr.Get("Code_Backups_BackspaceNeedsYourSavedPasswords2"))) return;
        // Verify (U213): this backup's checks now, or another check once.
        var saved = ServiceLocator.Config.Current.Backups.FirstOrDefault(b => b.Id == card.Id) ?? card.Snapshot;
        IReadOnlyList<BackupCheckEntry> entries;
        try { entries = BackupCheckHistory.Entries(saved, await Task.Run(() => ServiceLocator.Logs.LoadTimelineByBackupId(saved.Id))); }
        catch (Exception ex) { _log.Warning(ex, "Could not read the check history of {Name}", saved.Name); entries = []; }
        var choices = await new VerifyWindow(new VerifyViewModel(saved, entries, DateTime.UtcNow)).ShowDialog<VerifyChoices?>(owner);
        if (choices is null || choices.Checks.Count == 0) return;
        var checks = choices.Checks;
        var backup = ServiceLocator.Config.Current.Backups.FirstOrDefault(b => b.Id == card.Id);
        if (backup is null) return;
        if (ServiceLocator.Orchestrator.IsRunning(backup.Id) || _verifications.ContainsKey(backup.Id))
        {
            await DestructiveConfirmWindow.ShowInfoAsync(owner, Tr.Get("Code_Backups_CouldNotStartTheChecks"), Tr.Get("Code_Backups_ThisBackupStartedRunningWhile"));
            return;
        }
        // Their conditions not met: ask (U226).
        if (await ConditionsChoiceAsync(card, checks) is not { } decision) return;
        StartChecks(card, backup, checks, decision);
    }

    /// <summary>Retry under a failed check (U281): that check again, at once,
    /// with no window to choose from; its conditions are asked as for Verify.</summary>
    [RelayCommand]
    private async Task RetryCheck(BackupCardViewModel card)
    {
        if (card?.FailedCheck is not { } failed || !card.CanRetryCheck) return;
        if (!await VaultGate.EnsureReadableAsync(Tr.Get("Code_Backups_BackspaceNeedsYourSavedPasswords2"))) return;
        var backup = ServiceLocator.Config.Current.Backups.FirstOrDefault(b => b.Id == card.Id);
        if (backup is null || ServiceLocator.Orchestrator.IsRunning(backup.Id) || _verifications.ContainsKey(backup.Id)) return;
        IReadOnlyList<BackupCheck> checks = [BackupCheckHistory.RetryFor(backup, failed)];
        if (await ConditionsChoiceAsync(card, checks) is not { } decision) return;
        StartChecks(card, backup, checks, decision);
    }

    /// <summary>Checks you started, their conditions decided (U226).</summary>
    internal void StartChecks(BackupCardViewModel card, Backup backup, IReadOnlyList<BackupCheck> checks, ManualRunConditions.Decision decision)
    {
        var stop = new CancellationTokenSource();
        _verifications[backup.Id] = stop;
        _ = Task.Run(async () =>
        {
            try
            {
                await RunFollowingConditionsAsync(card, checks, decision, async (ct, waived, only) =>
                {
                    using var both = CancellationTokenSource.CreateLinkedTokenSource(ct, stop.Token);
                    BackupOrchestrator.ConditionsWaived.Value = waived.Waived;
                    var targets = only is null ? null : backup.Targets.Where(t => only.Contains(Backup.TargetKey(t.DestinationId, t.StorageName))).ToList();
                    var record = await ServiceLocator.Orchestrator.RunChecksAsync(backup, checks, both.Token, targets, startedByOwner: true);
                    _log.Information("Verify of {Name}: {Status}", backup.Name, record.Status);
                    return record;
                });
            }
            catch (Exception ex) { _log.Error(ex, "Verify threw for {Name}", backup.Name); }
            finally
            {
                _verifications.TryRemove(backup.Id, out _);
                stop.Dispose();
                OnUiThread(() => { if (Cards.FirstOrDefault(c => c.Id == backup.Id) is { } done) done.ApplyVerifyState(ServiceLocator.Config.Current.Backups.FirstOrDefault(b => b.Id == backup.Id) ?? done.Snapshot); });
            }
        });
    }


    /// <summary>Runs waiting for their conditions, by backup: Stop ends the
    /// wait, Run now anyway starts it at once (U226).</summary>
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, ConditionWait> _conditionWaits = new();

    private sealed class ConditionWait : IDisposable
    {
        internal readonly CancellationTokenSource Stop = new();
        internal readonly TaskCompletionSource Anyway = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public void Dispose() => Stop.Dispose();
    }

    /// <summary>The parts of a run a metered connection held back (U226).</summary>
    internal static IReadOnlyList<CellOutcome> MeteredParts(RunRecord record) =>
        record.Cells.Where(c => !string.IsNullOrEmpty(c.DestinationId) && (c.WaitingFor == "unmetered"
            || c.Status == BackupRunStatus.Skipped && (c.Summary ?? "").Contains("metered", StringComparison.OrdinalIgnoreCase))).ToList();

    /// <summary>"Run now anyway" on a run waiting for its conditions (U226):
    /// it starts at once, ignoring what held it back until it ends.</summary>
    [RelayCommand]
    private void RunNowAnyway(BackupCardViewModel card)
    {
        if (ComputerClaim.RestoreOnly) { _ = RefusedOnThisComputerAsync(); return; }
        if (card is not null && _conditionWaits.TryGetValue(card.Id, out var waiting)) waiting.Anyway.TrySetResult();
    }

    /// <summary>Asks what to do when a run you start isn't allowed by its
    /// conditions now (U226): null for not now; otherwise the conditions you
    /// chose to ignore, once what remains is met (it waits on the card meanwhile).</summary>
    /// <param name="checks">The checks Verify runs; null for a backup.</param>
    private async Task<ManualRunConditions.Decision?> ConditionsChoiceAsync(BackupCardViewModel card, IReadOnlyList<BackupCheck>? checks)
    {
        var assessment = Assess(card, checks);
        if (assessment.Unmet.Count == 0) return ManualRunConditions.Decision.None;
        var decision = await ManualRunConditions.AskAsync(card.Snapshot.Name, checks is not null, assessment, TestRestoreOwner?.Invoke() ?? Owner());
        return decision is null ? null : await UntilAllowedAsync(card, decision, checks);
    }

    private static ManualRunConditions.Assessment Assess(BackupCardViewModel card, IReadOnlyList<BackupCheck>? checks) => ManualRunConditions.Assess(
        ServiceLocator.Config.Current.Backups.FirstOrDefault(b => b.Id == card.Id) ?? card.Snapshot, ServiceLocator.Config.Current.Destinations, checks);

    /// <summary>At once when <paramref name="decision"/> leaves nothing
    /// holding it back, or after waiting for it.</summary>
    private async Task<ManualRunConditions.Decision?> UntilAllowedAsync(BackupCardViewModel card, ManualRunConditions.Decision decision, IReadOnlyList<BackupCheck>? checks)
        => ManualRunConditions.Blocking(Assess(card, checks), decision).Count == 0 ? decision
            : await WaitForConditionsAsync(card, decision, () => ManualRunConditions.Blocking(Assess(card, checks), decision), checks);

    /// <summary>The run waits on its card ("Queued", why on hover) until
    /// nothing holds it back, or you click Run now anyway: the conditions it
    /// then runs with; null when Stop ended the wait.</summary>
    private async Task<ManualRunConditions.Decision?> WaitForConditionsAsync(BackupCardViewModel card, ManualRunConditions.Decision decision,
        Func<IReadOnlyList<ManualRunConditions.Condition>> blocking, IReadOnlyList<BackupCheck>? checks, DateTime? sinceUtc = null)
    {
        var wait = new ConditionWait();
        if (!_conditionWaits.TryAdd(card.Id, wait)) { wait.Dispose(); return null; }
        // Kept in Backspace.config: it still starts after a restart (U226).
        QueuedManualRuns.Add(new(card.Id, checks?.Select(c => c.Id).ToArray(), decision.WaiveBattery, decision.WaiveMetered, sinceUtc ?? DateTime.UtcNow));
        var ended = false;
        try
        {
            var since = (sinceUtc ?? DateTime.UtcNow).ToLocalTime();
            IReadOnlyList<ManualRunConditions.Condition> held = [];
            void Say()
            {
                // A Say posted while the wait was ending runs after it ended:
                // it would put "Run now anyway" back on a running card.
                if (ended) return;
                var waiting = blocking();
                if (waiting.Count == 0) return;
                card.SetQueuedReason(Tr.Format("Code_Backups_WaitingForSinceItStarts", Tr.List(waiting.Select(ManualRunConditions.Awaited).ToArray()), since));
                // Battery and a metered connection can be ignored; no network can't.
                card.RunAnywayTip = ManualRunConditions.RunAnywayTip(waiting);
            }
            card.SetRunning(operation: checks is null ? "backup" : "check");
            if (checks is not null) card.RunningActivity = checks.Count == 1 ? checks[0].Title : $"{checks.Count} checks";
            Say();
            await ManualRunConditions.WaitAsync(() =>
            {
                var b = blocking();
                if (wait.Anyway.Task.IsCompleted) { held = b; return []; }
                if (b.Count > 0) OnUiThread(Say);
                return b;
            }, wait.Stop.Token, wait.Anyway.Task);
            ended = true;
            card.RunAnywayTip = "";
            card.SetQueuedReason("");
            if (held.Count > 0) _log.Information("Run now anyway: {Name} starts without waiting for {Conditions}", card.Snapshot.Name, string.Join(", ", held));
            return decision.Waiving(held);
        }
        catch (OperationCanceledException)
        {
            ended = true;
            card.RunAnywayTip = "";
            card.EndQueuedWait();
            return null;
        }
        finally { _conditionWaits.TryRemove(card.Id, out _); wait.Dispose(); QueuedManualRuns.Remove(card.Id); }
    }

    /// <summary>A backup you started that a restart, a crash or Quit cut short,
    /// with automatic backups off or snoozed, is queued again (U316, owner,
    /// 5 December 2026: "a manually started backup should be resumed if it
    /// halted just because of a reboot"). It waits for its conditions like any
    /// run you queued; one with automatic backups on is resumed by its
    /// schedule instead. A resume cut short by a crash or a power loss isn't
    /// resumed again, so a backup that brings the computer down doesn't
    /// restart at every start.</summary>
    /// <returns>The backups queued again.</returns>
    internal static IReadOnlySet<string> QueueCutShortRuns()
    {
        var queued = new HashSet<string>(StringComparer.Ordinal);
        var root = AppPaths.ConfigRoot;
        IReadOnlyList<string> abandoned;
        try { abandoned = DesktopRunMarker.Abandoned(root); }
        catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException)
        { _log.Warning(ex, "Could not read the backups cut short"); return queued; }
        var now = DateTime.UtcNow;
        foreach (var id in abandoned)
        {
            try
            {
                var backup = ServiceLocator.Config.Current.Backups.FirstOrDefault(b => b.Id == id);
                if (backup is not null && ScheduleLoop.ResumesOnSchedule(backup, now)) continue;
                // A backup deleted meanwhile: only its mark goes.
                if (backup is null) DesktopRunMarker.Finished(root, id);
                else if (DesktopRunMarker.WasResuming(root, id))
                {
                    _log.Information("The resumed backup of {Name} was cut short again; it waits for you to run it", backup.Name);
                    DesktopRunMarker.Finished(root, id);
                }
                else
                {
                    _log.Information("The backup of {Name} you started was cut short; it is resumed", backup.Name);
                    DesktopRunMarker.MarkResuming(root, id);
                    QueuedManualRuns.Add(new(id, null, false, false, now));
                    queued.Add(id);
                }
                DesktopRunMarker.Claim(root, id);
            }
            catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException)
            { _log.Warning(ex, "Could not resume a backup cut short ({Id})", id); }
        }
        return queued;
    }

    /// <summary>An update that stopped backups you had started is called off
    /// (U463): they resume now. The ones already waiting are left alone.</summary>
    private void OnCutShortRunsReleased() => Avalonia.Threading.Dispatcher.UIThread.Post(() =>
    {
        if (QueueCutShortRuns() is { Count: > 0 } again) _ = ResumeQueuedRunsAsync(again);
    });

    /// <summary>Runs you queued before Backspace last closed wait again, and
    /// start by themselves once their conditions are met (U226).</summary>
    private async Task ResumeQueuedRunsAsync(IReadOnlySet<string>? only = null)
    {
        // Let go of before it got here: it has no cards any more, and every run
        // left waiting looked like one of a deleted backup (U463).
        if (_disposed) return;
        foreach (var entry in QueuedManualRuns.Load())
        {
            if (only?.Contains(entry.BackupId) == false) continue;
            if (Cards.FirstOrDefault(c => c.Id == entry.BackupId) is not { } card
                || ServiceLocator.Config.Current.Backups.FirstOrDefault(b => b.Id == entry.BackupId) is not { } backup)
            { QueuedManualRuns.Remove(entry.BackupId); continue; }
            IReadOnlyList<BackupCheck>? checks = entry.CheckIds is null ? null
                : entry.CheckIds.Select(id => backup.Checks.FirstOrDefault(c => c.Id == id)).OfType<BackupCheck>().ToList();
            if (checks is { Count: 0 }) { QueuedManualRuns.Remove(entry.BackupId); continue; }
            var decision = new ManualRunConditions.Decision(entry.WaiveBattery, entry.WaiveMetered);
            ManualRunConditions.Assessment Assess() => ManualRunConditions.Assess(
                ServiceLocator.Config.Current.Backups.FirstOrDefault(b => b.Id == card.Id) ?? card.Snapshot, ServiceLocator.Config.Current.Destinations, checks);
            _log.Information("Resuming the queued {What} of {Name}", checks is null ? "backup" : "checks", backup.Name);
            _ = Task.Run(async () =>
            {
                try
                {
                    if (await OnUiThreadAsync(() => WaitForConditionsAsync(card, decision, () => ManualRunConditions.Blocking(Assess(), decision), checks, entry.SinceUtc)) is not { } chosen) return;
                    if (checks is null) await OnUiThreadAsync(() => StartBackupAsync(card, chosen));
                    else OnUiThread(() => StartChecks(card, backup, checks, chosen));
                }
                catch (Exception ex) { _log.Warning(ex, "A queued run of {Name} could not resume", backup.Name); }
            });
        }
        await Task.CompletedTask;
    }

    /// <summary>Checks started with Verify, by backup: Stop ends them (U213).</summary>
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, CancellationTokenSource> _verifications = new();

    /// <summary>
    /// Per-backup "Restore files" action. Routes the user to the
    /// existing Restore wizard with this backup pre-selected. Replaces
    /// the now-removed top-level "Restore files" sidebar entry.
    /// </summary>
    [RelayCommand]
    private void RestoreFiles(BackupCardViewModel card)
    {
        if (card is null) return;
        // Navigate to the (still-existing) Restore page; the
        // RestoreViewModel auto-selects the first backup, but for an
        // explicit per-backup launch we want THIS backup pre-selected
        // regardless. Resolve the live Backup model and push it onto
        // the shared restore VM.
        var b = ServiceLocator.Config.Current.Backups.FirstOrDefault(x => x.Id == card.Id);
        if (b is null) return;
        // Navigate FIRST so MainWindowViewModel lazy-constructs the
        // RestoreViewModel and the new instance subscribes to
        // RestorePreselectRequested. Only THEN raise the preselect
        // event — otherwise the event fires into a dead AppNavigator
        // (no subscribers yet) and the wizard lands on step 1 with no
        // backup picked, defeating the whole "skip step 1" UX. Nav also
        // fires RestartWizard on the VM, which clears any prior
        // SelectedBackup; the preselect that follows immediately re-
        // populates it and auto-advances past PickBackup.
        AppNavigator.Go(NavItem.Restore);
        AppNavigator.PreselectRestoreBackup(b);
    }

    /// <summary>
    /// Click-handler for a destination pill on a BackupCard. Opens the
    /// Destination editor for the given id; persists changes via
    /// upsert (the editor returns a Destination instance, possibly
    /// with mutations on the working copy).
    /// </summary>
    /// <summary>Stands in for the setup window in tests.</summary>
    internal Func<string, Task>? DestinationSetupOverride;

    private async Task EditDestinationByIdAsync(string destinationId, string? setupNotice = null)
    {
        if (DestinationSetupOverride is { } setup) { await setup(destinationId); return; }
        var owner = TestRestoreOwner?.Invoke() ?? Owner();
        if (owner is null) return;
        var dest = ServiceLocator.Config.Current.Destinations.FirstOrDefault(d => d.Id == destinationId);
        if (dest is null) return;
        var dlg = new DestinationEditorWindow(dest, isNew: false);
        if (setupNotice is not null && dlg.DataContext is DestinationEditorViewModel editor) editor.SetupNotice = setupNotice;
        var saved = await dlg.ShowDialog<Destination?>(owner);
        if (saved is null) return;
        await ServiceLocator.Config.UpdateAsync(cfg =>
        {
            var idx = cfg.Destinations.FindIndex(x => x.Id == saved.Id);
            if (idx >= 0) cfg.Destinations[idx] = saved;
        });
    }

    private static void ApplyScheduleIfPossible(Backup b)
    {
        try
        {
            var actualExe = Environment.ProcessPath
                ?? System.Reflection.Assembly.GetExecutingAssembly().Location;
            ServiceLocator.Scheduler.UpsertTask(b, actualExe);
        }
        catch (Exception ex)
        {
            _log.Warning(ex, "Scheduler upsert failed for {Name}", b.Name);
        }
    }

    /// <summary>Save and run. The pages stay until it ends, as for Run now, and
    /// it never ends with them: Backspace let go of them a minute after the
    /// window closed (U435), which stopped a backup the background service was
    /// running, as if you had (review, 30 December 2026, U463). Stop, Quit and
    /// an update end it themselves.</summary>
    internal async void FireBackgroundRun(Backup b)
    {
        try { if (!await DriveConfirmation.ConfirmAsync(b, Owner())) return; }
        catch (Exception ex) { _log.Error(ex, "Drive confirmation failed for {Name}", b.Name); return; }
        _ = Task.Run(async () =>
        {
            // "Queued: …" while the background service can't start it yet,
            // as for Run now (U156).
            Interlocked.Increment(ref _runsFollowed);
            using var stop = new CancellationTokenSource();
            using var starting = Startable(b.Id, stop);
            try { await RunSaved(b, stop.Token, reason => OnUiThread(() => ShowServiceQueued(b.Id, reason))); }
            catch (OperationCanceledException) { }
            catch (Exception ex) { _log.Error(ex, "Background run-after-save threw for {Name}", b.Name); }
            finally { Interlocked.Decrement(ref _runsFollowed); }
        });
    }

    /// <summary>Replaced by tests.</summary>
    internal static Func<Backup, CancellationToken, Action<string>, Task> RunSaved = (backup, ct, queued) => DesktopBackupRun.RunAsync(backup, ct, queued);

    /// <summary>A run the background service can't start yet: its card says
    /// "Queued: …" (U156); the service's activity takes over once it starts.</summary>
    internal void ShowServiceQueued(string backupId, string reason)
    {
        if (Cards.FirstOrDefault(c => c.Id == backupId) is not { } card) return;
        if (reason.Length > 0 && !card.IsRunning) card.SetRunning();
        card.SetQueuedReason(reason);
    }

    /// <summary>Mount's first step (U162): which revisions the drive shows.
    /// Null when the person cancels.</summary>
    private async Task<Services.WebDav.MountSelection?> ChooseMountRevisionsAsync(BackupCardViewModel card)
    {
        var owner = TestRestoreOwner?.Invoke() ?? Owner();
        if (owner is null) return null;
        var backup = ServiceLocator.Config.Current.Backups.FirstOrDefault(b => b.Id == card.Id) ?? card.Snapshot;
        var picker = new MountRevisionPickerViewModel(backup,
            (path, ct) => Services.WebDav.MountSelection.ListRevisionsAsync(backup, path, ct));
        return await new MountRevisionPickerWindow(picker).ShowDialog<Services.WebDav.MountSelection?>(owner);
    }

    private static Avalonia.Controls.Window? Owner()
    {
        if (Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime l)
            return l.MainWindow;
        return null;
    }
}
