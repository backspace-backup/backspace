using System;
using System.Linq;
using System.Reflection;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;
using Backspace.Models;
using Backspace.Services;
using Backspace.ViewModels;
using Backspace.Localization;

namespace Backspace.Views;

public partial class MainWindow : Window
{
    private async void OnLimitedProtection(object? sender, RoutedEventArgs e)
    {
        try
        {
            var affected = ServiceLocator.Config.Current.Backups.Where(b => !b.UseVss).ToList();
            var names = string.Join(", ", affected.Select(b => b.Name));
            var enable = await DestructiveConfirmWindow.ShowConfirmAsync(this,
                Tr.Get("Code_MainWindow_SomeBackupsCannotCaptureLocked"),
                OperatingSystem.IsWindows()
                    ? Tr.Format("Code_MainWindow_WindowsSnapshotsAreOffFor", names)
                    : Tr.Format("Code_MainWindow_SnapshotsAreOffForA", names, (OperatingSystem.IsMacOS() ? Tr.Get("Code_MainWindow_OtherThanAPFS") : Tr.Get("Code_MainWindow_OtherThanBtrfsZFSOr"))),
                Tr.Get("Code_MainWindow_EnableSnapshots"), Tr.Get("Code_MainWindow_KeepCurrentSettings"));
            if (!enable) return;
            if (affected.Any(b => ServiceLocator.Orchestrator.IsRunning(b.Id)))
            {
                await DestructiveConfirmWindow.ShowInfoAsync(this, Tr.Get("Code_MainWindow_WaitForTheCurrentBackup"),
                    Tr.Get("Code_MainWindow_StopTheAffectedBackupsOr"));
                return;
            }
            var ids = affected.Select(b => b.Id).ToHashSet();
            await ServiceLocator.Config.UpdateAsync(c =>
            {
                foreach (var b in c.Backups.Where(b => ids.Contains(b.Id)))
                {
                    b.UseVss = true;
                    b.VssDisabledAcknowledged = false;
                }
            });
        }
        catch (Exception ex)
        {
            await DestructiveConfirmWindow.ShowInfoAsync(this, Tr.Get("Code_MainWindow_CouldNotUpdateSnapshotProtection"), ex.Message);
        }
    }

    /// <summary>The sidebar badge's fix: close its flyout so Windows'
    /// prompt isn't hidden behind it, then ask for approval.</summary>
    private async void OnAllowAdministratorAccess(object? sender, RoutedEventArgs e)
    {
        this.FindControl<Button>("AdministratorAccessBadge")?.Flyout?.Hide();
        if (DataContext is MainWindowViewModel vm)
            await vm.Backups.AllowAdministratorAccessCommand.ExecuteAsync(null);
    }


    // Cached event handler refs so OnClosed can unsubscribe by the same
    // delegate identity that subscribed. Inline lambdas would compile
    // to fresh delegate instances on each `+=` and `-=` call, so the
    // unsubscribe would silently no-op (the same pattern that bit the
    // earlier MeteredNetworkWatchdog audit). MainWindow is process-
    // lifetime today so the practical leak is small, but keeping the
    // pattern correct survives future refactors that recreate the
    // window (theme reload, settings reset).
    private EventHandler? _onConfigChanged;
    private Action<string[]>? _onSecondInstanceForwarded;

    // Decoded icons cached per asset key so the syncing animation
    // doesn't allocate a new WindowIcon + Bitmap every 160ms — that
    // pattern leaked GDI ICON handles ~6/sec until the per-process
    // quota (10k) was exhausted, after which Win32Icon.CreateIcon
    // failed with "operation completed successfully" (LastError 0
    // returned for a NULL handle). Eventually a notification window's
    // icon-copy step crashed the entire process. Cached entries are
    // reused for the lifetime of the app — at most ~5 accents × 5
    // states (idle + 4 syncing frames) = 25 entries.
    private readonly System.Collections.Generic.Dictionary<string, WindowIcon> _iconCache = new();
    private readonly System.Collections.Generic.Dictionary<string, Bitmap> _bitmapCache = new();

    internal bool ReleaseWindowOnTrayClose { get; set; }
    internal bool WasClosedToTray { get; private set; }

    public MainWindow() : this(routeForwardedArguments: true) { }

