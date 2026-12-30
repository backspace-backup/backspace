using System;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Threading;
using Backspace.Models;
using Backspace.Services;
using Backspace.Views;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Backspace.Localization;

namespace Backspace.ViewModels;

/// <summary>One update controller for the application. An automatic check
/// installs what it finds once nothing runs, unless turned off (U317); with it
/// off, or after a check you start, download and restart follow your action.</summary>
public sealed partial class WindowsUpdateViewModel : ViewModelBase, IDisposable
{
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromMinutes(30) };
    private readonly HttpClient _http;
    private readonly Func<Action, Task<bool>> _requestRestart;

    /// <summary>What to do when work runs as the update is ready (U238).</summary>
    internal enum BusyChoice { NotNow, WhenFinished, StopNow }

    /// <summary>What runs now, in words ("«local_c» backup"); empty when nothing does. Replaceable in tests.</summary>
    internal Func<Task<System.Collections.Generic.IReadOnlyList<string>>> RunningWork { get; set; } = MainWindow.DescribeRunningWorkAsync;
    /// <summary>Stops what runs, for the update. Replaceable in tests.</summary>
    internal Func<Task> StopWork { get; set; } = MainWindow.StopWorkForUpdateAsync;
    /// <summary>Undoes what <see cref="StopWork"/> held back, when you choose
    /// not to update after all (U322). Replaceable in tests.</summary>
    internal Action ResumeWork { get; set; } = MainWindow.ResumeAfterUpdateAbandoned;
    /// <summary>Asks what to do while work runs. Replaceable in tests.</summary>
    internal Func<System.Collections.Generic.IReadOnlyList<string>, string, Task<BusyChoice>> AskWhenBusy { get; set; } = AskAsync;
    internal static TimeSpan WaitPoll = TimeSpan.FromSeconds(5);
    private CancellationTokenSource? _waiting;

    /// <summary>What it does now (U461); everything below about being busy
    /// reads it. Only <see cref="Move"/> changes it.</summary>
    public UpdateStep Step
    {
        get => _step;
        private set
        {
            if (!SetProperty(ref _step, value)) return;
            OnPropertyChanged(nameof(IsBusy));
            OnPropertyChanged(nameof(IsDownloading));
            OnPropertyChanged(nameof(IsWaitingForWork));
            OnPropertyChanged(nameof(ShowsStatus));
            OnPropertyChanged(nameof(CanCheck));
            OnPropertyChanged(nameof(CanDownload));
            OnPropertyChanged(nameof(CanSkip));
            CheckNowCommand.NotifyCanExecuteChanged();
            DownloadAndRestartCommand.NotifyCanExecuteChanged();
            SkipVersionCommand.NotifyCanExecuteChanged();
        }
    }
    private UpdateStep _step;
    /// <summary>The update waits for work to finish, then restarts by itself (U238).</summary>
    public bool IsWaitingForWork => Step == UpdateStep.Waiting;
    public bool IsBusy => Step is UpdateStep.Checking or UpdateStep.Downloading or UpdateStep.Restarting;
    public bool IsDownloading => Step == UpdateStep.Downloading;

    /// <summary>False, and nothing changes, when this step can't follow the
    /// one under way.</summary>
    private bool Move(UpdateStep to)
    {
        if (!UpdateSteps.Allowed(Step, to))
        {
            AppLogger.For<WindowsUpdateViewModel>().Debug("App updates is {Step}: {Next} does not start", Step, to);
            return false;
        }
        Step = to;
        return true;
    }

    /// <summary>Back to nothing under way. Unless Backspace is restarting,
    /// the work stopped for the update goes on: it stayed held until the
    /// next start when the restart failed (U461).</summary>
    private void Finish(bool restarting = false)
    {
        var from = Step;
        if (from == UpdateStep.Idle) return;
        Move(UpdateStep.Idle);
        if (!restarting && from is UpdateStep.Restarting or UpdateStep.Waiting) ResumeWork();
        ScheduleNext();
    }

    /// <summary>The status is something to act on: drawn as an amber notice.</summary>
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(ShowsStatus))] private bool _statusIsWarning;
    private WindowsUpdatePackage.Release? _release;
    private WindowsUpdatePackage.Plan? _prepared;
    private CancellationTokenSource? _operation;
    private Timer? _timer;
    private bool _started;
    private bool _disposed;
    private bool _loading;
    private DateTime _lastAttempt;
    /// <summary>When you called off the restart: the check that came due
    /// while it waited would bring the same update straight back.</summary>
    private DateTime? _calledOffAt;
    /// <summary>Windows, and since U245 Linux and macOS.</summary>
    /// <summary>The Microsoft Store edition is updated by the Store (U354).</summary>
    public bool Supported => (OperatingSystem.IsWindows() || OperatingSystem.IsLinux() || OperatingSystem.IsMacOS()) && !StoreEdition.IsPackaged;
    public string CurrentVersionText => Tr.Format("Code_Update_Backspace", WindowsUpdatePackage.CurrentVersion);
    public string[] Frequencies { get; } = { "Daily", "Weekly", "Monthly", "Never" };
    public bool InstallAvailable { get; }
    public string InstallExplanation { get; }
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(ChecksAutomatically))] private string _frequency = "Weekly";
    /// <summary>An update an automatic check finds is installed without
    /// asking, once nothing runs (U317, owner, 5 December 2026: "Otherwise non
    /// power users will never update").</summary>
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(CheckExplanation))] private bool _installAutomatically = true;
    public bool ChecksAutomatically => Frequency != "Never";
    /// <summary>Wherever this copy can install an update (Windows, macOS and
    /// Linux, U317: "Always ensure feature parity").</summary>
    public bool AutoInstallOffered => InstallAvailable;
    public string CheckExplanation => InstallAutomatically && AutoInstallOffered
        ? Tr.Get("Code_Update_BackspaceLooksForAStable")
        : Tr.Get("Code_Update_BackspaceTellsYouWhenA");
    /// <summary>The window is closed (Backspace in the tray): an automatic
    /// update reopens it there. Replaceable in tests. No window is there at
    /// all then: looked for as a hidden one, it was never closed, and no
    /// automatic update was ever installed (review, 30 December 2026, U463).
    /// A notification doesn't count.</summary>
    internal Func<bool> WindowClosed { get; set; } = () => Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop
        && desktop.Windows.All(w => !w.IsVisible || Equals(w.Tag, NotificationService.AlertTag));
    /// <summary>A backup is mounted: an automatic update waits (U317). Replaceable in tests.</summary>
    internal Func<bool> Mounted { get; set; } = () => ServiceLocator.SnapshotMounts?.HasMounts == true;
    private bool _automatic;
    [ObservableProperty] private string _restartNowLabel = Tr.Get("Code_Update_StopItAndRestartNow");
    [ObservableProperty] private string _status = Tr.Get("Code_Update_CheckForANewerVersion");
    [ObservableProperty] private string _notes = "";
    [ObservableProperty] private string _availableVersion = "";
    /// <summary>An update is offered: <see cref="_release"/>, set with it by <see cref="Offer"/>.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowsStatus), nameof(UpdateTitle), nameof(CanDownload), nameof(CanSkip))]
    [NotifyCanExecuteChangedFor(nameof(DownloadAndRestartCommand), nameof(SkipVersionCommand))]
    private bool _hasUpdate;
    [ObservableProperty] private double _progress;
    public bool CanCheck => Step == UpdateStep.Idle;

    private void Offer(WindowsUpdatePackage.Release? release)
    {
        _release = release;
        HasUpdate = release is not null;
        Notes = release is null ? "" : ReleaseNotes.Since(release.Notes, WindowsUpdatePackage.CurrentVersion);
        AvailableVersion = release is null ? "" : Tr.Format("Code_Update_UpdateTo", release.Version);
        Skipped = release is not null && ServiceLocator.Config.Current.Preferences.SkippedUpdateVersion == release.Version.ToString();
    }

    // ---- Sidebar indicator (U088) ----
    // Like a browser's update badge: the version shows whether it is up to
    // date or a newer one is waiting, and opens App updates when clicked.
    /// <summary>"available", "current" or "unknown" (never checked, or the check failed).</summary>
    public string FooterState
    {
        get
        {
            if (HasUpdate || NewerKnown() is not null) return "available";
            var prefs = ServiceLocator.Config?.Current?.Preferences;
            return prefs is not null && prefs.LastUpdateCheckUtc > DateTime.UtcNow.AddDays(-45) ? "current" : "unknown";
        }
    }
    public bool FooterUpdateAvailable => FooterState == "available";
    public bool FooterUpToDate => FooterState == "current";
    public string FooterTooltip => FooterState switch
    {
        "available" => Tr.Format("Code_Update_BackspaceIsAvailableClickTo", (NewerKnown() ?? "")),
        "current" => Tr.Format("Code_Update_UpToDateLastChecked", Tr.Shown(HumanFormat.Ago(ServiceLocator.Config.Current.Preferences.LastUpdateCheckUtc))),
        _ => Tr.Get("Code_Update_ClickToCheckForUpdates"),
    };

    private string? NewerKnown()
    {
        if (_release is { } release) return release.Version.ToString();
        var saved = ServiceLocator.Config?.Current?.Preferences.AvailableUpdateVersion;
        return Version.TryParse(saved, out var v) && v > WindowsUpdatePackage.CurrentVersion ? saved : null;
    }

    internal void RaiseFooter()
    {
        OnPropertyChanged(nameof(LastCheckedText));
        OnPropertyChanged(nameof(FooterState));
        OnPropertyChanged(nameof(FooterUpdateAvailable));
        OnPropertyChanged(nameof(FooterUpToDate));
        OnPropertyChanged(nameof(FooterTooltip));
    }

    public bool CanDownload => HasUpdate && Step == UpdateStep.Idle && InstallAvailable;

    // ---- Layout (U253, owner 15 November 2026: "make better use of the space
    // ... avoid redundant stuff and make it more intuitive where you have to
    // click") ----
    /// <summary>The update's own card says it is available, so the status line
    /// only shows when it says something else (checking, downloading, waiting,
    /// a problem).</summary>
    public bool ShowsStatus => !HasUpdate || Step != UpdateStep.Idle || StatusIsWarning;
    /// <summary>The update card's title.</summary>
    public string UpdateTitle => _release is { } r ? Tr.Format("Code_Update_Backspace2", r.Version, (Skipped ? Tr.Get("Code_Update_IsAvailableSkippedAutomaticChecks") : Tr.Get("Code_Update_IsAvailable"))) : "";
    /// <summary>This version was skipped: it can still be installed by hand.</summary>
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(UpdateTitle))] private bool _skipped;
    /// <summary>Under the version: when it was last checked.</summary>
    public string LastCheckedText
    {
        get
        {
            var at = ServiceLocator.Config?.Current?.Preferences.LastUpdateCheckUtc ?? DateTime.MinValue;
            return at > DateTime.UtcNow.AddYears(-5) ? Tr.Format("Code_Update_Checked", Tr.Shown(HumanFormat.Ago(at))) : Tr.Get("Code_Update_NotCheckedYet");
        }
    }
    public bool CanSkip => HasUpdate && Step == UpdateStep.Idle;

    public WindowsUpdateViewModel() : this(Http, RequestRestart) { }
    internal WindowsUpdateViewModel(HttpClient http, Func<Action, Task<bool>> restart, bool? installAvailable = null)
    {
        _http = http; _requestRestart = restart;
        var available = WindowsUpdateRuntime.CanInstall(out var why);
        InstallAvailable = installAvailable ?? available;
        InstallExplanation = InstallAvailable ? Tr.Get("Code_Update_YourSettingsStayInPlace") : why;
        _loading = true;
        Frequency = NormalizeFrequency(ServiceLocator.Config.Current.Preferences.UpdateCheckFrequency);
        InstallAutomatically = ServiceLocator.Config.Current.Preferences.InstallUpdatesAutomatically;
        _loading = false;
        try
        {
            var latest = DateTime.MinValue;
            foreach (var parent in new[] { WindowsUpdateRuntime.UpdatesFolder(WindowsUpdateRuntime.Root) })
            {
                var result = Path.Combine(parent, "result.json");
                if (!File.Exists(result) || new FileInfo(result).Length > 16384) continue;
                using var doc = JsonDocument.Parse(File.ReadAllText(result));
                if (!doc.RootElement.TryGetProperty("at", out var at) || !at.TryGetDateTime(out var date) || date < latest) continue;
                latest = date; Status = doc.RootElement.GetProperty("message").GetString() ?? Status;
            }
        }
        catch { }
    }
    internal static string NormalizeFrequency(string value) => value is "Daily" or "Weekly" or "Monthly" or "Never" ? value : "Weekly";
    internal static TimeSpan? Interval(string frequency) => frequency switch
    { "Daily" => TimeSpan.FromDays(1), "Weekly" => TimeSpan.FromDays(7), "Never" => null, _ => TimeSpan.FromDays(30) };
    partial void OnFrequencyChanged(string value)
    {
        if (_loading) return;
        SaveChoice(c => c.Preferences.UpdateCheckFrequency = NormalizeFrequency(value));
        if (_started) ScheduleNext();
    }
    partial void OnInstallAutomaticallyChanged(bool value)
    {
        if (_loading) return;
        SaveChoice(c => c.Preferences.InstallUpdatesAutomatically = value);
    }
    /// <summary>Saves a choice made here, off the window's thread; a failure
    /// is said on the card.</summary>
    private async void SaveChoice(Action<AppConfig> change)
    {
        try { await ServiceLocator.Config.UpdateAsync(change); }
        catch (Exception ex)
        {
            AppLogger.For<WindowsUpdateViewModel>().Error(ex, "The update settings could not be saved");
            Status = Tr.Format("Code_SettingsViewModel_SettingsWerentSavedYourChange", Tr.Shown(ex.Message));
            StatusIsWarning = true;
        }
    }
    partial void OnHasUpdateChanged(bool value) => RaiseFooter();

    public void Begin()
    {
        if (_started || !Supported || Environment.GetEnvironmentVariable("BACKSPACE_NO_UPDATE_CHECK") == "1") return;
        _started = true; ScheduleNext();
    }
    private void ScheduleNext()
    {
        _timer?.Dispose(); _timer = null;
        if (_disposed || !_started || Interval(Frequency) is not { } interval) return;
        var lastCheck = ServiceLocator.Config.Current.Preferences.LastUpdateCheckUtc;
        if (lastCheck > DateTime.UtcNow) lastCheck = DateTime.UtcNow;
        var due = lastCheck + interval;
        if (_lastAttempt != default && due < _lastAttempt.AddHours(1)) due = _lastAttempt.AddHours(1);
        if (_calledOffAt is { } at && due < at + interval) due = at + interval;
        var wait = due - DateTime.UtcNow;
        if (wait < TimeSpan.Zero) wait = TimeSpan.Zero;
        if (wait > TimeSpan.FromDays(30)) wait = TimeSpan.FromDays(30);
        _timer = new Timer(_ => Dispatcher.UIThread.Post(async () => await CheckAsync(false)), null, wait, Timeout.InfiniteTimeSpan);
    }

    [RelayCommand(CanExecute = nameof(CanCheck))]
    private Task CheckNow() => CheckAsync(true);

    internal async Task CheckAsync(bool manual)
    {
        // One due while something is under way comes after it (Finish).
        if (_disposed || !Move(UpdateStep.Checking)) return;
        Status = Tr.Get("Code_Update_CheckingGitHubForUpdates"); StatusIsWarning = false; _lastAttempt = DateTime.UtcNow;
        Offer(null);
        _operation = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, WindowsUpdatePackage.ApiUrl);
            request.Headers.UserAgent.ParseAdd("Backspace-Updater");
            request.Headers.Accept.ParseAdd("application/vnd.github+json");
            using var response = await _http.SendAsync(request, _operation.Token);
            if (response.StatusCode == HttpStatusCode.NotFound)
                Status = Tr.Get("Code_Update_ThereAreNoPublishedUpdates");
            else
            {
                response.EnsureSuccessStatusCode();
                Offer(WindowsUpdatePackage.ParseRelease(await response.Content.ReadAsStringAsync(_operation.Token), WindowsUpdatePackage.CurrentVersion));
                Status = _release is null ? Tr.Get("Code_Update_YoureUpToDate") : Tr.Format("Code_Update_BackspaceIsAvailable", _release.Version);
            }
            var available = _release?.Version.ToString() ?? "";
            await ServiceLocator.Config.UpdateAsync(c =>
            {
                c.Preferences.LastUpdateCheckUtc = DateTime.UtcNow;
                c.Preferences.AvailableUpdateVersion = available;
            });
            RaiseFooter();
            if (_release is { } release)
            {
                var skipped = Skipped;
                if (skipped && !manual) Status += Tr.Get("Code_Update_YouSkippedThisVersionYou");
                if (!manual && !skipped && InstallAutomatically && AutoInstallOffered)
                    Dispatcher.UIThread.Post(() => _ = InstallAutomaticallyAsync(release), DispatcherPriority.Background);
                else if (!manual && !skipped)
                    await ServiceLocator.Notifier.NotifyAsync(Tr.Get("Code_Update_ABackspaceUpdateIsAvailable"), Tr.Format("Code_Update_VersionOpenSettingsToRead", release.Version), NotificationSeverity.Info,
                        onClick: () => AppNavigator.OpenWindowThen(() => AppNavigator.Go(NavItem.Settings)));
            }
        }
        catch (OperationCanceledException) { Status = Tr.Get("Code_Update_TheUpdateCheckWasCancelled"); }
        catch (Exception ex) { Status = Tr.Format("Code_Update_CouldntCheckForUpdates", Tr.Shown(ex.Message)); }
        finally { _operation?.Dispose(); _operation = null; Finish(); }
    }

    [RelayCommand(CanExecute = nameof(CanDownload))]
    private async Task DownloadAndRestart()
    {
        if (_release is not { } release || !Move(UpdateStep.Downloading)) return;
        _automatic = false;
        Progress = 0;
        _operation = new CancellationTokenSource();
        try
        {
            var exe = WindowsUpdateRuntime.ProgramPath!;
            if (_prepared is null || _prepared.Version != release.Version.ToString())
            {
                if (_prepared is { Is: UpdatePlanState.Prepared } prior) WindowsUpdatePackage.SafeRemoveWork(prior.Root, prior.Work);
                Status = Tr.Get("Code_Update_DownloadingAndCheckingTheUpdate");
                _prepared = await WindowsUpdatePackage.DownloadAsync(_http, release, exe,
                    new Progress<double>(p => Progress = p * 100), _operation.Token);
            }
            _operation.Token.ThrowIfCancellationRequested();
            Status = Tr.Get("Code_Update_TheUpdateIsReadyChecking");
            StatusIsWarning = false;
            await RestartWhenPossibleAsync(release.Version.ToString());
        }
        // Said as a warning (U326): while an update is offered, a plain status
        // hides once the button is free again, so a failure looked like
        // nothing happening (the owner's 1.1.89 in Dropbox, 5 December 2026).
        catch (OperationCanceledException) { Status = Tr.Get("Code_Update_DownloadCancelledYourInstalledVersion"); StatusIsWarning = true; }
        catch (Exception ex)
        {
            Status = Tr.Format("Code_Update_TheUpdateWasNotInstalled", Tr.Shown(ex.Message));
            StatusIsWarning = true;
            AppLogger.For<WindowsUpdateViewModel>().Warning(ex, "The update to Backspace {Version} failed", release.Version);
        }
        finally { _operation?.Dispose(); _operation = null; if (!IsWaitingForWork) Finish(); }
    }
    /// <summary>An update an automatic check found (U317): downloaded, then
    /// installed once no backup, check, cleanup or restore runs and no backup
    /// is mounted. Nothing is stopped and nothing is asked; Cancel the restart
    /// keeps it downloaded for later.</summary>
    internal async Task InstallAutomaticallyAsync(WindowsUpdatePackage.Release release)
    {
        if (_disposed || !Move(UpdateStep.Downloading)) return;
        Progress = 0;
        _operation = new CancellationTokenSource();
        try
        {
            if (_prepared is null || _prepared.Version != release.Version.ToString())
            {
                if (_prepared is { Is: UpdatePlanState.Prepared } prior) WindowsUpdatePackage.SafeRemoveWork(prior.Root, prior.Work);
                Status = Tr.Format("Code_Update_DownloadingBackspaceToInstallIt", release.Version);
                _prepared = await WindowsUpdatePackage.DownloadAsync(_http, release, WindowsUpdateRuntime.ProgramPath!,
                    new Progress<double>(p => Progress = p * 100), _operation.Token);
            }
            AppLogger.For<WindowsUpdateViewModel>().Information("Backspace {Version} is downloaded; it installs once nothing runs", release.Version);
            _automatic = true;
            await StartWaitingAsync(release.Version.ToString());
        }
        catch (OperationCanceledException) { Status = Tr.Get("Code_Update_DownloadCancelledYourInstalledVersion"); StatusIsWarning = true; }
        catch (Exception ex)
        {
            Status = Tr.Format("Code_Update_TheUpdateWasNotInstalled", Tr.Shown(ex.Message));
            StatusIsWarning = true;
            AppLogger.For<WindowsUpdateViewModel>().Warning(ex, "The automatic update of Backspace {Version} failed", release.Version);
        }
        finally { _operation?.Dispose(); _operation = null; if (!IsWaitingForWork) Finish(); }
    }

    /// <summary>Restarts into the downloaded update, or, while work runs, says
    /// what runs and offers to wait for it or stop it (U238).</summary>
    internal async Task RestartWhenPossibleAsync(string version)
    {
        if (!Move(UpdateStep.Restarting)) return;
        var cancel = _operation?.Token ?? CancellationToken.None;
        try { await RestartOrAskAsync(version, cancel); }
        // Cancel, pressed while work stopped: it goes on.
        catch (OperationCanceledException) when (cancel.IsCancellationRequested) { SayItStays(); }
        finally { if (Step == UpdateStep.Restarting) Finish(); }
    }

    private void SayItStays()
    {
        _calledOffAt = DateTime.UtcNow;
        StatusIsWarning = false;
        Status = Tr.Get("Code_Update_TheUpdateStaysDownloadedChoose");
    }

    private async Task RestartOrAskAsync(string version, CancellationToken cancel)
    {
        if (!await TryRestartAsync())
        {
            cancel.ThrowIfCancellationRequested();
            // Something runs (U238): say what, and offer to wait for it or stop it.
            var running = await RunningWork();
            if (running.Count == 0)
            {
                Status = Tr.Format("Code_Update_BackspaceIsDownloadedButBackspace", version);
                StatusIsWarning = true;
            }
            else switch (await AskWhenBusy(running, version))
            {
                case BusyChoice.StopNow:
                    Status = Tr.Format("Code_Update_Stopping", Join(running));
                    await StopWork();
                    cancel.ThrowIfCancellationRequested();
                    if (!await TryRestartAsync()) await StartWaitingAsync(version);
                    break;
                case BusyChoice.WhenFinished:
                    await StartWaitingAsync(version);
                    break;
                default:
                    Status = Tr.Plural("Code_Update_BackspaceIsDownloadedAreStill", running.Count, version, Capitalize(Join(running)));
                    StatusIsWarning = true;
                    break;
            }
        }
    }

    /// <summary>Tests: an update already downloaded.</summary>
    internal void UsePrepared(WindowsUpdatePackage.Plan plan) => _prepared = plan;

    [RelayCommand] private void Cancel() => _operation?.Cancel();

    private async Task<bool> TryRestartAsync()
    {
        var plan = _prepared;
        if (plan is null) return false;
        // An automatic update doesn't close the window while you use it, nor
        // a backup you are browsing (U317); it reopens in the tray.
        if (_automatic && (Mounted() || !WindowClosed())) return false;
        var background = _automatic;
        if (!await _requestRestart(() => { plan.Background = background; WindowsUpdateRuntime.Pending = plan; })) return false;
        Finish(restarting: true);
        return true;
    }

    /// <summary>Waits for the work to finish, then restarts (U238).</summary>
    private async Task StartWaitingAsync(string version)
    {
        if (!Move(UpdateStep.Waiting)) return;
        _waiting?.Cancel();
        var waiting = _waiting = new CancellationTokenSource();
        StatusIsWarning = true;
        void Say(System.Collections.Generic.IReadOnlyList<string> running)
        {
            RestartNowLabel = running.Count > 0 ? Tr.Get("Code_Update_StopItAndRestartNow") : Tr.Get("Code_Update_RestartNow");
            Status = running.Count > 0 ? Tr.Format("Code_Update_WaitingForToFinishBackspace", Join(running), version)
                : _automatic && Mounted() ? Tr.Format("Code_Update_BackspaceIsDownloadedItRestarts", version)
                : _automatic && !WindowClosed() ? Tr.Format("Code_Update_BackspaceIsDownloadedItInstalls", version, (OperatingSystem.IsMacOS() ? Tr.Get("Code_Update_TheMenuBar") : Tr.Get("Code_Update_TheTray")))
                : Tr.Format("Code_Update_RestartingToBackspace", version);
        }
        System.Collections.Generic.IReadOnlyList<string> now;
        try { now = await RunningWork(); }
        catch (Exception ex) { AppLogger.For<WindowsUpdateViewModel>().Warning(ex, "What runs could not be asked; the update waits"); now = []; }
        // Cancelled while the background service was asked.
        if (waiting.IsCancellationRequested) return;
        Say(now);
        // What you chose to wait for (U322): once it has ended, work that
        // started meanwhile (a data check after the backup, the next
        // scheduled backup) is interrupted instead of waited for; it resumes
        // after the update. An automatic update waits for the window to
        // close too, so it never stops anything.
        var waitedFor = now.ToHashSet(StringComparer.Ordinal);
        _ = Task.Run(async () =>
        {
            var failed = false;
            try
            {
                while (!waiting.IsCancellationRequested)
                {
                    await Task.Delay(WaitPoll, waiting.Token);
                    bool restarted;
                    try { restarted = await Dispatcher.UIThread.InvokeAsync(async () =>
                    {
                        if (waiting.IsCancellationRequested) return true;
                        if (await TryRestartAsync()) return true;
                        var running = await RunningWork();
                        if (waiting.IsCancellationRequested) return true;
                        if (!_automatic && waitedFor.Count > 0 && running.Count > 0 && !running.Any(waitedFor.Contains))
                        {
                            AppLogger.For<WindowsUpdateViewModel>().Information("What the update waited for has ended; stopping what started since: {Work}", Join(running));
                            Status = Tr.Format("Code_Update_StoppingWhichStartedMeanwhile", Join(running));
                            await StopWork();
                            if (waiting.IsCancellationRequested)
                            {
                                // Called off while it stopped: that work goes
                                // on now, unless another try holds it (U461).
                                if (Step is not (UpdateStep.Restarting or UpdateStep.Waiting)) ResumeWork();
                                return true;
                            }
                            if (await TryRestartAsync()) return true;
                            waitedFor = (running = await RunningWork()).ToHashSet(StringComparer.Ordinal);
                            if (waiting.IsCancellationRequested) return true;
                        }
                        Say(running);
                        return false;
                    }); }
                    // One failed try ended the wait without a word, the page
                    // still saying it waited (U461). Logged once.
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        if (!failed) AppLogger.For<WindowsUpdateViewModel>().Warning(ex, "The update could not restart Backspace; trying again");
                        failed = true;
                        continue;
                    }
                    if (restarted) return;
                }
            }
            catch (OperationCanceledException) { }
        });
    }

    /// <summary>Stops waiting: the update stays downloaded.</summary>
    [RelayCommand]
    private void CancelWaiting()
    {
        if (!IsWaitingForWork) return;
        _waiting?.Cancel();
        _automatic = false;
        SayItStays();
        Finish();
    }

    /// <summary>Stops what runs now and restarts (U238).</summary>
    [RelayCommand]
    private async Task StopAndUpdate()
    {
        if (_release is not { } release || !IsWaitingForWork) return;
        // The wait ends here: it no longer restarts or stops anything meanwhile.
        _waiting?.Cancel();
        Move(UpdateStep.Restarting);
        // You chose now: the window and a mounted backup no longer hold it.
        _automatic = false;
        var operation = _operation = new CancellationTokenSource();
        try
        {
            if (await RunningWork() is { Count: > 0 } running) Status = Tr.Format("Code_Update_Stopping", Join(running));
            operation.Token.ThrowIfCancellationRequested();
            await StopWork();
            operation.Token.ThrowIfCancellationRequested();
            if (!await TryRestartAsync()) await StartWaitingAsync(release.Version.ToString());
        }
        catch (OperationCanceledException) when (operation.IsCancellationRequested) { SayItStays(); }
        catch (Exception ex)
        {
            Status = Tr.Format("Code_Update_TheUpdateWasNotInstalled", Tr.Shown(ex.Message));
            StatusIsWarning = true;
            AppLogger.For<WindowsUpdateViewModel>().Warning(ex, "The update to Backspace {Version} failed", release.Version);
        }
        finally { operation.Dispose(); _operation = null; if (Step == UpdateStep.Restarting) Finish(); }
    }

    internal static string Join(System.Collections.Generic.IReadOnlyList<string> items) => Tr.List(items);

    private static string Capitalize(string text) => text.Length == 0 || char.IsUpper(text[0]) || text[0] == '«' ? text : char.ToUpperInvariant(text[0]) + text[1..];

    private static async Task<BusyChoice> AskAsync(System.Collections.Generic.IReadOnlyList<string> running, string version)
    {
        var owner = Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime { MainWindow: { } window } ? window : null;
        var choice = await new UpdateBusyWindow(version, running).AskAsync(owner);
        return choice switch
        {
            UpdateBusyWindow.Choice.WhenDone => BusyChoice.WhenFinished,
            UpdateBusyWindow.Choice.StopNow => BusyChoice.StopNow,
            _ => BusyChoice.NotNow,
        };
    }
    [RelayCommand(CanExecute = nameof(CanSkip))]
    private void SkipVersion()
    {
        if (_release is not { } release) return;
        SaveChoice(c => c.Preferences.SkippedUpdateVersion = release.Version.ToString());
        Status = Tr.Format("Code_Update_SkippedVersionAutomaticChecksWont", release.Version);
        Skipped = true;
    }
    [RelayCommand]
    private void OpenReleaseNotes()
    {
        var url = _release?.Url ?? WindowsUpdatePackage.ReleasesUrl;
        if (!WindowsUpdatePackage.IsReleaseUrl(url)) return;
        try { using var process = Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); }
        // Hidden as a plain status while an update is offered (as in U326).
        catch (Exception ex) { Status = Tr.Format("Code_Update_CouldntOpenTheReleasePage", Tr.Shown(ex.Message)); StatusIsWarning = true; }
    }
    private static async Task<bool> RequestRestart(Action prepare) => Application.Current is App app && await app.TryQuitForUpdateAsync(prepare);
    public void Dispose() { _disposed = true; _timer?.Dispose(); _operation?.Cancel(); _waiting?.Cancel(); }
}
