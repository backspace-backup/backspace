using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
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

public sealed partial class DestinationsViewModel : ViewModelBase, IDisposable
{
    private static Serilog.ILogger _log => AppLogger.For<DestinationsViewModel>();

    public ObservableCollection<DestinationRow> Rows { get; } = new();
    [ObservableProperty] private bool _isEmpty;

    /// <summary>
    /// Singular / plural word ("Destination" / "Destinations") to pair
    /// with <see cref="Rows"/>.Count in the toolbar's count display.
    /// Mirrors BackupsViewModel.BackupsCountWord so the two pages
    /// share the same count-figure + count-word visual treatment.
    /// </summary>
    public string DestinationsCountWord => Tr.Plural("Code_Destinations_DESTINATIONS", Rows.Count);

    private readonly UiThreadDebouncer _refreshDebouncer;

    public DestinationsViewModel()
    {
        _refreshDebouncer = new UiThreadDebouncer(Refresh);
        Refresh();
        ServiceLocator.Config.Changed += OnConfigChanged;
    }

    private void OnConfigChanged(object? sender, EventArgs e) => _refreshDebouncer.Schedule();

    public void Dispose()
    {
        ServiceLocator.Config.Changed -= OnConfigChanged;
        _refreshDebouncer.Dispose();
    }

    /// <summary>
    /// Diff-based refresh: keep existing DestinationRow instances for
    /// destinations still in config, replace mutated ones, remove
    /// deleted ones, insert new ones in alphabetical order. Without
    /// this, every Config.Changed (which fires for any backup edit too,
    /// not just destination edits) clears + rebuilds the list, dropping
    /// any per-row UI state and producing visible flicker.
    /// </summary>
    public void Refresh()
    {
        var desired = ServiceLocator.Config.Current.Destinations
            .OrderBy(d => d.Name).ToList();
        var existing = Rows.ToDictionary(r => r.Id);

        var keep = new HashSet<string>(desired.Select(d => d.Id));
        for (int i = Rows.Count - 1; i >= 0; i--)
            if (!keep.Contains(Rows[i].Id))
                Rows.RemoveAt(i);

        for (int i = 0; i < desired.Count; i++)
        {
            var d = desired[i];
            // DestinationRow snapshots fields at construction time. If
            // any field changed (rename, encrypt toggle, etc.), the
            // existing row is stale — replace by index. Otherwise leave
            // the row alone to preserve per-row UI affordances.
            if (existing.TryGetValue(d.Id, out var row) && DestinationRow.HasSameFields(row, d))
            {
                var currentIndex = Rows.IndexOf(row);
                if (currentIndex != i) Rows.Move(currentIndex, i);
            }
            else if (existing.TryGetValue(d.Id, out var stale))
            {
                var currentIndex = Rows.IndexOf(stale);
                Rows[currentIndex] = new DestinationRow(d);
                if (currentIndex != i) Rows.Move(currentIndex, i);
            }
            else
            {
                Rows.Insert(i, new DestinationRow(d));
            }
        }

        IsEmpty = Rows.Count == 0;
        OnPropertyChanged(nameof(DestinationsCountWord));
    }

    [RelayCommand]
    private async Task AddNew()
    {
        var dlg = new DestinationEditorWindow(new Destination(), isNew: true);
        var owner = Owner();
        if (owner is not null)
        {
            var result = await dlg.ShowDialog<Destination?>(owner);
            if (result is not null)
            {
                await ServiceLocator.Config.UpdateAsync(cfg => cfg.Destinations.Add(result));
                _log.Information("Destination created: name={Name} kind={Kind} encrypted={Enc}",
                    result.Name, result.Kind, result.Encrypted);
            }
            else
            {
                _log.Debug("Destination creation cancelled");
            }
        }
    }

