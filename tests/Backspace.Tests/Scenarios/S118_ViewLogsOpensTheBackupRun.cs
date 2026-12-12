using System;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.VisualTree;
using Backspace.Models;
using Backspace.Services;
using Backspace.ViewModels;
using Backspace.Views;
using Xunit;

namespace Backspace.Tests.Scenarios;

/// <summary>
/// U293 and U294 (owner, 2 December 2026): "local_c finished with warning, if
/// I click View logs it takes me to the restore check log instead of the
/// backup log. And the View logs/retry buttons didn't show up at first (then
/// they started showing up not sure what happened)."
/// local_c's tile is already orange (its scheduled run was missed). The
/// background service's backup then ends with warnings, and an hour later its
/// restore check passes. Retry and View logs show as soon as the backup's
/// result arrives, and View logs opens that backup's run, not the check.
/// </summary>
[Collection(ScenarioCollection.Name)]
public sealed class S118_ViewLogsOpensTheBackupRun : ScenarioBase
{
    protected override string ScenarioName => "S118-view-logs-opens-the-backup-run";

    [AvaloniaFact] public async Task Run_S118() => await Run();

    protected override async Task RunAsync(ScenarioContext ctx)
    {
        var now = DateTime.UtcNow;
        var drive = new Destination { Name = "Google Drive", Kind = DestinationKind.LocalFolder, PathOrSubpath = ctx.MakeLocalDestination("drive") };
        // Last backed up 9 days ago on a daily schedule: orange, missed.
        var localC = new Backup { Name = "local_c", SourcePaths = { ctx.MakeSource("c", targetBytes: 4096) }, Schedule = TestSchedules.DueInAnHour(),
            CreatedUtc = now.AddDays(-60), LastSuccessUtc = now.AddDays(-9), LastRunStatus = BackupRunStatus.Success,
            LastRunStartUtc = now.AddDays(-9).AddMinutes(-30), LastRunEndUtc = now.AddDays(-9), LastRunSummary = "5.19 GB uploaded · 1771 new / 801 mod / 0 rem · in 34m 50s" };
        localC.Targets.Add(new BackupTarget { DestinationId = drive.Id, StorageName = "default" });
        ServiceLocator.Config.Update(cfg => { cfg.Destinations.Add(drive); cfg.Backups.Add(localC); });

        using var main = new MainWindowViewModel();
        var host = ctx.Driver.Show(new MainWindow { Width = 1300, Height = 900, DataContext = main });
        var backups = host.GetVisualDescendants().OfType<BackupsView>().Single();
        var vm = (BackupsViewModel)backups.DataContext!;
        var card = vm.Cards.Single(c => c.Id == localC.Id);
        await card.CheckHistoryRead.WaitAsync(TimeSpan.FromSeconds(10));
        await ctx.Driver.PumpAsync(300);
        var view = backups.GetVisualDescendants().OfType<BackupCard>().Single(c => c.DataContext == card);
        Control Of(string name) => view.GetVisualDescendants().OfType<Control>().Single(x => x.Name == name);
        Assert.Equal("warn", card.StatusClass);
        Assert.False(Of("RunActions").IsEffectivelyVisible, "A missed schedule alone has no log to view.");

        // The service's backup ends with warnings (as the owner's did: Windows
        // deleted the shadow copy during it).
        var backupRun = new RunRecord { BackupId = localC.Id, BackupName = localC.Name, Kind = RunKind.Backup,
            StartedUtc = now.AddHours(-2), EndedUtc = now.AddHours(-2).AddMinutes(22), Status = BackupRunStatus.Warning,
            Summary = "3.47 GB uploaded · 2414 new / 1098 mod / 0 rem · in 22m 47s",
            Cells = { new CellOutcome { DestinationName = drive.Name, StorageName = "default", SourcePath = localC.SourcePaths[0], Status = BackupRunStatus.Warning,
                Summary = "Backup result: STATUS_WARNING. Partial backup, some files may not have been read completely." } } };
        // The service reports the finished run to the card first (its history
        // file is read later).
        card.Apply(backupRun);
        await ctx.Driver.PumpAsync(50);
        // Before: the tile was already orange, so the buttons were told to
        // update before the run's status was set, and stayed hidden.
        Assert.Equal(BackupRunStatus.Warning, card.DisplayedRunStatus);
        Assert.True(Of("RunRetry").IsEffectivelyVisible && Of("RunLogs").IsEffectivelyVisible,
            "Retry and View logs show as soon as the backup with warnings is shown.");
        ServiceLocator.Logs.AppendRun(backupRun);
        await ctx.Driver.PumpAsync(200);

        // An hour later its restore check passes: the backup's latest run is now the check.
        var checkRun = new RunRecord { BackupId = localC.Id, BackupName = localC.Name, Kind = RunKind.Check, CheckKind = CheckKind.TestRestore,
            StartedUtc = now.AddHours(-1), EndedUtc = now.AddMinutes(-20), Status = BackupRunStatus.Success,
            Summary = "Restore check (1% of files, at most 1 GiB) passed in 41m 38s." };
        ServiceLocator.Logs.AppendRun(checkRun);
        card.ApplyVerifyState(localC, checkRun);
        await ctx.Driver.PumpAsync(200);
        Assert.True(Of("RunLogs").IsEffectivelyVisible);
        ctx.Snapshot(host, "warning-with-actions",
            "local_c: Last backup with warnings (orange), Retry and View logs under it; Backup health: the restore check passed.");

        // View logs, clicked: Activity & logs on the backup run, not the check.
        string? opened = null;
        void OnRun(string backupId, string runId) => opened = runId;
        AppNavigator.RunDetailsRequested += OnRun;
        try { ctx.Driver.ClickByName(view, "RunLogs"); }
        finally { AppNavigator.RunDetailsRequested -= OnRun; }
        Assert.Equal(backupRun.Id, opened);
        Assert.NotEqual(checkRun.Id, opened);
        for (var i = 0; i < 50 && main.Logs.SelectedRun?.Id != backupRun.Id; i++) await ctx.Driver.PumpAsync(50);
        Assert.Equal(backupRun.Id, main.Logs.SelectedRun?.Id);
        Assert.Equal(RunKind.Backup, main.Logs.SelectedRun!.Kind);
        await ctx.Driver.PumpAsync(300);
        ctx.Snapshot(host, "backup-run-opened",
            "Activity & logs after View logs: local_c's backup of 2 hours ago (with warnings) is selected, not the restore check that ran after it.");

        // Another run ending while that log is read is listed, and the
        // backup run stays selected (seen on GitHub, E53, 12 December 2026).
        var later = new RunRecord { BackupId = localC.Id, BackupName = localC.Name, Kind = RunKind.Check, CheckKind = CheckKind.Structure,
            StartedUtc = now.AddMinutes(-2), EndedUtc = now.AddMinutes(-1), Status = BackupRunStatus.Success, Summary = "Backup records intact." };
        ServiceLocator.Logs.AppendRun(later);
        await ctx.Driver.PumpAsync(300);
        Assert.Contains(main.Logs.History, r => r.Id == later.Id);
        Assert.Equal(backupRun.Id, main.Logs.SelectedRun?.Id);

        // Reading the newest run instead, the next one to end is followed.
        main.Logs.SelectedRun = main.Logs.History.First(r => r.Id == later.Id);
        var next = new RunRecord { BackupId = localC.Id, BackupName = localC.Name, Kind = RunKind.Check, CheckKind = CheckKind.Structure,
            StartedUtc = now.AddSeconds(-30), EndedUtc = now, Status = BackupRunStatus.Success, Summary = "Backup records intact." };
        ServiceLocator.Logs.AppendRun(next);
        await ctx.Driver.PumpAsync(300);
        Assert.Equal(next.Id, main.Logs.SelectedRun?.Id);
    }
}
