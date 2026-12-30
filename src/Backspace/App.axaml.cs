using System;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Markup.Xaml.Styling;
using Avalonia.Styling;
using Avalonia.Threading;
using Backspace.Models;
using Backspace.Services;
using Backspace.ViewModels;
using Backspace.Views;
using Backspace.Localization;

namespace Backspace;

public partial class App : Application
{
    /// <summary>
    /// The currently-merged accent resource dictionary, kept as a field so
    /// <see cref="ApplyAccentFromConfig"/> can swap it out without removing
    /// the other merged dictionaries (Theme, Icons).
    /// </summary>
    private IResourceProvider? _currentAccent;

    /// <summary>
    /// Last-applied values, so the Config.Changed handler can skip the
    /// (relatively expensive) resource-dictionary swap when the user
    /// touched some unrelated setting and accent / theme didn't actually
    /// move. This also avoids the visual flicker caused by removing then
    /// re-adding the SAME merged dictionary.
    /// </summary>
    private AccentColor? _lastAppliedAccent;
    private AppTheme? _lastAppliedTheme;
    private readonly TrayStatusPresenter _trayPresenter = new();
    private TrayScheduleStatus _trayStatus = new(ScheduleReadiness.Unknown, Tr.Get("App_CheckingSchedules"), "");
    private bool _trayRefreshRunning;
    private int _trayRefreshVersion;
    private DispatcherTimer? _trayPauseTimer;
    private readonly System.Threading.CancellationTokenSource _removalRetry = new();
    private static System.Threading.CancellationTokenSource? _startupTaskResume;
    /// <summary>Alerts of the background service's runs, shown here (U332 on macOS and Linux).</summary>
    private IDisposable? _backgroundNotifications;

    internal static void CancelPendingStartupTaskResume()
    {
        try { _startupTaskResume?.Cancel(); } catch (ObjectDisposedException) { }
    }

    public override void Initialize()
    {
        AvaloniaXamlLoader.Load(this);
        // Texts the services write in English, shown in the person's language (P011).
        ShownText.Start();
        BundledFonts.Apply(Resources);
        Views.NumericInput.Install();
        Views.AccessibleNames.Install();
    }

    private TrayWindowHost? _windowHost;

    /// <summary>The only window shown when the settings can't be used (U378):
    /// why, and which version to install; closing it quits.</summary>
    internal static Views.DestructiveConfirmWindow SettingsRefusalWindow(string refusal)
        => new(Tr.Get("Code_App_BackspaceCantOpenTheseSettings"), refusal, confirmString: "");