    [RelayCommand]
    private async Task Edit(DestinationRow row)
    {
        var dest = ServiceLocator.Config.Current.Destinations.FirstOrDefault(d => d.Id == row.Id);
        if (dest is null) return;

        // Block edits while any backup using this destination is in
        // flight. Rotating an OAuth token or changing the storage URL
        // mid-run would either fail the live backup mid-write or
        // (worse, on encryption-key changes) write a snapshot restic
        // can't read back.
        var runningUsers = ServiceLocator.Config.Current.Backups
            .Where(b => b.Targets.Any(t => t.DestinationId == dest.Id))
            .Where(b => ServiceLocator.Orchestrator.IsRunning(b.Id))
            .Select(b => b.Name)
            .ToList();
        if (runningUsers.Count > 0)
        {
            var ownerForBlock = Owner();
            if (ownerForBlock is null) return;
            // Informational block — no typing gate; user just acknowledges.
            await DestructiveConfirmWindow.ShowInfoAsync(ownerForBlock,
                title: Tr.Get("Code_Destinations_CantEditABackupIs"),
                subtitle:
                    Tr.Format("Code_Destinations_IsCurrentlyInUseBy", dest.Name, (Tr.Plural("Code_Destinations_RunningBackups", runningUsers.Count)), string.Join(", ", runningUsers)));
            return;
        }

        // Edit a clone so cancel is actually cancel. A full copy: a hand-made
        // one left out the cloud folder and OneDrive drive fields, so saving
        // a Google Drive or OneDrive destination from here broke it ("older
        // cloud connection") (review, 30 November 2026).
        var clone = DestinationEditorViewModel.CopyOf(dest);

        var dlg = new DestinationEditorWindow(clone, isNew: false);
        var owner = Owner();
        if (owner is not null)
        {
            var result = await dlg.ShowDialog<Destination?>(owner);
            if (result is not null)
            {
                await ServiceLocator.Config.UpdateAsync(cfg =>
                {
                    var idx = cfg.Destinations.FindIndex(x => x.Id == result.Id);
                    if (idx >= 0) cfg.Destinations[idx] = result;
                });
                _log.Information("Destination updated: name={Name} kind={Kind}", result.Name, result.Kind);
            }
            else
            {
                _log.Debug("Destination edit cancelled for {Name}", dest.Name);
            }
        }
    }

    /// <summary>The question before a destination and what its backups
    /// stored there are removed (Destinations page).</summary>
    internal static DestructiveConfirmWindow DeletionConfirmation(Destination dest, System.Collections.Generic.IEnumerable<Backup> backups)
    {
        // Used by N backups: don't block — explain the implication and
        // let the user proceed. On confirm we strip this destination
        // from every referencing backup. Compute which backups would
        // be left with ZERO targets (fully-orphaned) vs. which still
        // have other destinations after this removal — the message
        // text changes accordingly so we don't claim "no destination"
        // about a backup that retains a sibling target.
        var orphaned = new System.Collections.Generic.List<string>();
        var diminished = new System.Collections.Generic.List<string>();
        foreach (var b in backups)
        {
            if (!b.Targets.Any(t => t.DestinationId == dest.Id)) continue;
            var remaining = b.Targets.Count(t => t.DestinationId != dest.Id);
            (remaining == 0 ? orphaned : diminished).Add(b.Name);
        }
        string usedBySuffix = "";
        if (orphaned.Count > 0 && diminished.Count > 0)
        {
            usedBySuffix =
                Tr.Format("Code_Destinations_IsAlsoUsedByRemoving", dest.Name, string.Join(", ", orphaned.Concat(diminished)), string.Join(", ", orphaned), string.Join(", ", diminished));
        }
        else if (orphaned.Count > 0)
        {
            usedBySuffix =
                Tr.Format("Code_Destinations_IsCurrentlyUsedByRemoving", dest.Name, string.Join(", ", orphaned), string.Join(", ", orphaned));
        }
        else if (diminished.Count > 0)
        {
            usedBySuffix =
                Tr.Format("Code_Destinations_IsCurrentlyUsedByThey", dest.Name, string.Join(", ", diminished));
        }

        return new DestructiveConfirmWindow(
            title: Tr.Get("Code_Destinations_RemoveThisDestinationAndIts"),
            subtitle:
                Tr.Format("Code_Destinations_TheDestinationWillDisappearFrom", usedBySuffix),
            confirmString: "OK",
            caseInsensitive: true);
    }

