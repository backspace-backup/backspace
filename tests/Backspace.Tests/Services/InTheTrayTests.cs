using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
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
        try
        {
            set.SetValue(app, proxy);
            desktop.Host = app.AttachDesktopWindows(proxy);
            // As a minute after the window closed: its pages are gone too.
            desktop.Host.Window!.Show();
            desktop.Host.Window!.CloseToTray();
            for (var i = 0; i < 100 && desktop.Host.Window is not null; i++) { Dispatcher.UIThread.RunJobs(); await Task.Delay(20); }
            Assert.Null(desktop.Host.Window);
            Assert.True(desktop.Host.ReleaseWhenIdle());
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
            WindowsUpdateRuntime.Pending = null;
            WindowsUpdateRuntime.RestartAfterExit = false;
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