    public override void OnFrameworkInitializationCompleted()
    {
        // When a Backspace window last lost the focus: a tray click first
        // gives it to the taskbar (U300).
        WindowBase.IsActiveProperty.Changed.AddClassHandler<Window>((_, e) =>
        {
            if (e.NewValue is false) _lastWindowDeactivatedAt = Environment.TickCount64;
        });
        Dispatcher.UIThread.UnhandledException += Views.UnsavedSettings.OnUnhandled;
        // The window that asks for the saved-passwords password (U153); tests
        // install their own script before this runs.
        VaultGate.Prompt ??= new Views.VaultPasswordPrompt();

        StartupClock.Mark("the program and its look");
        ServiceLocator.InitializeCore();
        StartupClock.Mark("settings");

        // Catastrophic-exit hook: if the app dies without going
        // through Avalonia's ShutdownRequested (unhandled exception,
        // SIGTERM, parent terminal closes), still try to unmount any
        // in-place snapshot mounts. The job object with
        // KILL_ON_JOB_CLOSE that every restic joins is the safety net
        // for the engine processes; the unmount cleanup matters because
        // `net use` drive-letter mappings persist past process exit
        // and would otherwise leave the user with a half-dead
        // Z:\ drive until reboot.
        AppDomain.CurrentDomain.ProcessExit += (_, __) =>
        {
            if (ForceQuitRequested) return;
            try { ServiceLocator.SnapshotMounts?.DisposeAllAsync().GetAwaiter().GetResult(); }
            catch { /* dying process — best-effort */ }
        };

        // Sweep stale shell-integration verbs left by predecessor
        // builds (Duplimate's "DuplimateRestore" verb) and by older
        // Backspace dev builds that registered the verb without an
        // Icon value. Idempotent and best-effort; failure here can't
        // block startup.
        try { ShellIntegrationService.CleanLegacyEntries(); }
        catch (Exception ex) { AppLogger.For<App>().Warning(ex, "Shell-integration legacy sweep threw"); }

        // Only do UI-thread work when we're actually running as a desktop
        // app with a window. Under the headless test lifetime we still load
        // App.axaml's resources (so views render), but skip the live-update
        // Config.Changed subscription — otherwise a background-thread config
        // mutation during a test would try to touch Application.Resources
        // from the wrong thread and crash.
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            // No white rectangle before a window is drawn (U240).
            NoWhiteFlash.Install();
            // The right-click entry in the language shown (U410).
            ShellIntegrationService.Relabel();
            // Settings this version can't use (U378): say why and which version to
            // install, and run nothing, so they stay as they are.
            if (ServiceLocator.Config.Refusal is { } refusal)
            {
                QuitRequested = true;
                if (TrayIcon.GetIcons(this) is { } trayIcons) foreach (var icon in trayIcons) icon.IsVisible = false;
                desktop.ShutdownMode = ShutdownMode.OnExplicitShutdown;
                var notice = SettingsRefusalWindow(refusal);
                notice.Closed += (_, _) => desktop.Shutdown();
                desktop.MainWindow = notice;
                base.OnFrameworkInitializationCompleted();
                return;
            }
            ApplyAccentFromConfig();
            ApplyThemeFromConfig();
#if WINDOWS
            // Folders this account can't open are measured by the running
            // background service, which backs them up (U106).
            Services.SourceSizeProbe.Elevated = async (path, rules, ct) =>
            {
                var system = Services.Platform.Windows.SystemService.ForCopy(Services.AppPaths.ExeDirectory);
                if (system is not { Activated: true }
                    || Services.Platform.Windows.SystemService.Status(system.ServiceName) != System.ServiceProcess.ServiceControllerStatus.Running)
                    return null;
                return await Services.Platform.Windows.SystemServiceClient.MeasureAsync(system, path, rules, TimeSpan.FromMinutes(4), ct);
            };
            // One copy per Windows account (U100): another copy is set up.
            if (!Program.StartedInBackground && OtherInstallation() is { } other)
            {
                QuitRequested = true;
                if (TrayIcon.GetIcons(this) is { } icons) foreach (var icon in icons) icon.IsVisible = false;
                desktop.ShutdownMode = ShutdownMode.OnExplicitShutdown;
                Dispatcher.UIThread.Post(() => _ = HandOverAsync(desktop, other));
                base.OnFrameworkInitializationCompleted();
                return;
            }
#endif
            ApplyTrayVisibility();
            // Defer via Dispatcher.UIThread.Post: Config.Changed fires
            // synchronously from the call site that mutated config, which
            // is typically a binding setter on the Settings combobox.
            // Doing the resource-dictionary surgery synchronously inside
            // that setter can leave the visual tree in an inconsistent
            // state (DynamicResource lookups for accent brushes briefly
            // return null between the Remove and Add), and any exception
            // raised by a downstream subscriber cascades back into the
            // binding system as a hard error. Posting puts the work
            // after the current binding callback completes.
            ServiceLocator.Config.Changed += (_, __) => Dispatcher.UIThread.Post(() =>
            {
                try { ApplyAccentFromConfig(); }
                catch (Exception ex) { AppLogger.For<App>().Warning(ex, "Accent re-apply failed"); }
                try { ApplyThemeFromConfig(); }
                catch (Exception ex) { AppLogger.For<App>().Warning(ex, "Theme re-apply failed"); }
                ApplyTrayVisibility();
                RefreshTrayStatus();
            });

            WarmUpEditor(AttachDesktopWindows(desktop));
#if WINDOWS
            if (OperatingSystem.IsWindows())
                _backgroundNotifications = Services.Platform.Windows.BackgroundServiceNotifications.Start(ServiceLocator.Notifier);
#endif
            if (!OperatingSystem.IsWindows())
                _backgroundNotifications = Services.Platform.Unix.UnixServiceNotifications.Start(ServiceLocator.Notifier);
            AppStatus.Changed += _ => Dispatcher.UIThread.Post(ApplyTrayStatus);
            Services.BackgroundServiceActivity.ActivityChanged += () => Dispatcher.UIThread.Post(RefreshTrayStatus);
            // macOS and Linux (U332): the service saves its runs in these same
            // settings (sizes measured, last results): read them as a run ends.
            if (!OperatingSystem.IsWindows())
                Services.BackgroundServiceActivity.ActivityChanged += () => Dispatcher.UIThread.Post(() =>
                {
                    if (desktop.MainWindow?.DataContext is ViewModels.MainWindowViewModel main) _ = main.RefreshExternalStateAsync();
                });
            TaskSchedulerService.Changed += () => Dispatcher.UIThread.Post(RefreshTrayStatus);
            // A check's result changes the Backups tab's banner, so the menu too (U258).
            ServiceLocator.Logs.RunAppended += _ => Dispatcher.UIThread.Post(RefreshTrayStatus);
            ServiceLocator.Logs.HistoryRefreshed += _ => Dispatcher.UIThread.Post(RefreshTrayStatus);
            RefreshTrayStatus();

            // Wire the WinFSP install-consent prompt: shown the first
            // time a user clicks Mount on a clean Backspace install
            // without the WinFSP runtime registered. The MSI ships
            // bundled next to Backspace.exe (FetchWinFsp.targets), so
            // a Yes here triggers msiexec + UAC; the install completes
            // in seconds and the mount proceeds. Saying No just returns
            // an "Install cancelled" toast — the user can try again.
            // Windows-only — SnapshotMounts is null on macOS/Linux,
            // and MountedSnapshotRegistry is csproj-Compile-Removed
            // off the cross-platform TFM.
#if WINDOWS
            if (ServiceLocator.SnapshotMounts is Backspace.Services.WebDav.MountedSnapshotRegistry winFspRegistry)
            {
                winFspRegistry.RequestInstallConsent = () =>
                    DestructiveConfirmWindow.ShowConfirmAsync(
                        desktop.MainWindow!,
                        title: Tr.Get("Code_App_OneTimeInstallNeeded"),
                        subtitle:
                            Tr.Get("Code_App_MountNeedsWindowsWinFSPFilesystem"),
                        confirmLabel: Tr.Get("Code_App_Install"),
                        cancelLabel: Tr.Get("Code_App_NotNow"));
            }
#endif
            // Linux (U333): FUSE, installed the same way when it's missing.
            if (ServiceLocator.SnapshotMounts is Services.Platform.Unix.UnixSnapshotMountRegistry macRegistry && OperatingSystem.IsMacOS())
                macRegistry.RequestFuseTConsent = () =>
                    DestructiveConfirmWindow.ShowConfirmAsync(
                        desktop.MainWindow!,
                        title: Tr.Get("Code_App_InstallFUSET"),
                        subtitle:
                            Tr.Get("Code_App_BackspaceOpensABackupAs"),
                        confirmLabel: Tr.Get("Code_App_Install"),
                        cancelLabel: Tr.Get("Code_App_UseWebDAV"));
            if (ServiceLocator.SnapshotMounts is Services.Platform.Unix.UnixSnapshotMountRegistry unixRegistry)
                unixRegistry.RequestInstallConsent = () =>
                    DestructiveConfirmWindow.ShowConfirmAsync(
                        desktop.MainWindow!,
                        title: Tr.Get("Code_App_OneTimeInstallNeeded"),
                        subtitle:
                            Tr.Get("Code_App_MountNeedsFUSEThePart"),
                        confirmLabel: Tr.Get("Code_App_Install"),
                        cancelLabel: Tr.Get("Code_App_NotNow"));

            // Cleanup on shutdown — both branches run regardless of
            // why we're closing (user clicked X, OS asked us to quit,
            // unhandled exception bubbled up).
            //
            // 1. Unmount any "Mount in Explorer" drive letters —
            //    otherwise the WebDAV server stops but the net-use
            //    mapping lingers as a half-dead drive until the user
            //    reboots / runs `net use /delete`. Windows-only.
            //
            // 2. Release the engine's ownership: each restic run has
            //    ended by now (runs return only once restic has), and
            //    the kill-on-close job catches whatever this misses.
            // ShutdownRequested is cancellable. Never tear down a live
            // engine before the main window has finished its safe-quit flow.
            desktop.ShutdownRequested += (_, e) =>
            {
                if (QuitRequested) return;
                if (SessionEnd.Is(e))
                {
                    QuitRequested = true; // nothing is asked, and nothing holds the computer up
                    SessionEnd.InterruptWork();
                    return;
                }
                e.Cancel = true;
                Dispatcher.UIThread.Post(() =>
                {
                    _windowHost!.With(w => w.RequestQuit());
                });
            };
            desktop.Exit += (_, __) =>
            {
                DesktopSchedule.Stop();
                ServiceLocator.BackgroundActivity?.Dispose();
                _backgroundNotifications?.Dispose();
                _windowHost?.Dispose();
                _removalRetry.Cancel();
                // A change still being saved is finished first; a file another
                // program holds can't keep Backspace from quitting for good.
                if (!ServiceLocator.Config.WhenSaved().Wait(TimeSpan.FromSeconds(ForceQuitRequested ? 5 : 30)))
                    AppLogger.For<App>().Warning("Backspace quit before the last change to its settings was saved");
                if (ForceQuitRequested) return;
                try { ServiceLocator.SnapshotMounts?.DisposeAllAsync().GetAwaiter().GetResult(); }
                catch (Exception ex) { AppLogger.For<App>().Warning(ex, "Unmount-on-shutdown threw"); }
                try { ServiceLocator.Maintenance?.ReleaseEngineOwnershipAfterStop(); }
                catch (Exception ex) { AppLogger.For<App>().Warning(ex, "Engine release on shutdown threw"); }
            };

            // Post-init startup: broken-install probe + deferred
            // housekeeping (stub extract, scheduler re-upsert,
            // missed-run check). Invoked HERE — not from Program.RunGui
            // — because both the install probe and the stub extract
            // resolve avares:// URIs, which need Avalonia's
            // IAssetLoader service. That service is registered by the
            // time this callback fires; calling them earlier silently
            // returned "not bundled" on debug builds where the
            // binaries are only present as embedded AvaloniaResources.
            var taskResume = new System.Threading.CancellationTokenSource();
            var startedInBackground = Program.StartedInBackground;
            _startupTaskResume = taskResume;
            Dispatcher.UIThread.Post(async () =>
            {
                // Show the window before saving the task resume state. A
                // locked file can then be explained and cancelled in the UI.
                try { if (!startedInBackground) await System.Threading.Tasks.Task.Run(() => new SessionTaskControl().ResumeOnGuiLaunch(taskResume.Token)); }
                catch (OperationCanceledException) { /* The waiting panel explains that tasks stay paused. */ }
                catch (Exception ex)
                {
                    AppLogger.For<App>().Error(ex, "Could not resume scheduled tasks");
                    _windowHost!.Show();
                    await DestructiveConfirmWindow.ShowInfoAsync(_windowHost.GetOrCreate(), Tr.Get("Code_App_ScheduledTasksAreStillPaused"),
                        Tr.Format("Code_App_BackspaceCouldNotSaveThe", Tr.Shown(ex.Message)));
                }
                finally
                {
                    if (ReferenceEquals(_startupTaskResume, taskResume)) _startupTaskResume = null;
                    taskResume.Dispose();
                }
                if (taskResume.IsCancellationRequested || QuitRequested) return;
                // The first Backspace to run this version names its computer (U306).
                try { await System.Threading.Tasks.Task.Run(() => ComputerClaim.ClaimIfUnclaimed()); }
                catch (Exception ex) { AppLogger.For<App>().Warning(ex, "Could not name the computer that backs up"); }
                // Schedules run while Backspace runs, including a start at sign-in (U043).
                DesktopSchedule.Start();
                if (!startedInBackground) Program.RunPostInitStartup();
                // Here, not as the window opens: started in the tray, Backspace
                // never looked for an update until then (U463).
                try { ServiceLocator.UpdateCheck.Begin(); }
                catch (Exception ex) { AppLogger.For<App>().Warning(ex, "Updates could not be looked for"); }
                if (startedInBackground) await TakeUpWaitingRunsAsync();
                await SayWhenTheServiceIsGoneAsync();
                // Backups without their Healthchecks.io check get one (U187).
                try { await ServiceLocator.Healthcheck.EnsureChecksAsync(System.Threading.CancellationToken.None); }
                catch (Exception ex) { AppLogger.For<App>().Warning(ex, "Could not create the Healthchecks.io checks"); }
                // A changed backup (its quiet period, its checks, its name)
                // changes its checks on Healthchecks.io too (U211); only what
                // differs is sent.
                ServiceLocator.Config.Changed += (_, _) => HealthchecksFollowSettings();
                try { await ServiceLocator.TestRestores.ResumeInterruptedAsync(); }
                catch (Exception ex) { AppLogger.For<App>().Error(ex, "Could not load interrupted test restores"); }
                // What finished or abandoned updates left in Backspace.config\updates
                // (U389), also when Backspace starts in the background.
                _ = System.Threading.Tasks.Task.Run(() => WindowsUpdateRuntime.TidyUpdates(WindowsUpdateRuntime.Root, WindowsUpdatePackage.CurrentVersion,
                    ex => AppLogger.For<App>().Information(ex, "An update folder was left as it is")));
                // The files opened in a mounted backup, when it didn't end with its Backspace.
                _ = System.Threading.Tasks.Task.Run(() =>
                {
                    try { Services.WebDav.MountCache.RemoveLeftovers(); }
                    catch (Exception ex) { AppLogger.For<App>().Warning(ex, "The file copies of earlier mounts could not be removed"); }
                });
                // Finish deleting removed backups' copies once their drive or
                // network is reachable again (U029).
                ServiceLocator.Removals.StartRetrying(_removalRetry.Token);
                // Healthchecks.io pings a run could not send before it ended (U463).
                ServiceLocator.Healthcheck.KeepSendingWaiting(_removalRetry.Token);
            });

            // Opened straight from Downloads: offered once to move (U301).
            // Then, once, how to stop Avast holding it up at each start (U347).
            if (!startedInBackground) Dispatcher.UIThread.Post(async () =>
            {
                await OfferToLeaveDownloadsAsync(desktop);
                await ShowAvastTipAsync();
            });
#if WINDOWS
            // Moved by hand while the background service still runs the old folder (U312).
            if (!startedInBackground) Dispatcher.UIThread.Post(() => _ = OfferToMoveServiceAsync());
#endif
            // Opened on a computer other than the one that backs up (U306).
            if (!startedInBackground) Dispatcher.UIThread.Post(() => _ = AskAboutThisComputerAsync());
            // Open the lazy vault before deciding whether to warn. A busy file
            // is reported separately from a preserved, unreadable encrypted blob.
            var startupSecrets = ServiceLocator.Secrets;
            Dispatcher.UIThread.Post(async () =>
            {
                try
                {
                    var warning = await SecretsStartupWarning.CheckAsync(startupSecrets);
                    if (warning is not null && !QuitRequested && desktop.MainWindow?.IsVisible == true)
                        await DestructiveConfirmWindow.ShowInfoAsync(
                            desktop.MainWindow!,
                            title: warning.Title, subtitle: warning.Message);
                    // Saved passwords (U153): a locked vault shows a banner,
                    // never a dialog.
                    await VaultStartup.RunAsync(startupSecrets);
                }
                catch (Exception ex)
                {
                    AppLogger.For<App>().Warning(ex, "Failed to surface secrets-load warning dialog");
                }
            });
        }