    [RelayCommand]
    private async Task Delete(DestinationRow row)
    {
        var dest = ServiceLocator.Config.Current.Destinations.FirstOrDefault(d => d.Id == row.Id);
        if (dest is null) return;

        var owner = Owner();
        if (owner is null) return;
        if (await RefusedOnThisComputerAsync(owner, dest)) return;

        // Refuse the wipe outright if any backup that targets this
        // destination is currently running. Earlier the wipe would race
        // the engine binary — a recursive Directory.Delete tripping over
        // open file handles, or a restic prune racing the live
        // backup's snapshot writes — and crash the whole app. The user
        // hit this with a Dropbox destination mid-run; the only safe
        // answer is "stop the backup first, then remove the
        // destination".
        var runningUsers = ServiceLocator.Config.Current.Backups
            .Where(b => b.Targets.Any(t => t.DestinationId == dest.Id))
            .Where(b => ServiceLocator.Orchestrator.IsRunning(b.Id))
            .Select(b => b.Name)
            .ToList();
        if (runningUsers.Count > 0)
        {
            // Informational block — no typing gate.
            await DestructiveConfirmWindow.ShowInfoAsync(owner,
                title: Tr.Get("Code_Destinations_CantRemoveABackupIs"),
                subtitle:
                    Tr.Format("Code_Destinations_IsCurrentlyInUseBy2", dest.Name, (Tr.Plural("Code_Destinations_RunningBackups", runningUsers.Count)), string.Join(", ", runningUsers)));
            return;
        }

        // Safety: refuse to delete a destination that backups still point at.
        // Cascading a full wipe while backups still target the folder would
        // leave those backups pointing at freshly-empty storage.
        var usedBy = ServiceLocator.Config.Current.Backups
            .Where(b => b.Targets.Any(t => t.DestinationId == dest.Id))
            .Select(b => b.Name)
            .ToList();

        // Refuse to wipe if a SIBLING destination points at the same
        // remote storage. Wiping one would silently destroy
        // the other's data even though no backup currently references
        // either. Rare but a real footgun for users who duplicate
        // destinations.
        var sharedWith = ServiceLocator.Config.Current.Destinations
            .Where(d => d.Id != dest.Id
                        && d.SamePlaceAs(dest))
            .Select(d => d.Name)
            .ToList();
        if (sharedWith.Count > 0)
        {
            // Informational block — no typing gate.
            await DestructiveConfirmWindow.ShowInfoAsync(owner,
                title: Tr.Get("Code_Destinations_CantWipeStorageIsShared"),
                subtitle:
                    Tr.Format("Code_Destinations_WritesToTheSamePlace", dest.Name, string.Join(", ", sharedWith)));
            return;
        }

        var ok = await DeletionConfirmation(dest, ServiceLocator.Config.Current.Backups).ShowDialog<bool>(owner);
        if (!ok) return;

        // Keep target ownership available until cleanup has finished.
        _log.Information("Destination wipe starting: name={Name} kind={Kind}", dest.Name, dest.Kind);

        // Always remove the destination from config — even if the wipe
        // throws or partially fails. A user who chose "Remove" expects
        // the row gone from the app; the alternative ("crash leaves
        // dead destination wired up") is far worse than orphan data on
        // remote storage that the user can clean up by hand.
        CleanupReport? report = null;
        Exception? wipeError = null;
        var detached = false;

        // Surface a modal "Erasing…" dialog so the user knows the
        // wipe is in flight (otherwise the Destinations tab sat
        // motionless for the duration — multi-minute on cloud) and
        // so the cleaner's per-step messages have somewhere to land.
        // Same RunAsync pattern as the per-target erase in
        // BackupEditorViewModel — the dialog is intentionally
        // non-cancellable to avoid orphaning fossils on restic
        // storages.
        try
        {
            await ErasingProgressWindow.RunAsync(
                owner,
                Tr.Format("Code_Destinations_Erasing", dest.Name),
                async (progress, chunkPct, ct) =>
                {
                    // Take the global maintenance lock so no backup /
                    // restore / test-restore overlaps the wipe. Cancels
                    // any in-flight backup before proceeding.
                    using var maintenance = await ServiceLocator.Maintenance.AcquireAsync(
                        Tr.Format("Code_Destinations_Erasing", dest.Name), progress, cancelGracePeriod: null, ct);
                    try
                    {
                        report = await ServiceLocator.Cleaner.WipeEntireDestinationAsync(dest, ct, progress, chunkPct);
                        _log.Information("Destination wipe done: {Summary}", report.Summarize());
                    }
                    catch (Exception ex)
                    {
                        wipeError = ex;
                        _log.Error(ex, "Destination wipe threw: name={Name} kind={Kind}", dest.Name, dest.Kind);
                    }
                    finally
                    {
                        // Update ownership before releasing the exclusive lease:
                        // a queued backup must not recreate the just-erased data.
                        await DetachDestination();
                    }
                });
        }
        // Refused before anything was erased (a snapshot is mounted): the
        // destination stays, with what it stores. It was taken out of the
        // settings, leaving its data behind (review, 28 December 2026, U463).
        catch (MaintenanceRefusedException ex)
        {
            _log.Information("Destination not removed: name={Name}: {Reason}", dest.Name, ex.Message);
            await DestructiveConfirmWindow.ShowInfoAsync(owner,
                title: Tr.Format("Code_Destinations_NotRemoved", dest.Name),
                subtitle: Tr.Shown(ex.Message));
            return;
        }
        catch (Exception ex)
        {
            // The maintenance Acquire / dialog itself threw before
            // the wipe could even start — surface as a wipe error
            // and fall through to the config mutation below. The
            // "always remove from config" comment above is a
            // contract: if the user clicked Remove we MUST detach
            // this destination. Without this catch, an OCE on app
            // shutdown or a bug in the dialog wiring would leave the
            // backups' Targets stripped (line 322-327 above already
            // ran) but the destination still in the list — orphan
            // state with no UI affordance to recover.
            wipeError ??= ex;
            _log.Error(ex, "Erase orchestration threw before wipe could complete: name={Name}", dest.Name);
        }

        // Reset run state on every backup that referenced this
        // destination — the data is gone, so showing "Last successful
        // run on date X" against a now-empty destination is misleading.
        // Per-source size cache + verify state are reset for the same
        // reason. The user explicitly asked: "invalidate the status
        // of the backup writing to this destination so it becomes
        // like when it was never run."
        if (!detached) await DetachDestination();

        async Task DetachDestination()
        {
            var affected = usedBy.ToHashSet(StringComparer.OrdinalIgnoreCase);
            var removed = row.Id;
            await ServiceLocator.Config.UpdateAsync(cfg =>
            {
                cfg.Destinations.RemoveAll(x => x.Id == removed);
                foreach (var b in cfg.Backups)
                {
                    b.Targets.RemoveAll(t => t.DestinationId == dest.Id);
                    if (!affected.Contains(b.Name)) continue;
                    b.LastRunStatus = BackupRunStatus.NeverRun;
                    b.LastRunSummary = null;
                    b.LastRunStartUtc = null;
                    b.LastRunEndUtc = null;
                    b.LastSuccessUtc = null;
                    b.SourceLastSizeBytes.Clear();
                    b.LastVerifyUtc = null;
                    b.LastVerifyPass = null;
                    b.LastVerifySummary = null;
                }
            });
            detached = true;
            await Task.Run(() =>
            {
                var left = ServiceLocator.Config.Current.Destinations;
                try { ServiceLocator.Secrets.ForgetSignIn(dest, left); }
                catch (Exception ex) { _log.Warning(ex, "The removed destination's sign-in is still among the saved passwords: name={Name}", dest.Name); }
                RcloneConfigBuilder.ForgetUnused(left, dest);
            });
        }
        // Drop the per-destination wipe gate. Without this, a long-running
        // app accumulates a SemaphoreSlim per ever-deleted destination —
        // small but unbounded.
        ServiceLocator.Cleaner.ForgetWipeGate(dest.Id);
        _log.Information("Destination removed from config: name={Name}", dest.Name);

        // Surface partial-failure state so the user can decide whether
        // to clean up the remote by hand (Dropbox cloud paths in
        // particular — the cleaner tries to enumerate snapshot ids and
        // delete only known-owned folders; if enumeration fails it
        // skips the wipe rather than risk wiping foreign data).
        if (wipeError is not null)
        {
            // Post-action info dialog — no typing gate.
            await DestructiveConfirmWindow.ShowInfoAsync(owner,
                title: Tr.Get("Code_Destinations_RemovedFromBackspaceButStorage"),
                subtitle:
                    Tr.Format("Code_Destinations_IsGoneFromTheApp", dest.Name, wipeError.Message));
        }
        else if (report is not null && report.Errors.Count > 0)
        {
            await DestructiveConfirmWindow.ShowInfoAsync(owner,
                title: Tr.Get("Code_Destinations_RemovedFromBackspaceButCleanup"),
                subtitle:
                    Tr.Format("Code_Destinations_IsGoneFromTheApp2", dest.Name, string.Join(" · ", report.Errors)));
        }
        else if (report is not null)
        {
            await DestructiveConfirmWindow.ShowInfoAsync(owner,
                title: Tr.Format("Code_Destinations_Removed", dest.Name),
                subtitle: string.Join(" ", report.Notes));
        }
    }