    internal MainWindow(bool routeForwardedArguments)
    {
        InitializeComponent();
        WindowPlacement.Attach(this);

        // Tear down VM event subscriptions on close so the app shuts
        // down cleanly. Without this, MainWindowViewModel and its child
        // VMs hold references to ConfigStore.Changed / Orchestrator
        // events for the lifetime of the process — fine while the
        // window is alive but a leak hazard if MainWindow is ever
        // re-created (e.g. settings reset, theme change with reload).
        Closed += OnClosed;
        Activated += OnActivated;
        // Intercept the X-button close: depending on user prefs +
        // running-op state we either hide-to-tray, ask the user to
        // confirm (cancels the in-flight ops), or proceed straight
        // to shutdown.
        Closing += OnClosingAsync;

        // Footer version line — read once from the assembly's
        // InformationalVersion (or AssemblyVersion as a fallback).
        // Avoids hardcoding "v1.0" in XAML which would silently get
        // stale across releases.
        if (FooterVersionText is not null)
        {
            try
            {
                var asm = typeof(MainWindow).Assembly;
                var ver = asm
                    .GetCustomAttribute<System.Reflection.AssemblyInformationalVersionAttribute>()
                    ?.InformationalVersion
                  ?? asm.GetName().Version?.ToString(3)
                  ?? "1.0";
                // Drop the +commitsha suffix some build pipelines add.
                var plus = ver.IndexOf('+');
                if (plus > 0) ver = ver[..plus];
                FooterVersionText.Text = $"v{ver}";
            }
            catch { FooterVersionText.Text = "v1.0"; }
        }

        // Auto-update light: fire-and-forget GitHub Releases check on
        // launch. Surfaces a non-blocking toast if a newer version is
        // out. See UpdateChecker for failure isolation; the check
        // never blocks the UI thread.
        try { ServiceLocator.UpdateCheck.Begin(); } catch { /* never block startup */ }

        // Taskbar / alt-tab icon + sidebar logo: both driven by the chosen
        // accent; both stay still while syncing.
        ApplyAccentIcon();
        _onConfigChanged = (_, __) => Dispatcher.UIThread.Post(ApplyAccentIcon);
        ServiceLocator.Config.Changed += _onConfigChanged;
        AppStatus.Changed += OnActivityChanged;
        OnActivityChanged(AppStatus.Current);

        // If the app was launched via the Explorer right-click verb, the
        // path is sitting on Program.PendingRestorePath. Route the user
        // to the Restore tab on first paint so they land where they expect.
        Opened += (_, _) =>
        {
#if WINDOWS
            RetainedFrames.EnsureSoon(this);
            DisplayClock.Install(this);
#endif
            ConsumePendingRestorePath();
            // Drain any forwarded args that arrived BEFORE we hooked
            // the SecondInstanceForwarded event below. A second
            // launch arriving in the small window between
            // Coordinator.StartServer (Program.cs) and this Opened
            // handler subscribing the event would otherwise be
            // silently dropped — the event fires once with no
            // subscribers, the args evaporate.
            if (Backspace.Program.Coordinator?.DrainPending() is string[] pending)
                HandleForwardedArgs(pending);
        };

        // When a SECOND launch forwards its args via the named pipe
        // (single-instance coordinator), the primary process gets them
        // here. Marshal to the UI thread, parse out --restore-prompt,
        // and route to the Restore tab. Also bring the window forward
        // so the user sees the result of their right-click.
        if (routeForwardedArguments && Backspace.Program.Coordinator is { } coord)
        {
            _onSecondInstanceForwarded = args =>
                Dispatcher.UIThread.Post(() => HandleForwardedArgs(args));
            coord.SecondInstanceForwarded += _onSecondInstanceForwarded;
        }
    }

    private void OnActivated(object? sender, EventArgs e)
    {
        if (DataContext is MainWindowViewModel vm) _ = vm.RefreshExternalStateAsync();
    }

    internal void HandleForwardedArgs(string[] args)
    {
        BringToFront();
        var path = ExtractRestorePath(args);
        if (!string.IsNullOrEmpty(path))
        {
            Backspace.Program.PendingRestorePath = path;
            ConsumePendingRestorePath();
        }
    }

