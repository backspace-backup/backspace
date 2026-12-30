using System;
using System.IO;
using System.Linq;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using Backspace.Models;
using Backspace.Services;
using Backspace.Services.Platform.Unix;
using Backspace.Tests.TestHelpers;
using Xunit;

namespace Backspace.Tests.Services;

/// <summary>U332 (owner, 7 December 2026: "This is not feature parity! Please
/// be more thorough!"): the macOS and Linux background service answers the
/// window on a socket, as the Windows service does on its pipes. Its run
/// shows with its progress and live output, Stop stops it, Run now and the
/// command line run in it, and its alerts are saved for the window to show.
/// The real server and client talk over a real socket here; only the engine
/// is the in-memory stand-in.</summary>
[Collection("UnixFileSnapshots")]
public sealed class UnixServiceActivityTests
{
    private sealed class Rig : IDisposable
    {
        public readonly TempWorkspace Workspace = new("u332-service");
        public readonly InMemoryBackupEngine Engine = new();
        public readonly ConfigStore Config = new();
        public readonly LogStore Logs = new();
        public readonly BackupProgressService Progress = new();
        public readonly BackupOrchestrator Orchestrator;
        public readonly UnixServiceActivity.Server Server;
        public readonly Backup Backup;
        private readonly string? _program;