    /// <summary>Prune from Destinations (U395, owner, 14 December 2026:
    /// "Wouldn't it make sense to have the prune button in Destinations? ...
    /// This pruning would apply to all backups using this destination"): the
    /// backup editor's Prune (keep only the latest revision) for every backup
    /// stored on this destination, one after the other.</summary>
    [RelayCommand]
    private async Task Prune(DestinationRow row)
    {
        var dest = ServiceLocator.Config.Current.Destinations.FirstOrDefault(d => d.Id == row.Id);
        if (dest is null) return;
        var owner = Owner();
        if (owner is null) return;

        var users = BackupsOn(dest, ServiceLocator.Config.Current.Backups);
        if (users.Count == 0)
        {
            await DestructiveConfirmWindow.ShowInfoAsync(owner,
                title: Tr.Get("Code_Destinations_NothingToPrune"),
                subtitle: Tr.Format("Code_Destinations_NoBackupIsStoredOn", dest.Name));
            return;
        }
        if (await RefusedOnThisComputerAsync(owner, dest)) return;
        // As for Edit and Delete: a backup writing there now finishes first.
        var running = users.Where(b => ServiceLocator.Orchestrator.IsRunning(b.Id)).Select(b => b.Name).ToList();
        if (running.Count > 0)
        {
            await DestructiveConfirmWindow.ShowInfoAsync(owner,
                title: Tr.Get("Code_Destinations_CantPruneABackupIs"),
                subtitle: Tr.Format("Code_Destinations_PruneOnceItHasFinished", dest.Name,
                    Tr.Plural("Code_Destinations_RunningBackups", running.Count), string.Join(", ", running)));
            return;
        }

        var names = string.Join(", ", users.Select(b => "«" + b.Name + "»"));
        var dialog = new DestructiveConfirmWindow(
            title: Tr.Get("Code_BackupEditor_KeepOnlyTheLatestRevision"),
            subtitle: Tr.Format("Code_Destinations_AllEarlierRevisionsOfEveryBackup", dest.Name, names),
            confirmString: "OK",
            caseInsensitive: true);
        // Or the revisions of the last N days (U395).
        dialog.OfferAgeChoice(days => days is not { } d
            ? (Tr.Get("Code_BackupEditor_KeepOnlyTheLatestRevision"), Tr.Format("Code_Destinations_AllEarlierRevisionsOfEveryBackup", dest.Name, names))
            : (Tr.Format("Code_Prune_RemoveRevisionsOlderThan", Tr.Plural("Code_Prune_Days", d)),
               Tr.Format("Code_Destinations_RevisionsOfEveryBackupOlderThan", dest.Name, names, Tr.Plural("Code_Prune_Days", d))));
        var ok = await dialog.ShowDialog<bool>(owner);
        if (!ok) return;
        var olderThan = DestructiveConfirmWindow.OlderThanUtc(dialog.KeepDays, BackupEditorViewModel.PruneClock());

        var failures = new List<string>();
        try
        {
            await ErasingProgressWindow.RunAsync(owner, Tr.Format("Code_Destinations_Pruning", dest.Name), async (progress, ct) =>
            {
                using var maintenance = await ServiceLocator.Maintenance.AcquireAsync(
                    Tr.Format("Code_Destinations_Pruning", dest.Name), progress, cancelGracePeriod: null, ct);
                // The stored backups, read again: one removed meanwhile is skipped.
                failures.AddRange(await PruneEveryBackupAsync(dest, BackupsOn(dest, ServiceLocator.Config.Current.Backups),
                    ServiceLocator.Engine, progress, ct, olderThan));
            });
        }
        catch (Exception ex)
        {
            _log.Error(ex, "Prune of destination {Name} stopped", dest.Name);
            failures.Add(ex.Message);
        }
        if (failures.Count > 0)
            await DestructiveConfirmWindow.ShowInfoAsync(owner,
                title: Tr.Get("Code_BackupEditor_CouldNotFinishFreeingSpace2"),
                subtitle: Tr.Format("Code_BackupEditor_OpenActivityLogsForDetails", Tr.Shown(string.Join(" · ", failures))));
    }