    private void ConsumePendingRestorePath()
    {
        var path = Backspace.Program.PendingRestorePath;
        if (string.IsNullOrEmpty(path)) return;
        Backspace.Program.PendingRestorePath = null;
        try
        {
            // Navigate first: arriving on Restore starts its wizard over,
            // which cleared the right-clicked item and left "pick a backup
            // from Backups" (U351). Then open the item's versions.
            AppNavigator.Go(NavItem.Restore);
            if (DataContext is ViewModels.MainWindowViewModel mvm)
                mvm.Restore.HandleShellLaunchPath(path);
        }
        catch (Exception ex)
        {
            AppLogger.For<MainWindow>().Warning(ex, "Failed to route to Restore for shell-launch path {Path}", path);
        }
    }

    private static string? ExtractRestorePath(string[] args)
    {
        for (int i = 0; i < args.Length - 1; i++)
            if (args[i] == "--restore-prompt") return Backspace.Program.RestorePath(args[i + 1]);
        return null;
    }

    private void BringToFront()
    {
        try
        {
            if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
            Activate();
            Topmost = true;
            Topmost = false;
        }
        catch { /* best-effort focus grab */ }
    }

    // ---- icon state machine ---------------------------------------------

    // The window and taskbar icon stay still while syncing (owner, 14 November
    // 2026: the turning taskbar icon "looks like crap", and "don't animate the
    // Backspace logo of the top left"). The tray shows the activity.
    private void OnActivityChanged(AppActivity activity) => Dispatcher.UIThread.Post(ApplyAccentIcon);

    private void ApplyAccentIcon() => SetIconFromAccent();

    // Open-on-demand is cheap (embedded resource read) and matches how
    // Avalonia itself resolves an <Window Icon="avares://..."> attribute —
    // which is the proven pattern, so accent swaps stay reliable.
    // Decoded results are cached per resource name (see _iconCache /
    // _bitmapCache), so an accent change back and forth doesn't reallocate.
    private void SetIconFromAccent()
    {
        var accent = ServiceLocator.Config.Current.Preferences.Accent;
        var resName = $"Backspace-{accent}.ico";
        var uri = new Uri($"avares://Backspace/Assets/{resName}");

        // Window icon: cached. Setting Icon to the SAME WindowIcon
        // instance the property already holds is a fast no-op in
        // Avalonia's PlatformImpl, so even ticking the same animation
        // frame repeatedly has zero GDI cost.
        try
        {
            if (!_iconCache.TryGetValue(resName, out var icon))
            {
                using var s = AssetLoader.Open(uri);
                icon = new WindowIcon(s);
                _iconCache[resName] = icon;
            }
            if (!ReferenceEquals(Icon, icon)) Icon = icon;
        }
        catch (Exception ex)
        {
            AppLogger.For<MainWindow>().Warning(ex, "Icon load failed for {Res}", resName);
        }

        // Sidebar Image: same caching strategy.
        if (SidebarLogo is not null)
        {
            try
            {
                if (!_bitmapCache.TryGetValue(resName, out var bmp))
                {
                    using var s = AssetLoader.Open(uri);
                    bmp = new Bitmap(s);
                    _bitmapCache[resName] = bmp;
                }
                if (!ReferenceEquals(SidebarLogo.Source, bmp)) SidebarLogo.Source = bmp;
            }
            catch (Exception ex)
            {
                AppLogger.For<MainWindow>().Warning(ex, "Sidebar image decode failed for {Res}", resName);
            }
        }
    }

    // ---- window-chrome handlers ----------------------------------------

