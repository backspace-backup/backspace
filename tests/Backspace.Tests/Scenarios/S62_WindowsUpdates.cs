using System;
using System.Linq;
using System.Net.Http;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Styling;
using Avalonia.VisualTree;
using Backspace.Services;
using Backspace.Tests.Services;
using Backspace.ViewModels;
using Backspace.Views;
using Xunit;

namespace Backspace.Tests.Scenarios;

[Collection(ScenarioCollection.Name)]
public sealed class S62_WindowsUpdates : ScenarioBase
{
    protected override string ScenarioName => "S62-windows-updates";
    [AvaloniaFact] public Task Run_S62() => Run();

    protected override async Task RunAsync(ScenarioContext ctx)
    {
        if (!OperatingSystem.IsWindows()) ctx.Skip("Windows only: Windows updates");
        App.QuitRequested = false;
        using var http = new HttpClient(new WindowsUpdateTests.ReplyHandler(WindowsUpdateTests.ReleaseJson()));
        using var updates = new WindowsUpdateViewModel(http, _ => throw new Exception("No restart expected"), true);
        using var settings = new SettingsViewModel(updates);
        var view = new SettingsView { DataContext = settings };
        var window = ctx.Driver.Show(new Window { Width = 920, Height = 740, Content = view,
            RequestedThemeVariant = ThemeVariant.Light });
        await Settle();
        var card = view.FindControl<Border>("AppUpdatesCard")!;
        card.BringIntoView(); await Settle();
        Click(updates.CheckNowCommand);
        for (var i = 0; i < 100 && updates.IsBusy; i++) await Settle();
        Assert.True(updates.HasUpdate);
        Assert.Equal("Update to 99.0.0", updates.AvailableVersion);
        Assert.True(updates.CanDownload);
        card.BringIntoView(); await Settle();
        ctx.Snapshot(window, "available-update-light", "App updates (U253): one line with the version, when it was checked and a Release notes link, Check now beside it; the new version in one card with Skip and Download and restart beside its name and what changed shown below; the check frequency last. GitHub response is simulated.");
        Click(updates.SkipVersionCommand); await Settle();
        // Saved off the window's thread: a busy computer takes longer than a settle.
        for (var i = 0; i < 100 && ServiceLocator.Config.Current.Preferences.SkippedUpdateVersion.Length == 0; i++) await Settle();
        Assert.Equal("99.0.0", ServiceLocator.Config.Current.Preferences.SkippedUpdateVersion);
        Assert.Contains("Skipped version", updates.Status);
        Assert.True(updates.HasUpdate); // Skipping notifications must not remove manual installation.
        Assert.True(updates.Skipped);
        Assert.EndsWith("skipped, automatic checks won’t mention it", updates.UpdateTitle);
        Assert.True(updates.DownloadAndRestartCommand.CanExecute(null));
        // U326: a failed Download and restart says why. The owner's 1.1.89 in
        // Dropbox failed after its download and showed nothing: a plain status
        // hides while an update is offered. Here the restart itself fails.
        updates.UsePrepared(new WindowsUpdatePackage.Plan { Version = "99.0.0", Root = ctx.RootDir, Work = ctx.RootDir });
        Click(updates.DownloadAndRestartCommand);
        for (var i = 0; i < 100 && updates.IsBusy; i++) await Settle();
        Assert.Equal("The update was not installed. No restart expected", updates.Status);
        Assert.True(updates.ShowsStatus);
        var statusText = view.FindControl<TextBlock>("UpdateStatusText")!;
        Assert.True(statusText.IsEffectivelyVisible);
        Assert.Equal(updates.Status, statusText.Text);
        card.BringIntoView(); await Settle();
        ctx.Snapshot(window, "failed-update-says-why", "Download and restart failed (simulated): the card says \"The update was not installed.\" and why, in a warning, instead of showing nothing.");
        // A new check clears the warning.
        Click(updates.CheckNowCommand);
        for (var i = 0; i < 100 && updates.IsBusy; i++) await Settle();
        Assert.False(updates.StatusIsWarning);
        updates.UsePrepared(null!);
        var frequency = card.GetVisualDescendants().OfType<ComboBox>().Single();
        frequency.Focus();
        // Weekly by default (U317): two steps down to Never.
        for (var step = 0; step < 2; step++) { window.KeyPressQwerty(PhysicalKey.ArrowDown, RawInputModifiers.None); window.KeyReleaseQwerty(PhysicalKey.ArrowDown, RawInputModifiers.None); await Settle(); }
        Assert.Equal("Never", ServiceLocator.Config.Current.Preferences.UpdateCheckFrequency);
        window.RequestedThemeVariant = ThemeVariant.Dark;
        await Settle(); card.BringIntoView(); await Settle();
        ctx.Snapshot(window, "skipped-update-dark", "After Skip this version: the card says it was skipped, the Skip button is gone and Download and restart stays. Automatic checks can be disabled, without disabling Check now.");
        Assert.True(updates.CheckNowCommand.CanExecute(null));
        var main = ctx.Driver.Show(new MainWindow());
        for (var i = 0; i < 40 && await MainWindow.HasAnyRunningOperationAsync(); i++) await Settle();
        Assert.False(await MainWindow.HasAnyRunningOperationAsync());
        bool prepared = false, cancelled = false;
        using var operationTimeout = new System.Threading.CancellationTokenSource(TimeSpan.FromSeconds(5));
        using (await ServiceLocator.Maintenance.AcquireReadAsync(operationTimeout.Token, () => cancelled = true))
        {
            Assert.False(await main.TryQuitForUpdateAsync(() => prepared = true));
            Assert.False(prepared); Assert.False(cancelled);
            Assert.False(ServiceLocator.Maintenance.IsShuttingDown);
        }
        await Assert.ThrowsAsync<InvalidOperationException>(() => main.TryQuitForUpdateAsync(() => throw new InvalidOperationException("Preparation failed")));
        Assert.False(ServiceLocator.Maintenance.IsShuttingDown);
        Assert.False(App.QuitRequested);
        // U388: while the background service backs up, an update waits (it
        // stops the service), but a language restart goes ahead: only the
        // window restarts, and the service's work goes on. Reaching
        // preparation (which throws here) is where it would quit.
        MainWindow.ServiceRunningOverride = () => true;
        try
        {
            Assert.False(await main.TryQuitForUpdateAsync(() => prepared = true));
            Assert.False(prepared);
            await Assert.ThrowsAsync<InvalidOperationException>(() => main.TryQuitForUpdateAsync(() => throw new InvalidOperationException("Restart for the language"), serviceWorkGoesOn: true));
            Assert.False(App.QuitRequested);
        }
        finally { MainWindow.ServiceRunningOverride = null; }
        // Once you chose to stop what runs, the macOS and Linux service no
        // longer holds the update: it stops its own runs when it sees the new
        // version (U463). Windows' service is stopped first, and still holds it.
        var stopsItself = MainWindow.ServiceStopsItselfForUpdate;
        MainWindow.ServiceRunningOverride = () => true;
        ScheduleLoop.HeldForUpdate = true;
        try
        {
            MainWindow.ServiceStopsItselfForUpdate = () => false;
            Assert.False(await main.TryQuitForUpdateAsync(() => prepared = true));
            MainWindow.ServiceStopsItselfForUpdate = () => true;
            await Assert.ThrowsAsync<InvalidOperationException>(() => main.TryQuitForUpdateAsync(() => throw new InvalidOperationException("Restart for the update")));
            Assert.False(prepared);
            Assert.False(App.QuitRequested);
        }
        finally { ScheduleLoop.HeldForUpdate = false; MainWindow.ServiceRunningOverride = null; MainWindow.ServiceStopsItselfForUpdate = stopsItself; }
        using (await ServiceLocator.Maintenance.AcquireReadAsync(operationTimeout.Token)) { }
        ctx.Report.RecordNote("Scope", "Actual Settings controls with pointer clicks on Check now and Skip, plus keyboard frequency selection. Simulated GitHub HTTP response; this does not prove a published release download, Windows replacement, restart, or SmartScreen behavior.");

        void Click(System.Windows.Input.ICommand command)
        {
            var button = card.GetVisualDescendants().OfType<Button>().Single(b => b.Command == command);
            button.BringIntoView(); window.UpdateLayout();
            var p = button.TranslatePoint(new Point(button.Bounds.Width / 2, button.Bounds.Height / 2), window)!.Value;
            window.MouseDown(p, MouseButton.Left); window.MouseUp(p, MouseButton.Left);
        }
        async Task Settle()
        {
            for (var i = 0; i < 8; i++) { await Task.Delay(16); AvaloniaHeadlessPlatform.ForceRenderTimerTick(); ctx.Driver.Pump(); }
        }
    }
}
