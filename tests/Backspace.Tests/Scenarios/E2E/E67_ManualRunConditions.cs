using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.VisualTree;
using Backspace.Models;
using Backspace.Services;
using Backspace.Tests.TestHelpers;
using Backspace.ViewModels;
using Backspace.Views;
using Xunit;

namespace Backspace.Tests.Scenarios.E2E;

/// <summary>
/// U226 (owner, 13 November 2026): "Proceed, but yes manual runs should never
/// be stopped if user has specifically confirmed at the start he wanted to
/// bypass the conditions". With the real engine, through the card's Run now:
/// on battery, a backup that runs only on AC power asks; "Run when conditions
/// allow" queues it on the card ("waiting for AC power since …"), and it runs
/// by itself once plugged in. Stop during the wait runs nothing.
/// </summary>
[Collection(ScenarioCollection.Name)]
public sealed class E67_ManualRunConditions(ITestOutputHelper output) : BackupE2EBase(output)
{
    protected override string ScenarioName => "E67-manual-run-conditions";
    [AvaloniaFact] public Task Run_E67() => Run();
    internal static bool ProbeFailure;

    protected override async Task RunE2EAsync(ScenarioContext ctx, RealEngineFixture fixture)
    {
        var source = ctx.MakeSource("c", 6701, 400_000);
        var dest = new Destination { Name = "USB drive", Kind = DestinationKind.LocalFolder, PathOrSubpath = ctx.MakeLocalDestination("repo") };
        var backup = new Backup { Name = "local_c", UseVss = false, VssDisabledAcknowledged = true, SourcePaths = { source },
            PruneSchedule = new(), Targets = { new() { DestinationId = dest.Id } } };
        backup.Schedule.SkipOnBattery = true;
        ServiceLocator.Config.Update(c => { c.Backups.Add(backup); c.Destinations.Add(dest); });

        var onBattery = true;
        Task? started = null;
        var asked = new System.Collections.Generic.List<ManualRunConditions.Assessment>();
        ManualRunConditions.Decision? answer = ManualRunConditions.Decision.None; // "Run when ready"
        var (battery, poll, grace) = (ManualRunConditions.OnBattery, ManualRunConditions.Poll, ManualRunConditions.BatteryGrace);
        ManualRunConditions.BatteryGrace = TimeSpan.FromMilliseconds(300);
        ManualRunConditions.OnBattery = () => onBattery;
        ManualRunConditions.Poll = TimeSpan.FromMilliseconds(200);
        ManualRunConditions.AskOverride = (_, _, a) => { asked.Add(a); return Task.FromResult(answer); };
        try
        {
            using var mainVm = new MainWindowViewModel();
            var main = ctx.Driver.Show(new MainWindow { DataContext = mainVm, Width = 1100, Height = 760 });
            var view = main.GetVisualDescendants().OfType<BackupsView>().Single();
            await ctx.Driver.PumpAsync(200);
            var vm = (BackupsViewModel)view.DataContext!;
            var card = vm.Cards.Single(c => c.Id == backup.Id);

            // On battery: asked, then queued on the card.
            var run = vm.RunNowCommand.ExecuteAsync(card);
            Assert.True(ctx.Driver.WaitFor(() => card.IsQueued, 5000), "The run was not queued.");
            var question = Assert.Single(asked);
            Assert.Equal(new[] { ManualRunConditions.Condition.Battery }, question.Unmet);
            // Kept in Backspace.config, so a restart doesn't lose it (owner: "people will not keep the app open").
            var saved = Assert.Single(QueuedManualRuns.Load());
            Assert.Equal(backup.Id, saved.BackupId);
            Assert.False(saved.WaiveBattery);
            Assert.StartsWith("waiting for AC power since ", card.QueuedReason);
            Assert.Equal("Queued", card.LastRunLabel);
            Assert.Empty(ServiceLocator.Logs.LoadHistoryByBackupId(backup.Id));
            // U239: the sidebar says something waits on the Backups page.
            Assert.True(mainVm.BackupsActive);
            Assert.Equal("local_c · queued", mainVm.BackupsActivityTip);
            // No turning icon beside it (owner, 14 November 2026); the hover tells what runs.
            Assert.Null(main.FindControl<Avalonia.Controls.PathIcon>("BackupsActivity"));
            Assert.Equal("local_c · queued", Avalonia.Controls.ToolTip.GetTip(main.FindControl<Avalonia.Controls.TextBlock>("BackupsLabel")!));
            // U239 (owner: "the accent color moving through the text"): "Backups" carries a
            // moving gradient while something runs; held mid-word for the picture.
            var label = main.FindControl<Avalonia.Controls.TextBlock>("BackupsLabel")!;
            Assert.IsType<Avalonia.Media.LinearGradientBrush>(label.Foreground);
            // While something syncs, the logo at the top left keeps the still picture
            // (owner, 14 November 2026: "don't animate the Backspace logo"), and so does the taskbar icon.
            var logo = main.FindControl<Avalonia.Controls.Image>("SidebarLogo")!;
            var stillLogo = logo.Source;
            var stillIcon = main.Icon;
            using (Backspace.Services.AppStatus.BeginSyncing())
            {
                await ctx.Driver.PumpAsync(600);
                Assert.Same(stillLogo, logo.Source);
                Assert.Same(stillIcon, main.Icon);
            }
            Backspace.Views.TextShimmer.HeldAt = 0.5;
            await ctx.Driver.PumpAsync(150);
            ctx.Snapshot(main, "sidebar backups shimmer selected",
                "Sidebar while local_c waits, Backups being the open page (its text already in the accent colour): a band of the ordinary text colour sweeps through \"Backups\" (held mid-word for the picture), no turning icon beside it; the logo at the top left stays still.");
            mainVm.SelectedNav = NavItem.Destinations;
            await ctx.Driver.PumpAsync(300);
            Assert.IsType<Avalonia.Media.LinearGradientBrush>(label.Foreground);
            ctx.Snapshot(main, "sidebar backups shimmer",
                "Sidebar while local_c waits, on another page: the accent colour sweeping through \"Backups\" (held mid-word for the picture), no turning icon beside it.");
            mainVm.SelectedNav = NavItem.Backups;
            await ctx.Driver.PumpAsync(300);
            Backspace.Views.TextShimmer.HeldAt = 0.5; // held, as for every test (TestSetup)
            ctx.Snapshot(main, "queued until plugged in",
                "local_c's card after Run now on battery and \"Run when plugged in\": Queued, its hover says \"waiting for AC power since HH:mm; it starts by itself\". Nothing has run.");

            // Plugged in: it runs by itself.
            onBattery = false;
            await run;
            // Off the window's thread, the history file itself: there a read
            // slower than a quarter second gets the window's copy from before the run (U296).
            var record = (await Task.Run(() => ServiceLocator.Logs.LoadHistoryByBackupId(backup.Id))).OrderByDescending(r => r.StartedUtc).FirstOrDefault();
            Assert.NotNull(record);
            Assert.Equal(BackupRunStatus.Success, record!.Status);
            Assert.Empty(QueuedManualRuns.Load());
            await ctx.Driver.PumpAsync(200);
            Assert.False(mainVm.BackupsActive);
            // Quiet again: the word is back to its own plain colour.
            Assert.IsNotType<Avalonia.Media.LinearGradientBrush>(main.FindControl<Avalonia.Controls.TextBlock>("BackupsLabel")!.Foreground);

            // On battery again: asked, queued, then Stop: nothing runs.
            onBattery = true;
            asked.Clear();
            var second = vm.RunNowCommand.ExecuteAsync(card);
            Assert.True(ctx.Driver.WaitFor(() => card.IsQueued, 5000));
            await vm.CancelRunCommand.ExecuteAsync(card);
            await second;
            Assert.False(card.IsRunning);
            Assert.False(card.IsQueued);
            Assert.Single(ServiceLocator.Logs.LoadHistoryByBackupId(backup.Id));

            // Not now: nothing.
            answer = null; // Not now
            await vm.RunNowCommand.ExecuteAsync(card);
            Assert.False(card.IsRunning);
            Assert.Single(ServiceLocator.Logs.LoadHistoryByBackupId(backup.Id));

            // Plugged in: nothing is asked.
            onBattery = false;
            asked.Clear();
            answer = ManualRunConditions.Decision.None;
            await vm.RunNowCommand.ExecuteAsync(card);
            Assert.Empty(asked);
            Assert.Equal(2, ServiceLocator.Logs.LoadHistoryByBackupId(backup.Id).Count);

            // Started plugged in, it follows its conditions: unplugged mid-run it
            // stops, waits on the card, and runs again by itself once plugged in.
            var big = ctx.MakeSource("big", 6702, 300_000_000);
            ServiceLocator.Config.Update(c => c.Backups.Single(b => b.Id == backup.Id).SourcePaths.Add(big));
            await ctx.Driver.PumpAsync(200);
            card = vm.Cards.Single(c => c.Id == backup.Id);
            var before = ServiceLocator.Logs.LoadHistoryByBackupId(backup.Id).Count;
            var third = started = vm.RunNowCommand.ExecuteAsync(card);
            Assert.True(ctx.Driver.WaitFor(() => ServiceLocator.Orchestrator.IsRunning(backup.Id), 10000), "The run did not start.");
            if (ProbeFailure) ctx.Driver.WaitFor(() => ServiceLocator.Orchestrator.TryGetRunningRecord(backup.Id, out var live) && live.Cells.Count > 0, 60000);
            else await Task.Delay(500);
            onBattery = true;
            Assert.True(ctx.Driver.WaitFor(() => card.IsQueued, 60000), "Unplugged, the run was not stopped and queued.");
            Assert.StartsWith("waiting for AC power since ", card.QueuedReason);
            var stopped = ServiceLocator.Logs.LoadHistoryByBackupId(backup.Id).OrderByDescending(r => r.StartedUtc).First();
            Assert.Equal(before + 1, ServiceLocator.Logs.LoadHistoryByBackupId(backup.Id).Count);
            Assert.False(ProbeFailure, "TEMPORARY");
            // On a fast machine the first source is done by then: what it saved
            // counts, and the run is cut short, not skipped.
            Assert.True(stopped.Status == BackupRunStatus.Skipped || stopped.CutShort && stopped.Status == BackupRunStatus.Warning, $"{stopped.Status}: {stopped.Summary} | " + string.Join(" | ", stopped.Cells.Select(c => $"{c.Status}: {c.Summary}")));
            Assert.Contains("on battery", stopped.Summary);
            ctx.Snapshot(main, "stopped on battery, queued",
                "local_c started plugged in, then unplugged: the run stopped and the card is Queued again, waiting for AC power.");
            onBattery = false;
            await third;
            var resumed = ServiceLocator.Logs.LoadHistoryByBackupId(backup.Id).OrderByDescending(r => r.StartedUtc).First();
            Assert.Equal(before + 2, ServiceLocator.Logs.LoadHistoryByBackupId(backup.Id).Count);
            Assert.Equal(BackupRunStatus.Success, resumed.Status);

            // Queued, then Backspace restarted: it waits again and runs by itself.
            onBattery = true;
            QueuedManualRuns.Add(new(backup.Id, null, false, false, DateTime.UtcNow.AddMinutes(-30)));
            var count = ServiceLocator.Logs.LoadHistoryByBackupId(backup.Id).Count;
            using (var again = new MainWindowViewModel())
            {
                var reopened = ctx.Driver.Show(new MainWindow { DataContext = again, Width = 1100, Height = 760 });
                var resumed2 = again.Backups.Cards.Single(c => c.Id == backup.Id);
                Assert.True(ctx.Driver.WaitFor(() => resumed2.IsQueued, 5000), "The queued run did not resume after a restart.");
                Assert.StartsWith("waiting for AC power since ", resumed2.QueuedReason);
                onBattery = false;
                Assert.True(ctx.Driver.WaitFor(() => ServiceLocator.Logs.LoadHistoryByBackupId(backup.Id).Count > count, 60000), "The resumed run did not start.");
                Assert.True(ctx.Driver.WaitFor(() => !resumed2.IsRunning, 60000));
                reopened.Close();
            }
            Assert.Empty(QueuedManualRuns.Load());

            // Owner's additions (U226, 13 November 2026). The big source out, to keep it quick.
            ServiceLocator.Config.Update(c => c.Backups.Single(b => b.Id == backup.Id).SourcePaths.Remove(big));
            await ctx.Driver.PumpAsync(200);

            // U316 (owner, 5 December 2026: "a manually started backup should be
            // resumed if it halted just because of a reboot"). Automatic backups
            // off, its run cut short by a restart (the background service left
            // its mark): Backspace opens and resumes it by itself, once.
            ServiceLocator.Config.Update(c => c.Backups.Single(b => b.Id == backup.Id).Enabled = false);
            onBattery = false;
            DesktopRunMarker.Abandon(Backspace.Services.AppPaths.ConfigRoot, backup.Id);
            var beforeReboot = ServiceLocator.Logs.LoadHistoryByBackupId(backup.Id).Count;
            using (var rebooted = new MainWindowViewModel())
            {
                var window = ctx.Driver.Show(new MainWindow { DataContext = rebooted, Width = 1100, Height = 760 });
                var resumedCard = rebooted.Backups.Cards.Single(c => c.Id == backup.Id);
                Assert.True(ctx.Driver.WaitFor(() => ServiceLocator.Logs.LoadHistoryByBackupId(backup.Id).Count > beforeReboot, 60000),
                    "The backup started by hand and cut short was not resumed.");
                Assert.True(ctx.Driver.WaitFor(() => !resumedCard.IsRunning, 60000));
                window.Close();
            }
            Assert.Empty(DesktopRunMarker.Abandoned(Backspace.Services.AppPaths.ConfigRoot));
            // The card can stop showing the run a moment before the run's end
            // clears its resume mark (seen once on GitHub's Linux machine).
            Assert.True(ctx.Driver.WaitFor(() => !DesktopRunMarker.WasResuming(Backspace.Services.AppPaths.ConfigRoot, backup.Id), 10000),
                "The resume ended, yet it still counts as pending.");
            // A resume cut short by a crash in turn: not resumed again.
            DesktopRunMarker.MarkResuming(Backspace.Services.AppPaths.ConfigRoot, backup.Id);
            DesktopRunMarker.Abandon(Backspace.Services.AppPaths.ConfigRoot, backup.Id);
            var afterResume = ServiceLocator.Logs.LoadHistoryByBackupId(backup.Id).Count;
            using (var crashed = new MainWindowViewModel())
            {
                var window = ctx.Driver.Show(new MainWindow { DataContext = crashed, Width = 1100, Height = 760 });
                await ctx.Driver.PumpAsync(3000);
                Assert.Equal(afterResume, ServiceLocator.Logs.LoadHistoryByBackupId(backup.Id).Count);
                Assert.Empty(QueuedManualRuns.Load());
                window.Close();
            }
            Assert.Empty(DesktopRunMarker.Abandoned(Backspace.Services.AppPaths.ConfigRoot));
            ServiceLocator.Config.Update(c => c.Backups.Single(b => b.Id == backup.Id).Enabled = true);
            await ctx.Driver.PumpAsync(200);
            card = vm.Cards.Single(c => c.Id == backup.Id);

            // 1. Queued on battery, the card offers Run now anyway: it starts at
            //    once and is never queued twice.
            onBattery = true;
            asked.Clear();
            answer = ManualRunConditions.Decision.None;
            var atStart = ServiceLocator.Logs.LoadHistoryByBackupId(backup.Id).Count;
            var waiting = vm.RunNowCommand.ExecuteAsync(card);
            Assert.True(ctx.Driver.WaitFor(() => card.IsQueued && card.CanRunAnyway, 5000), "The run was not queued with Run now anyway.");
            Assert.Equal("Start now, on battery, until the run ends.", card.RunAnywayTip);
            await ctx.Driver.PumpAsync(200);
            var anywayButton = main.GetVisualDescendants().OfType<Button>().Single(b => b.Name == "RunAnywayButton" && b.DataContext == card);
            Assert.True(anywayButton.IsEffectivelyVisible);
            ctx.Snapshot(main, "queued with run now anyway",
                "local_c queued on battery: next to Stop, a «Run now anyway» button (its hover: «Start now, on battery, until the run ends.»).");
            // Run now again on the queued backup: it runs now, nothing is asked again.
            await vm.RunNowCommand.ExecuteAsync(card);
            await waiting;
            Assert.Single(asked);
            Assert.Empty(QueuedManualRuns.Load());
            var history = ServiceLocator.Logs.LoadHistoryByBackupId(backup.Id).OrderByDescending(r => r.StartedUtc).ToList();
            Assert.Equal(atStart + 1, history.Count);
            var anyway = history[0];
            Assert.Equal(BackupRunStatus.Success, anyway.Status);
            Assert.False(card.CanRunAnyway);

            // 2. The run says why it ran on battery, in its record and its log.
            Assert.Equal(new[] { WaivedConditions.BatteryNote }, anyway.Notes);
            using (var logs = new LogsViewModel())
            {
                logs.SelectedBackup = "local_c";
                var logView = new LogsView { DataContext = logs };
                var logWindow = ctx.Driver.Show(new Window { Content = logView, Width = 1180, Height = 640 });
                logs.SelectedRun = logs.History.First(r => r.Id == anyway.Id);
                await ctx.Driver.PumpAsync(800);
                Assert.Contains(logs.DisplayLines, l => l.Text == "[backspace] " + WaivedConditions.BatteryNote);
                ctx.Snapshot(logWindow, "the run says it ran on battery",
                    "The saved log of that run: right under its header, «[backspace] Started on battery at your request.», then the backup as usual.");
                logWindow.Close();
            }
            // A run plugged in says nothing of the kind.
            Assert.All(history.Skip(1), r => Assert.Null(r.Notes));

            // 3. On a metered connection, a backup to a drive and a cloud backs up
            //    the drive now; after the pause only the cloud runs: the drive's
            //    part is kept, not done again.
            if (OperatingSystem.IsWindows())
            {
                onBattery = false;
                var metered = true;
                var (meteredNow, online) = (ManualRunConditions.Metered, ManualRunConditions.Online);
                ManualRunConditions.Metered = () => metered;
                ManualRunConditions.Online = () => true;
                ServiceLocator.Orchestrator.MeteredOverride = () => metered;
                ServiceLocator.Orchestrator.NetworkAvailableOverride = () => true;
                try
                {
                    // A folder here, counted as a network destination as a cloud would be.
                    var cloud = new Destination { Name = "Cloud", Kind = DestinationKind.LocalFolder, PathOrSubpath = ctx.MakeLocalDestination("cloud") };
                    Backup.NeedsNetworkOverride = d => d.Id == cloud.Id ? true : null;
                    ServiceLocator.Config.Update(c =>
                    {
                        c.Destinations.Add(cloud);
                        var b = c.Backups.Single(x => x.Id == backup.Id);
                        b.Targets.Add(new() { DestinationId = cloud.Id });
                        b.WaitForUnmeteredNetwork = true;
                    });
                    await ctx.Driver.PumpAsync(200);
                    card = vm.Cards.Single(c => c.Id == backup.Id);
                    asked.Clear();
                    var before3 = ServiceLocator.Logs.LoadHistoryByBackupId(backup.Id).Count;
                    var meteredRun = vm.RunNowCommand.ExecuteAsync(card);
                    Assert.True(ctx.Driver.WaitFor(() => card.IsQueued && card.QueuedReason.StartsWith("waiting for an unmetered connection", StringComparison.Ordinal), 60000),
                        $"After the drive, the cloud part did not wait for an unmetered connection. Card: queued={card.IsQueued} running={card.IsRunning} label={card.LastRunLabel}; asked={asked.Count}");
                    Assert.Equal(new[] { ManualRunConditions.Condition.Metered }, Assert.Single(asked).Unmet);
                    var first = ServiceLocator.Logs.LoadHistoryByBackupId(backup.Id).OrderByDescending(r => r.StartedUtc).First();
                    Assert.Equal(BackupRunStatus.Success, Assert.Single(first.Cells, c => c.DestinationName == "USB drive").Status);
                    Assert.Equal("unmetered", Assert.Single(first.Cells, c => c.DestinationName == "Cloud").WaitingFor);
                    Assert.Equal("Start now over this metered connection, until the run ends.", card.RunAnywayTip);
                    ctx.Snapshot(main, "drive done, cloud waits",
                        "local_c on a metered connection: the drive was backed up; the card is Queued, waiting for an unmetered connection for the cloud part, with Run now anyway.");
                    metered = false;
                    await meteredRun;
                    var after = ServiceLocator.Logs.LoadHistoryByBackupId(backup.Id).OrderByDescending(r => r.StartedUtc).ToList();
                    Assert.Equal(before3 + 2, after.Count);
                    // Only the part left: the cloud. The drive's part is not run again.
                    Assert.True(after[0].Cells.Count == 1, string.Join(" | ", after.Take(3).Select(r => r.StartedUtc.ToString("HH:mm:ss.fff") + " " + string.Join("; ", r.Cells.Select(c => System.IO.Path.GetFileName(c.SourcePath) + "->" + c.DestinationName + "=" + c.Status + "/" + c.WaitingFor)))));
                    var rest = Assert.Single(after[0].Cells);
                    Assert.Equal("Cloud", rest.DestinationName);
                    Assert.Equal(BackupRunStatus.Success, rest.Status);
                    Assert.Null(after[0].Notes);
                }
                finally
                {
                    ManualRunConditions.Metered = meteredNow;
                    ManualRunConditions.Online = online;
                    ServiceLocator.Orchestrator.MeteredOverride = null;
                    ServiceLocator.Orchestrator.NetworkAvailableOverride = null;
                    Backup.NeedsNetworkOverride = null;
                }
            }

            // The question itself.
            var both = new ManualRunConditions.Assessment([ManualRunConditions.Condition.Battery, ManualRunConditions.Condition.Metered], true, ["Google Drive"]);
            var dialog = new RunConditionsWindow("local_c", false, both);
            ctx.Driver.Show(dialog);
            await ctx.Driver.PumpAsync(150);
            var go = dialog.GetVisualDescendants().OfType<Avalonia.Controls.Button>().Single(b => b.Name == "RunConditionsGo");
            Assert.Equal("Run when ready", go.Content);
            ctx.Snapshot(dialog, "the question",
                "Both conditions unmet: each listed on its own (on battery; metered, where the drive is backed up now either way and only Google Drive waits), each with its own 'anyway'. The main button says Run when ready.");
            dialog.GetVisualDescendants().OfType<Avalonia.Controls.CheckBox>().Single(b => b.Name == "WaiveBattery").IsChecked = true;
            await ctx.Driver.PumpAsync(100);
            // The metered connection alone doesn't hold back a backup with a drive: it runs now.
            Assert.Equal("Run now", go.Content);
            dialog.Close();
            // Each decided on its own.
            Assert.Equal(new[] { ManualRunConditions.Condition.Battery }, ManualRunConditions.Blocking(both, ManualRunConditions.Decision.None));
            Assert.Empty(ManualRunConditions.Blocking(both, new(WaiveBattery: true, WaiveMetered: false)));
            var cloudOnly = both with { LocalAlsoRuns = false };
            Assert.Equal(new[] { ManualRunConditions.Condition.Metered }, ManualRunConditions.Blocking(cloudOnly, new(WaiveBattery: true, WaiveMetered: false)));
            Assert.Empty(ManualRunConditions.Blocking(cloudOnly, new(WaiveBattery: true, WaiveMetered: true)));
        }
        finally
        {
            // Still waiting for AC power after a failed check, the run started
            // again in the next test, with its folders gone.
            onBattery = false;
            if (started is not null && !ProbeFailure) ctx.Driver.WaitFor(() => started.IsCompleted, 60000);
            ManualRunConditions.OnBattery = battery;
            ManualRunConditions.Poll = poll;
            ManualRunConditions.BatteryGrace = grace;
            ManualRunConditions.AskOverride = null;
        }
    }
}