        base.OnFrameworkInitializationCompleted();
    }

    /// <summary>
    /// Tray-menu item handler: bring the main window back to the
    /// foreground. Also fired by single-clicking the tray icon
    /// (see <see cref="OnTrayIconClicked"/>) — most users expect the
    /// click to re-open the window, not just the right-click menu.
    /// </summary>
    private void OnTrayShow(object? sender, EventArgs e) => RestoreMainWindow();

    /// <summary>A system upgrade can leave the background service out (U434).
    /// Backspace usually starts without its window, so the loss is said once on
    /// the desktop; the sidebar keeps saying it until it is set up again. A
    /// service that is there is noted, so that its loss can be told later.</summary>
    internal async System.Threading.Tasks.Task SayWhenTheServiceIsGoneAsync()
    {
        try
        {
            var state = await ViewModels.BackgroundBackupViewModel.DefaultSetup().InspectAsync();
            if (!state.Lost || !await System.Threading.Tasks.Task.Run(() => BackgroundServiceRecord.ShouldAnnounce())) return;
            AppLogger.For<App>().Warning("The background service is gone, although Backspace did not remove it: {Why}", state.Detail);
            await ServiceLocator.Notifier.NotifyAsync(Tr.Get("Code_BackgroundBackup_BackspaceNeedsYourApprovalAgain"),
                Tr.Shown(state.Detail.Split('\n')[0]), NotificationSeverity.Warning, RestoreMainWindow);
        }
        // A copy that can't have the service says so in Settings.
        catch (Exception ex) { AppLogger.For<App>().Debug(ex, "The background service could not be looked at"); }
    }

    /// <summary>Single-click on the tray icon → restore main window.
    /// Avalonia routes both left and right click here; the right-click
    /// also pops the context menu via the NativeMenu wiring in App.axaml,
    /// so RestoreMainWindow is harmless either way.</summary>
    internal void ApplyTrayVisibility()
    {
        var icons = TrayIcon.GetIcons(this);
        if (icons is null) return;
        foreach (var icon in icons) icon.IsVisible = ServiceLocator.Config.Current.Preferences.ShowTrayIcon;
        if (!ServiceLocator.Config.Current.Preferences.ShowTrayIcon && _windowHost?.Window is null && _windowHost is not null)
            RestoreMainWindow();
    }

