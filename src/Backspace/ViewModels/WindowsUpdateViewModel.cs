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
using Backspace.Services;
using Backspace.Views;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace Backspace.ViewModels;

/// <summary>One update controller for the application. An automatic check
/// installs what it finds once nothing runs, unless turned off (U317); with it
/// off, or after a check you start, download and restart follow your action.</summary>
public sealed partial class WindowsUpdateViewModel : ViewModelBase, IDisposable
{
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromMinutes(30) };
    private readonly HttpClient _http;
    private readonly Func<Action, bool> _requestRestart;

    /// <summary>What to do when work runs as the update is ready (U238).</summary>
    internal enum BusyChoice { NotNow, WhenFinished, StopNow }

    /// <summary>What runs now, in words ("«local_c» backup"); empty when nothing does. Replaceable in tests.</summary>
    internal Func<System.Collections.Generic.IReadOnlyList<string>> RunningWork { get; set; } = MainWindow.DescribeRunningWork;
    /// <summary>Stops what runs, for the update. Replaceable in tests.</summary>
    internal Func<Task> StopWork { get; set; } = MainWindow.StopWorkForUpdateAsync;
    /// <summary>Undoes what <see cref="StopWork"/> held back, when you choose
    /// not to update after all (U322). Replaceable in tests.</summary>
    internal Action ResumeWork { get; set; } = MainWindow.ResumeAfterUpdateAbandoned;
    /// <summary>Asks what to do while work runs. Replaceable in tests.</summary>
    internal Func<System.Collections.Generic.IReadOnlyList<string>, string, Task<BusyChoice>> AskWhenBusy { get; set; } = AskAsync;
    internal static TimeSpan WaitPoll = TimeSpan.FromSeconds(5);
    private CancellationTokenSource? _waiting;

    /// <summary>The update waits for work to finish, then restarts by itself (U238).</summary>
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(ShowsStatus))] private bool _isWaitingForWork;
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
    /// <summary>Windows, and since U245 Linux and macOS.</summary>
    /// <summary>The Microsoft Store edition is updated by the Store (U354).</summary>
    public bool Supported => (OperatingSystem.IsWindows() || OperatingSystem.IsLinux() || OperatingSystem.IsMacOS()) && !StoreEdition.IsPackaged;
    public string CurrentVersionText => "Backspace " + WindowsUpdatePackage.CurrentVersion;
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
        ? "Backspace looks for a stable release and installs it as described below."
        : "Backspace tells you when a stable release is out. You choose when to restart.";
    /// <summary>The window is closed (Backspace in the tray): an automatic
    /// update reopens it there. Replaceable in tests.</summary>
    internal Func<bool> WindowClosed { get; set; } = () => Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime { MainWindow: { IsVisible: false } };
    /// <summary>A backup is mounted: an automatic update waits (U317). Replaceable in tests.</summary>
    internal Func<bool> Mounted { get; set; } = () => ServiceLocator.SnapshotMounts?.HasMounts == true;
    private bool _automatic;
    [ObservableProperty] private string _restartNowLabel = "Stop it and restart now";
    [ObservableProperty] private string _status = "Check for a newer version whenever you like.";
    [ObservableProperty] private string _notes = "";
    [ObservableProperty] private string _availableVersion = "";
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(ShowsStatus))] [NotifyPropertyChangedFor(nameof(UpdateTitle))] private bool _hasUpdate;
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(ShowsStatus))] private bool _isBusy;
    [ObservableProperty] private bool _isDownloading;
    [ObservableProperty] private double _progress;
    public bool CanCheck => !IsBusy;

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
        "available" => "Backspace " + (NewerKnown() ?? "") + " is available. Click to read what changed and update.",
        "current" => "Up to date. Last checked " + HumanFormat.Ago(ServiceLocator.Config.Current.Preferences.LastUpdateCheckUtc) + ". Click to check again.",
        _ => "Click to check for updates.",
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

    public bool CanDownload => HasUpdate && !IsBusy && InstallAvailable && !IsWaitingForWork;

    // ---- Layout (U253, owner 15 November 2026: "make better use of the space
    // ... avoid redundant stuff and make it more intuitive where you have to
    // click") ----
    /// <summary>The update's own card says it is available, so the status line
    /// only shows when it says something else (checking, downloading, waiting,
    /// a problem).</summary>
    public bool ShowsStatus => !HasUpdate || IsBusy || IsWaitingForWork || StatusIsWarning;
    /// <summary>The update card's title.</summary>
    public string UpdateTitle => _release is { } r ? "Backspace " + r.Version + (Skipped ? " is available · skipped, automatic checks won’t mention it" : " is available") : "";
    /// <summary>This version was skipped: it can still be installed by hand.</summary>
    [ObservableProperty] [NotifyPropertyChangedFor(nameof(UpdateTitle))] private bool _skipped;
    /// <summary>Under the version: when it was last checked.</summary>
    public string LastCheckedText
    {
        get
        {
            var at = ServiceLocator.Config?.Current?.Preferences.LastUpdateCheckUtc ?? DateTime.MinValue;
            return at > DateTime.UtcNow.AddYears(-5) ? "Checked " + HumanFormat.Ago(at) : "Not checked yet";
        }
    }
    public bool CanSkip => HasUpdate && !IsBusy;

    public WindowsUpdateViewModel() : this(Http, RequestRestart) { }
    internal WindowsUpdateViewModel(HttpClient http, Func<Action, bool> restart, bool? installAvailable = null)
    {
        _http = http; _requestRestart = restart;
        var available = WindowsUpdateRuntime.CanInstall(out var why);
        InstallAvailable = installAvailable ?? available;
        InstallExplanation = InstallAvailable ? "Your settings stay in place. Mounted snapshots close when Backspace restarts." : why;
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
        ServiceLocator.Config.Update(c => c.Preferences.UpdateCheckFrequency = NormalizeFrequency(value));
        if (_started) ScheduleNext();
    }
    partial void OnInstallAutomaticallyChanged(bool value)
    {
        if (_loading) return;
        ServiceLocator.Config.Update(c => c.Preferences.InstallUpdatesAutomatically = value);
    }
    partial void OnIsBusyChanged(bool value) => UpdateButtons();
    partial void OnIsWaitingForWorkChanged(bool value) => UpdateButtons();
    partial void OnHasUpdateChanged(bool value) { UpdateButtons(); RaiseFooter(); }
    private void UpdateButtons()
    {
        OnPropertyChanged(nameof(CanCheck)); OnPropertyChanged(nameof(CanDownload)); OnPropertyChanged(nameof(CanSkip));
        CheckNowCommand.NotifyCanExecuteChanged(); DownloadAndRestartCommand.NotifyCanExecuteChanged(); SkipVersionCommand.NotifyCanExecuteChanged();
    }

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
        var wait = due - DateTime.UtcNow;
        if (wait < TimeSpan.Zero) wait = TimeSpan.Zero;
        if (wait > TimeSpan.FromDays(30)) wait = TimeSpan.FromDays(30);
        _timer = new Timer(_ => Dispatcher.UIThread.Post(async () => await CheckAsync(false)), null, wait, Timeout.InfiniteTimeSpan);
    }

    [RelayCommand(CanExecute = nameof(CanCheck))]
    private Task CheckNow() => CheckAsync(true);

    internal async Task CheckAsync(bool manual)
    {
        if (IsBusy || _disposed) return;
        IsBusy = true; Status = "Checking GitHub for updates…"; StatusIsWarning = false; _lastAttempt = DateTime.UtcNow;
        HasUpdate = false; _release = null; Notes = ""; AvailableVersion = ""; Skipped = false;
        _operation = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, WindowsUpdatePackage.ApiUrl);
            request.Headers.UserAgent.ParseAdd("Backspace-Updater");
            request.Headers.Accept.ParseAdd("application/vnd.github+json");
            using var response = await _http.SendAsync(request, _operation.Token);
            if (response.StatusCode == HttpStatusCode.NotFound)
            { _release = null; Status = "There are no published updates yet."; }
            else
            {
                response.EnsureSuccessStatusCode();
                _release = WindowsUpdatePackage.ParseRelease(await response.Content.ReadAsStringAsync(_operation.Token), WindowsUpdatePackage.CurrentVersion);
                Status = _release is null ? "You’re up to date." : "Backspace " + _release.Version + " is available.";
            }
            HasUpdate = _release is not null;
            Notes = _release is null ? "" : ReleaseNotes.Since(_release.Notes, WindowsUpdatePackage.CurrentVersion); AvailableVersion = _release is null ? "" : "Update to " + _release.Version;
            ServiceLocator.Config.Update(c =>
            {
                c.Preferences.LastUpdateCheckUtc = DateTime.UtcNow;
                c.Preferences.AvailableUpdateVersion = _release?.Version.ToString() ?? "";
            });
            RaiseFooter();
            if (_release is { } release)
            {
                var skipped = ServiceLocator.Config.Current.Preferences.SkippedUpdateVersion == release.Version.ToString();
                Skipped = skipped;
                if (skipped && !manual) Status += " You skipped this version; you can still install it here.";
                if (!manual && !skipped && InstallAutomatically && AutoInstallOffered)
                    Dispatcher.UIThread.Post(() => _ = InstallAutomaticallyAsync(release), DispatcherPriority.Background);
                else if (!manual && !skipped)
                    await ServiceLocator.Notifier.NotifyAsync("A Backspace update is available", "Version " + release.Version + ". Open Settings to read what changed and choose when to restart.", NotificationSeverity.Info,
                        onClick: () => Dispatcher.UIThread.Post(() => AppNavigator.Go(NavItem.Settings)));
            }
        }
        catch (OperationCanceledException) { Status = "The update check was cancelled or timed out. Try again when you’re ready."; }
        catch (Exception ex) { Status = "Couldn’t check for updates. " + ex.Message; }
        finally { _operation?.Dispose(); _operation = null; IsBusy = false; ScheduleNext(); }
    }

    [RelayCommand(CanExecute = nameof(CanDownload))]
    private async Task DownloadAndRestart()
    {
        if (_release is not { } release) return;
        _automatic = false;
        IsBusy = true; IsDownloading = true; Progress = 0;
        _operation = new CancellationTokenSource();
        try
        {
            var exe = WindowsUpdateRuntime.ProgramPath!;
            if (_prepared is null || _prepared.Version != release.Version.ToString())
            {
                if (_prepared is { State: "Prepared" } prior) WindowsUpdatePackage.SafeRemoveWork(prior.Root, prior.Work);
                Status = "Downloading and checking the update. Your installed version stays untouched…";
                _prepared = await WindowsUpdatePackage.DownloadAsync(_http, release, exe,
                    new Progress<double>(p => Progress = p * 100), _operation.Token);
            }
            Status = "The update is ready. Checking that Backspace can restart safely…";
            StatusIsWarning = false;
            await RestartWhenPossibleAsync(release.Version.ToString());
        }
        // Said as a warning (U326): while an update is offered, a plain status
        // hides once the button is free again, so a failure looked like
        // nothing happening (the owner's 1.1.89 in Dropbox, 5 December 2026).
        catch (OperationCanceledException) { Status = "Download cancelled. Your installed version has not changed."; StatusIsWarning = true; }
        catch (Exception ex)
        {
            Status = "The update was not installed. " + ex.Message;
            StatusIsWarning = true;
            AppLogger.For<WindowsUpdateViewModel>().Warning(ex, "The update to Backspace {Version} failed", release.Version);
        }
        finally { _operation?.Dispose(); _operation = null; IsDownloading = false; IsBusy = false; ScheduleNext(); }
    }
    /// <summary>An update an automatic check found (U317): downloaded, then
    /// installed once no backup, check, cleanup or restore runs and no backup
    /// is mounted. Nothing is stopped and nothing is asked; Cancel the restart
    /// keeps it downloaded for later.</summary>
    internal async Task InstallAutomaticallyAsync(WindowsUpdatePackage.Release release)
    {
        if (IsBusy || _disposed || IsWaitingForWork) return;
        IsBusy = true; IsDownloading = true; Progress = 0;
        _operation = new CancellationTokenSource();
        try
        {
            if (_prepared is null || _prepared.Version != release.Version.ToString())
            {
                if (_prepared is { State: "Prepared" } prior) WindowsUpdatePackage.SafeRemoveWork(prior.Root, prior.Work);
                Status = "Downloading Backspace " + release.Version + " to install it automatically…";
                _prepared = await WindowsUpdatePackage.DownloadAsync(_http, release, WindowsUpdateRuntime.ProgramPath!,
                    new Progress<double>(p => Progress = p * 100), _operation.Token);
            }
            AppLogger.For<WindowsUpdateViewModel>().Information("Backspace {Version} is downloaded; it installs once nothing runs", release.Version);
            _automatic = true;
            StartWaiting(release.Version.ToString());
        }
        catch (OperationCanceledException) { Status = "Download cancelled. Your installed version has not changed."; StatusIsWarning = true; }
        catch (Exception ex)
        {
            Status = "The update was not installed. " + ex.Message;
            StatusIsWarning = true;
            AppLogger.For<WindowsUpdateViewModel>().Warning(ex, "The automatic update of Backspace {Version} failed", release.Version);
        }
        finally { _operation?.Dispose(); _operation = null; IsDownloading = false; IsBusy = false; }
    }

    /// <summary>Restarts into the downloaded update, or, while work runs, says
    /// what runs and offers to wait for it or stop it (U238).</summary>
    internal async Task RestartWhenPossibleAsync(string version)
    {
        if (!TryRestart())
        {
            // Something runs (U238): say what, and offer to wait for it or stop it.
            var running = RunningWork();
            if (running.Count == 0)
            {
                Status = $"Backspace {version} is downloaded, but Backspace can't restart yet: storage maintenance must finish first. Choose Download and restart again later; it won't download again.";
                StatusIsWarning = true;
            }
            else switch (await AskWhenBusy(running, version))
            {
                case BusyChoice.StopNow:
                    Status = $"Stopping {Join(running)}…";
                    await StopWork();
                    if (!TryRestart()) StartWaiting(version);
                    break;
                case BusyChoice.WhenFinished:
                    StartWaiting(version);
                    break;
                default:
                    Status = $"Backspace {version} is downloaded. {Capitalize(Join(running))} {(running.Count == 1 ? "is" : "are")} still running: choose Download and restart when you're ready; it won't download again.";
                    StatusIsWarning = true;
                    break;
            }
        }
    }

    /// <summary>Tests: an update already downloaded.</summary>
    internal void UsePrepared(WindowsUpdatePackage.Plan plan) => _prepared = plan;

    [RelayCommand] private void Cancel() => _operation?.Cancel();

    private bool TryRestart()
    {
        var plan = _prepared;
        if (plan is null) return false;
        // An automatic update doesn't close the window while you use it, nor
        // a backup you are browsing (U317); it reopens in the tray.
        if (_automatic && (Mounted() || !WindowClosed())) return false;
        var background = _automatic;
        return _requestRestart(() => { plan.Background = background; WindowsUpdateRuntime.Pending = plan; });
    }

    /// <summary>Waits for the work to finish, then restarts (U238).</summary>
    private void StartWaiting(string version)
    {
        _waiting?.Cancel();
        var waiting = _waiting = new CancellationTokenSource();
        IsWaitingForWork = true;
        StatusIsWarning = true;
        void Say()
        {
            var running = RunningWork();
            RestartNowLabel = running.Count > 0 ? "Stop it and restart now" : "Restart now";
            Status = running.Count > 0 ? $"Waiting for {Join(running)} to finish. Backspace then restarts to {version} by itself."
                : _automatic && Mounted() ? $"Backspace {version} is downloaded. It restarts to install it once you close the mounted backup."
                : _automatic && !WindowClosed() ? $"Backspace {version} is downloaded. It installs when you close this window (Backspace stays in {(OperatingSystem.IsMacOS() ? "the menu bar" : "the tray")}), or now with Restart now."
                : $"Restarting to Backspace {version}…";
        }
        Say();
        // What you chose to wait for (U322): once it has ended, work that
        // started meanwhile (a data check after the backup, the next
        // scheduled backup) is interrupted instead of waited for; it resumes
        // after the update. An automatic update waits for the window to
        // close too, so it never stops anything.
        var waitedFor = RunningWork().ToHashSet(StringComparer.Ordinal);
        _ = Task.Run(async () =>
        {
            try
            {
                while (!waiting.IsCancellationRequested)
                {
                    await Task.Delay(WaitPoll, waiting.Token);
                    var restarted = await Dispatcher.UIThread.InvokeAsync(async () =>
                    {
                        if (waiting.IsCancellationRequested) return true;
                        if (TryRestart()) { IsWaitingForWork = false; return true; }
                        var running = RunningWork();
                        if (!_automatic && waitedFor.Count > 0 && running.Count > 0 && !running.Any(waitedFor.Contains))
                        {
                            AppLogger.For<WindowsUpdateViewModel>().Information("What the update waited for has ended; stopping what started since: {Work}", Join(running));
                            Status = $"Stopping {Join(running)}, which started meanwhile…";
                            await StopWork();
                            if (waiting.IsCancellationRequested) return true;
                            if (TryRestart()) { IsWaitingForWork = false; return true; }
                            waitedFor = RunningWork().ToHashSet(StringComparer.Ordinal);
                        }
                        Say();
                        return false;
                    });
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
        _waiting?.Cancel();
        ResumeWork();
        _automatic = false;
        IsWaitingForWork = false;
        StatusIsWarning = false;
        Status = "The update stays downloaded. Choose Download and restart when you're ready; it won't download again.";
    }

    /// <summary>Stops what runs now and restarts (U238).</summary>
    [RelayCommand]
    private async Task StopAndUpdate()
    {
        if (_release is not { } release) return;
        // You chose now: the window and a mounted backup no longer hold it.
        _automatic = false;
        if (RunningWork().Count > 0) Status = $"Stopping {Join(RunningWork())}…";
        await StopWork();
        if (TryRestart()) return;
        StartWaiting(release.Version.ToString());
    }

    internal static string Join(System.Collections.Generic.IReadOnlyList<string> items) => items.Count switch
    {
        0 => "",
        1 => items[0],
        _ => string.Join(", ", items.Take(items.Count - 1)) + " and " + items[^1],
    };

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
        ServiceLocator.Config.Update(c => c.Preferences.SkippedUpdateVersion = release.Version.ToString());
        Status = "Skipped version " + release.Version + ". Automatic checks won’t notify you about it again.";
        Skipped = true;
    }
    [RelayCommand]
    private void OpenReleaseNotes()
    {
        var url = _release?.Url ?? WindowsUpdatePackage.ReleasesUrl;
        if (!WindowsUpdatePackage.IsReleaseUrl(url)) return;
        try { using var process = Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); }
        catch (Exception ex) { Status = "Couldn’t open the release page. " + ex.Message; }
    }
    private static bool RequestRestart(Action prepare) => Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime { MainWindow: MainWindow window }
        && window.TryQuitForUpdate(prepare);
    public void Dispose() { _disposed = true; _timer?.Dispose(); _operation?.Cancel(); _waiting?.Cancel(); }
}