    private void OnTitleBarPressed(object? sender, PointerPressedEventArgs e)
    {
        if (e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
            BeginMoveDrag(e);
    }

    private void OnMinimize(object? sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

    private void OnMaximize(object? sender, RoutedEventArgs e) =>
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;

    private void OnClose(object? sender, RoutedEventArgs e) => Close();

    private void OnRestoresNavClick(object? sender, RoutedEventArgs e) => AppNavigator.Go(NavItem.ActiveRestores);

    private bool _explicitQuit;
    private bool _quitInProgress;
    private bool _forceQuitInProgress;
    private bool _savingQuitPause;
    private string? _sessionPauseGeneration;
    internal SessionTaskControl SessionTasks { get; set; } = new();
    private static string QuitScheduleExplanation => Tr.Get("Code_MainWindow_AutomaticBackupsStopUntilBackspace");

    private bool _closeToTrayRequested;

    /// <summary>Puts the window away to the tray, whatever the Close button
    /// does (U300: a double-click on the tray icon while the window has
    /// the focus). Work in progress carries on.</summary>
    internal void CloseToTray()
    {
        _closeToTrayRequested = true;
        Close();
    }

    /// <summary>Tray Quit and window close share the same operation checks.</summary>
    public void RequestQuit()
    {
        _explicitQuit = true;
        Show();
        Activate();
        Close();
    }

    private IDisposable? _shutdownAdmission;

    /// <summary>Updates never cancel active work. Seal admission, recheck the
    /// actual operation leases, and keep the seal until the process exits.</summary>
    /// <param name="serviceWorkGoesOn">A restart that leaves the background
    /// service running (U388): only work in this window holds it up.</param>
    internal async System.Threading.Tasks.Task<bool> TryQuitForUpdateAsync(Action prepare, bool serviceWorkGoesOn = false)
    {
        System.Threading.Tasks.Task<bool> BusyAsync() => HoldsRestartAsync(serviceWorkGoesOn);
        bool Quitting() => _quitInProgress || _forceQuitInProgress || App.QuitRequested;
        if (Quitting() || await BusyAsync() || Quitting() || ServiceLocator.Maintenance.IsBlocked) return false;
        // What was just changed is saved before anything replaces the program.
        await ServiceLocator.Config.WhenSaved();
        if (Quitting() || !ServiceLocator.Maintenance.TryBeginShutdown(out _shutdownAdmission)) return false;
        try
        {
            if (await BusyAsync() || Quitting()) { _shutdownAdmission?.Dispose(); _shutdownAdmission = null; return false; }
            prepare();
            App.QuitRequested = true;
            _explicitQuit = true;
            Close();
            return true;
        }
        catch
        {
            WindowsUpdateRuntime.Pending = null;
            App.QuitRequested = false;
            _shutdownAdmission?.Dispose(); _shutdownAdmission = null;
            throw;
        }
    }

    /// <summary>Whether running work holds a restart now.</summary>
    internal static System.Threading.Tasks.Task<bool> HoldsRestartAsync(bool serviceWorkGoesOn)
        => serviceWorkGoesOn ? System.Threading.Tasks.Task.FromResult(HasWindowRunningOperation()) : HoldsUpdateAsync();

    internal async System.Threading.Tasks.Task RequestForceQuitAsync()
    {
        // Force quit must remain available while an ordinary quit is
        // waiting for an operation that has not stopped.
        if (_forceQuitInProgress || App.QuitRequested || _savingQuitPause) return;
        Show(); Activate();
        _forceQuitInProgress = true;
        try
        {
            if (!await DestructiveConfirmWindow.ShowConfirmAsync(this,
                Tr.Get("Code_MainWindow_ForceQuitBackspace"),
                Tr.Format("Code_MainWindow_ActiveBackupsRestoresAndMaintenance", QuitScheduleExplanation),
                Tr.Get("Code_MainWindow_ForceQuitNow"), Tr.Get("Code_MainWindow_KeepRunning"))) return;
            App.CancelPendingStartupTaskResume();
            try { _sessionPauseGeneration = await System.Threading.Tasks.Task.Run(() => SessionTasks.PauseForCurrentSession(force: true)); }
            catch (OperationCanceledException) { return; }
            catch (Exception ex)
            {
                AppLogger.For<MainWindow>().Warning(ex, "Could not save the task pause before forced quit");
                await DestructiveConfirmWindow.ShowInfoAsync(this, Tr.Get("Code_MainWindow_CouldNotPauseScheduledTasks"),
                    Tr.Format("Code_MainWindow_BackspaceIsStayingOpenBecause", Tr.Shown(ex.Message)));
                return;
            }
            if (_shutdownAdmission is null)
                ServiceLocator.Maintenance.TryBeginShutdown(out _shutdownAdmission);
            // Each stopped run records how it ended before Backspace exits (U126).
            await ServiceLocator.Orchestrator.CancelAndRecordRunsAsync(() => CancelEverything(), TimeSpan.FromSeconds(5), "Backspace was force quit");
            // End this instance's restic runs at once, with everything they
            // started (U175); Windows also owns their process job.
            ResticRunner.EndAll();
            App.ForceQuitRequested = true;
            App.QuitRequested = true;
            Close();
        }
        finally { _forceQuitInProgress = false; }
    }

    private async void OnClosingAsync(object? sender, WindowClosingEventArgs e)
    {
        // A change made just before closing counts: "keep running in the tray"
        // decides what closing does. It is saved off the window's thread.
        if (!App.QuitRequested && ServiceLocator.Config.HasSavesUnderWay)
        {
            e.Cancel = true;
            if (_closingOnceSaved) return;
            _closingOnceSaved = true;
            try
            {
                await ServiceLocator.Config.WhenSaved();
                // What waited for the save goes first (Settings saves once more
                // what was typed meanwhile).
                await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
            }
            finally { _closingOnceSaved = false; }
            Close();
            return;
        }
        WasClosedToTray = false;
        var toTray = _closeToTrayRequested;
        _closeToTrayRequested = false;
        if (App.QuitRequested) return;
        if (_quitInProgress || _forceQuitInProgress) { e.Cancel = true; return; }
        var prefs = ServiceLocator.Config.Current.Preferences;
        if (!_explicitQuit && (prefs.MinimizeToTrayOnClose || toTray) && prefs.ShowTrayIcon)
        {
            if (ReleaseWindowOnTrayClose)
            {
                // The app host owns the model across native windows. Disposing
                // it here would cancel the user's active restores and backups.
                WasClosedToTray = true;
                return;
            }
            e.Cancel = true;
            Hide();
            return;
        }

        e.Cancel = true;
        _quitInProgress = true;
        App.QuitUnderWay = true;
        var committed = false;
        try
        {
            var hadWork = await HasAnyRunningOperationAsync();
            if (hadWork && !await ConfirmStopAsync()) return;
            if (!ServiceLocator.Maintenance.TryBeginShutdown(out _shutdownAdmission)) return;
            // A reader can enter between the first idle check and closing
            // admission. Recheck after the gate before committing the exit.
            if (!hadWork && await HasAnyRunningOperationAsync() && !await ConfirmStopAsync()) return;
            App.CancelPendingStartupTaskResume();
            _savingQuitPause = true;
            try { _sessionPauseGeneration = await System.Threading.Tasks.Task.Run(() => SessionTasks.PauseForCurrentSession()); }
            finally { _savingQuitPause = false; }
            CancelEverything();
            var deadline = DateTime.UtcNow.AddSeconds(30);
            bool stillRunning;
            while ((stillRunning = await HasAnyRunningOperationAsync()) && DateTime.UtcNow < deadline)
                await System.Threading.Tasks.Task.Delay(100);
            if (stillRunning)
            {
                await DestructiveConfirmWindow.ShowInfoAsync(this,
                    Tr.Get("Code_MainWindow_StillStoppingSafely"),
                    Tr.Get("Code_MainWindow_AnOperationHasNotFinished"));
                return;
            }
            // Keep admission closed through desktop.Exit and daemon cleanup.
            committed = true;
            App.QuitRequested = true;
            Dispatcher.UIThread.Post(Close);
        }
        catch (OperationCanceledException) { /* Cancel quit leaves the window and previous task state intact. */ }
        catch (Exception ex)
        {
            AppLogger.For<MainWindow>().Warning(ex, Tr.Get("Code_MainWindow_CouldNotFinishSafeShutdown"));
            await DestructiveConfirmWindow.ShowInfoAsync(this, Tr.Get("Code_MainWindow_BackspaceCouldNotFinishQuitting"),
                Tr.Format("Code_MainWindow_TheAppIsStayingOpen", Tr.Shown(ex.Message)));
        }
        finally
        {
            if (!committed && !App.ForceQuitRequested)
            {
                try { await System.Threading.Tasks.Task.Run(() => SessionTasks.CancelQuit(_sessionPauseGeneration)); }
                catch (Exception ex) { AppLogger.For<MainWindow>().Warning(ex, "Could not undo the cancelled quit pause; reopening Backspace will retry"); }
                _sessionPauseGeneration = null;
                _shutdownAdmission?.Dispose();
                _shutdownAdmission = null;
                _explicitQuit = false;
            }
            _quitInProgress = false;
            App.QuitUnderWay = false;
        }
    }

    private System.Threading.Tasks.Task<bool> ConfirmStopAsync() =>
        DestructiveConfirmWindow.ShowConfirmAsync(this,
            title: Tr.Get("Code_MainWindow_WorkIsStillRunning"),
            subtitle: Tr.Format("Code_MainWindow_QuittingStopsActiveBackupsChecks", QuitScheduleExplanation),
            confirmLabel: Tr.Get("Code_MainWindow_StopWorkAndQuit"), cancelLabel: Tr.Get("Code_MainWindow_KeepRunning"));
    /// <summary>Whether this window or the background service runs something.
    /// The service is asked off the window's thread: busy or starting, it can
    /// take seconds to answer (U433).</summary>
    internal static async System.Threading.Tasks.Task<bool> HasAnyRunningOperationAsync() => HasWindowRunningOperation() || await ServiceHasRunningTasksAsync();

    /// <summary>Whether an update still waits for work. Once you chose to stop
    /// it, the macOS and Linux background service no longer holds the update:
    /// it interrupts its own runs when it sees the new version, and resumes
    /// them in it. "Stop it and restart now" waited for the whole backup there
    /// (review, 28 December 2026, U463).</summary>
    private static System.Threading.Tasks.Task<bool> HoldsUpdateAsync() => ScheduleLoop.HeldForUpdate && ServiceStopsItselfForUpdate()
        ? System.Threading.Tasks.Task.FromResult(HasWindowRunningOperation()) : HasAnyRunningOperationAsync();
    /// <summary>Replaced by tests.</summary>
    internal static Func<bool> ServiceStopsItselfForUpdate = () => !OperatingSystem.IsWindows();

    private bool _closingOnceSaved;

    /// <summary>Work this window runs itself, which quitting would stop.</summary>
    internal static bool HasWindowRunningOperation() =>
        ServiceLocator.Orchestrator.SnapshotRunningBackupIds().Count > 0
        || ServiceLocator.ActiveRestores.HasRunning
        || ServiceLocator.SnapshotMounts?.HasPendingOperations == true
        || ServiceLocator.Maintenance.HasReaders
        || ServiceLocator.Maintenance.IsActive;

    /// <summary>For tests: whether the background service runs work.</summary>
    internal static Func<bool>? ServiceRunningOverride;

    // While background setup is unfinished the service runs nothing, and its
    // lookup refuses; closing the window crashed the app here (U095).
    private static async System.Threading.Tasks.Task<bool> ServiceHasRunningTasksAsync()
    {
        if (ServiceRunningOverride is { } running) return running();
        try { return await System.Threading.Tasks.Task.Run(() => new SessionTaskControl().HasRunningTasks); }
        // Any failure (U328): a reply this version can't read crashed Quit and
        // silently blocked Download and restart. An update stops the service
        // anyway, and its runs resume after.
        catch (Exception ex)
        {
            AppLogger.For<MainWindow>().Warning(ex, "Could not ask the background service about running tasks");
            return false;
        }
    }

    /// <summary>What runs now, in words, for the update's question (U238):
    /// "«local_c» backup", "a restore", "«local_d» check in the background".</summary>
    internal static async System.Threading.Tasks.Task<System.Collections.Generic.IReadOnlyList<string>> DescribeRunningWorkAsync()
    {
        var items = new System.Collections.Generic.List<string>();
        var backups = ServiceLocator.Config.Current.Backups;
        string Name(string id) => backups.FirstOrDefault(b => b.Id == id)?.Name is { } n ? "«" + n + "»" : Tr.Get("Code_MainWindow_ABackup");
        foreach (var id in ServiceLocator.Orchestrator.SnapshotRunningBackupIds()) items.Add(Tr.Format("Code_MainWindow_Backup", Name(id)));
        if (ServiceLocator.ActiveRestores.HasRunning) items.Add(Tr.Get("Code_MainWindow_ARestore"));
        if (ServiceLocator.SnapshotMounts?.HasPendingOperations == true) items.Add(Tr.Get("Code_MainWindow_ASnapshotBeingMounted"));
        if (ServiceLocator.Maintenance.IsActive || ServiceLocator.Maintenance.HasReaders) items.Add(Tr.Get("Code_MainWindow_StorageMaintenance"));
        var activity = ServiceLocator.BackgroundActivity?.Current;
        var runs = activity?.Runs is { Length: > 0 } list ? list : activity is null ? [] : [activity];
        foreach (var run in runs.Where(r => ServiceRunPhases.IsGoing(r.State) && r.BackupId is not null))
            items.Add(Name(run.BackupId!) + (run.Operation switch { "check" => Tr.Get("Code_MainWindow_Check"), "prune" => Tr.Get("Code_MainWindow_Cleanup"), _ => Tr.Get("Code_MainWindow_Backup2") }) + Tr.Get("Code_MainWindow_InTheBackground"));
        if (items.Count == 0 && await ServiceHasRunningTasksAsync()) items.Add(Tr.Get("Code_MainWindow_WorkInTheBackground"));
        return items.Distinct().ToList();
    }

    /// <summary>Stops what runs, for an update (U238), then waits up to a
    /// minute for it to end. A backup is interrupted, not stopped (U322,
    /// owner 5 December 2026: "it should not show any warning, just resume
    /// the ongoing backup"): it resumes by itself once Backspace restarts,
    /// going on from the sources it had finished (U314). Nothing new starts
    /// meanwhile: a data check started the moment the backup stopped, and
    /// the update waited for it. The background service is stopped as the
    /// update itself stops it, which interrupts its runs the same way.</summary>
    internal static async System.Threading.Tasks.Task StopWorkForUpdateAsync()
    {
        if (await HasAnyRunningOperationAsync()) AppLogger.For<MainWindow>().Information("Stopping the running backups to install an update; they continue after it");
        ScheduleLoop.HeldForUpdate = true;
        DesktopRunMarker.StoppingForUpdate();
        CancelEverything(RunRecord.InterruptedForUpdateReason);
#if WINDOWS
        if (OperatingSystem.IsWindows() && await ServiceHasRunningTasksAsync()
            && await System.Threading.Tasks.Task.Run(() => Services.Platform.Windows.SystemService.ForCopy(AppContext.BaseDirectory.TrimEnd('\\'))) is { } system)
        {
            try
            {
                await System.Threading.Tasks.Task.Run(() => Services.Platform.Windows.SystemService.StopAndWait(system.ServiceName, TimeSpan.FromSeconds(90)));
                _serviceStoppedForUpdate = true;
                AppLogger.For<MainWindow>().Information("The background service stopped for the update; its backups resume after it");
            }
            catch (Exception ex)
            {
                // Not stopped: its runs are stopped one by one instead.
                AppLogger.For<MainWindow>().Warning(ex, "Could not stop the background service for the update; stopping its runs");
                if (ServiceLocator.BackgroundActivity is { } monitor && monitor.Current is { } activity)
                {
                    var runs = activity.Runs is { Length: > 0 } list ? list : [activity];
                    foreach (var run in runs.Where(r => ServiceRunPhases.Parse(r.State) is ServiceRunPhase.Starting or ServiceRunPhase.Running && r.RunId is not null))
                    {
                        using var timeout = new System.Threading.CancellationTokenSource(TimeSpan.FromSeconds(30));
                        try { await monitor.CancelAsync(run.RunId!, timeout.Token); }
                        catch (Exception cancel) { AppLogger.For<MainWindow>().Warning(cancel, "Could not stop a background run for the update"); }
                    }
                }
            }
        }
#endif
        var deadline = DateTime.UtcNow.AddMinutes(1);
        while (await HoldsUpdateAsync() && DateTime.UtcNow < deadline)
            await System.Threading.Tasks.Task.Delay(250);
    }

    private static volatile bool _serviceStoppedForUpdate;

    /// <summary>You chose not to update after all, once work had stopped
    /// for it (U322): the schedule goes on, the backups it stopped resume, and
    /// the background service the update stopped starts again, resuming what it
    /// interrupted.</summary>
    internal static void ResumeAfterUpdateAbandoned()
    {
        if (!ScheduleLoop.HeldForUpdate && !_serviceStoppedForUpdate) return;
        ScheduleLoop.HeldForUpdate = false;
        _ = System.Threading.Tasks.Task.Run(() =>
        {
            try { DesktopSchedule.ResumeStoppedForUpdate(); }
            catch (Exception ex) { AppLogger.For<MainWindow>().Warning(ex, "Could not resume the scheduled backups stopped for the update"); }
            DesktopRunMarker.UpdateCalledOff(AppPaths.ConfigRoot);
        });
#if WINDOWS
        if (OperatingSystem.IsWindows() && _serviceStoppedForUpdate)
        {
            _serviceStoppedForUpdate = false;
            _ = System.Threading.Tasks.Task.Run(() =>
            {
                try { Services.Platform.Windows.SystemService.Start(Services.Platform.Windows.SystemService.ForCopy(AppContext.BaseDirectory.TrimEnd('\\'))!.ServiceName, TimeSpan.FromSeconds(60)); }
                catch (Exception ex) { AppLogger.For<MainWindow>().Warning(ex, "Could not start the background service again after the update was cancelled"); }
            });
        }
#endif
    }

    internal static void CancelEverything(string reason = "User quit Backspace")
    {
        foreach (var id in ServiceLocator.Orchestrator.SnapshotRunningBackupIds())
            ServiceLocator.Orchestrator.CancelRun(id, reason);
        ServiceLocator.ActiveRestores.CancelAll();
        ServiceLocator.SnapshotMounts?.CancelPending();
        ServiceLocator.Maintenance.CancelReaders();
    }

    /// <summary>
    /// Sidebar footer GitHub link. Launches the user's default browser
    /// at the project repo.
    /// </summary>
    private void OnOpenGitHub(object? sender, RoutedEventArgs e) =>
        OpenExternal("https://github.com/backspace-backup/backspace", "GitHub");

    /// <summary>
    /// Opens restic's website — matches the "Powered by restic"
    /// attribution in the sidebar footer: Backspace runs the bundled
    /// restic for every backup and restore (U175).
    /// </summary>
    private void OnOpenRestic(object? sender, RoutedEventArgs e) =>
        OpenExternal("https://restic.net/", "restic");

    /// <summary>The sidebar version opens Settings at App updates (U088).</summary>
    private void OnOpenAppUpdates(object? sender, RoutedEventArgs e)
    {
        AppNavigator.Go(ViewModels.NavItem.Settings);
        // The Settings page is built on navigation; scroll once it is laid out.
        Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            var card = Avalonia.VisualTree.VisualExtensions.GetVisualDescendants(this).OfType<SettingsView>().FirstOrDefault()?.FindControl<Border>("AppUpdatesCard");
            card?.BringIntoView();
        }, Avalonia.Threading.DispatcherPriority.Loaded);
    }

