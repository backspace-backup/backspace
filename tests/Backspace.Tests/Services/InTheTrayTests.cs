using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using Backspace.Models;
using Backspace.Services;
using Backspace.Tests.TestHelpers;
using Backspace.ViewModels;
using Backspace.Views;
using Xunit;

namespace Backspace.Tests.Services;

/// <summary>U463: Backspace as it is most of the time, in the tray with no
/// window at all, with the app's own window handling and nothing of it
/// replaced. Tests that replaced it missed that an automatic update never
/// installed there and that a notification opened the wrong page.</summary>
public sealed class InTheTrayTests
{
    /// <summary>The desktop as Avalonia gives it to the app; quitting is counted.</summary>
    public class Desktop : DispatchProxy
    {
        internal TrayWindowHost? Host;
        internal Window? Main;
        internal readonly List<Window> Others = [];
        internal int Quits;
        protected override object? Invoke(MethodInfo? method, object?[]? args) => method!.Name switch
        {
            "get_MainWindow" => Main,
            "set_MainWindow" => Main = (Window?)args![0],
            "get_Windows" => (IReadOnlyList<Window>)[.. Others, .. Host?.Window is { } w ? new Window[] { w } : []],
            "Shutdown" => ++Quits,
            _ => method.ReturnType == typeof(bool) ? false : method.ReturnType.IsValueType && method.ReturnType != typeof(void) ? Activator.CreateInstance(method.ReturnType) : null,
        };
    }

    private static async Task InTheTrayAsync(Func<App, Desktop, Task> test)
    {
        var app = (App)Application.Current!;
        const BindingFlags own = BindingFlags.Instance | BindingFlags.NonPublic;
        var (host, relief) = (typeof(App).GetField("_windowHost", own)!, typeof(App).GetField("_memoryRelief", own)!);
        // Avalonia lets it be set only while the app starts.
        var set = typeof(Application).GetFields(own).Single(f => f.FieldType == typeof(IApplicationLifetime));
        var (lifetime, quit) = (app.ApplicationLifetime, App.QuitRequested);
        var proxy = DispatchProxy.Create<IClassicDesktopStyleApplicationLifetime, Desktop>();
        var desktop = (Desktop)(object)proxy;
        App.QuitRequested = false;
        // Without its tray icon Backspace quits as its window closes; an
        // earlier test can have left it off.
        var (icon, toTray) = (ServiceLocator.Config.Current.Preferences.ShowTrayIcon, ServiceLocator.Config.Current.Preferences.MinimizeToTrayOnClose);
        ServiceLocator.Config.Update(c => { c.Preferences.ShowTrayIcon = true; c.Preferences.MinimizeToTrayOnClose = true; });
        try
        {
            set.SetValue(app, proxy);
            desktop.Host = app.AttachDesktopWindows(proxy);
            // As a minute after the window closed: its pages are gone too.
            desktop.Host.Window!.Show();
            desktop.Host.Window!.CloseToTray();
            for (var i = 0; i < 100 && desktop.Host.Window is not null; i++) { Dispatcher.UIThread.RunJobs(); await Task.Delay(20); }
            Assert.Null(desktop.Host.Window);
            // Work an earlier test left ends first: the pages stay until then.
            var released = desktop.Host.ReleaseWhenIdle();
            for (var i = 0; i < 1500 && !released; i++) { Dispatcher.UIThread.RunJobs(); await Task.Delay(20); released = desktop.Host.ReleaseWhenIdle(); }
            Assert.True(released, $"Kept by: runs waiting {desktop.Host.RunsWait}, backups {string.Join(",", ServiceLocator.Orchestrator.SnapshotRunningBackupIds())}, restores {ServiceLocator.ActiveRestores.HasRunning}, "
                + $"mounts {ServiceLocator.SnapshotMounts?.HasPendingOperations}, readers {ServiceLocator.Maintenance.HasReaders}, maintenance {ServiceLocator.Maintenance.IsActive}");
            await test(app, desktop);
        }
        finally
        {
            App.QuitRequested = true;
            desktop.Host?.Window?.Close();
            desktop.Host?.Dispose();
            (relief.GetValue(app) as DispatcherTimer)?.Stop();
            host.SetValue(app, null);
            set.SetValue(app, lifetime);
            App.QuitRequested = quit;
            // The update test really quits: later tests of this process start work again.
            ServiceLocator.Maintenance.ResetShutdownForTests();
            ScheduleLoop.HeldForUpdate = false;
            WindowsUpdateRuntime.Pending = null;
            WindowsUpdateRuntime.RestartAfterExit = false;
            ServiceLocator.Config.Update(c => { c.Preferences.ShowTrayIcon = icon; c.Preferences.MinimizeToTrayOnClose = toTray; });
        }
    }