#if WINDOWS
    private static Services.Platform.Windows.InstallationHandover.Other? OtherInstallation()
    {
        try
        {
            var root = AppContext.BaseDirectory.TrimEnd('\\');
            if (!OperatingSystem.IsWindows() || !string.Equals(Environment.ProcessPath, System.IO.Path.Combine(root, "Backspace.exe"), StringComparison.OrdinalIgnoreCase)
                || !Services.Platform.Windows.ServicePortableLayout.IsPortableConfig(root, AppPaths.ConfigRoot)) return null;
            return Services.Platform.Windows.InstallationHandover.Find(root);
        }
        catch (Exception ex) { AppLogger.For<App>().Warning(ex, "Could not look for another copy of Backspace"); return null; }
    }
#endif

    /// <summary>The folder's settings name another computer as the one that
    /// backs up (U306): get files back only, or make this one the computer
    /// that backs up. A folder no computer was named for is claimed silently.</summary>
#if WINDOWS
    /// <summary>This copy was moved by hand and the background service still
    /// runs the folder it left (U312): until it points here, Run now runs in
    /// the window (cut short when Windows restarts) and nothing runs on
    /// schedule. One Windows approval points it here.</summary>
    private async System.Threading.Tasks.Task OfferToMoveServiceAsync()
    {
        try
        {
            var here = AppContext.BaseDirectory.TrimEnd('\\');
            if (!Services.Platform.Windows.ServicePortableLayout.IsPortableConfig(here, AppPaths.ConfigRoot)) return;
            if (await System.Threading.Tasks.Task.Run(() => Services.Platform.Windows.InstallationHandover.MovedFrom(here)) is not { } old) return;
            AppLogger.For<App>().Information("The background service still runs {Old}; this copy moved to {Here}", old, here);
            if (QuitRequested || _windowHost is null) return;
            // The old folder's drive is here and holds no backups any more: the
            // copy was moved (or deleted), and the service there can't start. It
            // is pointed here straight away, Windows' approval being the only
            // prompt (owner, U312). A drive that's absent (a USB drive unplugged)
            // may still hold the copy the service runs: asked first.
            if (!System.IO.Directory.Exists(System.IO.Path.GetPathRoot(old)))
            {
                _windowHost.Show();
                // Said without the service (owner: "Users are not even supposed to know
                // there is a background service"); the approval itself can't be avoided.
                if (!await DestructiveConfirmWindow.ShowConfirmAsync(_windowHost.GetOrCreate(), Tr.Get("Code_App_BackspaceWasMoved"),
                        Tr.Format("Code_App_BackspaceMovedFromToKeep", old),
                        Tr.Get("Code_App_Continue"), Tr.Get("Code_App_NotNow"))) return;
            }
            await System.Threading.Tasks.Task.Run(() => Services.Platform.Windows.InstallationHandover.PointServiceHere(here));
            AppLogger.For<App>().Information("The background service now runs this copy ({Here})", here);
        }
        catch (Exception ex)
        {
            AppLogger.For<App>().Warning(ex, "Could not point the background service at this copy");
            if (_windowHost is not null) await DestructiveConfirmWindow.ShowInfoAsync(_windowHost.GetOrCreate(), Tr.Get("Code_App_TheBackgroundServiceStillRuns"), ex.Message);
        }
    }
