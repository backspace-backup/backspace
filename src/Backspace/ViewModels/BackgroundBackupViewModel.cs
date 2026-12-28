using System;
using System.Threading.Tasks;
using Backspace.Services;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Backspace.Localization;

namespace Backspace.ViewModels;

public sealed partial class BackgroundBackupViewModel : ViewModelBase
{
    internal static string RunAllTheTime => Tr.Get("Code_BackgroundBackup_AllowAdministratorAccess");
    private readonly IBackgroundBackupSetup _setup;
    private long _generation;
    /// <summary>Not in the Microsoft Store edition yet (U354): its package
    /// must declare the service, and Microsoft grant it.</summary>
    public bool Supported => (OperatingSystem.IsWindows() || OperatingSystem.IsLinux() || OperatingSystem.IsMacOS()) && !StoreEdition.IsPackaged;

    /// <summary>Who asks for approval: Windows, or a password prompt on macOS
    /// and Linux (U332).</summary>
    private static string Approve => OperatingSystem.IsWindows() ? Tr.Get("Code_BackgroundBackup_WindowsAsksForApproval") : OperatingSystem.IsMacOS() ? Tr.Get("Code_BackgroundBackup_MacOSAsksForYourPassword") : Tr.Get("Code_BackgroundBackup_TheSystemAsksForYour");
    public string RemoveHint => Tr.Format("Code_BackgroundBackup_YourBackupsHistoryAndSign", Approve);
    private static bool Win => OperatingSystem.IsWindows();
    internal static string OnTitle => Win ? Tr.Get("Code_BackgroundBackup_FilesInUseAreIncluded") : Tr.Get("Code_BackgroundBackup_BackupsRunEvenWhenYoure");
    internal static string OffTitle => Win ? Tr.Get("Code_BackgroundBackup_FilesThatAreOpenMay") : Tr.Get("Code_BackgroundBackup_BackupsRunOnlyWhileYoure");
    private static string PromptStep => Win ? Tr.Get("Code_BackgroundBackup_ApproveTheWindowsPrompt") : Tr.Get("Code_BackgroundBackup_EnterYourPasswordWhenAsked");
    [ObservableProperty] private string _title = Tr.Get("Code_BackgroundBackup_CheckingAdministratorAccess");
    [ObservableProperty] private string _detail = "";
    /// <summary>"ok" once files in use are included, otherwise "warn".</summary>
    [ObservableProperty, NotifyPropertyChangedFor(nameof(FilesInUseIncluded)), NotifyPropertyChangedFor(nameof(NeedsAttention))]
    private string _statusClass = "warn";
    public bool FilesInUseIncluded => StatusClass == "ok";
    /// <summary>Settings opens its Administrator access section only while
    /// something needs doing or is in progress; once access is on it stays
    /// collapsed, with Remove access inside (U027, 29 October 2026).</summary>
    public bool NeedsAttention => StatusClass != "ok" || IsBusy || !string.IsNullOrEmpty(Error) || !string.IsNullOrEmpty(ShareSignInNotice) || !string.IsNullOrEmpty(SnapshotModuleOffer);
    /// <summary>Linux (U338): what snapshots of ext4 and xfs without LVM need,
    /// where a backup's source is on such a disk and blksnap isn't installed,
    /// or the restart that finishes it. Empty hides it.</summary>
    [ObservableProperty, NotifyPropertyChangedFor(nameof(NeedsAttention))] private string _snapshotModuleOffer = "";
    [ObservableProperty, NotifyCanExecuteChangedFor(nameof(InstallSnapshotModuleCommand))] private bool _canInstallSnapshotModule;
    /// <summary>Test-only: the module's state, in place of this computer's.</summary>
    internal static Func<(bool Available, string? MokPassword, System.Collections.Generic.IReadOnlyList<string> Sources)>? SnapshotModuleOverride { get; set; }
    /// <summary>With access on, the network shares the service can't sign in
    /// to (U171). Empty hides it.</summary>
    [ObservableProperty, NotifyPropertyChangedFor(nameof(NeedsAttention))] private string _shareSignInNotice = "";
    [ObservableProperty] private string _actionText = RunAllTheTime;
    /// <summary>One line under the action button, for example that Windows
    /// will ask for approval. Empty hides it.</summary>
    [ObservableProperty] private string _actionHint = "";
    /// <summary>True once the background service is set up, whether or
    /// not its latest settings still need approval.</summary>
    [ObservableProperty] private bool _isOn;
    /// <summary>Why the last attempt to apply saved changes failed; null when
    /// none failed. Busy is not a failure: it is retried after the run.</summary>
    private string? _applyFailure;
    /// <summary>Outcome of the last quiet apply, for callers that retry.</summary>
    internal QuietApplyResult? LastQuietResult { get; private set; }
    /// <summary>Access is on but saved changes wait for one approval.</summary>
    [ObservableProperty] private bool _changesPending;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(NeedsAttention))] private string _error = "";
    /// <summary>True when the last Apply ended because the person cancelled
    /// Windows' prompt. Nothing failed, so callers need not show an error.</summary>
    [ObservableProperty] private bool _lastApplyCancelled;
    /// <summary>It was set up and a system upgrade removed it (U434).</summary>
    internal bool Lost { get; private set; }
    /// <summary>Access is off and one Windows approval would turn it on.</summary>
    public bool CanOffer => Supported && !IsOn && HasAction && ActionText == RunAllTheTime;
    /// <summary>What the card does now (U461). Only <see cref="Begin"/> and
    /// <see cref="End"/> change it.</summary>
    public AccessStep Step
    {
        get => _step;
        private set
        {
            if (!SetProperty(ref _step, value)) return;
            OnPropertyChanged(nameof(IsBusy));
            OnPropertyChanged(nameof(CanApply));
            OnPropertyChanged(nameof(NeedsAttention));
            ApplyCommand.NotifyCanExecuteChanged();
            RemoveCommand.NotifyCanExecuteChanged();
            InstallSnapshotModuleCommand.NotifyCanExecuteChanged();
        }
    }
    private AccessStep _step;
    public bool IsBusy => Step != AccessStep.Idle;
    private TaskCompletionSource _ended = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>False when another step is under way: one at a time.</summary>
    private bool Begin(AccessStep step)
    {
        if (!AccessSteps.Allowed(Step, step))
        {
            AppLogger.For<BackgroundBackupViewModel>().Information("Administrator access is {Step}: {Next} does not start", Step, step);
            return false;
        }
        // What was being read before this step says nothing about it.
        ++_generation;
        _ended = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Step = step;
        return true;
    }

    private void End()
    {
        Step = AccessStep.Idle;
        _ended.TrySetResult();
    }

    [ObservableProperty, NotifyPropertyChangedFor(nameof(CanApply)), NotifyCanExecuteChangedFor(nameof(ApplyCommand))]
    private bool _hasAction;
    public bool CanApply => HasAction && !IsBusy;
    [ObservableProperty, NotifyCanExecuteChangedFor(nameof(RemoveCommand))] private bool _canRemove;
    private bool CanRemoveNow => CanRemove && !IsBusy;
    private bool CanInstallModuleNow => CanInstallSnapshotModule && !IsBusy;

    public BackgroundBackupViewModel() : this(DefaultSetup()) { }
    internal BackgroundBackupViewModel(IBackgroundBackupSetup setup) => _setup = setup;

    /// <summary>Test-only: the website screenshots run inside the test host,
    /// which is not a portable Backspace.exe and would otherwise show a setup
    /// error instead of the normal first-run state.</summary>
    internal static Func<IBackgroundBackupSetup>? SetupOverride { get; set; }

    internal static IBackgroundBackupSetup DefaultSetup()
    {
        if (SetupOverride is { } setupOverride) return setupOverride();
#if WINDOWS
        return new Services.Platform.Windows.WindowsBackgroundBackupSetup();
#endif
        if ((OperatingSystem.IsLinux() || OperatingSystem.IsMacOS()) && Environment.ProcessPath is { } executable)
            return new Services.Platform.Unix.UnixBackgroundBackupSetup(executable);
        return new UnavailableBackgroundBackupSetup();
    }

    [RelayCommand]
    public async Task RefreshAsync()
    {
        // The step under way says what it does, and looks when it ends: the
        // status before it came back over "Setting up" (U461).
        if (IsBusy) return;
        var generation = ++_generation;
        try
        {
            var state = await _setup.InspectAsync();
            if (generation != _generation) return;
            // Three things a person needs to know: when schedules run, what
            // to do if something is unfinished, and why this folder cannot
            // do more. Everything else stays out of this card.
            // Say what it means for the person's files, not which permission
            // is set (U027, 29 October 2026).
            // Saved changes are applied without a prompt (U043): only a
            // failure to apply them needs the person's attention.
            var applying = state.State == BackgroundBackupState.ChangesPending && _applyFailure is null;
            Title = state.State switch
            {
                BackgroundBackupState.Ready => OnTitle,
                BackgroundBackupState.ChangesPending => applying ? OnTitle : Tr.Get("Code_BackgroundBackup_YourLatestChangesArentApplied"),
                BackgroundBackupState.SetupPending => Tr.Get("Code_BackgroundBackup_SetupIsntFinished"),
                _ => state.Lost ? Tr.Get("Code_BackgroundBackup_BackspaceNeedsYourApprovalAgain") : OffTitle,
            };
            Lost = state.Lost;
            StatusClass = state.State == BackgroundBackupState.Ready || applying ? "ok" : "warn";
            IsOn = state.State is BackgroundBackupState.Ready or BackgroundBackupState.ChangesPending;
            ChangesPending = state.State == BackgroundBackupState.ChangesPending;
            Detail = applying ? Tr.Get("Code_BackgroundBackup_ApplyingYourLatestChangesTo")
                : state.State == BackgroundBackupState.ChangesPending ? _applyFailure! : state.Detail;
            if (state.State == BackgroundBackupState.Ready) Error = "";
            CanRemove = state.CanRemove;
            ShareSignInNotice = IsOn && ServiceLocator.Config.IsLoaded ? NetworkSharePath.ServiceSignInNotice(ServiceLocator.Config.Current) : "";
            await RefreshSnapshotModuleAsync();
            HasAction = state.State is BackgroundBackupState.Off or BackgroundBackupState.SetupPending
                || (state.State == BackgroundBackupState.ChangesPending && !applying);
            ActionText = state.State switch
            {
                BackgroundBackupState.ChangesPending => Tr.Get("Code_BackgroundBackup_TryAgain"),
                BackgroundBackupState.SetupPending => Tr.Get("Code_BackgroundBackup_FinishSetup"),
                _ => RunAllTheTime,
            };
            ActionHint = state.State == BackgroundBackupState.Off
                ? (Win ? Tr.Get("Code_BackgroundBackup_WindowsAsksYouToApprove") : OperatingSystem.IsMacOS() ? Tr.Get("Code_BackgroundBackup_MacOSAsksForYourPassword2") : Tr.Get("Code_BackgroundBackup_TheSystemAsksForYour2"))
                : HasAction && state.State != BackgroundBackupState.ChangesPending ? (Win ? Tr.Get("Code_BackgroundBackup_WindowsAsksForAdministratorApproval") : Approve) : "";
        }
        catch (Exception ex)
        {
            if (generation != _generation) return;
            Title = OffTitle;
            StatusClass = "warn";
            Detail = Tr.Format("Code_BackgroundBackup_BackspaceCouldNotCheckIts", Tr.Shown(ex.Message));
            HasAction = false;
            ChangesPending = false;
            CanRemove = false;
            ActionHint = "";
        }
    }

    internal static string MokSteps(string password) =>
        Tr.Format("Code_BackgroundBackup_RestartTheComputerToFinish", password);

    /// <summary>Linux only, and only with access on: the helper that uses the module is part of it.</summary>
    private async Task RefreshSnapshotModuleAsync()
    {
        if (!OperatingSystem.IsLinux() && SnapshotModuleOverride is null) { SnapshotModuleOffer = ""; CanInstallSnapshotModule = false; return; }
        try
        {
            var (available, mok, sources) = SnapshotModuleOverride is { } o ? o() : await Task.Run(() =>
            {
                var installed = Services.Platform.Unix.Blksnap.Available();
                var pending = Services.Platform.Unix.BlksnapInstaller.PendingMokPassword();
                var needing = !installed && ServiceLocator.Config.IsLoaded
                    ? Services.Platform.Unix.BlksnapInstaller.SourcesNeedingIt(ServiceLocator.Config.Current)
                    : (System.Collections.Generic.IReadOnlyList<string>)[];
                return (installed, pending, needing);
            });
            if (mok is not null && !available) { SnapshotModuleOffer = MokSteps(mok); CanInstallSnapshotModule = false; return; }
            if (available || sources.Count == 0 || !IsOn) { SnapshotModuleOffer = ""; CanInstallSnapshotModule = false; return; }
            SnapshotModuleOffer = Tr.Plural("Code_BackgroundBackup_BlksnapOffer", sources.Count, string.Join(", ", sources));
            CanInstallSnapshotModule = true;
        }
        catch (Exception ex) { AppLogger.For<BackgroundBackupViewModel>().Warning(ex, "Checking blksnap failed"); SnapshotModuleOffer = ""; CanInstallSnapshotModule = false; }
    }

    [RelayCommand(CanExecute = nameof(CanInstallModuleNow))]
    private async Task InstallSnapshotModuleAsync()
    {
        if (!Begin(AccessStep.InstallingModule)) return;
        CanInstallSnapshotModule = false; Error = "";
        SnapshotModuleOffer = Tr.Get("Code_BackgroundBackup_InstallingBlksnapEnterYourPassword");
        try
        {
            var outcome = await Services.Platform.Unix.BlksnapInstaller.InstallAsync();
            AppLogger.For<BackgroundBackupViewModel>().Information("blksnap installed: loaded {Loaded}, Secure Boot approval pending {Pending}", outcome.Loaded, outcome.MokPassword is not null);
            SnapshotModuleOffer = outcome.MokPassword is { } password ? MokSteps(password) : "";
        }
        catch (OperationCanceledException) { SnapshotModuleOffer = ""; }
        catch (Exception ex)
        {
            AppLogger.For<BackgroundBackupViewModel>().Warning(ex, "Installing blksnap failed");
            Error = Tr.Format("Code_BackgroundBackup_SnapshotSupportCouldntBeInstalled", Tr.Shown(ex.Message));
            SnapshotModuleOffer = "";
        }
        finally
        {
            End();
            var shown = SnapshotModuleOffer;
            await RefreshAsync();
            if (shown.Length > 0 && SnapshotModuleOffer.Length == 0) SnapshotModuleOffer = shown;
        }
    }

    /// <summary>Applies saved changes through the background service's
    /// settings task: no Windows prompt (U043). Only a setup made by an
    /// earlier version, which lacks that task, asks Windows once.</summary>
    internal Task ApplyChangesQuietlyAsync()
    {
        // Saving, a debounced change and Try again can overlap: they share one
        // attempt, which looks once more for what was saved after it began.
        if (_quiet is { IsCompleted: false }) { _askedAgain = true; return _quiet; }
        return _quiet = ApplyChangesQuietlyCoreAsync();
    }
    private Task? _quiet;
    private bool _askedAgain;

    /// <summary>Asks the setup itself, not this view's last refresh, which can
    /// lag behind a save, whether saved changes are waiting; applies them if so.</summary>
    internal async Task ApplyPendingChangesAsync()
    {
        if (await ChangesWaitAsync()) await ApplyChangesQuietlyAsync();
    }

    private async Task<bool> ChangesWaitAsync()
    {
        try { return (await _setup.InspectAsync()).State == BackgroundBackupState.ChangesPending; }
        catch (Exception) { return false; }
    }

    private async Task ApplyChangesQuietlyCoreAsync()
    {
        do
        {
            _askedAgain = false;
            // Saved during a setup or a removal: applied once it ends, unless
            // it took them along. Nothing did, and the card went on saying
            // "Applying your latest changes" (U461).
            var waited = IsBusy;
            while (IsBusy) await _ended.Task;
            if (waited && !await ChangesWaitAsync()) { await RefreshAsync(); return; }
            await ApplyChangesOnceAsync();
        } while (_askedAgain && await ChangesWaitAsync());
    }

    private async Task ApplyChangesOnceAsync()
    {
        if (!Begin(AccessStep.ApplyingChanges)) return;
        var outcome = new QuietApplyOutcome(QuietApplyResult.Failed);
        try
        {
            outcome = await _setup.ApplyChangesQuietlyAsync();
            _applyFailure = outcome.Result == QuietApplyResult.Failed
                ? outcome.Reason ?? Tr.Get("Code_BackgroundBackup_YourSavedSettingsAreKept") : null;
        }
        catch (Exception ex) { _applyFailure = ex.Message; AppLogger.For<BackgroundBackupViewModel>().Warning(ex, "Applying saved settings to the background service failed"); }
        finally { LastQuietResult = outcome.Result; End(); await RefreshAsync(); }
        AppLogger.For<BackgroundBackupViewModel>().Information("Applying saved settings to the background service: {Result} {Reason}", outcome.Result, outcome.Reason ?? "");
        if (outcome.Result == QuietApplyResult.NeedsApproval) await ElevatedApplyAsync();
    }

    [RelayCommand(CanExecute = nameof(CanApply))]
    private async Task ApplyAsync()
    {
        if (ChangesPending) { await ApplyChangesQuietlyAsync(); return; }
        await ElevatedApplyAsync();
    }

    private async Task ElevatedApplyAsync()
    {
        if (!Begin(AccessStep.SettingUp)) return;
        LastApplyCancelled = false;
        // The service gets this computer's key to the saved passwords: they
        // must be open here first (U153). Without a vault nothing is asked.
        if (!await VaultGate.EnsureReadableAsync(Tr.Get("Code_BackgroundBackup_TheBackgroundServiceUsesYour")))
        {
            Error = Tr.Get("Code_BackgroundBackup_AdministratorAccessWasntSetUp");
            End();
            return;
        }
        Error = ""; ActionHint = "";
        Title = Tr.Get("Code_BackgroundBackup_SettingUp");
        Detail = Tr.Format("Code_BackgroundBackup_ToContinue", PromptStep);
        try { await _setup.ApplyAsync(); }
        catch (OperationCanceledException ex) { Error = ex.Message; LastApplyCancelled = true; }
        catch (Exception ex) { Error = ex.Message; }
        finally { End(); await RefreshAsync(); }
    }

    [RelayCommand(CanExecute = nameof(CanRemoveNow))]
    private async Task RemoveAsync()
    {
        if (!Begin(AccessStep.Removing)) return;
        Error = ""; LastApplyCancelled = false;
        Title = Tr.Get("Code_BackgroundBackup_RemovingAccess");
        Detail = Tr.Format("Code_BackgroundBackup_YourBackupsHistoryAndSign2", PromptStep);
        string? failure = null;
        try { await _setup.RemoveAsync(); }
        catch (Exception ex) { failure = ex.Message; }
        finally
        {
            End();
            await RefreshAsync();
            // Access still on after a cancelled or failed removal: the status
            // reads as before, and the reason stays visible.
            if (failure is not null) Error = failure;
        }
    }
}