    /// <summary>The backups with a target on this destination, in the order of Backups.</summary>
    internal static List<Backup> BackupsOn(Destination dest, IEnumerable<Backup> backups)
        => backups.Where(b => b.Targets.Any(t => t.DestinationId == dest.Id)).ToList();

    /// <summary>Keeps only the latest revision of each source of every backup
    /// on <paramref name="dest"/>, then frees their space once for all of them.
    /// One that fails does not stop the others: returns what failed, one line
    /// per backup.</summary>
    internal static async Task<List<string>> PruneEveryBackupAsync(Destination dest, IReadOnlyList<Backup> backups,
        IBackupEngine engine, IProgress<string> progress, System.Threading.CancellationToken ct, DateTime? olderThanUtc = null)
    {
        var failures = new List<string>();
        var repositories = new Dictionary<string, (Backup Backup, bool Removed)>(StringComparer.Ordinal);
        for (var i = 0; i < backups.Count; i++)
        {
            var backup = backups[i];
            progress.Report(Tr.Format("Code_Destinations_PruningBackupOf", backup.Name, i + 1, backups.Count));
            foreach (var target in backup.Targets.Where(t => t.DestinationId == dest.Id))
            foreach (var source in backup.SourcePaths)
            {
                repositories.TryAdd(target.StorageName, (backup, false));
                ct.ThrowIfCancellationRequested();
                try
                {
                    var result = await engine.PruneToLatestAsync(backup, source, dest, target.StorageName, ct, olderThanUtc);
                    if (result.Status != BackupRunStatus.Success)
                        failures.Add($"«{backup.Name}»: {result.Summary ?? Tr.Get("Code_BackupEditor_CouldNotFinishFreeingSpace")}");
                    if (result.SnapshotsRemoved > 0) repositories[target.StorageName] = (backup, true);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    failures.Add($"«{backup.Name}»: {ex.Message}");
                }
            }
        }
        foreach (var (storage, (backup, removed)) in repositories)
        {
            ct.ThrowIfCancellationRequested();
            try { await StorageCleaner.FreeSpaceAsync(engine, backup, dest, storage, removed, ct, progress,
                backups.Where(b => b.Targets.Any(t => t.DestinationId == dest.Id && t.StorageName == storage))); }
            catch (Exception ex) when (ex is not OperationCanceledException) { failures.Add($"«{backup.Name}»: {ex.Message}"); }
        }
        return failures;
    }