#endif

    private async System.Threading.Tasks.Task AskAboutThisComputerAsync()
    {
        try
        {
            if (await System.Threading.Tasks.Task.Run(ComputerClaim.ClaimIfUnclaimed) is null) return;
            if (QuitRequested || _windowHost is null) return;
            _windowHost.Show();
            await Views.OtherComputerFlow.AskAsync(_windowHost.GetOrCreate(), atStart: true);
        }
        catch (Exception ex) { AppLogger.For<App>().Warning(ex, "Could not check which computer backs up"); }
    }

    /// <summary>With Avast or AVG installed, how to add Backspace to its
    /// exceptions, shown once (U347). Never throws: a failure means no tip.</summary>
    internal async System.Threading.Tasks.Task ShowAvastTipAsync()
    {
        try
        {
            if (ServiceLocator.Config.Current.Preferences.AvastTipShown) return;
            // A released Backspace, not a development build.
            if (Services.DownloadsRelocation.ProgramItem() is not { } program || !Services.DownloadsRelocation.IsProgram(program)) return;
            if (await System.Threading.Tasks.Task.Run(Services.AvastTip.Detect) is not { } product) return;
            if (QuitRequested || _windowHost is null) return;
            await ServiceLocator.Config.UpdateAsync(c => c.Preferences.AvastTipShown = true);
            AppLogger.For<App>().Information("{Product} found: showing how to add Backspace to its exceptions", product);
            _windowHost.Show();
            await new Views.AvastTipWindow(product, program).ShowDialog(_windowHost.GetOrCreate());
        }
        catch (Exception ex) { AppLogger.For<App>().Warning(ex, "The Avast tip could not be shown"); }
    }

    /// <summary>The first time this copy opens from the Downloads folder
    /// (U301, Windows, Linux and macOS): move it to its own folder, to one the
    /// person chooses, or keep it there. The answer is saved, so it is asked once.</summary>
    private async System.Threading.Tasks.Task OfferToLeaveDownloadsAsync(IClassicDesktopStyleApplicationLifetime desktop)
    {
        try
        {
            // A released Backspace (not a development build) keeping its
            // settings beside it.
            var root = AppPaths.ExeDirectory;
            if (Services.DownloadsRelocation.ProgramItem() is not { } program || !Services.DownloadsRelocation.IsProgram(program)
                || !string.Equals(System.IO.Path.GetFullPath(AppPaths.ConfigRoot), System.IO.Path.Combine(root, AppPaths.AppFolderName), Services.DownloadsRelocation.PathComparison)) return;
            var answered = ServiceLocator.Config.Current.Preferences.DownloadsMoveAnswered;
            if (!await System.Threading.Tasks.Task.Run(() => Services.DownloadsRelocation.ShouldOffer(root, answered))) return;
            var target = Services.DownloadsRelocation.Recommended();
            if (QuitRequested || _windowHost is null) return;
            _windowHost.Show();
            var owner = _windowHost.GetOrCreate();
            while (!QuitRequested)
            {
                var window = new Views.DownloadsMoveWindow(target);
                var choice = await window.ShowDialog<Views.DownloadsMoveWindow.Choice>(owner);
                if (choice == Views.DownloadsMoveWindow.Choice.Keep)
                {
                    // Closing the window counts too: never asked again.
                    await ServiceLocator.Config.UpdateAsync(c => c.Preferences.DownloadsMoveAnswered = true);
                    return;
                }
                target = window.Target;
                try
                {
                    // Saved first: Backspace.config moves with the answer in it.
                    await ServiceLocator.Config.UpdateAsync(c => c.Preferences.DownloadsMoveAnswered = true);
                    await System.Threading.Tasks.Task.Run(() => Services.DownloadsRelocation.Start(target));
                }
                catch (Exception ex)
                {
                    AppLogger.For<App>().Warning(ex, "Could not move Backspace out of Downloads");
                    await ServiceLocator.Config.UpdateAsync(c => c.Preferences.DownloadsMoveAnswered = false);
                    await DestructiveConfirmWindow.ShowInfoAsync(owner, Tr.Get("Code_App_BackspaceCouldNotMoveThere"), ex.Message);
                    continue;
                }
                AppLogger.For<App>().Information("Moving Backspace out of Downloads to {Target}", target);
                // The copy there waits for this one to close, then opens.
                QuitRequested = true;
                if (TrayIcon.GetIcons(this) is { } icons) foreach (var icon in icons) icon.IsVisible = false;
                desktop.Shutdown();
                return;
            }
        }
        catch (Exception ex) { AppLogger.For<App>().Warning(ex, "Could not offer to move Backspace out of Downloads"); }
    }

#if WINDOWS
    private static async System.Threading.Tasks.Task HandOverAsync(IClassicDesktopStyleApplicationLifetime desktop,
        Services.Platform.Windows.InstallationHandover.Other other)
    {
        var thisVersion = typeof(App).Assembly.GetName().Version?.ToString(3) ?? "";
        var reason = other.ThisCopyHasSettings ? Tr.Get("Code_App_MovingIsntOfferedBecauseThis") : null;
        var window = new Views.InstallationChoiceWindow(other.Installation, other.Version, thisVersion, reason is null, reason);
        desktop.MainWindow = window;
        var choice = await window.AskAsync();
        try
        {
            if (choice == Views.InstallationChoiceWindow.Choice.Update)
                await System.Threading.Tasks.Task.Run(() => Services.Platform.Windows.InstallationHandover.UpdateOther(other));
            else if (choice == Views.InstallationChoiceWindow.Choice.Move)
                Services.Platform.Windows.InstallationHandover.StartMove(other);
        }
        catch (Exception ex)
        {
            AppLogger.For<App>().Warning(ex, "Handing over to the other copy did not finish");
            var info = new DestructiveConfirmWindow(Tr.Get("Code_App_BackspaceCouldNotDoThat"), ex.Message, "");
            var closed = new System.Threading.Tasks.TaskCompletionSource();
            info.Closed += (_, _) => closed.TrySetResult();
            desktop.MainWindow = info;
            info.Show();
            await closed.Task;
        }
        desktop.Shutdown();
    }
