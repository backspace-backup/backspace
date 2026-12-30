using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Headless.XUnit;
using Avalonia.VisualTree;
using Backspace.Models;
using Backspace.Services;
using Backspace.Tests.TestHelpers;
using Backspace.ViewModels;
using Backspace.Views;
using Xunit;

namespace Backspace.Tests.Scenarios;

/// <summary>
/// The computer goes on battery when the first of two sources is done (GitHub's
/// Mac, 24 December 2026, in E67): History and Activity &amp; logs did not
/// say why, and "completed with warnings" was notified beside "paused: on battery".
/// The run says why, only the pause is told, and once plugged in the backup
/// ends with the source it had left.
/// </summary>
[Collection(ScenarioCollection.Name)]
public sealed class S158_OnBatteryAfterTheFirstSource : ScenarioBase
{
    protected override string ScenarioName => "S158-on-battery-after-the-first-source";

    [AvaloniaFact] public async Task Run_S158() => await Run();

    protected override async Task RunAsync(ScenarioContext ctx)
    {
        var drive = new Destination { Name = "USB drive", Kind = DestinationKind.LocalFolder, PathOrSubpath = ctx.MakeLocalDestination("drive") };
        var documents = ctx.MakeSource("Documents", targetBytes: 4096);
        var pictures = ctx.MakeSource("Pictures", targetBytes: 4096);
        var backup = new Backup { Name = "Family files", UseVss = false, VssDisabledAcknowledged = true, SourcePaths = { documents, pictures },
            Schedule = TestSchedules.DueInAnHour(), Targets = { new BackupTarget { DestinationId = drive.Id } } };
        backup.Schedule.SkipOnBattery = true;
        ServiceLocator.Config.Update(c =>
        {
            c.Destinations.Add(drive); c.Backups.Add(backup);
            c.Notifications.OnFailure = new NotificationChannels { Toast = true };
        });

        var onBattery = false;
        var proxy = DispatchProxy.Create<IBackupEngine, TwoSources>();
        var engine = (TwoSources)(object)proxy;
        engine.First = () => onBattery = true;
        var told = new ConcurrentQueue<string>();
        Action? click = null;
        var (previous, observed) = (ServiceLocator.Engine, ServiceLocator.Notifier.NotificationObserved);
        var (battery, poll, grace) = (ManualRunConditions.OnBattery, ManualRunConditions.Poll, ManualRunConditions.BatteryGrace);
        ManualRunConditions.OnBattery = () => onBattery;
        ManualRunConditions.Poll = TimeSpan.FromMilliseconds(50);
        ManualRunConditions.BatteryGrace = TimeSpan.Zero;
        ServiceLocator.Notifier.NotificationObserved = (title, _, _, onClick, _) => { told.Enqueue(title); click = onClick; };
        Use(proxy);
        Task? run = null;
        try
        {
            using var main = new MainWindowViewModel();
            var window = ctx.Driver.Show(new MainWindow { Width = 1200, Height = 800, DataContext = main });
            var vm = main.Backups;
            await ctx.Driver.PumpAsync(200);
            var card = vm.Cards.Single(c => c.Id == backup.Id);

            run = vm.RunNowCommand.ExecuteAsync(card);
            Assert.True(ctx.Driver.WaitFor(() => card.IsQueued, 20000), "On battery, the run was not stopped and queued.");
            var stopped = Assert.Single(await SavedRunsAsync(backup.Id));
            Assert.Equal([documents], engine.Called);
            Assert.True(stopped.CutShort);
            Assert.Equal(BackupRunStatus.Warning, stopped.Status); // Documents stored, Pictures not
            Assert.StartsWith("Stopped: the computer is on battery; it runs again once plugged in · ", stopped.Summary);
            Assert.True(ctx.Driver.WaitFor(() => !told.IsEmpty, 10000), "The pause was not told.");
            await ctx.Driver.PumpAsync(500);
            Assert.Equal("«Family files» paused: on battery", Assert.Single(told));

            // Clicked with no window to ask in (U463): that ended the app.
            click!();
            await ctx.Driver.PumpAsync(200);
            Assert.True(card.IsQueued);

            main.SelectedNav = NavItem.Logs;
            main.Logs.SelectedBackup = backup.Name;
            Assert.True(ctx.Driver.WaitFor(() => main.Logs.SelectedRun?.Id == stopped.Id, 10000), "The stopped run is not shown.");
            Assert.StartsWith("Stopped: the computer is on battery", RunPickerRow.From(stopped).Detail);
            Assert.True(ctx.Driver.WaitFor(() => main.Logs.DisplayText.Contains("Stopped: the computer is on battery; it runs again once plugged in"), 10000),
                "The shown log does not say why the run stopped:\n" + main.Logs.DisplayText);
            await ctx.Driver.PumpAsync(300);
            ctx.Snapshot(window, "activity says why it stopped",
                "Activity & logs, the run that backed up Documents and then stopped: under Documents' success, the last line says the computer is on battery and that the backup runs again once plugged in. Before, nothing said why.");

            onBattery = false;
            await run.WaitAsync(TimeSpan.FromSeconds(30));
            Assert.Equal([documents, pictures], engine.Called);
            Assert.Equal(BackupRunStatus.Success, (await SavedRunsAsync(backup.Id)).OrderByDescending(r => r.StartedUtc).First().Status);
        }
        finally
        {
            onBattery = false;
            if (run is not null) ctx.Driver.WaitFor(() => run.IsCompleted, 30000);
            (ManualRunConditions.OnBattery, ManualRunConditions.Poll, ManualRunConditions.BatteryGrace) = (battery, poll, grace);
            ServiceLocator.Notifier.NotificationObserved = observed;
            Use(previous);
        }
    }

    /// <summary>Read off the window's thread, which gets its last copy while a
    /// busy computer reads the new one (U383).</summary>
    private static Task<System.Collections.Generic.List<RunRecord>> SavedRunsAsync(string backupId) =>
        Task.Run(() => ServiceLocator.Logs.LoadHistoryByBackupId(backupId));

    private static void Use(IBackupEngine engine)
    {
        typeof(ServiceLocator).GetProperty(nameof(ServiceLocator.Engine))!.SetValue(null, engine);
        ServiceLocator.RebuildEngineDependents();
    }

    /// <summary>The first source ends just as the run is stopped.</summary>
    public class TwoSources : DispatchProxy
    {
        private readonly InMemoryBackupEngine _other = new();
        public ConcurrentQueue<string> Called { get; } = new();
        public Action First { get; set; } = () => { };

        protected override object? Invoke(MethodInfo? method, object?[]? args) =>
            method!.Name == nameof(IBackupEngine.BackupPruneCheckAsync)
                ? BackUp((string)args![1]!, args.OfType<CancellationToken>().Single())
                : method.Invoke(_other, args);

        private async Task<RunRecord> BackUp(string source, CancellationToken ct)
        {
            Called.Enqueue(source);
            if (Called.Count == 1)
            {
                First();
                try { await Task.Delay(TimeSpan.FromSeconds(20), ct); } catch (OperationCanceledException) { }
            }
            return new RunRecord { Status = BackupRunStatus.Success, Summary = "Backup result: STATUS_SUCCESS.", FilesNew = 12, BytesUploaded = 3_400_000 };
        }
    }
}