    /// <summary>On a computer that only restores (U306), what another
    /// computer's backups stored is not erased or pruned from here, as those
    /// backups can't be changed from Backups (U463). A destination none of
    /// them uses can go.</summary>
    private static async Task<bool> RefusedOnThisComputerAsync(Avalonia.Controls.Window owner, Destination dest)
    {
        if (ComputerClaim.OtherComputer() is not { } other || BackupsOn(dest, ServiceLocator.Config.Current.Backups).Count == 0) return false;
        await DestructiveConfirmWindow.ShowInfoAsync(owner, Tr.Get("Code_Backups_ThisComputerOnlyRestores"),
            Tr.Format("Code_Backups_BacksUpFromTheseSettings2", other));
        return true;
    }

    /// <summary>Tests: the window the page's dialogs open over (headless tests have no main window).</summary>
    internal static Func<Avalonia.Controls.Window?>? OwnerForTests;

    private static Avalonia.Controls.Window? Owner()
    {
        if (OwnerForTests is { } forTests) return forTests();
        if (Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime l)
            return l.MainWindow;
        return null;
    }
}

public sealed partial class DestinationRow : ObservableObject
{
    public string Id { get; }
    [ObservableProperty] private string _name;
    [ObservableProperty] private string _kind;
    [ObservableProperty] private string _url;
    [ObservableProperty] private string _kindGlyph;