#endif

    /// <summary>Opening a backup's editor is quick from the first time (U227,
    /// owner: "Why can't we precompute this when Backspace's main window first
    /// loads?"). A few seconds after start, while nothing else happens, one
    /// editor is built and thrown away, so its layout is ready. Reading rules
    /// takes no time worth preparing for (U438).</summary>
    private static void WarmUpEditor(TrayWindowHost host)
    {
        _ = System.Threading.Tasks.Task.Run(async () =>
        {
            try
            {
                await System.Threading.Tasks.Task.Delay(TimeSpan.FromSeconds(3)).ConfigureAwait(false);
                // Cloud folders are looked up here, off the window's thread:
                // the editor warmed up below then reads the answer (U247).
                RecommendedFilters.DetectCloudSyncFolders();
                Dispatcher.UIThread.Post(() =>
                {
                    // Only for a window that is open, and not on a computer too
                    // busy to open it quickly: building the editor would then
                    // hold the window for many seconds (32 s on the owner's,
                    // U433), to save a moment on an edit that may never come.
                    using var self = System.Diagnostics.Process.GetCurrentProcess();
                    if (host.Window is not { IsVisible: true } || DateTime.Now - self.StartTime > TimeSpan.FromSeconds(12)) return;
                    using var step = UiStallWatchdog.Doing("building an edit window ahead");
                    try
                    {
                        // No sources: nothing is measured or read.
                        var editor = new BackupEditorWindow(new Backup { Name = "warm-up" }, isNew: false);
                        editor.Measure(new Size(1100, 800));
                        editor.Arrange(new Rect(0, 0, 1100, 800));
                        // Its native window is created with it: closed, or it
                        // stayed alive with the whole editor for the life of
                        // the process (review, 30 November 2026).
                        editor.Close();
                        (editor.DataContext as IDisposable)?.Dispose();
                    }
                    catch (Exception ex) { AppLogger.For<App>().Debug(ex, "Editor warm-up failed"); }
                }, DispatcherPriority.ApplicationIdle);
            }
            catch (Exception ex) { AppLogger.For<App>().Debug(ex, "Editor warm-up failed"); }
        });
    }

    internal TrayWindowHost AttachDesktopWindows(IClassicDesktopStyleApplicationLifetime desktop)
    {
        if (_windowHost is not null) return _windowHost;
        desktop.ShutdownMode = ShutdownMode.OnExplicitShutdown;
        _windowHost = new TrayWindowHost(window =>
        {
            desktop.MainWindow = window;
            if (window is not null) window.Activated += (_, _) => RefreshTrayStatus();
            else if (QuitRequested) desktop.Shutdown();
            // How often the window asks the background service (U224).
            if (window is not null)
            {
                void Shown() => Services.BackgroundServiceActivity.WindowShown =
                    window.IsVisible && window.WindowState != WindowState.Minimized;
                window.PropertyChanged += (_, e) =>
                {
                    if (e.Property == Visual.IsVisibleProperty || e.Property == Window.WindowStateProperty) Shown();
                };
                window.Closed += (_, _) => Services.BackgroundServiceActivity.WindowShown = false;
                Shown();
            }
            else Services.BackgroundServiceActivity.WindowShown = false;

        });
        if (!Program.StartedInBackground)
        {
            var window = _windowHost.GetOrCreate();
            StartupClock.Mark("window made");
            window.Opened += (_, _) =>
            {
                StartupClock.Mark("window open");
                Dispatcher.UIThread.Post(() => StartupClock.Finish("window drawn"), DispatcherPriority.Background);
            };
        }
        else StartupClock.Finish("waiting in the tray");
        StartMemoryRelief(_windowHost);
        if (Program.Coordinator is { } coordinator)
        {
            void Forwarded(string[] args) => Dispatcher.UIThread.Post(() =>
            {
                if (QuitRequested) return;
                // Another copy is taking over (InstallationHandover, U100).
                if (args is [SingleInstanceCoordinator.QuitArgument]) { _windowHost.With(w => w.RequestQuit()); return; }
                Program.OpenFromBackground(); _windowHost.Show(w => w.HandleForwardedArgs(args));
            });
            coordinator.SecondInstanceForwarded += Forwarded;
            // One that came before anyone listened: in the tray no window
            // opens to pick it up (U463).
            if (Program.StartedInBackground && coordinator.DrainPending() is { } early) Forwarded(early);
        }
        return _windowHost;
    }

    private DispatcherTimer? _memoryRelief;

    /// <summary>U435: a minute after the window stops being shown, with
    /// nothing running in this process, the closed window's state is dropped
    /// and the memory no longer used goes back to the system; again after
    /// each piece of work ends while the window stays hidden.</summary>
    private void StartMemoryRelief(TrayWindowHost host)
    {
        var due = true;
        var held = 0L;
        DateTime? hiddenSince = null;
        _memoryRelief = new DispatcherTimer(TimeSpan.FromSeconds(30), DispatcherPriority.Background, (_, _) =>
        {
            if (QuitRequested || host.IsCreating) return;
            var window = host.Window;
            if (window is { IsVisible: true } && window.WindowState != WindowState.Minimized)
            {
                hiddenSince = null; due = true;
                return;
            }
            if (Views.MainWindow.HasWindowRunningOperation()) { due = true; return; }
            hiddenSince ??= DateTime.UtcNow;
            if (DateTime.UtcNow - hiddenSince < TimeSpan.FromMinutes(1)) return;
            var released = host.ReleaseWhenIdle();
            // Also when what the tray reads while the window is closed has piled up.
            if (!released && !due && GC.GetTotalMemory(false) - held < 32L * 1024 * 1024) return;
            due = false;
            try { Services.MemoryRelief.Release(released ? "the window was closed" : "nothing runs and the window is not shown"); }
            catch (Exception ex) { AppLogger.For<App>().Debug(ex, "Could not give memory back"); }
            held = GC.GetTotalMemory(false);
        });
        _memoryRelief.Start();
    }

    private int _healthchecksPending;

    /// <summary>Once settings stop changing for two seconds, Backspace's
    /// Healthchecks.io checks follow them (U211).</summary>
    private void HealthchecksFollowSettings()
    {
        // A key that doesn't work waits for Settings (saving the key tries again).
        if (!ServiceLocator.Config.Current.Monitoring.HealthchecksEnabled || ServiceLocator.Healthcheck.LastProblem is not null) return;
        if (System.Threading.Interlocked.Exchange(ref _healthchecksPending, 1) == 1) return;
        _ = System.Threading.Tasks.Task.Run(async () =>
        {
            await System.Threading.Tasks.Task.Delay(TimeSpan.FromSeconds(2));
            System.Threading.Volatile.Write(ref _healthchecksPending, 0);
            try { await ServiceLocator.Healthcheck.EnsureChecksAsync(System.Threading.CancellationToken.None); }
            catch (Exception ex) { AppLogger.For<App>().Warning(ex, "Could not update the Healthchecks.io checks"); }
        });
    }

    private void OnTrayMenuOpening(object? sender, EventArgs e)
    {
        // Force quit only matters once a quit is under way and stuck (U258).
        if (sender is NativeMenu menu)
            foreach (var item in menu.Items.OfType<NativeMenuItem>())
                // While an ordinary quit waits for work to stop: once QuitRequested
                // is set, there is nothing left to force, and Force quit
                // refused it, so the item never did anything (review, 30 November 2026).
                if (item.Header == Tr.Get("App_ForceQuit")) item.IsVisible = QuitUnderWay && !QuitRequested;
        RefreshTrayStatus();
    }

    private void ApplyTrayStatus()
    {
        var icons = TrayIcon.GetIcons(this);
        if (icons is null) return;
        foreach (var icon in icons)
            _trayPresenter.Apply(icon, _trayStatus, ServiceLocator.Config.Current.Preferences.Accent,
                AppStatus.Current == AppActivity.Syncing || ServiceRunning(), RestoreMainWindow);
    }

    /// <summary>A run in the background service counts as work in progress for
    /// the tray icon too (U260: a backup run by the service left the failed
    /// badge of its previous run on the tray icon).</summary>
    private static bool ServiceRunning()
    {
        try { return Services.ServiceActivity.AnyRunning(ServiceLocator.BackgroundActivity?.Current); }
        catch (Exception) { return false; }
    }

    internal async void RefreshTrayStatus()
    {
        if (ApplicationLifetime is not IClassicDesktopStyleApplicationLifetime || QuitRequested) return;
        _trayRefreshVersion++;
        if (_trayRefreshRunning) return;
        _trayRefreshRunning = true;
        try
        {
            int version;
            do
            {
                version = _trayRefreshVersion;
                // The menu keeps what it said until the new status is ready:
                // opening it refreshes it, and a menu emptied meanwhile showed
                // only "Checking schedules…".
                // Freeze this configuration before querying COM off the UI thread.
                var backups = System.Text.Json.JsonSerializer.Deserialize<System.Collections.Generic.List<Backup>>(
                    System.Text.Json.JsonSerializer.Serialize(ServiceLocator.Config.Current.Backups))!;
                _trayPauseTimer?.Stop();
                // One wake-up when a snooze expires; no recurring idle polling.
                var nextResume = backups.Where(b => b.Enabled)
                    .Select(b => b.Schedule.PausedUntilUtc)
                    .Where(t => t > DateTime.UtcNow).OrderBy(t => t).FirstOrDefault();
                if (nextResume is { } resume)
                {
                    _trayPauseTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(Math.Max(100, (resume - DateTime.UtcNow).TotalMilliseconds)) };
                    _trayPauseTimer.Tick += (_, _) => { _trayPauseTimer.Stop(); RefreshTrayStatus(); };
                    _trayPauseTimer.Start();
                }
                var scheduler = ServiceLocator.Scheduler;
                var executable = Environment.ProcessPath ?? "";
                var query = System.Threading.Tasks.Task.Run(() => TrayScheduleStatus.Schedules(backups, scheduler, executable, DateTime.UtcNow));
                // The menu says what the Backups tab says (U258): its cards,
                // made from the saved settings as the tab makes them.
                try
                {
                    var schedules = await query.WaitAsync(TimeSpan.FromSeconds(5));
                    _trayStatus = await TrayScheduleStatus.FromCardsAsync(ServiceLocator.Config.Current.Backups.ToList(), DateTime.UtcNow, schedules, TimeSpan.FromSeconds(5));
                }
                catch (TimeoutException)
                {
                    _trayStatus = new(ScheduleReadiness.Unknown, Tr.Get("Code_App_SchedulesNotVerified"), Tr.Get("Code_App_WindowsDidNotAnswerIn"));
                    ApplyTrayStatus();
                    // Keep only one outstanding OS query, even if menus reopen.
                    try { await query; } catch { }
                    continue;
                }
                if (version == _trayRefreshVersion) ApplyTrayStatus();
            } while (version != _trayRefreshVersion && !QuitRequested);
        }
        catch (Exception ex)
        {
            AppLogger.For<App>().Warning(ex, "Tray schedule check failed");
            _trayStatus = new(ScheduleReadiness.Unknown, Tr.Get("Code_App_SchedulesNotVerified"), Tr.Get("Code_App_CouldNotReadTheCurrent"));
            ApplyTrayStatus();
        }
        finally { _trayRefreshRunning = false; }
    }

    private readonly TrayClickGesture _trayClicks = new();
    private long _lastWindowDeactivatedAt = long.MinValue / 2;

    /// <summary>A click on the tray icon (U300, owner, 4 December 2026:
    /// "Double clicking on the systray icon should focus the window if open
    /// but not focused, and minimize the window to tray if the window was
    /// already focused"). A click shows and focuses the window at once; the
    /// second click of a double-click puts it away to the tray only when the
    /// window had the focus before the first. Avalonia reports each click
    /// (button up), not the double-click, so <see cref="TrayClickGesture"/>
    /// pairs them.</summary>
    private void OnTrayIconClicked(object? sender, EventArgs e)
    {
        var now = Environment.TickCount64;
        var doubleClick = PlatformSettings?.GetDoubleTapTime(Avalonia.Input.PointerType.Mouse) ?? TimeSpan.FromMilliseconds(500);
        var hadFocus = WindowHadFocus(now);
        var action = _trayClicks.Click(now, hadFocus, (long)doubleClick.TotalMilliseconds);
        AppLogger.For<App>().Information("Tray icon click: {Action} (window had the focus: {HadFocus})", action, hadFocus);
        switch (action)
        {
            case TrayClickGesture.Action.Show:
            case TrayClickGesture.Action.Refocus:
                RestoreMainWindow();
                break;
            case TrayClickGesture.Action.HideToTray:
                HideMainWindowToTray();
                break;
        }
    }

    /// <summary>Whether a Backspace window had the focus when the icon was
    /// clicked. Pressing the icon gives the focus to the taskbar first, so a
    /// window that lost it a moment before the click counts as focused.</summary>
    private bool WindowHadFocus(long now)
    {
        if (ApplicationLifetime is not IClassicDesktopStyleApplicationLifetime desktop) return false;
        var main = _windowHost is not null ? _windowHost.Window : desktop.MainWindow;
        if (main is null || !main.IsVisible || main.WindowState == WindowState.Minimized) return false;
        return desktop.Windows.Any(w => w.IsActive) || now - _lastWindowDeactivatedAt <= TrayClickGesture.FocusGraceMs;
    }

    /// <summary>The window goes to the tray. With another Backspace window
    /// open over it (an editor, a question), nothing is closed: the windows
    /// are minimized together instead, so nothing typed is lost.</summary>
    private void HideMainWindowToTray()
    {
        if (ApplicationLifetime is not IClassicDesktopStyleApplicationLifetime desktop || QuitRequested) return;
        var main = _windowHost is not null ? _windowHost.Window : desktop.MainWindow;
        if (main is not MainWindow window) return;
        try
        {
            // A notification is not a window someone works in: it stays on
            // its own and does not keep the main window out of the tray.
            if (desktop.Windows.Any(w => !ReferenceEquals(w, window) && w.IsVisible && !Equals(w.Tag, NotificationService.AlertTag)))
                window.WindowState = WindowState.Minimized;
            else window.CloseToTray();
        }
        catch (Exception ex) { AppLogger.For<App>().Warning(ex, "Could not put the window away to the tray"); }
    }

    /// <summary>Tray Quit uses the same safe operation drain as window
    /// close. Exit and ProcessExit handle committed engine teardown.</summary>
    private void OnTrayQuit(object? sender, EventArgs e)
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            if (_windowHost is not null) _windowHost.With(w => w.RequestQuit());
            else if (desktop.MainWindow is MainWindow window) window.RequestQuit();
            else desktop.Shutdown();
        }
    }

    /// <summary>Flag set when the user has chosen "Quit Backspace"
    /// from the tray menu (or another truly-exit path). MainWindow
    /// reads this in its Closing handler to know whether to honour
    /// the MinimizeToTrayOnClose preference or just shut down.</summary>
    public static bool QuitRequested { get; set; }
    internal static bool ForceQuitRequested { get; set; }
    /// <summary>An ordinary quit is waiting for work to stop.</summary>
    internal static bool QuitUnderWay { get; set; }

    private async void OnTrayForceQuit(object? sender, EventArgs e)
    {
        if (_windowHost is not null) await _windowHost.GetOrCreate().RequestForceQuitAsync();
        else if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime { MainWindow: MainWindow window })
            await window.RequestForceQuitAsync();
    }

    /// <summary>Quits so that an update or a new language can start Backspace
    /// again (<see cref="MainWindow.TryQuitForUpdateAsync"/>), also from the
    /// tray, where there is no window: one is made, never shown, and quits as
    /// the tray's Quit does (U463).</summary>
    internal async System.Threading.Tasks.Task<bool> TryQuitForUpdateAsync(Action prepare, bool serviceWorkGoesOn = false)
    {
        var window = _windowHost?.Window ?? (ApplicationLifetime as IClassicDesktopStyleApplicationLifetime)?.MainWindow as MainWindow;
        if (window is null)
        {
            if (_windowHost is null || QuitRequested) return false;
            // Asked first: no window is made while work holds the restart.
            if (await MainWindow.HoldsRestartAsync(serviceWorkGoesOn) || QuitRequested || _windowHost.IsCreating) return false;
            window = _windowHost.GetOrCreate();
        }
        return await window.TryQuitForUpdateAsync(prepare, serviceWorkGoesOn);
    }

    /// <summary>Runs you started that a restart left waiting go on in the
    /// tray, without a window (U463).</summary>
    internal async System.Threading.Tasks.Task TakeUpWaitingRunsAsync()
    {
        try
        {
            if (await System.Threading.Tasks.Task.Run(ViewModels.BackupsViewModel.RunsWaitToResume) && !QuitRequested) _windowHost?.MakeState();
        }
        catch (Exception ex) { AppLogger.For<App>().Warning(ex, "The runs left waiting could not be taken up; they are once the window opens"); }
    }

    internal void RestoreMainWindow()
    {
        if (!QuitRequested) Program.OpenFromBackground();
        if (ApplicationLifetime is not IClassicDesktopStyleApplicationLifetime desktop) return;
        if (_windowHost is not null)
        {
            if (!QuitRequested) _windowHost.Show();
            return;
        }
        var w = desktop.MainWindow;
        if (w is null) return;
        try
        {
            if (!w.IsVisible) w.Show();
            if (w.WindowState == WindowState.Minimized) w.WindowState = WindowState.Normal;
            w.Activate();
        }
        catch (Exception ex) { AppLogger.For<App>().Warning(ex, "RestoreMainWindow threw"); }
    }

    private void ApplyThemeFromConfig()
    {
        var theme = ServiceLocator.Config.Current.Preferences.Theme;
        if (_lastAppliedTheme == theme) return;

        RequestedThemeVariant = theme switch
        {
            AppTheme.Dark   => ThemeVariant.Dark,
            AppTheme.System => ThemeVariant.Default,
            _               => ThemeVariant.Light,
        };
        _lastAppliedTheme = theme;
    }

    /// <summary>
    /// Swaps in the user's chosen accent palette. One dictionary owns
    /// the BS.Brush.Accent / AccentHover / AccentDeep / AccentTint brushes;
    /// switching replaces just that dictionary so we don't churn icons or
    /// the core theme.
    /// </summary>
    internal void ApplyAccentFromConfig()
    {
        var accent = ServiceLocator.Config.Current.Preferences.Accent;
        if (_lastAppliedAccent == accent && _currentAccent is not null) return;

        var uri = accent switch
        {
            AccentColor.Emerald     => new Uri("avares://Backspace/Themes/Accent_Emerald.axaml"),
            AccentColor.Plum        => new Uri("avares://Backspace/Themes/Accent_Plum.axaml"),
            AccentColor.Graphite    => new Uri("avares://Backspace/Themes/Accent_Graphite.axaml"),
            AccentColor.Terracotta  => new Uri("avares://Backspace/Themes/Accent_Terracotta.axaml"),
            _                       => new Uri("avares://Backspace/Themes/Accent_Ocean.axaml"),
        };

        var include = new ResourceInclude(uri) { Source = uri };

        // Add-then-remove (instead of remove-then-add) so DynamicResource
        // lookups for accent brushes never see a moment where neither
        // dictionary is present — Avalonia walks dictionaries in reverse
        // order, so the new one wins immediately and the old one becomes
        // unreachable before we drop it.
        Resources.MergedDictionaries.Add(include);
        if (_currentAccent is not null)
            Resources.MergedDictionaries.Remove(_currentAccent);
        _currentAccent = include;
        _lastAppliedAccent = accent;
        ApplyAccentToStandardControls(include);
    }

    /// <summary>Check boxes, the selected tab's underline, radio buttons and
    /// other standard controls take Backspace's accent, not Windows' (owner,
    /// 12 November 2026: "Since when do we use orange as the checkbox colors
    /// and underline for Schedule?" — their Windows accent is orange-red;
    /// those controls had always followed it, unlike the rest of the app).</summary>
    private ResourceDictionary? _standardAccent;

    private void ApplyAccentToStandardControls(ResourceInclude include)
    {
        try
        {
            // The app's own resources are looked up before the Fluent theme's,
            // so these replace Windows' accent for every standard control.
            var theme = Styles.OfType<Avalonia.Themes.Fluent.FluentTheme>().FirstOrDefault();
            var colors = new ResourceDictionary();
            foreach (var variant in new[] { ThemeVariant.Light, ThemeVariant.Dark })
            {
                if (!include.TryGetResource("BS.Brush.Accent", variant, out var value) || value is not Avalonia.Media.ISolidColorBrush brush) continue;
                var accent = brush.Color;
                var shades = new ResourceDictionary
                {
                    ["SystemAccentColor"] = accent,
                    // Light: fills use Dark1; dark: fills use Light2. Both are the accent itself.
                    ["SystemAccentColorDark1"] = variant == ThemeVariant.Light ? accent : Shade(accent, -0.15),
                    ["SystemAccentColorDark2"] = Shade(accent, variant == ThemeVariant.Light ? -0.12 : -0.30),
                    ["SystemAccentColorDark3"] = Shade(accent, variant == ThemeVariant.Light ? -0.25 : -0.45),
                    ["SystemAccentColorLight1"] = variant == ThemeVariant.Dark ? accent : Shade(accent, 0.15),
                    ["SystemAccentColorLight2"] = variant == ThemeVariant.Dark ? accent : Shade(accent, 0.30),
                    ["SystemAccentColorLight3"] = Shade(accent, variant == ThemeVariant.Dark ? 0.15 : 0.45),
                };
                // The tick in a box, the dot in a circle: a dark one on a light accent (U463).
                if (include.TryGetResource("BS.Brush.OnAccent", variant, out var on) && on is Avalonia.Media.ISolidColorBrush mark && mark.Color != Avalonia.Media.Colors.White)
                    foreach (var part in new[] { "CheckBoxCheckGlyphForegroundChecked", "CheckBoxCheckGlyphForegroundIndeterminate", "RadioButtonCheckGlyphFill", "ToggleSwitchKnobFillOn" })
                        foreach (var state in new[] { "", "PointerOver", "Pressed" }) shades[part + state] = mark;
                colors.ThemeDictionaries[variant] = shades;
                // The theme's own brushes (a ticked box's fill) look for the accent inside the
                // theme and never reach the resources above: theirs is the theme's palette (U446).
                if (theme is null) continue;
                if (theme.Palettes.TryGetValue(variant, out var palette)) palette.Accent = accent;
                else theme.Palettes[variant] = new Avalonia.Themes.Fluent.ColorPaletteResources { Accent = accent };
            }
            Resources.MergedDictionaries.Add(colors);
            if (_standardAccent is not null) Resources.MergedDictionaries.Remove(_standardAccent);
            _standardAccent = colors;
        }
        catch (Exception ex) { AppLogger.For<App>().Warning(ex, "Could not apply the accent to standard controls"); }
    }

    /// <summary>The colour mixed towards white (positive) or black (negative).</summary>
    internal static Avalonia.Media.Color Shade(Avalonia.Media.Color c, double amount)
    {
        byte Mix(byte v) => (byte)Math.Clamp(Math.Round(amount >= 0 ? v + (255 - v) * amount : v * (1 + amount)), 0, 255);
        return Avalonia.Media.Color.FromArgb(c.A, Mix(c.R), Mix(c.G), Mix(c.B));
    }
}
