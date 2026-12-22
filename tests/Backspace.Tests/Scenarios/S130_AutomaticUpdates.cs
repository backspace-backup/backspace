using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Styling;
using Backspace.Services;
using Backspace.Tests.Services;
using Backspace.ViewModels;
using Backspace.Views;
using Xunit;

namespace Backspace.Tests.Scenarios;

/// <summary>
/// U317 (owner, 5 December 2026): "We should implement automatic updates (and
/// restart of Backspace), enabled by default at the same interval as when it
/// checks for update. Otherwise non power users will never update. Maybe ...
/// wait for no jobs to be running (backup or checks or restore or a mounted
/// backup)". An automatic check that finds a release downloads it, then
/// restarts into it once nothing runs, no backup is mounted and the window is
/// closed; the new version opens in the tray. Turned off, it only tells.
/// Runs on Windows, macOS and Linux (U317, owner: "Always ensure feature
/// parity"; the cross-platform workflow runs it on each).
/// </summary>
[Collection(ScenarioCollection.Name)]
public sealed class S130_AutomaticUpdates : ScenarioBase
{
    protected override string ScenarioName => "S130-automatic-updates";
    [AvaloniaFact] public Task Run_S130() => Run();

    protected override async Task RunAsync(ScenarioContext ctx)
    {
        App.QuitRequested = false;
        // Scenarios share the preferences: S62 skips 99.0.0, which an automatic
        // update rightly leaves alone.
        ServiceLocator.Config.Update(c => c.Preferences.SkippedUpdateVersion = "");
        Assert.True(ServiceLocator.Config.Current.Preferences.InstallUpdatesAutomatically); // on by default
        Assert.Equal("Weekly", new Backspace.Models.AppPreferences().UpdateCheckFrequency); // checked weekly by default (owner, 5 December)
        var running = new List<string> { "«local_c» backup" };
        var mounted = false;
        var windowClosed = false;
        var restarts = 0;
        using var http = new HttpClient(new WindowsUpdateTests.ReplyHandler(WindowsUpdateTests.ReleaseJson()));
        using var updates = new WindowsUpdateViewModel(http, prepare => { restarts++; prepare(); return Task.FromResult(true); }, true);
        updates.RunningWork = () => Task.FromResult<System.Collections.Generic.IReadOnlyList<string>>(running.ToArray());
        updates.Mounted = () => mounted;
        updates.WindowClosed = () => windowClosed;
        updates.AskWhenBusy = (_, _) => throw new InvalidOperationException("An automatic update never asks.");
        var plan = new WindowsUpdatePackage.Plan { Version = "99.0.0" };
        updates.UsePrepared(plan); // already downloaded: the test sends no download
        var poll = WindowsUpdateViewModel.WaitPoll;
        WindowsUpdateViewModel.WaitPoll = TimeSpan.FromMilliseconds(100);
        try
        {
            using var settings = new SettingsViewModel(updates);
            var view = new SettingsView { DataContext = settings };
            var window = ctx.Driver.Show(new Window { Width = 920, Height = 900, Content = view, RequestedThemeVariant = ThemeVariant.Light });
            await ctx.Driver.PumpAsync(100);

            // The automatic check finds 99.0.0: it waits for the backup, asking nothing.
            await updates.CheckAsync(manual: false);
            Assert.True(ctx.Driver.WaitFor(() => updates.IsWaitingForWork, 5000), "The automatic update did not start waiting: " + updates.Status);
            Assert.Equal("Waiting for «local_c» backup to finish. Backspace then restarts to 99.0.0 by itself.", updates.Status);
            Assert.Equal("Stop it and restart now", updates.RestartNowLabel);

            // The backup ends, but the window is open: it waits for it to close.
            running.Clear();
            Assert.True(ctx.Driver.WaitFor(() => updates.Status.Contains("installs when you close this window", StringComparison.Ordinal), 5000), updates.Status);
            Assert.Equal("Restart now", updates.RestartNowLabel);
            Assert.Equal(0, restarts);
            var card = view.FindControl<Border>("AppUpdatesCard")!;
            card.BringIntoView(); await ctx.Driver.PumpAsync(200);
            var box = view.FindControl<CheckBox>("InstallAutomaticallyBox")!;
            Assert.True(box.IsChecked);
            Assert.True(box.IsEffectivelyVisible);
            ctx.Snapshot(window, "downloaded, waiting for the window to close",
                "Settings › App updates after an automatic check: \"Backspace 99.0.0 is downloaded. It installs when you close this window (Backspace stays in the tray), or now with Restart now.\", a Restart now button, and below \"Install updates automatically\" ticked with what it waits for.");

            // Window closed, but a backup is mounted: still waiting.
            windowClosed = true; mounted = true;
            Assert.True(ctx.Driver.WaitFor(() => updates.Status.Contains("close the mounted backup", StringComparison.Ordinal), 5000), updates.Status);
            Assert.Equal(0, restarts);

            // Nothing holds it: it restarts, to open in the tray.
            mounted = false;
            Assert.True(ctx.Driver.WaitFor(() => restarts == 1, 5000), "It did not restart once nothing held it.");
            Assert.True(plan.Background, "The new version would open its window instead of the tray.");
            Assert.Same(plan, WindowsUpdateRuntime.Pending);
            WindowsUpdateRuntime.Pending = null;
            window.Close();

            // Turned off: an automatic check only tells.
            using var manualOnly = new WindowsUpdateViewModel(http, _ => { restarts++; return Task.FromResult(true); }, true);
            manualOnly.InstallAutomatically = false;
            await TestHelpers.SettingsSaves.DoneAsync();
            Assert.False(ServiceLocator.Config.Current.Preferences.InstallUpdatesAutomatically);
            manualOnly.UsePrepared(new WindowsUpdatePackage.Plan { Version = "99.0.0" });
            manualOnly.RunningWork = () => Task.FromResult<System.Collections.Generic.IReadOnlyList<string>>([]);
            manualOnly.WindowClosed = () => true;
            await manualOnly.CheckAsync(manual: false);
            await ctx.Driver.PumpAsync(500);
            Assert.False(manualOnly.IsWaitingForWork);
            Assert.Equal(1, restarts);
            Assert.True(manualOnly.HasUpdate);
        }
        finally
        {
            WindowsUpdateViewModel.WaitPoll = poll;
            WindowsUpdateRuntime.Pending = null;
            ServiceLocator.Config.Update(c => c.Preferences.InstallUpdatesAutomatically = true);
        }
    }
}
