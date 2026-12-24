using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Threading;
using System.Threading.Tasks;
using Backspace.Models;
using Backspace.Services;
using Backspace.Services.Platform.Windows;
using Xunit;

namespace Backspace.Tests.E2E;

/// <summary>
/// U246 A (owner, 14 November 2026: Stop on a running backup did nothing and
/// no progress showed, because the window and the installed background
/// service did not understand each other; approved: "a GitHub test that
/// installs the real background service"). On a disposable Windows machine
/// with administrator rights, this installs the real service for a portable
/// copy of the release candidate, then, with the window's own code:
/// starts a backup in the service (Run now), follows its progress through the
/// service's activity, stops it (Stop on the card), checks that the run is
/// recorded as stopped by you, runs it again to completion, and removes the
/// service. Runs only when BACKSPACE_INSTALLED_SERVICE_ROOT names the copy's
/// folder (Backspace.exe beside an empty Backspace.config, which must also be
/// BACKSPACE_CONFIG_ROOT): never on a developer's computer by accident.
/// </summary>
public sealed class InstalledServiceTests(ITestOutputHelper output)
{
    [Fact]
    public async Task The_window_runs_follows_and_stops_a_backup_in_the_installed_service()
    {
        var root = Environment.GetEnvironmentVariable("BACKSPACE_INSTALLED_SERVICE_ROOT");
        if (string.IsNullOrEmpty(root))
            Assert.Skip("Set BACKSPACE_INSTALLED_SERVICE_ROOT (on a disposable Windows machine) to install the real background service.");
        Assert.True(new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(WindowsBuiltInRole.Administrator), "Run as administrator.");
        root = Path.GetFullPath(root).TrimEnd('\\');
        var config = Path.Combine(root, "Backspace.config");
        Assert.True(File.Exists(Path.Combine(root, "Backspace.exe")), "No Backspace.exe in " + root);
        Assert.Equal(config, Path.GetFullPath(AppPaths.ConfigRoot).TrimEnd('\\'), ignoreCase: true);
        Assert.Null(SystemService.ForCopy(root));

        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(20));
        var work = Path.Combine(Path.GetDirectoryName(root)!, "installed-service-work");
        var source = Path.Combine(work, "source");
        var repo = Path.Combine(work, "repo");
        Directory.CreateDirectory(source);
        // Enough data to stop the run while it reads: 2 GB that does not compress.
        var chunk = new byte[16 * 1024 * 1024];
        for (var file = 0; file < 16; file++)
        {
            await using var stream = File.Create(Path.Combine(source, $"data-{file:00}.bin"));
            for (var i = 0; i < 8; i++) { RandomNumberGenerator.Fill(chunk); await stream.WriteAsync(chunk, deadline.Token); }
        }

        var destination = new Destination { Name = "Test drive", Kind = DestinationKind.LocalFolder, PathOrSubpath = repo };
        var backup = new Backup
        {
            Name = "service test", UseVss = false, VssDisabledAcknowledged = true, AbortOnMeteredNetwork = false,
            SourcePaths = { source }, Targets = { new() { DestinationId = destination.Id } },
        };
        var store = new ConfigStore();
        store.Load();
        store.Update(c => { c.Backups.Add(backup); c.Destinations.Add(destination); });

