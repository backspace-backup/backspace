using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Backspace.Models;
using Backspace.Services;
using Backspace.Tests.TestHelpers;
using Backspace.ViewModels;
using Xunit;

namespace Backspace.Tests.Services;

/// <summary>
/// U242 (owner, 13 November 2026): a backup you stop is not a warning. When
/// the run took longer than Stop's watchdog to end, it was recorded as
/// stuck, without being yours: the card turned to a warning and the
/// backup's saved status became Skipped (E68 on a busy GitHub Windows
/// machine, 14 December 2026). The watchdog now waits 30 s, and a run it
/// records after your Stop is still yours.
/// </summary>
[Collection(Backspace.Tests.Scenarios.ScenarioCollection.Name)]
public sealed class SlowStopTests
{
    [Fact]
    public void Stop_waits_long_enough_for_restic_to_end()
        // restic gets 3 s after Ctrl+Break, then is ended; the run then records itself.
        => Assert.True(BackupsViewModel.StopWatchdog >= TimeSpan.FromSeconds(20), $"{BackupsViewModel.StopWatchdog}");

    [Fact]
    public async Task A_stop_recorded_by_the_watchdog_is_still_yours_and_keeps_the_last_status()
    {
        if (ServiceLocator.Engine is not InMemoryBackupEngine engine) return;
        using var workspace = new TempWorkspace("slow-stop");
        var source = Directory.CreateDirectory(Path.Combine(workspace.Root, "source")).FullName;
        File.WriteAllText(Path.Combine(source, "a.txt"), "a");
        var destination = new Destination { Name = "Local (slow stop)", Kind = DestinationKind.LocalFolder,
            PathOrSubpath = Directory.CreateDirectory(Path.Combine(workspace.Root, "dest")).FullName };
        var backup = new Backup { Name = "Slow stop test", SourcePaths = { source }, UseVss = false, VssDisabledAcknowledged = true,
            PruneSchedule = new BackupSchedule(), CheckSchedule = new BackupSchedule(), LastRunStatus = BackupRunStatus.Success,
            Targets = { new BackupTarget { DestinationId = destination.Id, StorageName = "default" } } };
        ServiceLocator.Config.Update(cfg => { cfg.Destinations.Add(destination); cfg.Backups.Add(backup); });
        var lines = engine.ScriptedBackupLines;
        engine.ScriptedBackupLines = ["[fake] chunk"];
        // The backup has not confirmed it stopped until the test says so: the
        // case the watchdog records. Without this, your Stop could end the run
        // before the watchdog's record on a fast machine (Ubuntu on GitHub,
        // 19 December 2026), leaving nothing to assert for an instant.
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        engine.HoldBackup = (_, _) => { entered.TrySetResult(); return release.Task; };
        try
        {
            var run = Task.Run(() => ServiceLocator.Orchestrator.RunBackupAsync(backup, CancellationToken.None));
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(30));
            Assert.True(ServiceLocator.Orchestrator.IsRunning(backup.Id));

            // Your Stop, then the watchdog's record before the run has ended.
            ServiceLocator.Orchestrator.CancelRun(backup.Id, RunRecord.StoppedByYouReason);
            ServiceLocator.Orchestrator.ForceFinaliseRun(backup.Id, "You asked to stop this backup, but its background operation has not confirmed that it stopped.");

            var saved = Assert.Single(ServiceLocator.Logs.LoadHistoryByBackupId(backup.Id));
            Assert.True(saved.StoppedByYou);
            Assert.Equal(BackupRunStatus.Skipped, saved.Status);
            Assert.True(saved.CutShort); // no complete backup (U463)
            Assert.False(saved.Interrupted);
            Assert.Equal(BackupRunStatus.Success, ServiceLocator.Config.Current.Backups.Single(b => b.Id == backup.Id).LastRunStatus);
            release.TrySetResult();
            await run;
            // The run ending later doesn't record it twice.
            Assert.Single(ServiceLocator.Logs.LoadHistoryByBackupId(backup.Id));
        }
        finally
        {
            release.TrySetResult();
            engine.HoldBackup = null;
            engine.ScriptedBackupLines = lines;
            ServiceLocator.Config.Update(cfg => { cfg.Backups.RemoveAll(b => b.Id == backup.Id); cfg.Destinations.RemoveAll(d => d.Id == destination.Id); });
        }
    }

    [Fact]
    public async Task A_run_recorded_as_stuck_without_your_Stop_is_not_yours()
    {
        if (ServiceLocator.Engine is not InMemoryBackupEngine engine) return;
        using var workspace = new TempWorkspace("slow-stop-other");
        var source = Directory.CreateDirectory(Path.Combine(workspace.Root, "source")).FullName;
        File.WriteAllText(Path.Combine(source, "a.txt"), "a");
        var destination = new Destination { Name = "Local (stuck)", Kind = DestinationKind.LocalFolder,
            PathOrSubpath = Directory.CreateDirectory(Path.Combine(workspace.Root, "dest")).FullName };
        var backup = new Backup { Name = "Stuck test", SourcePaths = { source }, UseVss = false, VssDisabledAcknowledged = true,
            PruneSchedule = new BackupSchedule(), CheckSchedule = new BackupSchedule(),
            Targets = { new BackupTarget { DestinationId = destination.Id, StorageName = "default" } } };
        ServiceLocator.Config.Update(cfg => { cfg.Destinations.Add(destination); cfg.Backups.Add(backup); });
        var lines = engine.ScriptedBackupLines;
        engine.ScriptedBackupLines = ["[fake] chunk"];
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        engine.HoldBackup = (_, _) => { entered.TrySetResult(); return release.Task; };
        try
        {
            var run = Task.Run(() => ServiceLocator.Orchestrator.RunBackupAsync(backup, CancellationToken.None));
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(30));
            // Stopped for an update: it resumes by itself (U322), as a run that ends in time says.
            ServiceLocator.Orchestrator.CancelRun(backup.Id, RunRecord.InterruptedForUpdateReason);
            ServiceLocator.Orchestrator.ForceFinaliseRun(backup.Id, "stuck");
            var saved = Assert.Single(ServiceLocator.Logs.LoadHistoryByBackupId(backup.Id));
            Assert.False(saved.StoppedByYou);
            Assert.True(saved.Interrupted);
            Assert.Equal(new[] { "stuck" }, saved.Errors);
            release.TrySetResult();
            await run;
        }
        finally
        {
            release.TrySetResult();
            engine.HoldBackup = null;
            engine.ScriptedBackupLines = lines;
            ServiceLocator.Config.Update(cfg => { cfg.Backups.RemoveAll(b => b.Id == backup.Id); cfg.Destinations.RemoveAll(d => d.Id == destination.Id); });
        }
    }
}