    public DestinationRow(Destination d)
    {
        Id = d.Id;
        _name = d.Name;
        _kind = Humanize(d.Kind);
        _url = UrlOf(d);
        _kindGlyph = GlyphFor(d.Kind);
    }

    /// <summary>
    /// True iff every visible field on <paramref name="row"/> still
    /// matches the underlying destination — used by the diff-merge in
    /// <see cref="DestinationsViewModel.Refresh"/> to decide whether
    /// the existing row instance can be kept (preserving any per-row
    /// UI state) or must be replaced by a new one. Compares the same
    /// projections the constructor sets.
    /// </summary>
    // An external drive by its name, as on the cards (U276, U284): the letter
    // saved with it is the one it had when it was picked.
    private static string UrlOf(Destination d) => d.Kind == DestinationKind.ExternalDrive ? d.ShownLocation : d.BuildStorageUrl();

    public static bool HasSameFields(DestinationRow row, Destination d) =>
        string.Equals(row.Name, d.Name, StringComparison.Ordinal)
        && string.Equals(row.Kind, Humanize(d.Kind), StringComparison.Ordinal)
        && string.Equals(row.Url, UrlOf(d), StringComparison.Ordinal)
        && string.Equals(row.KindGlyph, GlyphFor(d.Kind), StringComparison.Ordinal);

    /// <summary>
    /// Resource key for the PathIcon used in the kind-glyph badge. The
    /// corresponding StreamGeometry lives in Themes/Icons.axaml.
    /// </summary>
    private static string GlyphFor(DestinationKind k) => k switch
    {
        DestinationKind.LocalFolder       => "Icon.Folder",
        DestinationKind.ExternalDrive     => "Icon.HardDrive",
        DestinationKind.NetworkShare      => "Icon.Network",
        DestinationKind.DropboxAppScoped  => "Icon.Cloud",
        DestinationKind.DropboxFullAccess => "Icon.Cloud",
        DestinationKind.OneDrivePersonal  => "Icon.Cloud",
        DestinationKind.OneDriveBusiness  => "Icon.Cloud",
        DestinationKind.GoogleDrive       => "Icon.Cloud",
        DestinationKind.S3Compatible      => "Icon.Database",
        _                                 => "Icon.Folder",
    };

    private static string Humanize(DestinationKind k) => k switch
    {
        DestinationKind.LocalFolder       => Tr.Get("Code_Destinations_LocalFolder"),
        DestinationKind.ExternalDrive     => Tr.Get("Code_Destinations_ExternalDrive"),
        DestinationKind.NetworkShare      => Tr.Get("Code_Destinations_NetworkShare"),
        DestinationKind.DropboxAppScoped  => Tr.Get("Code_Destinations_DropboxAppScoped"),
        DestinationKind.DropboxFullAccess => Tr.Get("Code_Destinations_DropboxFullAccess"),
        DestinationKind.OneDrivePersonal  => "OneDrive",
        DestinationKind.OneDriveBusiness  => Tr.Get("Code_Destinations_OneDriveForBusiness"),
        DestinationKind.GoogleDrive       => Tr.Get("Code_Destinations_GoogleDrive"),
        DestinationKind.S3Compatible      => "S3-compatible",
        _                                  => k.ToString(),
    };
}
