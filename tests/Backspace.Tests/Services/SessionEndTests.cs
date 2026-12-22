using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Controls.ApplicationLifetimes;
using Backspace.Models;
using Backspace.Services;
using Backspace.Tests.TestHelpers;
using Xunit;

namespace Backspace.Tests.Services;

/// <summary>U438: the computer shuts down while Backspace is open. It leaves at
/// once, and what its window was running is recorded as interrupted, to be
/// resumed, not as stopped by you.</summary>
[Collection(Backspace.Tests.Scenarios.ScenarioCollection.Name)]
public sealed class SessionEndTests
{
    [Fact]
    public void Whether_the_system_ends_the_session_can_be_read_from_Avalonia()
    {
        // The property is internal: an Avalonia without it fails here, not on
        // someone's Mac as it shuts down.
        var request = new ShutdownRequestedEventArgs();
        Assert.False(SessionEnd.SystemShutsDown(request));
        // Windows and Linux only ask as the session ends; macOS also for Quit.
        Assert.Equal(!OperatingSystem.IsMacOS(), SessionEnd.Is(request));
    }

    [Fact]
    public async Task A_run_in_the_window_is_recorded_as_interrupted_within_the_time_the_system_gives()
    {
        if (ServiceLocator.Engine is not InMemoryBackupEngine engine) return;
        using var workspace = new TempWorkspace("session-end");
        var source = Directory.CreateDirectory(Path.Combine(workspace.Root, "source")).FullName;
        File.WriteAllText(Path.Combine(source, "a.txt"), "a");
        var destination = new Destination { Name = "Local (session end)", Kind = DestinationKind.LocalFolder,
            PathOrSubpath = Directory.CreateDirectory(Path.Combine(workspace.Root, "dest")).FullName };
        var backup = new Backup { Name = "Session end test", SourcePaths = { source }, UseVss = false, VssDisabledAcknowledged = true,
            PruneSchedule = new BackupSchedule(), CheckSchedule = new BackupSchedule(),
            Targets = { new BackupTarget { DestinationId = destination.Id, StorageName = "default" } } };
        ServiceLocator.Config.Update(cfg => { cfg.Destinations.Add(destination); cfg.Backups.Add(backup); });
        var lines = engine.ScriptedBackupLines;
        engine.ScriptedBackupLines = Enumerable.Range(0, 200).Select(i => $"[fake] chunk {i}").ToArray();
        try
        {
            var run = Task.Run(() => ServiceLocator.Orchestrator.RunBackupAsync(backup, CancellationToken.None));
            Assert.True(SpinWait.SpinUntil(() => ServiceLocator.Orchestrator.IsRunning(backup.Id), 5000));
            await Task.Delay(300);

            var watch = System.Diagnostics.Stopwatch.StartNew();
            await Task.Run(SessionEnd.InterruptWork);
            Assert.True(watch.Elapsed < TimeSpan.FromSeconds(5), $"Waited {watch.Elapsed.TotalSeconds:0.0} s: Windows gives five.");
            var saved = Assert.Single(ServiceLocator.Logs.LoadHistoryByBackupId(backup.Id));
            Assert.Equal(RunState.Interrupted, RunLifecycle.StateOf(saved));
            Assert.False(saved.StoppedByYou);
            Assert.False(ServiceLocator.Orchestrator.IsRunning(backup.Id));
            await run;
        }
        finally
        {
            engine.ScriptedBackupLines = lines;
            ServiceLocator.Config.Update(cfg => { cfg.Backups.RemoveAll(b => b.Id == backup.Id); cfg.Destinations.RemoveAll(d => d.Id == destination.Id); });
        }
    }
}