    [AvaloniaFact]
    public Task An_automatic_update_installs_while_Backspace_is_in_the_tray() => InTheTrayAsync(async (app, desktop) =>
    {
        using var updates = new WindowsUpdateViewModel();
        Assert.True(updates.WindowClosed());
        // A notification is no window someone works in; an open window is.
        var other = new Window { Tag = NotificationService.AlertTag };
        other.Show(); desktop.Others.Add(other);
        Assert.True(updates.WindowClosed());
        other.Tag = null;
        Assert.False(updates.WindowClosed());
        other.Close(); desktop.Others.Clear();

        var plan = new WindowsUpdatePackage.Plan { Version = "99.0.0" };
        var restart = (Func<Action, Task<bool>>)typeof(WindowsUpdateViewModel).GetField("_requestRestart", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(updates)!;
        // Work that runs holds it, without making a window.
        MainWindow.ServiceRunningOverride = () => true;
        try { Assert.False(await restart(() => WindowsUpdateRuntime.Pending = plan)); }
        finally { MainWindow.ServiceRunningOverride = () => false; }
        try
        {
            Assert.Null(desktop.Host!.Window);
            Assert.Null(WindowsUpdateRuntime.Pending);
            Assert.Equal(0, desktop.Quits);
            Assert.True(await restart(() => WindowsUpdateRuntime.Pending = plan));
            Dispatcher.UIThread.RunJobs();
            Assert.Same(plan, WindowsUpdateRuntime.Pending);
            Assert.Equal(1, desktop.Quits); // Backspace quits, and the update installs as it ends
        }
        finally { MainWindow.ServiceRunningOverride = null; }
    });

    /// <summary>The window's constructor was the only thing that started
    /// looking for updates: started in the tray, Backspace never did.</summary>
    [Fact]
    public void Updates_are_looked_for_as_Backspace_starts_not_as_its_window_opens()
    {
        var folder = AppContext.BaseDirectory;
        while (!System.IO.File.Exists(System.IO.Path.Combine(folder, "AGENTS.md"))) folder = System.IO.Path.GetDirectoryName(folder)!;
        var callers = System.IO.Directory.GetFiles(System.IO.Path.Combine(folder, "src", "Backspace"), "*.cs", System.IO.SearchOption.AllDirectories)
            .Where(file => !file.Replace('\\', '/').Contains("/obj/") && System.IO.File.ReadAllText(file).Contains("UpdateCheck.Begin(")).Select(System.IO.Path.GetFileName);
        Assert.Equal(["App.axaml.cs"], callers);
    }

    /// <summary>A run left waiting for its conditions by a restart goes on in
    /// the tray; the pages that hold it aren't let go of meanwhile, so the
    /// window's Stop still ends it.</summary>
    [AvaloniaFact]
    public Task A_run_left_waiting_is_taken_up_in_the_tray_and_Stop_ends_it() => InTheTrayAsync(async (app, desktop) =>
    {
        var backup = new Backup { Name = "Waiting", SourcePaths = { "C:\\nowhere" }, Schedule = { SkipOnBattery = true } };
        ServiceLocator.Config.Update(c => c.Backups.Add(backup));
        var battery = ManualRunConditions.OnBattery;
        var poll = ManualRunConditions.Poll;
        (ManualRunConditions.OnBattery, ManualRunConditions.Poll) = (() => true, TimeSpan.FromMilliseconds(50));
        async Task Until(Func<bool> met) { for (var i = 0; i < 300 && !met(); i++) { Dispatcher.UIThread.RunJobs(); await Task.Delay(20); } Assert.True(met()); }
        try
        {
            // Nothing waits: no pages are made.
            await app.TakeUpWaitingRunsAsync();
            Assert.False(desktop.Host!.HoldsState);
            QueuedManualRuns.Add(new(backup.Id, null, false, false, DateTime.UtcNow));
            await app.TakeUpWaitingRunsAsync();
            Assert.True(desktop.Host.HoldsState);
            Assert.Null(desktop.Host.Window);
            await Until(() => desktop.Host.RunsWait);
            Assert.False(desktop.Host.ReleaseWhenIdle());
            Assert.True(desktop.Host.HoldsState);
            // Opened: the same run, still waiting; Stop ends it for good.
            desktop.Host.Show();
            var pages = ((MainWindowViewModel)desktop.Host.Window!.DataContext!).Backups;
            var card = pages.Cards.Single(c => c.Id == backup.Id);
            await Until(() => card.IsQueued);
            Assert.True(pages.RunsWaitHere);
            await pages.CancelRunCommand.ExecuteAsync(card);
            await Until(() => !pages.RunsWaitHere);
            Assert.Empty(QueuedManualRuns.Load());
            desktop.Host.Window.CloseToTray();
            await Until(() => desktop.Host.Window is null);
            Assert.True(desktop.Host.ReleaseWhenIdle());
        }
        finally
        {
            (ManualRunConditions.OnBattery, ManualRunConditions.Poll) = (battery, poll);
            QueuedManualRuns.Clear();
            ServiceLocator.Config.Update(c => c.Backups.RemoveAll(b => b.Id == backup.Id));
        }
    });

    /// <summary>A run the background service does for you keeps the pages from
    /// its start: unplugged after they had gone, it waited in the old ones and
    /// in the new ones, and Stop ended only one of the two.</summary>
    [AvaloniaFact]
    public Task A_run_of_the_service_keeps_the_pages_that_may_have_to_wait_for_it() => InTheTrayAsync(async (_, desktop) =>
    {
        var backup = new Backup { Name = "In the service", SourcePaths = { "C:\\nowhere" }, Schedule = { SkipOnBattery = true } };
        ServiceLocator.Config.Update(c => c.Backups.Add(backup));
        async Task Until(Func<bool> met) { for (var i = 0; i < 300 && !met(); i++) { Dispatcher.UIThread.RunJobs(); await Task.Delay(20); } Assert.True(met()); }
        try
        {
            desktop.Host!.Show();
            var pages = ((MainWindowViewModel)desktop.Host.Window!.DataContext!).Backups;
            var card = pages.Cards.Single(c => c.Id == backup.Id);
            var runs = 0;
            // The service's run: it ends when asked to stop.
            var stopped = new TaskCompletionSource();
            var following = pages.RunFollowingConditionsAsync(card, [], ManualRunConditions.Decision.None, async (ct, _, _) =>
            {
                runs++;
                await Task.WhenAny(Task.Delay(-1, ct), stopped.Task);
                return null;
            });
            desktop.Host.Window.CloseToTray();
            await Until(() => desktop.Host.Window is null);
            Assert.False(desktop.Host.ReleaseWhenIdle());
            stopped.TrySetResult();
            await Until(() => following.IsCompleted);
            Assert.Equal(1, runs);
            Assert.True(desktop.Host.ReleaseWhenIdle());
        }
        finally
        {
            QueuedManualRuns.Clear();
            ServiceLocator.Config.Update(c => c.Backups.RemoveAll(b => b.Id == backup.Id));
        }
    });

    /// <summary>Save and run, done by the background service: a minute after
    /// the window closed its pages went, and the backup was stopped with them.</summary>
    [AvaloniaFact]
    public Task Save_and_run_goes_on_once_the_window_is_closed() => InTheTrayAsync(async (_, desktop) =>
    {
        var run = BackupsViewModel.RunSaved;
        var ends = new TaskCompletionSource();
        CancellationToken? given = null;
        BackupsViewModel.RunSaved = (_, ct, _) => { given = ct; return ends.Task.WaitAsync(ct); };
        async Task Until(Func<bool> met) { for (var i = 0; i < 300 && !met(); i++) { Dispatcher.UIThread.RunJobs(); await Task.Delay(20); } Assert.True(met()); }
        try
        {
            desktop.Host!.Show();
            var pages = ((MainWindowViewModel)desktop.Host.Window!.DataContext!).Backups;
            pages.FireBackgroundRun(new Backup { Name = "Saved", SourcePaths = { "C:\\nowhere" } });
            await Until(() => given is not null);
            desktop.Host.Window.CloseToTray();
            await Until(() => desktop.Host.Window is null);
            Assert.False(desktop.Host.ReleaseWhenIdle());
            // A restart for an update lets go of the pages whatever runs.
            pages.Dispose();
            Assert.False(given!.Value.IsCancellationRequested);
            ends.TrySetResult();
            await Until(() => !pages.RunsWaitHere);
            Assert.True(desktop.Host.ReleaseWhenIdle());
        }
        finally { ends.TrySetResult(); BackupsViewModel.RunSaved = run; }
    });

    /// <summary>With ten backups started at once the service takes eight. Stop
    /// on one of the others did nothing, and it ran once there was room.</summary>
    [AvaloniaFact]
    public async Task Stop_gives_up_a_backup_the_service_has_not_taken_yet()
    {
        var backup = new Backup { Name = "Tenth", SourcePaths = { "C:\\nowhere" } };
        ServiceLocator.Config.Update(c => c.Backups.Add(backup));
        var run = BackupsViewModel.RunSaved;
        async Task Until(Func<bool> met) { for (var i = 0; i < 300 && !met(); i++) { Dispatcher.UIThread.RunJobs(); await Task.Delay(20); } Assert.True(met()); }
        try
        {
            using var pages = new BackupsViewModel(new BackgroundBackupViewModel());
            var card = pages.Cards.Single(c => c.Id == backup.Id);
            // Run now, then Save and run.
            var stopped = 0;
            async Task Waits(CancellationToken ct) { pages.ShowServiceQueued(backup.Id, "waiting for the background service to start it"); try { await Task.Delay(-1, ct); } finally { stopped++; } }
            var following = pages.RunFollowingConditionsAsync(card, null, ManualRunConditions.Decision.None, async (ct, _, _) => { await Waits(ct); return null; });
            await Until(() => card.IsQueued);
            await pages.CancelRunCommand.ExecuteAsync(card);
            await Until(() => following.IsCompleted);
            Assert.Equal((1, false, false), (stopped, card.IsQueued, card.IsRunning));
            BackupsViewModel.RunSaved = (_, ct, queued) => { queued("waiting for the background service to start it"); return Waits(ct); };
            pages.FireBackgroundRun(backup);
            await Until(() => card.IsQueued);
            await pages.CancelRunCommand.ExecuteAsync(card);
            await Until(() => !pages.RunsWaitHere);
            Assert.Equal((2, false, false), (stopped, card.IsQueued, card.IsRunning));
        }
        finally
        {
            BackupsViewModel.RunSaved = run;
            ServiceLocator.Config.Update(c => c.Backups.RemoveAll(b => b.Id == backup.Id));
        }
    }

    /// <summary>Stop on the check that follows a backup you started is your
    /// stop, not a check that did not finish.</summary>
    [AvaloniaFact]
    public async Task Stop_on_the_checks_after_a_run_now_is_recorded_as_yours()
    {
        using var workspace = new TempWorkspace("stop-after");
        var source = workspace.Sub("source");
        System.IO.File.WriteAllText(System.IO.Path.Combine(source, "notes.txt"), "hello");
        var disk = new Destination { Name = "Disk", Kind = DestinationKind.LocalFolder, PathOrSubpath = workspace.Sub("repository") };
        var backup = new Backup { Name = "Checked after", UseVss = false, VssDisabledAcknowledged = true, SourcePaths = { source },
            Targets = { new() { DestinationId = disk.Id } }, Checks = [new() { Kind = CheckKind.Structure }] };
        ServiceLocator.Config.Update(c => { c.Destinations.Add(disk); c.Backups.Add(backup); });
        var engine = (InMemoryBackupEngine)ServiceLocator.Engine;
        var held = engine.HoldCheck;
        var checking = false;
        engine.HoldCheck = async (_, ct) => { checking = true; await Task.Delay(-1, ct); };
        async Task Until(Func<bool> met) { for (var i = 0; i < 1000 && !met(); i++) { Dispatcher.UIThread.RunJobs(); await Task.Delay(20); } Assert.True(met()); }
        try
        {
            using var pages = new BackupsViewModel(new BackgroundBackupViewModel());
            var card = pages.Cards.Single(c => c.Id == backup.Id);
            var following = pages.RunFollowingConditionsAsync(card, null, ManualRunConditions.Decision.None,
                async (ct, _, _) => await Task.Run(() => ServiceLocator.Orchestrator.RunBackupAsync(backup, ct)));
            await Until(() => checking);
            await pages.CancelRunCommand.ExecuteAsync(card);
            await Until(() => following.IsCompleted);
            var records = await Task.Run(() => ServiceLocator.Logs.LoadHistoryByBackupId(backup.Id));
            Assert.Equal(BackupRunStatus.Success, records.Single(r => r.Kind == RunKind.Backup).Status);
            Assert.True(records.Single(r => r.Kind == RunKind.Check).StoppedByYou);
        }
        finally
        {
            engine.HoldCheck = held;
            ServiceLocator.Config.Update(c => { c.Backups.RemoveAll(b => b.Id == backup.Id); c.Destinations.RemoveAll(d => d.Id == disk.Id); });
        }
    }

    /// <summary>The macOS and Linux background service, and Backspace in the
    /// tray, follow what another process saves: a backup added, turned off.</summary>
    [Fact]
    public void The_schedule_follows_settings_another_process_saves()
    {
        var other = new ConfigStore();
        other.Load();
        var backup = new Backup { Name = "Added elsewhere", SourcePaths = { "C:\\nowhere" }, Schedule = new BackupSchedule { Frequency = ScheduleFrequency.Daily } };
        Assert.DoesNotContain(DesktopSchedule.Plans()!, p => p.Backup.Id == backup.Id);
        other.Update(c => c.Backups.Add(backup));
        try
        {
            Assert.Contains(DesktopSchedule.Plans()!, p => p.Backup.Id == backup.Id);
            other.Update(c => c.Backups.Single(b => b.Id == backup.Id).Enabled = false);
            Assert.All(DesktopSchedule.Plans()!.Where(p => p.Backup.Id == backup.Id), p => Assert.False(p.Backup.Enabled));
        }
        finally { other.Update(c => c.Backups.RemoveAll(b => b.Id == backup.Id)); DesktopSchedule.Plans(); }
    }

    [AvaloniaFact]
    public Task A_notification_clicked_in_the_tray_opens_its_run() => InTheTrayAsync(async (app, desktop) =>
    {
        await Task.Yield();
        var backup = new Backup { Name = "Tray", SourcePaths = { "C:\\nowhere" } };
        ServiceLocator.Config.Update(c => c.Backups.Add(backup));
        try
        {
            var run = new RunRecord { BackupId = backup.Id, BackupName = backup.Name, StartedUtc = DateTime.UtcNow.AddHours(-1), EndedUtc = DateTime.UtcNow, Status = BackupRunStatus.Failed, Summary = "The drive was away." };
            ServiceLocator.Logs.AppendRun(run);
            AppNavigator.OpenWindowThen(() => AppNavigator.OpenRun(backup.Id, run.Id));
            for (var i = 0; i < 200 && (desktop.Host!.Window?.DataContext as MainWindowViewModel)?.Logs.SelectedRun?.Id != run.Id; i++) { Dispatcher.UIThread.RunJobs(); await Task.Delay(20); }
            var model = (MainWindowViewModel)desktop.Host!.Window!.DataContext!;
            Assert.True(desktop.Host.Window.IsVisible);
            Assert.Equal(NavItem.Logs, model.SelectedNav);
            Assert.Equal(run.Id, model.Logs.SelectedRun?.Id);
        }
        finally { ServiceLocator.Config.Update(c => c.Backups.RemoveAll(b => b.Id == backup.Id)); }
    });
}