        // Settings > Administrator access, with Windows' approval replaced by
        // running the copy's own setup command as administrator.
        var setup = new WindowsBackgroundBackupSetup(root, config, elevatedForTest: args => RunCopy(root, args));
        // The window finds the service's pipe names beside its own Backspace.exe;
        // this test process runs from elsewhere.
        BackupServicePipe.NamesDirectoryOverride = SystemService.DataDirectoryFor(root);
        try
        {
            await setup.ApplyAsync();
            var system = SystemService.ForCopy(root);
            Assert.NotNull(system);
            Assert.True(system!.Activated, "The service did not confirm its setup.");
            Assert.True(ServiceCommandLineRun.IsActive(root) || ServiceCommandLineRun.FindBinding(root, AppPaths.ConfigRoot) is not null,
                "The window does not see the service as set up.");
            output.WriteLine($"Installed {system.ServiceName} for {root}");

            // U261: while quit, Windows starts it only at a sign-in, a sign-out
            // (Winlogon 7001/7002, by keyword) or a start of Windows; at its
            // next start it has all its triggers again. Read back from Windows.
            SystemServiceTriggers.SetForOwnService(system.ServiceName, on: false);
            Assert.Equal(SystemServiceTriggers.WhileQuit, SystemServiceTriggers.Read(system.ServiceName));
            SystemServiceTriggers.SetForOwnService(system.ServiceName, on: true);
            Assert.Equal(SystemServiceTriggers.Providers.Select(p => new SystemServiceTriggers.Spec(p)), SystemServiceTriggers.Read(system.ServiceName));
            output.WriteLine("Start triggers while quit and after a start read back as set");

            // An open window follows every change of the service's activity.
            BackgroundServiceActivity.WindowShown = true;
            var monitor = BackgroundServiceActivity.ForDesktop(root);
            Assert.NotNull(monitor);

            // Run now: the window hands the backup to the service.
            var run = Task.Run(() => ServiceCommandLineRun.TryRunFromDesktopAsync(root, backup, deadline.Token));
            var progress = await WaitForAsync(monitor!, backup.Id, s => s.State == "running" && s.Progress is { Percent: > 0 and < 60 }, TimeSpan.FromMinutes(5), deadline.Token);
            output.WriteLine($"Progress seen: {progress.Progress!.Percent:F1}% ({progress.Progress.Activity})");

            // Stop on the card.
            await monitor!.CancelAsync(progress.RunId!, deadline.Token);
            Assert.True(await run.WaitAsync(TimeSpan.FromMinutes(3), deadline.Token), "Run now did not go through the service.");
            var stopped = await WaitForAsync(monitor, backup.Id, s => s.RunId == progress.RunId && s.State is not ("starting" or "running" or "stopping")
                && s.Progress?.Result is not null, TimeSpan.FromMinutes(3), deadline.Token);
            var stoppedRecord = stopped.Progress!.Result!;
            output.WriteLine($"Stopped: {stopped.State} · {stoppedRecord.Status} · {stoppedRecord.Summary}");
            Assert.True(stoppedRecord.StoppedByYou, "The stopped run was not recorded as stopped by you: " + stoppedRecord.Summary);
            Assert.Equal(BackupRunStatus.Skipped, stoppedRecord.Status);

            // Run now again: it completes in the service.
            Assert.True(await ServiceCommandLineRun.TryRunFromDesktopAsync(root, backup, deadline.Token));
            var completed = await WaitForAsync(monitor, backup.Id, s => s.RunId != progress.RunId && s.Progress?.Result is not null
                && s.State is not ("starting" or "running" or "stopping"), TimeSpan.FromMinutes(5), deadline.Token);
            var record = completed.Progress!.Result!;
            output.WriteLine($"Completed: {completed.State} · {record.Status} · {record.Summary}");
            Assert.Equal(BackupRunStatus.Success, record.Status);
            Assert.False(record.StoppedByYou);

            // U405: the window asks the service to list the revision; the
            // service's worker reads it with its own cache. The same files as
            // the window's own listing; a backup it doesn't have is refused.
            {
                var owner = ServiceWorkerBinding.LoadForOwner(root);
                var window = new ResticEngine(ServiceLocator.Secrets);
                var latest = await window.ResolveSnapshotIdAsync(backup, source, destination, "default", 1, deadline.Token);
                var own = await window.ListSnapshotTreeAsync(backup, source, destination, "default", 1, deadline.Token, expectedSnapshotId: latest.SnapshotId);
                var request = new ServiceListing.Request(backup.Id, source, destination.Id, "default", latest.SnapshotId);
                var listingClock = Stopwatch.StartNew();
                var byService = await ServiceActivity.ListAsync(owner, request, null, null, deadline.Token);
                output.WriteLine($"The service listed {byService?.Count} entries in {listingClock.ElapsedMilliseconds} ms; the window {own?.Count}");
                Assert.NotNull(byService);
                Assert.Equal(own!.OrderBy(n => n.Path, StringComparer.Ordinal), byService!.OrderBy(n => n.Path, StringComparer.Ordinal));
                Assert.Null(await ServiceActivity.ListAsync(owner, request with { BackupId = "not-this-one" }, null, null, deadline.Token));
                Assert.Null(await ServiceActivity.ListAsync(owner, request with { SourcePath = config }, null, null, deadline.Token));
            }

            // A cleanup, as the schedule or More > Clean up starts it: it reports
            // no live result, so the service reads it back from its history.
            // 1.1.54 sent that with its log paths, the window refused every
            // report from then on and said "Cannot reach the background backup
            // service" (U256).
            var binding = ServiceWorkerBinding.LoadForOwner(root);
            var cleanupCode = await ServiceScheduledRun.RunApprovedAsync(root, binding, Guid.NewGuid().ToString("N"), backup.Id, "prune", deadline.Token);
            Assert.Equal(0, cleanupCode);
            var cleanup = await WaitForAsync(monitor, backup.Id, s => s.Operation == "prune" && s.Progress?.Result is not null
                && s.State is not ("starting" or "running" or "stopping"), TimeSpan.FromMinutes(3), deadline.Token);
            output.WriteLine($"Cleanup: {cleanup.State} · {cleanup.Progress!.Result!.Status} · {cleanup.Progress.Result.Summary}");
            Assert.Null(monitor.Error);

            // U382: two backups of the same drive started together, with
            // shadow copies, read one that the service made and removed.
            var sharedStart = DateTime.UtcNow;
            var pair = Enumerable.Range(1, 2).Select(n =>
            {
                var folder = Path.Combine(work, $"shared-source-{n}");
                Directory.CreateDirectory(folder);
                File.WriteAllText(Path.Combine(folder, "notes.txt"), $"backup {n}");
                var to = new Destination { Name = $"Shared drive {n}", Kind = DestinationKind.LocalFolder, PathOrSubpath = Path.Combine(work, $"shared-repo-{n}") };
                return (Backup: new Backup
                {
                    Name = $"shared shadow copy {n}", UseVss = true, AbortOnMeteredNetwork = false,
                    SourcePaths = { folder }, Targets = { new() { DestinationId = to.Id } },
                }, Destination: to);
            }).ToArray();
            store.Update(c => { foreach (var (b, d) in pair) { c.Backups.Add(b); c.Destinations.Add(d); } });
            var copiesBefore = ShadowCopyIds();
            var started = await Task.WhenAll(pair.Select(p => ServiceCommandLineRun.TryRunFromDesktopAsync(root, p.Backup, deadline.Token)));
            Assert.All(started, Assert.True);
            foreach (var (b, _) in pair)
            {
                var done = await WaitForAsync(monitor, b.Id, s => s.Progress?.Result is not null
                    && s.State is not ("starting" or "running" or "stopping"), TimeSpan.FromMinutes(10), deadline.Token);
                output.WriteLine($"{b.Name}: {done.Progress!.Result!.Status} · {done.Progress.Result.Summary}");
                Assert.Equal(BackupRunStatus.Success, done.Progress.Result.Status);
            }
            var lines = Directory.EnumerateFiles(config, "*", SearchOption.AllDirectories)
                .Where(f => File.GetLastWriteTimeUtc(f) >= sharedStart)
                .SelectMany(f => { try { return File.ReadAllLines(f); } catch (IOException) { return []; } })
                .Where(l => l.Contains("[setup] Shadow copy of") || l.Contains("[setup] No shared shadow copy"))
                .Distinct().ToArray();
            foreach (var line in lines) output.WriteLine(line);
            Assert.DoesNotContain(lines, l => l.Contains("No shared shadow copy"));
            Assert.Contains(lines, l => l.Contains("backups starting in the next"));
            Assert.Contains(lines, l => l.Contains("this one reads it too"));
            // Removed once both were done (the holder lets it go within moments).
            var waitedForRemoval = System.Diagnostics.Stopwatch.StartNew();
            while (ShadowCopyIds().Except(copiesBefore).Any() && waitedForRemoval.Elapsed < TimeSpan.FromMinutes(2))
                await Task.Delay(1000, deadline.Token);
            Assert.Empty(ShadowCopyIds().Except(copiesBefore));

            // U394 (owner, 13 December 2026): Backspace quit, then opened again.
            // The window's monitor starts while the service is still stopped and
            // finds nothing; opening Backspace then starts the service. The
            // window stays shown, so nothing else wakes the monitor: before, it
            // waited for nothing while the service caught up two backups, and
            // the update said something ran that no card showed.
            monitor.Dispose();
            SystemServiceLifetime.Quit(system, TimeSpan.FromMinutes(2));
            Assert.Equal(System.ServiceProcess.ServiceControllerStatus.Stopped, SystemService.Status(system.ServiceName));
            using var reopened = BackgroundServiceActivity.ForDesktop(root)!;
            await Task.Delay(2000, deadline.Token);
            Assert.Null(reopened.Current);
            SystemServiceLifetime.Resume(system, TimeSpan.FromMinutes(1));
            var heard = Stopwatch.StartNew();
            while (reopened.Current is null && heard.Elapsed < TimeSpan.FromSeconds(30)) await Task.Delay(250, deadline.Token);
            Assert.True(reopened.Current is not null, "The window did not hear the service it started: " + reopened.Error);
            output.WriteLine($"After Quit and reopening, the window heard the service within {heard.Elapsed.TotalSeconds:F1} s");

            // U434: a Windows upgrade removes the service with its record, as
            // here. Looking at the state, as Backspace does when it opens,
            // brings it back as it was, without setup (which would run RunCopy).
            var approvals = _approvals;
            await RemoveAsWindowsDoesAsync(system.ServiceName, deadline.Token);
            var state = await setup.InspectAsync();
            Assert.Equal(BackgroundBackupState.Ready, state.State);
            Assert.False(state.Lost);
            Assert.Equal(system, SystemService.ForCopy(root));
            Assert.Equal(SystemServiceTriggers.Providers.Select(p => new SystemServiceTriggers.Spec(p)), SystemServiceTriggers.Read(system.ServiceName));
            Assert.Equal(approvals, _approvals);
            // It still opens the saved passwords: a scheduled-style run succeeds.
            Assert.True(await ServiceCommandLineRun.TryRunFromDesktopAsync(root, pair[0].Backup, deadline.Token), "The service that came back did not take the backup.");
            using (var after = BackgroundServiceActivity.ForDesktop(root)!)
            {
                var again = await WaitForAsync(after, pair[0].Backup.Id, s => s.Progress?.Result is not null
                    && s.State is not ("starting" or "running" or "stopping"), TimeSpan.FromMinutes(5), deadline.Token);
                Assert.Equal(BackupRunStatus.Success, again.Progress!.Result!.Status);
            }
            output.WriteLine("Removed as a Windows upgrade does: back without approval, and it backs up");

            // The task as someone without administrator rights starts it (the
            // window has none), and again while the service is there.
            await RemoveAsWindowsDoesAsync(system.ServiceName, deadline.Token);
            RunWithoutAdministratorRights($"schtasks /run /tn \"{SystemServiceKeeper.TaskName(system.OwnerSid)}\"");
            for (var waited = Stopwatch.StartNew(); SystemService.ForCopy(root) is not { Activated: true }; await Task.Delay(250, deadline.Token))
                Assert.True(waited.Elapsed < TimeSpan.FromMinutes(1), "The owner's rights did not start the task.");
            Assert.Equal(system, SystemService.ForCopy(root));
            Assert.Equal(1, SystemServiceKeeper.Return(root, system.OwnerSid, Guid.NewGuid().ToString("N"), @"C:\Elsewhere"));
            Assert.Equal(system, SystemService.ForCopy(root)); // there already: untouched
            output.WriteLine("Started without administrator rights too; a service that is there is left alone");

            await TheTaskEndsByItselfAsync(system, deadline.Token);

            // Told to stop as the task had just brought it back, it twice never
            // did (23 December 2026): that moment, again and again.
            for (var i = 0; i < 20; i++)
            {
                await RemoveAsWindowsDoesAsync(system.ServiceName, deadline.Token);
                using (var scheduler = new Microsoft.Win32.TaskScheduler.TaskService())
                    for (var waited = Stopwatch.StartNew(); scheduler.GetTask("\\" + SystemServiceKeeper.TaskName(system.OwnerSid))?.State == Microsoft.Win32.TaskScheduler.TaskState.Running; await Task.Delay(100, deadline.Token))
                        Assert.True(waited.Elapsed < TimeSpan.FromSeconds(20), "The task that brings the service back did not end.");
                Assert.True(SystemServiceKeeper.BringBack(root), $"The task did not bring the service back (time {i + 1}).");
                Stop(system.ServiceName);
                SystemService.Start(system.ServiceName, TimeSpan.FromMinutes(1));
                Stop(system.ServiceName);
                SystemService.Start(system.ServiceName, TimeSpan.FromMinutes(1));
            }
            output.WriteLine("Stopped 40 times just after the task brought it back or it started again");

            // A stop sent while the service starts, which .NET drops and after
            // which Windows takes no other: the service notices and stops.
            var dropped = 0;
            for (var i = 0; i < 10; i++)
            {
                Stop(system.ServiceName);
                using var controller = new System.ServiceProcess.ServiceController(system.ServiceName);
                controller.Start();
                var clock = Stopwatch.StartNew();
                var seen = new List<string>();
                var ended = false;
                while (!ended && clock.Elapsed < TimeSpan.FromSeconds(20))
                {
                    controller.Refresh();
                    var before = controller.Status;
                    var answer = Run("sc.exe", "stop " + system.ServiceName);
                    seen.Add($"{clock.ElapsedMilliseconds} ms {before}: " + (System.Text.RegularExpressions.Regex.Match(answer, @"FAILED (\d+)") is { Success: true } failed ? failed.Groups[1].Value : "taken"));
                    ended = before == System.ServiceProcess.ServiceControllerStatus.Stopped;
                }
                output.WriteLine("Stop while starting: " + string.Join(", ", seen));
                Assert.True(ended, "A stop sent while the service started was not carried out.");
                if (seen.Any(s => s.Contains("StartPending: taken"))) dropped++;
            }
            Assert.True(dropped > 0, "No stop arrived while the service was starting.");

            // At every moment of its start it stops, and without its limit.
            var stops = new List<string>();
            for (var i = 0; i < 40; i++)
            {
                Stop(system.ServiceName);
                SystemService.Start(system.ServiceName, TimeSpan.FromMinutes(1));
                await Task.Delay(i % 20 * 15, deadline.Token);
                var clock = Stopwatch.StartNew();
                Stop(system.ServiceName);
                stops.Add($"{i % 20 * 15} ms: {clock.Elapsed.TotalSeconds:F1} s");
            }
            output.WriteLine("Stopped after starting: " + string.Join(", ", stops));
            var late = AppLog(root)
                .Where(l => l.Contains("stops without it")).ToArray();
            Assert.True(late.Length == 0, string.Join('\n', late));
            SystemService.Start(system.ServiceName, TimeSpan.FromMinutes(1));

            // The service is gone and its task can't bring it back: removing
            // Backspace still takes the task away.
            await RemoveAsWindowsDoesAsync(system.ServiceName, deadline.Token);
            using (var scheduler = new Microsoft.Win32.TaskScheduler.TaskService())
            using (var task = scheduler.GetTask("\\" + SystemServiceKeeper.TaskName(system.OwnerSid))!)
                task.Enabled = false;
            Assert.Equal(BackgroundBackupState.Off, (await setup.InspectAsync()).State);
            Assert.True(SystemServiceKeeper.IsKept(root));
            await setup.RemoveAsync();
            Assert.False(SystemServiceKeeper.IsKept(root));
            output.WriteLine("The task is removed even when the service was already gone");
        }
        // The removal below may fail for the same reason and hide this.
        catch (Exception ex) { output.WriteLine("Failed: " + ex); throw; }
        finally
        {
            // Settings > Administrator access off: the service is removed.
            if (SystemService.ForCopy(root) is not null) await setup.RemoveAsync();
            Assert.Null(SystemService.ForCopy(root));
            // Turned off by the person: nothing may bring it back.
            using (var scheduler = new Microsoft.Win32.TaskScheduler.TaskService())
                Assert.Null(scheduler.GetTask("\\" + SystemServiceKeeper.TaskName(SystemService.CurrentOwnerSid())));
            Assert.Equal(BackgroundBackupState.Off, (await setup.InspectAsync()).State);
            BackupServicePipe.NamesDirectoryOverride = null;
            output.WriteLine("Service removed");
        }
    }

    /// <summary>What the service wrote in its own log.</summary>
    private static string[] AppLog(string root)
        => Directory.EnumerateFiles(Path.Combine(SystemService.DataDirectoryFor(root), "logs", "app"), "app-*.log")
            .SelectMany(f => { using var stream = new FileStream(f, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete); return new StreamReader(stream).ReadToEnd().Split('\n'); }).ToArray();

    /// <summary>The owner, 24 December 2026: no scheduled task may remain once
    /// Backspace is gone. The one of 1.26.1, without an end, gets one from the
    /// service; and Windows deletes a task like it once its end has passed.</summary>
    private async Task TheTaskEndsByItselfAsync(SystemService.Registration system, CancellationToken token)
    {
        using var scheduler = new Microsoft.Win32.TaskScheduler.TaskService();
        var name = "\\" + SystemServiceKeeper.TaskName(system.OwnerSid);
        Stop(system.ServiceName);
        using (var task = scheduler.GetTask(name)!)
        {
            using var before = task.Definition;
            Assert.InRange(before.Triggers[0].EndBoundary, DateTime.Now.AddDays(59), DateTime.Now.AddDays(61));
            before.Triggers[0].EndBoundary = DateTime.MaxValue;
            before.Settings.DeleteExpiredTaskAfter = TimeSpan.Zero;
            using (scheduler.RootFolder.RegisterTaskDefinition(name, before, Microsoft.Win32.TaskScheduler.TaskCreation.CreateOrUpdate, "SYSTEM", null, Microsoft.Win32.TaskScheduler.TaskLogonType.ServiceAccount)) { }
        }
        Assert.True(Ends() == DateTime.MaxValue);
        SystemService.Start(system.ServiceName, TimeSpan.FromMinutes(1));
        for (var waited = Stopwatch.StartNew(); Ends() == DateTime.MaxValue; await Task.Delay(250, token))
            Assert.True(waited.Elapsed < TimeSpan.FromSeconds(30), "The service did not give the earlier version's task an end. Its log: " + string.Join('\n', AppLog(system.Installation).TakeLast(15)));
        Assert.InRange(Ends(), DateTime.Now.AddDays(59), DateTime.Now.AddDays(61));
        output.WriteLine($"The task of 1.26.1, without an end, now ends on {Ends():yyyy-MM-dd}");

        // Backspace's folder was deleted: nothing moves the end any more.
        const string gone = "Backspace test (ends by itself)";
        using (var definition = SystemServiceKeeper.Define(scheduler, system with { Executable = @"C:\NoSuchFolder\Backspace.exe" }, DateTime.Now.AddSeconds(15)))
        using (scheduler.RootFolder.RegisterTaskDefinition(gone, definition, Microsoft.Win32.TaskScheduler.TaskCreation.CreateOrUpdate, "SYSTEM", null, Microsoft.Win32.TaskScheduler.TaskLogonType.ServiceAccount)) { }
        try
        {
            Assert.NotNull(scheduler.GetTask("\\" + gone));
            var clock = Stopwatch.StartNew();
            for (; scheduler.GetTask("\\" + gone) is not null; await Task.Delay(250, token))
                Assert.True(clock.Elapsed < TimeSpan.FromMinutes(2), "Windows kept a task whose end had passed.");
            output.WriteLine($"Windows deleted a task by itself after {clock.Elapsed.TotalSeconds:F0} s; its end was 15 s away");
        }
        finally { scheduler.RootFolder.DeleteTask(gone, exceptionOnNotExists: false); }

        DateTime Ends()
        {
            using var task = scheduler.GetTask(name)!;
            using var definition = task.Definition;
            return definition.Triggers[0].EndBoundary;
        }
    }

    /// <summary>The activity of this backup's run once it matches, as the card reads it.</summary>
    private async Task<ServiceActivity.Snapshot> WaitForAsync(BackgroundServiceActivity monitor, string backupId,
        Func<ServiceActivity.Snapshot, bool> done, TimeSpan limit, CancellationToken token)
    {
        var until = DateTime.UtcNow + limit;
        ServiceActivity.Snapshot? last = null;
        while (DateTime.UtcNow < until)
        {
            // The window's own follower (PollAsync) keeps Current up to date.
            last = ServiceActivity.ForBackup(monitor.Current, backupId);
            if (last is not null && last.BackupId == backupId && done(last)) return last;
            await Task.Delay(250, token);
        }
        throw new TimeoutException($"The service's activity did not reach the expected state; last: {last?.State} {last?.Progress?.Percent} {monitor.Error}");
    }

    /// <summary>The shadow copies on this computer, as vssadmin lists them.</summary>
    private static string[] ShadowCopyIds()
    {
        var start = new ProcessStartInfo("vssadmin") { UseShellExecute = false, RedirectStandardOutput = true, CreateNoWindow = true };
        start.ArgumentList.Add("list");
        start.ArgumentList.Add("shadows");
        using var process = Process.Start(start)!;
        var text = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        return System.Text.RegularExpressions.Regex.Matches(text, @"HarddiskVolumeShadowCopy\d+").Select(m => m.Value).Distinct().ToArray();
    }

    /// <summary>Stops the service; if it doesn't stop, says what its threads
    /// are doing (dotnet-stack, which the workflow installs).</summary>
    private void Stop(string name)
    {
        try { SystemService.StopAndWait(name, TimeSpan.FromSeconds(40)); }
        catch (System.TimeoutException ex)
        {
            output.WriteLine($"Did not stop: {ex.Data["State"]}, Windows' last answer {ex.Data["Answer"]}");
            var state = Run("sc.exe", "queryex " + name);
            output.WriteLine(state);
            if (System.Text.RegularExpressions.Regex.Match(state, @"PID\s*:\s*(\d+)") is { Success: true } pid)
                output.WriteLine(Run(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".dotnet", "tools", "dotnet-stack.exe"), "report -p " + pid.Groups[1].Value));
            throw;
        }
    }

    private static string Run(string program, string arguments)
    {
        try
        {
            using var process = Process.Start(new ProcessStartInfo(program, arguments) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true })!;
            var errors = process.StandardError.ReadToEndAsync();
            var text = process.StandardOutput.ReadToEnd();
            process.WaitForExit();
            return text + errors.GetAwaiter().GetResult();
        }
        catch (System.ComponentModel.Win32Exception ex) { return program + ": " + ex.Message; }
    }

    private async Task RemoveAsWindowsDoesAsync(string name, CancellationToken token)
    {
        // The task that brings it back is registered as the service starts.
        using (var scheduler = new Microsoft.Win32.TaskScheduler.TaskService())
            for (var waited = Stopwatch.StartNew(); scheduler.GetTask("\\" + SystemServiceKeeper.TaskName(SystemService.CurrentOwnerSid())) is null; await Task.Delay(250, token))
                Assert.True(waited.Elapsed < TimeSpan.FromSeconds(30), "The service did not register its task.");
        Stop(name);
        using var process = Process.Start(new ProcessStartInfo("sc.exe", "delete " + name) { UseShellExecute = false, CreateNoWindow = true })!;
        await process.WaitForExitAsync(token);
        Assert.Equal(0, process.ExitCode);
        for (var waited = Stopwatch.StartNew(); SystemService.ForCurrentUser() is not null; await Task.Delay(250, token))
            Assert.True(waited.Elapsed < TimeSpan.FromSeconds(30), "Windows still lists the service.");
    }

    private void RunWithoutAdministratorRights(string command)
    {
        var start = new ProcessStartInfo("runas.exe") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
        start.ArgumentList.Add("/trustlevel:0x20000");
        start.ArgumentList.Add(command);
        using var process = Process.Start(start)!;
        output.WriteLine($"{command}: {process.StandardOutput.ReadToEnd().Trim()} {process.StandardError.ReadToEnd().Trim()}");
        process.WaitForExit();
    }

    private int _approvals;

    private void RunCopy(string root, string[] args)
    {
        _approvals++;
        var start = new ProcessStartInfo(Path.Combine(root, "Backspace.exe")) { UseShellExecute = false, WorkingDirectory = root };
        foreach (var arg in args) start.ArgumentList.Add(arg);
        using var process = Process.Start(start)!;
        process.WaitForExit();
        var failure = Path.Combine(root, "Backspace.config", Program.SetupFailureFile);
        Assert.True(process.ExitCode == 0, $"Backspace.exe {args[0]} exited with {process.ExitCode}: " + (File.Exists(failure) ? File.ReadAllText(failure) : ""));
        output.WriteLine($"Backspace.exe {args[0]}: done");
    }
}