    private void OnClosed(object? sender, EventArgs e)
    {
        try { if (!WasClosedToTray) (DataContext as MainWindowViewModel)?.Dispose(); }
        catch (Exception ex) { AppLogger.For<MainWindow>().Warning(ex, "VM dispose threw"); }
        // Break the closed view's bindings to the retained model. Reopening
        // builds a new visual tree, with fresh view event subscriptions.
        DataContext = null;
        // Unsubscribe by the cached delegate refs so the same identity
        // that subscribed is the one detached. Without the cached refs
        // a fresh `(_, __) => …` lambda would compile to a different
        // delegate than the one ServiceLocator.Config.Changed is
        // holding, leaving the subscription live for the lifetime of
        // the process.
        if (_onConfigChanged is not null)
        {
            ServiceLocator.Config.Changed -= _onConfigChanged;
            _onConfigChanged = null;
        }
        AppStatus.Changed -= OnActivityChanged;
        if (_onSecondInstanceForwarded is not null
            && Backspace.Program.Coordinator is { } coord)
        {
            coord.SecondInstanceForwarded -= _onSecondInstanceForwarded;
            _onSecondInstanceForwarded = null;
        }
        // Drop cached icons + bitmaps. Bitmaps wrap native GDI surfaces
        // and are IDisposable; WindowIcon doesn't expose Dispose in
        // current Avalonia, so we just release the reference and let
        // finalisation reclaim the kernel handle. Closing to the tray
        // also comes through here: the next open gets a new native
        // window, so none of these resources should retain the old view.
        foreach (var b in _bitmapCache.Values)
        {
            try { b.Dispose(); } catch { /* best-effort */ }
        }
        _bitmapCache.Clear();
        _iconCache.Clear();
        Closed -= OnClosed;
        Activated -= OnActivated;
    }

    private static void OpenExternal(string url, string label)
    {
        try
        {
            using var _ = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = url,
                UseShellExecute = true,
            });
        }
        catch (Exception ex)
        {
            AppLogger.For<MainWindow>().Warning(ex, "Couldn't open {Label} link", label);
        }
    }
}