        /// <param name="socket">False: the server's list alone, which works on Windows too.</param>
        public Rig(bool socket = true)
        {
            Config.Load();
            var secrets = new SecretsStore();
            var destination = new Destination { Name = "Disk", Kind = DestinationKind.LocalFolder, PathOrSubpath = Workspace.Sub("repository") };
            var source = Workspace.Sub("source");
            File.WriteAllText(Path.Combine(source, "notes.txt"), "hello");
            Backup = new Backup { Name = "Documents", UseVss = false, VssDisabledAcknowledged = true, AbortOnMeteredNetwork = false,
                SourcePaths = { source }, Targets = { new() { DestinationId = destination.Id } }, LastSuccessUtc = DateTime.UtcNow.AddDays(-1) };
            Config.Update(c => { c.Backups.Add(Backup); c.Destinations.Add(destination);
                c.Notifications.OnSuccess = new(); c.Notifications.OnFailure = new(); c.Notifications.OnSkipped = new(); });
            Orchestrator = new BackupOrchestrator(Config, secrets, Engine, Logs, new HealthcheckService(Config, secrets),
                new MailService(Config, secrets), new NotificationService(Config), Progress);
            if (!socket)
            {
                _program = UnixServiceActivity.Program;
                Server = new UnixServiceActivity.Server(Path.Combine(Workspace.Sub("app"), "Backspace"), Orchestrator, Progress, Engine, Logs, Config);
                return;
            }
            // The helper's folder, owner only, as the root helper leaves it.
            UnixFileSnapshots.RunDirectoryOverride = ShortRunDirectory();
            var folder = Path.Combine(UnixFileSnapshots.RunDirectoryOverride, "socket");
            Directory.CreateDirectory(folder);
            File.SetUnixFileMode(folder, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            _program = UnixServiceActivity.Program;
            UnixServiceActivity.Program = Path.Combine(Workspace.Sub("app"), "Backspace");
            try
            {
                Server = new UnixServiceActivity.Server(UnixServiceActivity.Program, Orchestrator, Progress, Engine, Logs, Config);
                var until = DateTime.UtcNow.AddSeconds(20);
                while (!UnixServiceActivity.Reachable() && DateTime.UtcNow < until) Thread.Sleep(50);
                Assert.True(UnixServiceActivity.Reachable(), "The service's socket did not appear.");
            }
            catch
            {
                // Never leave the override to the tests that follow.
                Dispose();
                throw;
            }
        }

        public void Dispose()
        {
            Server?.Dispose();
            ResetRunDirectory();
            UnixServiceActivity.Program = _program;
            Workspace.Dispose();
        }
    }

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    /// <summary>A socket path is at most 104 bytes on macOS (108 on Linux):
    /// the temporary folder there (/var/folders/…) is too long for it, as
    /// /run/backspace-… is not. The tests' run folder is under /tmp.</summary>
    /// <summary>U463: a backup resumed right after an update found the
    /// snapshot helper not started again yet, and read files as they are.</summary>
    [Fact]
    public async Task A_backup_waits_for_the_snapshot_helper_that_is_starting_again()
    {
        if (OperatingSystem.IsWindows()) Assert.Skip("macOS and Linux only.");
        var program = "/opt/backspace-" + Guid.NewGuid().ToString("N") + "/Backspace";
        // No helper and none set up: no wait.
        UnixFileSnapshots.RunDirectoryOverride = ShortRunDirectory();
        var clock = System.Diagnostics.Stopwatch.StartNew();
        await UnixFileSnapshots.WaitForHelperAsync(program, Token);
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(1));
        // Its socket left behind and nothing listening, then the new one.
        var path = UnixFileSnapshots.SocketPath(program);
        System.IO.Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path)!);
        System.Net.Sockets.Socket Listen()
        {
            System.IO.File.Delete(path);
            var socket = new System.Net.Sockets.Socket(System.Net.Sockets.AddressFamily.Unix, System.Net.Sockets.SocketType.Stream, System.Net.Sockets.ProtocolType.Unspecified);
            socket.Bind(new System.Net.Sockets.UnixDomainSocketEndPoint(path));
            socket.Listen();
            return socket;
        }
        System.IO.File.WriteAllText(path, "");
        var waiting = UnixFileSnapshots.WaitForHelperAsync(program, Token);
        await Task.Delay(1500, Token);
        Assert.False(waiting.IsCompleted);
        using var listener = Listen();
        await waiting.WaitAsync(TimeSpan.FromSeconds(10), Token);
    }

    private static string ShortRunDirectory()
        => Directory.CreateDirectory(Path.Combine("/tmp", "bs-" + Guid.NewGuid().ToString("N")[..8])).FullName;

    private static void ResetRunDirectory()
    {
        if (UnixFileSnapshots.RunDirectoryOverride is { } run && run.StartsWith("/tmp/bs-", StringComparison.Ordinal))
            try { Directory.Delete(run, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        UnixFileSnapshots.RunDirectoryOverride = null;
    }

    private static async Task<ServiceActivity.Snapshot> UntilAsync(Func<ServiceActivity.Snapshot, bool> done, string what)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(Token);
        deadline.CancelAfter(TimeSpan.FromSeconds(30));
        var activity = await UnixServiceActivity.ReadAsync(deadline.Token);
        while (!done(activity))
        {
            try { activity = await UnixServiceActivity.WaitAsync(activity.Sequence, stateOnly: false, deadline.Token); }
            catch (OperationCanceledException) when (!Token.IsCancellationRequested) { Assert.Fail("Timed out waiting for " + what + "; last state " + activity.State); }
        }
        return activity;
    }

    [Fact]
    public async Task Run_now_runs_in_the_service_shows_its_live_output_and_Stop_stops_it()
    {
        if (OperatingSystem.IsWindows()) Assert.Skip("The macOS and Linux service; Windows has its own (S69, S71, S107).");
        using var rig = new Rig();
        var release = new TaskCompletionSource();
        rig.Engine.HoldBackup = async (_, ct) =>
        {
            rig.Engine.RaiseLineWritten("u332 live line from the service");
            await release.Task.WaitAsync(ct);
        };
        // The window's monitor, as the card and Activity & logs use it.
        var monitor = UnixServiceActivity.ForDesktop();
        Assert.NotNull(monitor);
        var changed = 0;
        BackgroundServiceActivity.ActivityChanged += Count;
        void Count() => Interlocked.Increment(ref changed);
        try
        {
            monitor!.StartPolling();
            Assert.Null(await UnixServiceActivity.StartAsync(rig.Backup.Id, default, null, Token));
            // Asked again while it runs: refused, not run twice.
            Assert.Equal("busy", await UnixServiceActivity.StartAsync(rig.Backup.Id, default, null, Token));

            var running = await UntilAsync(a => ServiceActivity.ForBackup(a, rig.Backup.Id)?.Progress?.TranscriptTail.Contains("u332 live line") == true, "the live line");
            var mine = ServiceActivity.ForBackup(running, rig.Backup.Id)!;
            Assert.Equal("running", mine.State);
            Assert.Equal("backup", mine.Operation);
            Assert.True(ServiceActivity.AnyRunning(running));
            Assert.True(UnixServiceActivity.AnyRunning());
            // The window's monitor sees the same run.
            var until = DateTime.UtcNow.AddSeconds(20);
            while (ServiceActivity.ForBackup(monitor.Current, rig.Backup.Id)?.RunId != mine.RunId && DateTime.UtcNow < until) await Task.Delay(50, Token);
            Assert.Equal(mine.RunId, ServiceActivity.ForBackup(monitor.Current, rig.Backup.Id)?.RunId);
            Assert.True(Volatile.Read(ref changed) > 0, "ActivityChanged (alerts, tray, history) never fired.");

            // Stop, as the card's Stop button sends it.
            await UnixServiceActivity.CancelAsync(mine.RunId!, Token);
            var ended = await UntilAsync(a => ServiceActivity.ForBackup(a, rig.Backup.Id) is { State: "completed" or "failed" }, "the run's end");
            var result = ServiceActivity.ForBackup(ended, rig.Backup.Id)!.Progress?.Result;
            Assert.NotNull(result);
            Assert.NotEqual(BackupRunStatus.Success, result!.Status);
            Assert.False(UnixServiceActivity.AnyRunning());
            // Its record is in the shared history the window reads.
            Assert.Contains(rig.Logs.LoadHistoryByBackupId(rig.Backup.Id), r => r.Id == result.Id);
        }
        finally
        {
            BackgroundServiceActivity.ActivityChanged -= Count;
            release.TrySetResult();
            monitor?.Dispose();
        }
    }

    /// <summary>U463: Quit stops it and leaves the service running; opened
    /// again, Backspace resumes it, not at the service's next start.</summary>
    [Fact]
    public async Task A_backup_you_started_that_Quit_stops_resumes_when_Backspace_is_opened_again()
    {
        if (OperatingSystem.IsWindows()) Assert.Skip("The macOS and Linux service; Windows' stops with Quit.");
        using var rig = new Rig();
        rig.Engine.HoldBackup = (_, ct) => Task.Delay(Timeout.Infinite, ct);
        var control = new SessionTaskControl();
        try
        {
            Assert.Null(await UnixServiceActivity.StartAsync(rig.Backup.Id, default, null, Token));
            Assert.Empty(DesktopRunMarker.Abandoned(AppPaths.ConfigRoot));
            control.PauseForCurrentSession();
            if (control.TryBeginUnattended(out var lease)) { lease?.Dispose(); Assert.Skip("No sign-in session to pause on this machine."); }
            var until = DateTime.UtcNow.AddSeconds(30);
            while (!DesktopRunMarker.Abandoned(AppPaths.ConfigRoot).Contains(rig.Backup.Id) && DateTime.UtcNow < until) await Task.Delay(50, Token);
            Assert.Contains(rig.Backup.Id, DesktopRunMarker.Abandoned(AppPaths.ConfigRoot));
        }
        finally
        {
            control.ResumeOnGuiLaunch();
            DesktopRunMarker.Claim(AppPaths.ConfigRoot, rig.Backup.Id);
        }
    }

    [Fact]
    public async Task The_command_line_runs_a_backup_and_a_check_in_the_service_and_prints_their_output()
    {
        if (OperatingSystem.IsWindows()) Assert.Skip("The macOS and Linux service; Windows has its own (ServiceCommandLineRunTests).");
        using var rig = new Rig();
        var output = new StringWriter();
        var code = await UnixServiceActivity.RunFromCommandLineAsync("documents", "backup", output, Token);
        var text = output.ToString();
        Assert.True(code == 0, text);
        Assert.Contains("=== Documents :: backup ===", text);
        Assert.Contains("[fake] uploading chunks", text);
        Assert.Contains(rig.Engine.Calls, c => c.StartsWith("BackupPruneCheck(Documents", StringComparison.Ordinal));

        output = new StringWriter();
        code = await UnixServiceActivity.RunFromCommandLineAsync("Documents", "check", output, Token);
        Assert.True(code == 0, output.ToString());
        Assert.Contains("=== Documents :: check ===", output.ToString());
        Assert.Contains(rig.Engine.Calls, c => c.StartsWith("RunCheckOnly(Documents", StringComparison.Ordinal));

        // The first backup's own turn is over: the checks after it would run these two as well.
        for (var until = DateTime.UtcNow.AddSeconds(20); rig.Orchestrator.ChecksAfterBackupRunning(rig.Backup.Id) && DateTime.UtcNow < until;) await Task.Delay(20, Token);
        Assert.False(rig.Orchestrator.ChecksAfterBackupRunning(rig.Backup.Id));
        // Two checks, the first fails and the second passes: it failed (U463).
        rig.Config.Update(c => c.Backups.Single().Checks = [new() { Kind = CheckKind.Structure }, new() { Kind = CheckKind.DataSample }]);
        var checks = 0;
        rig.Engine.HoldCheck = (_, _) => ++checks == 1 ? throw new InvalidOperationException("damaged") : Task.CompletedTask;
        code = await UnixServiceActivity.RunFromCommandLineAsync("Documents", "check", new StringWriter(), Token);
        Assert.Equal((2, 1), (checks, code));
        rig.Engine.HoldCheck = null;
        rig.Config.Update(c => c.Backups.Single().Checks = []);

        // Not a plain success: what its record says, as without the service (U463).
        rig.Engine.HoldBackup = (_, _) => throw new InvalidOperationException("not this time");
        code = await UnixServiceActivity.RunFromCommandLineAsync("Documents", "backup", new StringWriter(), Token);
        var record = ServiceActivity.ForBackup(await UnixServiceActivity.ReadAsync(Token), rig.Backup.Id)!.Progress!.Result!;
        Assert.Equal((BackupRunStatus.Failed, 1), (record.Status, code));
        rig.Engine.HoldBackup = null;

        // A name that matches nothing: 2, and nothing runs.
        var calls = rig.Engine.Calls.Count;
        output = new StringWriter();
        Assert.Equal(2, await UnixServiceActivity.RunFromCommandLineAsync("Nope", "backup", output, Token));
        Assert.Contains("No backup named 'Nope' found.", output.ToString());
        Assert.Equal(calls, rig.Engine.Calls.Count);
    }

    /// <summary>U463: each finished run's last lines were sent with every
    /// change; only a running one's, and the last one's, are, as on Windows.</summary>
    [Fact]
    public async Task Only_running_runs_and_the_last_one_come_with_their_output()
    {
        if (OperatingSystem.IsWindows()) Assert.Skip("The macOS and Linux service; Windows has its own.");
        using var rig = new Rig();
        var second = new Backup { Name = "Second", UseVss = false, VssDisabledAcknowledged = true, AbortOnMeteredNetwork = false,
            SourcePaths = { rig.Workspace.Sub("source2") }, Targets = { new() { DestinationId = rig.Backup.Targets[0].DestinationId } }, LastSuccessUtc = DateTime.UtcNow.AddDays(-1) };
        rig.Config.Update(c => c.Backups.Add(second));
        foreach (var name in new[] { "Documents", "Second" })
            Assert.Equal(0, await UnixServiceActivity.RunFromCommandLineAsync(name, "backup", new StringWriter(), Token));
        // Ended a moment ago: its last lines still come, for a command line waiting for them.
        Assert.All((await UnixServiceActivity.ReadAsync(Token)).Runs!, r => Assert.NotEqual("", r.Progress!.TranscriptTail));
        var kept = ServiceActivity.TailKeptFor;
        ServiceActivity.TailKeptFor = TimeSpan.Zero;
        ServiceActivity.Snapshot activity;
        try { activity = await UnixServiceActivity.ReadAsync(Token); }
        finally { ServiceActivity.TailKeptFor = kept; }
        Assert.Equal(second.Id, activity.BackupId);
        Assert.NotEqual("", activity.Progress!.TranscriptTail);
        Assert.All(activity.Runs!, r => Assert.Equal("", r.Progress!.TranscriptTail));
        Assert.Equal(2, activity.Runs!.Length);
        Assert.NotNull(ServiceActivity.ForBackup(activity, rig.Backup.Id)!.Progress!.Result);
    }

    /// <summary>U463: a cleanup that follows its backup saves a cleanup's
    /// record, and a check before the first backup none. Both stayed listed as
    /// a running check: Run now was refused and Quit waited for them.</summary>
    [Fact]
    public async Task What_follows_a_backup_leaves_the_list_of_running_runs()
    {
        using var rig = new Rig(socket: false);
        var seen = new System.Collections.Concurrent.ConcurrentBag<string?>();
        rig.Progress.Updated += _ => { if (ServiceActivity.AnyRunning(rig.Server.Activity())) seen.Add(rig.Server.Activity().Operation); };
        // Before the first backup: nothing to check.
        rig.Config.Update(c => { var b = c.Backups.Single(); (b.Checks, b.LastSuccessUtc) = ([new() { Kind = CheckKind.Structure, Schedule = new BackupSchedule() }], null); });
        Backup Now() => rig.Config.Current.Backups.Single();
        Assert.True((await rig.Orchestrator.RunCheckAsync(Now(), Now().Checks[0], Token)).NotRecorded);
        Assert.Contains("check", seen);
        Assert.False(ServiceActivity.AnyRunning(rig.Server.Activity()));

        // A cleanup that waited runs after the backup.
        rig.Config.Update(c => { var b = c.Backups.Single(); (b.Checks, b.PruneSchedule) = ([], new BackupSchedule()); });
        var at = DateTime.UtcNow;
        rig.Logs.AppendRun(new RunRecord { BackupId = rig.Backup.Id, BackupName = "Documents", Kind = RunKind.Prune, Status = BackupRunStatus.Skipped, StartedUtc = at, EndedUtc = at,
            Cells = [new() { DestinationName = "Disk", StorageName = "default", Status = BackupRunStatus.Skipped }] });
        Assert.Equal(BackupRunStatus.Success, (await rig.Orchestrator.RunBackupAsync(Now(), Token)).Status);
        var cleanup = Assert.Single(rig.Logs.LoadHistoryByBackupId(rig.Backup.Id), r => r.Kind == RunKind.Prune && r.Status == BackupRunStatus.Success);
        var activity = rig.Server.Activity();
        Assert.False(ServiceActivity.AnyRunning(activity));
        Assert.Equal(cleanup.Id, activity.Progress!.LogRunId);
    }

    /// <summary>U463: each of a backup's thousand lines a second woke the
    /// window. Its output is announced twice a second, a start or end at once.</summary>
    [Fact]
    public async Task A_run_writing_many_lines_wakes_the_window_twice_a_second()
    {
        using var rig = new Rig(socket: false);
        var idle = rig.Server.Activity();
        rig.Progress.ReportActivity(rig.Backup.Id, "Checking");
        var running = rig.Server.Activity();
        Assert.True(running.StateSequence > idle.StateSequence);
        var clock = System.Diagnostics.Stopwatch.StartNew();
        while (clock.Elapsed < TimeSpan.FromSeconds(1.2)) { for (var i = 0; i < 20; i++) rig.Engine.RaiseLineWritten("line"); await Task.Delay(5, Token); }
        var most = clock.Elapsed / UnixServiceActivity.Server.ProgressEvery + 1;
        await Task.Delay(UnixServiceActivity.Server.ProgressEvery * 2, Token);
        rig.Engine.RaiseLineWritten("the last one");
        for (var n = 0; n < 200 && rig.Server.Activity().Sequence == running.Sequence; n++) await Task.Delay(20, Token);
        var after = rig.Server.Activity();
        Assert.InRange(after.Sequence - running.Sequence, 1, (long)most + 2);
        Assert.Equal(running.StateSequence, after.StateSequence);
        Assert.Contains("the last one", after.Progress!.TranscriptTail);
    }

    /// <summary>U463: after Quit, a command line waited for ever for a run the
    /// service had refused.</summary>
    [Fact]
    public async Task A_command_refused_after_Quit_says_so()
    {
        if (OperatingSystem.IsWindows()) Assert.Skip("The macOS and Linux service; Windows has its own.");
        using var rig = new Rig();
        var control = new SessionTaskControl();
        control.PauseForCurrentSession();
        try
        {
            if (control.TryBeginUnattended(out var lease)) { lease?.Dispose(); Assert.Skip("No sign-in session to pause on this machine."); }
            var output = new StringWriter();
            Assert.Equal(4, await UnixServiceActivity.RunFromCommandLineAsync("Documents", "backup", output, Token).WaitAsync(TimeSpan.FromSeconds(30), Token));
            Assert.Contains(SessionTaskControl.PausedMessage, output.ToString());
            Assert.Empty(rig.Engine.Calls.Where(c => c.StartsWith("BackupPruneCheck", StringComparison.Ordinal)));
        }
        finally { control.ResumeOnGuiLaunch(); }
    }

    [Fact]
    public async Task A_socket_left_by_a_stopped_service_is_not_reached_so_the_window_runs_the_backup_itself()
    {
        if (OperatingSystem.IsWindows()) Assert.Skip("The macOS and Linux service.");
        using var ws = new TempWorkspace("u332-stale");
        var previous = UnixServiceActivity.Program;
        UnixFileSnapshots.RunDirectoryOverride = ShortRunDirectory();
        try
        {
            UnixServiceActivity.Program = Path.Combine(ws.Sub("app"), "Backspace");
            var path = UnixServiceActivity.SocketPath(UnixServiceActivity.Program);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            // Bound but not listening: what a crashed service leaves (connecting
            // is refused). Disposing a bound socket removes its file in .NET,
            // so it stays open while the window tries it.
            using var dead = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            dead.Bind(new UnixDomainSocketEndPoint(path));
            Assert.True(UnixServiceActivity.Reachable());
            await Assert.ThrowsAsync<UnixServiceActivity.NotReachedException>(() => UnixServiceActivity.StartAsync("b", default, null, Token));
        }
        finally { ResetRunDirectory(); UnixServiceActivity.Program = previous; }
    }

    [Fact]
    public async Task The_services_alerts_are_saved_and_the_window_shows_each_once()
    {
        if (OperatingSystem.IsWindows()) Assert.Skip("The macOS and Linux service; Windows has its own (S72, ServiceNotificationTests).");
        using var ws = new TempWorkspace("u332-alerts");
        // The service's side: no desktop, so its alert is saved.
        var config = new ConfigStore(); config.Load();
        var service = new NotificationService(config);
        var queue = UnixServiceNotifications.Queue();
        service.DurableDelivery = notice => { queue.Add(notice); return Task.CompletedTask; };
        await service.NotifyAsync("Backup failed", "Documents could not reach Disk.", NotificationSeverity.Failure);

        // The window's side shows it, then it is gone.
        var shown = new System.Collections.Generic.List<BackgroundNotification>();
        using var window = new UnixServiceNotifications(UnixServiceNotifications.Queue(), (notice, _) => { shown.Add(notice); return Task.CompletedTask; }, () => true);
        Assert.True(await window.DeliverOneAsync(Token));
        Assert.False(await window.DeliverOneAsync(Token));
        var alert = Assert.Single(shown);
        Assert.Equal("Backup failed", alert.Title);
        Assert.Equal(NotificationSeverity.Failure, alert.Severity);
        Assert.True(alert.Toast);

        // While the window can't show it (quitting), it stays saved.
        queue.Add(alert with { Id = Guid.NewGuid().ToString("N") });
        using var quitting = new UnixServiceNotifications(UnixServiceNotifications.Queue(), (notice, _) => { shown.Add(notice); return Task.CompletedTask; }, () => false);
        Assert.False(await quitting.DeliverOneAsync(Token));
        Assert.Single(shown);
        Assert.True(await window.DeliverOneAsync(Token));
        Assert.Equal(2, shown.Count);
    }

    /// <summary>U405: the window asks the service for a revision's files over
    /// its socket. A list longer than one line's limit arrives whole, in
    /// several lines; a revision its settings don't name is refused, and the
    /// window then lists it itself.</summary>
    [Fact]
    public async Task The_service_lists_a_revision_for_the_window_over_its_socket()
    {
        if (OperatingSystem.IsWindows()) Assert.Skip("The macOS and Linux service; the Windows pipe is covered by ServiceListingTests.");
        using var rig = new Rig();
        var source = rig.Backup.SourcePaths[0];
        var deep = Directory.CreateDirectory(Path.Combine(source, "Dossier été")).FullName;
        for (var i = 0; i < 5000; i++) File.WriteAllText(Path.Combine(deep, $"fichier {i:0000} " + new string('n', 150) + ".txt"), "x");
        var run = await rig.Orchestrator.RunBackupAsync(rig.Backup, Token);
        Assert.Equal(BackupRunStatus.Success, run.Status);
        var destination = rig.Config.Current.Destinations.Single();
        var expected = await rig.Engine.ListSnapshotTreeAsync(rig.Backup, source, destination, "default", 1, Token);
        Assert.NotNull(expected);
        Assert.True(expected!.Count > 5000);
        var request = new ServiceListing.Request(rig.Backup.Id, source, destination.Id, rig.Backup.Targets[0].StorageName, new string('a', 64));
        var shown = 0;
        var listed = await UnixServiceActivity.ListAsync(request, null, nodes => shown += nodes.Count, Token);
        Assert.NotNull(listed);
        Assert.Equal(expected.OrderBy(n => n.Path, StringComparer.Ordinal), listed!.OrderBy(n => n.Path, StringComparer.Ordinal));
        Assert.Equal(expected.Count, shown);
        // More than one line's worth crossed.
        Assert.True(ServiceListing.Files(expected).Count() > 1);
        // Not a backup the service has: refused, nothing listed.
        var calls = rig.Engine.Calls.Count(c => c.StartsWith("ListSnapshotTree", StringComparison.Ordinal));
        Assert.Null(await UnixServiceActivity.ListAsync(request with { BackupId = "someone-else" }, null, null, Token));
        Assert.Null(await UnixServiceActivity.ListAsync(request with { SourcePath = "/etc" }, null, null, Token));
        Assert.Equal(calls, rig.Engine.Calls.Count(c => c.StartsWith("ListSnapshotTree", StringComparison.Ordinal)));
    }
}
