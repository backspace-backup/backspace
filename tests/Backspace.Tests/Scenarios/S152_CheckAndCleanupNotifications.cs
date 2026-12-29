using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.VisualTree;
using Backspace.Models;
using Backspace.Services;
using Backspace.Tests.Services;
using Backspace.ViewModels;
using Backspace.Views;
using Xunit;

namespace Backspace.Tests.Scenarios;

/// <summary>U422 (owner, 19 December 2026): "Does backspace send
/// notifications about failed checks or cleanups like for backups? Seems it
/// should." A scheduled data check and a cleanup fail through the real
/// orchestrator: each shows the failure notification, and its Open run
/// details opens Activity &amp; logs on that run. The check failing again
/// right after shows nothing; once it passes, a notification says so.</summary>
[Collection(ScenarioCollection.Name)]
public sealed class S152_CheckAndCleanupNotifications : ScenarioBase
{
    protected override string ScenarioName => "S152-check-and-cleanup-notifications";
    [AvaloniaFact] public async Task Run_S152() => await Run();

    protected override async Task RunAsync(ScenarioContext ctx)
    {
        var destination = new Destination { Name = "Photo drive", Kind = DestinationKind.LocalFolder, PathOrSubpath = Path.Combine(ctx.RootDir, "repository") };
        Directory.CreateDirectory(destination.PathOrSubpath);
        var check = new BackupCheck { Kind = CheckKind.DataSample, Schedule = new BackupSchedule() };
        var backup = new Backup { Name = "Family photos", AbortOnMeteredNetwork = false, LastSuccessUtc = DateTime.UtcNow.AddDays(-1), Checks = [check] };
        backup.SourcePaths.Add(Path.Combine(ctx.RootDir, "photos"));
        backup.Targets.Add(new() { DestinationId = destination.Id });
        ServiceLocator.Config.Update(c =>
        {
            c.Backups.Add(backup); c.Destinations.Add(destination);
            c.Notifications.OnFailure = new NotificationChannels { Toast = true, Sound = false, Email = false };
        });
        // Yesterday's backup, which the check and cleanup follow.
        ServiceLocator.Logs.AppendRun(new RunRecord { BackupId = backup.Id, BackupName = backup.Name, Status = BackupRunStatus.Success,
            StartedUtc = DateTime.UtcNow.AddDays(-1), EndedUtc = DateTime.UtcNow.AddDays(-1).AddMinutes(12), Summary = "1,204 new, 3.1 GB uploaded in 12m" });

        var told = new System.Collections.Concurrent.ConcurrentQueue<(string Title, string Detail, NotificationSeverity Severity, Action? Click)>();
        var notify = new NotificationService(ServiceLocator.Config)
        {
            NotificationObserved = (title, detail, severity, click, _) => told.Enqueue((title, detail, severity, click)),
        };
        var engine = DispatchProxy.Create<IBackupEngine, MaintenanceOutcomeTests.OutcomeEngine>();
        var outcome = (MaintenanceOutcomeTests.OutcomeEngine)(object)engine;
        var orchestrator = new BackupOrchestrator(ServiceLocator.Config, ServiceLocator.Secrets, engine,
            ServiceLocator.Logs, ServiceLocator.Healthcheck, ServiceLocator.Mail, notify, ServiceLocator.Progress);
        async Task<(string Title, string Detail, NotificationSeverity Severity, Action? Click)> Next(int count)
        {
            for (var i = 0; i < 100 && told.Count < count; i++) await Task.Delay(50);
            Assert.Equal(count, told.Count);
            return told.Last();
        }

        using var vm = new MainWindowViewModel();
        var window = ctx.Driver.Show(new MainWindow { DataContext = vm });

        // 1. The scheduled data check finds damaged data.
        outcome.Result = (_, _) => new RunRecord
        {
            Status = BackupRunStatus.Failed, Summary = "The data check found damaged data", StartedUtc = DateTime.UtcNow.AddMinutes(-4), EndedUtc = DateTime.UtcNow,
            Errors = { "Pack 3f2a91c0 is damaged: 2 pieces of saved files could not be read back. Run a full data check, then a backup, to repair it." },
        };
        var failedCheck = await orchestrator.RunCheckAsync(backup, check, CancellationToken.None);
        Assert.Equal(BackupRunStatus.Failed, failedCheck.Status);
        var alert = await Next(1);
        Assert.Equal("Backspace: «Family photos» Data check (1 GiB sample) FAILED", alert.Title);
        Assert.Equal(NotificationSeverity.Failure, alert.Severity);
        var popup = NotificationService.BuildAlertWindow(alert.Title, alert.Detail, NotificationSeverity.Failure, false, null, alert.Click)!;
        ctx.Driver.Show(popup);
        await ctx.Driver.PumpAsync(150);
        ctx.Snapshot(popup, "check-failed-notification",
            "A scheduled data check that fails shows the red failure notification, as a failed backup does: which backup, which check, why, and Open run details.");
        Screenshots.ScreenshotDiffTests.SettleInitialTransitions(popup);
        Click(popup, popup.GetVisualDescendants().OfType<Button>().Single(b => b.Content?.ToString() == "Open run details"));
        await ctx.Driver.PumpAsync(200);
        Assert.Equal(NavItem.Logs, vm.SelectedNav);
        Assert.Equal(failedCheck.Id, vm.Logs.SelectedRun?.Id);
        ctx.Snapshot(window, "check-failed-opens-its-run",
            "Open run details opens Activity & logs on that failed check run.");

        // 2. It fails again right after: already told, nothing new.
        await orchestrator.RunCheckAsync(backup, check, CancellationToken.None);
        await Task.Delay(300);
        Assert.Single(told);
        ctx.Report.RecordNote("Failing again", "The same check failing again right after shows nothing: it tells again only 20 hours after it last did, while it keeps failing.");

        // 3. It passes: a notification says so.
        outcome.Result = (_, _) => new RunRecord { Status = BackupRunStatus.Success, Summary = "no errors were found", StartedUtc = DateTime.UtcNow.AddMinutes(-4), EndedUtc = DateTime.UtcNow };
        await orchestrator.RunCheckAsync(backup, check, CancellationToken.None);
        var passed = await Next(2);
        Assert.Equal("Backspace: «Family photos» Data check (1 GiB sample) passes again", passed.Title);
        Assert.Equal(NotificationSeverity.Success, passed.Severity);
        var passedPopup = NotificationService.BuildAlertWindow(passed.Title, passed.Detail, NotificationSeverity.Success, false, null, passed.Click)!;
        // Over the program in use, never taking the keyboard from it (U463).
        Assert.False(passedPopup.ShowActivated);
        Assert.Equal(!OperatingSystem.IsWindows(), passedPopup.Topmost);
        ctx.Driver.Show(passedPopup);
        await ctx.Driver.PumpAsync(150);
        ctx.Snapshot(passedPopup, "check-passes-again-notification",
            "The first time the check passes after the failure you were told about, a green notification says it passes again.");
        passedPopup.Close();

        // 4. A cleanup fails.
        outcome.Result = (_, _) => new RunRecord
        {
            Status = BackupRunStatus.Failed, Summary = "The cleanup could not finish", StartedUtc = DateTime.UtcNow.AddMinutes(-2), EndedUtc = DateTime.UtcNow,
            Errors = { "Fatal: unable to save the new index: the destination folder is read-only." },
        };
        var failedCleanup = await orchestrator.RunPruneAsync(backup, CancellationToken.None);
        Assert.Equal(BackupRunStatus.Failed, failedCleanup.Status);
        var cleanup = await Next(3);
        Assert.Equal("Backspace: «Family photos» cleanup FAILED", cleanup.Title);
        var cleanupPopup = NotificationService.BuildAlertWindow(cleanup.Title, cleanup.Detail, NotificationSeverity.Failure, false, null, cleanup.Click)!;
        ctx.Driver.Show(cleanupPopup);
        await ctx.Driver.PumpAsync(150);
        ctx.Snapshot(cleanupPopup, "cleanup-failed-notification",
            "A cleanup that fails shows the same red failure notification, naming the cleanup and why it failed.");
        Screenshots.ScreenshotDiffTests.SettleInitialTransitions(cleanupPopup);
        Click(cleanupPopup, cleanupPopup.GetVisualDescendants().OfType<Button>().Single(b => b.Content?.ToString() == "Open run details"));
        await ctx.Driver.PumpAsync(200);
        Assert.Equal(failedCleanup.Id, vm.Logs.SelectedRun?.Id);

        ctx.Report.RecordNote("scope of proof", "The check and cleanup run through the real orchestrator with a stand-in engine that returns the failure; the notification and its click are the production ones. Delivered through the channels chosen under Settings → Notifications → Failures and warnings (here the notification only). Email goes through the same path as a backup's and is covered by the unit tests' email text, not sent here.");
        Backspace.App.QuitRequested = true; window.Close(); Backspace.App.QuitRequested = false;
    }

    private static void Click(Window popup, Button button)
    {
        var point = button.TranslatePoint(new Point(button.Bounds.Width / 2, button.Bounds.Height / 2), popup)!.Value;
        popup.MouseDown(point, MouseButton.Left); popup.MouseUp(point, MouseButton.Left);
    }
}
