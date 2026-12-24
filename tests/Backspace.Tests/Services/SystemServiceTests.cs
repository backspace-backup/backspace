using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Backspace.Models;
using Backspace.Services;
using Backspace.Services.Platform.Windows;
using Backspace.Tests.TestHelpers;
using Xunit;

namespace Backspace.Tests.Services;

/// <summary>The version-3 background service (U100): Windows' own account,
/// one per Windows account, no permission changes, Quit stops it.</summary>
public sealed class SystemServiceTests
{
    private const string Owner = "S-1-5-21-1000000000-2000000000-3000000000-1001";

    [Fact]
    public void One_service_per_Windows_account_with_a_stable_name()
    {
        var name = SystemService.NameFor(Owner);
        Assert.Matches("^Backspace-[0-9a-f]{12}$", name);
        Assert.Equal(name, SystemService.NameFor(Owner));
        Assert.NotEqual(name, SystemService.NameFor("S-1-5-21-1000000000-2000000000-3000000000-1002"));
    }

    [Fact]
    public void Its_command_is_this_portable_executable_only()
    {
        var name = SystemService.NameFor(Owner);
        var command = SystemService.Command(@"C:\Users\me\Dropbox\Backspace\Backspace.exe", name);
        Assert.Equal($"\"C:\\Users\\me\\Dropbox\\Backspace\\Backspace.exe\" --system-service {name}", command);
        Assert.Equal(@"C:\Users\me\Dropbox\Backspace\Backspace.exe", SystemService.ExecutableFrom(command, name));
        // Another program, another service name or extra arguments are not this copy.
        Assert.Null(SystemService.ExecutableFrom(command.Replace("Backspace.exe", "evil.exe"), name));
        Assert.Null(SystemService.ExecutableFrom(command, SystemService.NameFor("S-1-5-21-1-2-3-4")));
        Assert.Null(SystemService.ExecutableFrom(command + " --extra", name));
        Assert.Null(SystemService.ExecutableFrom(@"C:\Backspace\Backspace.exe --system-service " + name, name));
        Assert.Throws<System.Security.SecurityException>(() => SystemService.Command(@"C:\Tools\other.exe", name));
    }

    /// <summary>U434: Windows removes the service's record with the service, so
    /// the task that puts it back carries all of it, and starts nothing else.</summary>
    [Theory]
    [InlineData(@"C:\Users\me\App Data\Backspace\bin")]
    [InlineData(@"D:\")]
    [InlineData("")]
    public void The_task_that_puts_the_service_back_carries_its_whole_record(string engines)
    {
        var id = Guid.NewGuid().ToString("N");
        var service = new SystemService.Registration(SystemService.NameFor(Owner), Owner, @"C:\Users\me\My Dropbox\Backspace\Backspace.exe", engines, id, true);
        using var scheduler = new Microsoft.Win32.TaskScheduler.TaskService();
        using var task = SystemServiceKeeper.Define(scheduler, service, DateTime.Now + SystemServiceKeeper.Lasts);
        var action = Assert.IsType<Microsoft.Win32.TaskScheduler.ExecAction>(Assert.Single(task.Actions));
        Assert.Equal(service.Executable, action.Path);
        Assert.Equal(new[] { SystemServiceKeeper.Argument, Owner, id, engines }, Split(action.Arguments));
        Assert.IsType<Microsoft.Win32.TaskScheduler.BootTrigger>(Assert.Single(task.Triggers));
        Assert.Equal("SYSTEM", task.Principal.UserId);
        // On battery too: a laptop is where it was lost.
        Assert.False(task.Settings.DisallowStartIfOnBatteries);
        Assert.Contains(service.ServiceName, SystemServiceKeeper.TaskName(Owner));
    }

    /// <summary>The owner, 24 December 2026: scheduled tasks "always tend to
    /// remain after you remove software". This one ends by itself, and only a
    /// running service moves the end.</summary>
    [Fact]
    public void Windows_deletes_the_task_by_itself_once_Backspace_is_gone()
    {
        var service = new SystemService.Registration(SystemService.NameFor(Owner), Owner, @"C:\B\Backspace.exe", "", Guid.NewGuid().ToString("N"), true);
        var now = new DateTime(2026, 12, 24, 12, 0, 0, DateTimeKind.Local);
        using var scheduler = new Microsoft.Win32.TaskScheduler.TaskService();
        using var task = SystemServiceKeeper.Define(scheduler, service, now + SystemServiceKeeper.Lasts);
        // What Windows reads: deleted as soon as its end has passed.
        Assert.Contains("<EndBoundary>2027-02-22T12:00:00", task.XmlText);
        Assert.Contains("<DeleteExpiredTaskAfter>PT0S</DeleteExpiredTaskAfter>", task.XmlText);

        Assert.False(SystemServiceKeeper.NeedsRenewal(task, now));
        Assert.False(SystemServiceKeeper.NeedsRenewal(task, now.AddDays(29)));
        Assert.True(SystemServiceKeeper.NeedsRenewal(task, now.AddDays(31)));
        // As 1.26.1 registered it: without an end.
        task.Triggers[0].EndBoundary = DateTime.MaxValue;
        Assert.True(SystemServiceKeeper.NeedsRenewal(task, now));
        task.Triggers[0].EndBoundary = now + SystemServiceKeeper.Lasts;
        task.Settings.DeleteExpiredTaskAfter = TimeSpan.Zero;
        Assert.True(SystemServiceKeeper.NeedsRenewal(task, now));
    }

    [Fact]
    public void A_record_that_can_not_be_kept_is_refused()
    {
        SystemService.Registration With(string engines, string id) => new(SystemService.NameFor(Owner), Owner, @"C:\B\Backspace.exe", engines, id, true);
        Assert.Throws<System.Security.SecurityException>(() => SystemServiceKeeper.Arguments(With(@"C:\Engines", "x --other")));
        Assert.Throws<System.Security.SecurityException>(() => SystemServiceKeeper.Arguments(With("C:\\En\"gines", Guid.NewGuid().ToString("N"))));
        Assert.Equal(2, SystemServiceKeeper.Return(@"C:\B", Owner, "not an id", @"C:\Engines"));
    }

    /// <summary>The arguments as Windows hands them to the program.</summary>
    private static string[] Split(string line)
    {
        var list = CommandLineToArgvW("x.exe " + line, out var count);
        try { return Enumerable.Range(1, count - 1).Select(i => System.Runtime.InteropServices.Marshal.PtrToStringUni(System.Runtime.InteropServices.Marshal.ReadIntPtr(list, i * IntPtr.Size))!).ToArray(); }
        finally { LocalFree(list); }
    }
    [System.Runtime.InteropServices.DllImport("shell32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)] private static extern IntPtr CommandLineToArgvW(string line, out int count);
    [System.Runtime.InteropServices.DllImport("kernel32.dll")] private static extern IntPtr LocalFree(IntPtr memory);

    private static (int Stops, TimeSpan Waited, Exception? Error) Stop(IEnumerable<System.ServiceProcess.ServiceControllerStatus> states, params int[] answers)
    {
        var state = states.GetEnumerator(); var stops = 0; var waited = TimeSpan.Zero;
        System.ServiceProcess.ServiceControllerStatus last = default;
        var error = Record.Exception(() => SystemService.StopAndWait(
            () => { if (state.MoveNext()) last = state.Current; return last; },
            () => stops < answers.Length ? answers[stops++] : answers.Length == 0 && stops++ >= 0 ? 0 : answers[^1],
            TimeSpan.FromSeconds(90), t => waited += t));
        return (stops, waited, error);
    }

    /// <summary>U434: on 19 December 2026 Windows started the service again
    /// 0.6 seconds after an update had stopped it, and the update waited 90
    /// seconds for a stop that had already happened.</summary>
    [Fact]
    public void A_service_started_again_while_it_stops_is_stopped_again()
    {
        const System.ServiceProcess.ServiceControllerStatus running = System.ServiceProcess.ServiceControllerStatus.Running,
            stopping = System.ServiceProcess.ServiceControllerStatus.StopPending, starting = System.ServiceProcess.ServiceControllerStatus.StartPending,
            stopped = System.ServiceProcess.ServiceControllerStatus.Stopped;
        var restarted = Stop([running, stopping, starting, running, stopping, stopped], 0, 0);
        Assert.Null(restarted.Error);
        Assert.Equal(2, restarted.Stops);
        // Never asked while it starts: .NET would drop that stop.
        Assert.Equal((0, true), (Stop([starting]).Stops, Stop([starting]).Error is System.TimeoutException));
        Assert.Equal((1, null), (Stop([starting, starting, running, stopping, stopped], 0).Stops, Stop([starting, starting, running, stopping, stopped], 0).Error));
        // Not ready for orders although it runs: again in a moment.
        Assert.Equal(2, Stop([running, running, stopping, stopped], 1061, 0).Stops);
        Assert.True(restarted.Waited < TimeSpan.FromSeconds(1));
        // An ordinary stop is asked for once.
        Assert.Equal(1, Stop([running, stopping, stopping, stopped], 0).Stops);
        // Already stopped, before or as it is asked.
        Assert.Equal((0, TimeSpan.Zero, null), Stop([stopped]));
        Assert.Null(Stop([running], 1062).Error);
    }

    /// <summary>U434: what the service asks Windows once it has started.</summary>
    [Fact]
    public void A_stop_dropped_while_the_service_started_is_noticed()
    {
        const System.ServiceProcess.ServiceControllerStatus running = System.ServiceProcess.ServiceControllerStatus.Running,
            stopping = System.ServiceProcess.ServiceControllerStatus.StopPending, starting = System.ServiceProcess.ServiceControllerStatus.StartPending;
        static (bool Dropped, int Asked) Look(int answer, bool stopArrives, params System.ServiceProcess.ServiceControllerStatus[] states)
        {
            var next = 0; var asked = 0;
            var dropped = SystemService.StopWasDropped(() => states[Math.Min(next++, states.Length - 1)], () => { asked++; return answer; }, _ => stopArrives);
            return (dropped, asked);
        }
        Assert.Equal((true, 1), Look(1061, false, starting, starting, running));
        Assert.Equal((false, 1), Look(0, false, starting, starting, running));
        // Never asked while it starts; a stop that did arrive ends the wait.
        Assert.Equal((false, 0), Look(1061, true, starting));
        // Already stopping: that stop was not dropped.
        Assert.Equal((false, 0), Look(1061, false, starting, stopping));
    }

    [Fact]
    public void A_service_that_never_stops_ends_the_wait_and_a_refusal_ends_it_at_once()
    {
        var never = Stop(Enumerable.Repeat(System.ServiceProcess.ServiceControllerStatus.StopPending, 10_000));
        Assert.IsType<System.TimeoutException>(never.Error);
        Assert.InRange(never.Waited, TimeSpan.FromSeconds(90), TimeSpan.FromSeconds(91));
        var refused = Stop([System.ServiceProcess.ServiceControllerStatus.Running], 5);
        Assert.Equal(5, Assert.IsType<System.ComponentModel.Win32Exception>(refused.Error).NativeErrorCode);
        Assert.Equal(TimeSpan.Zero, refused.Waited);
    }

    [Fact]
    public void Its_working_files_stay_in_Backspace_config()
        => Assert.Equal(@"C:\Backspace\Backspace.config\service", SystemService.DataDirectoryFor(@"C:\Backspace"));

    [Fact]
    public void Its_binding_uses_Windows_own_account_for_endpoints()
    {
        var binding = new SystemService.Registration(SystemService.NameFor(Owner), Owner, @"C:\Backspace\Backspace.exe",
            @"C:\Users\me\AppData\Local\Backspace\bin", Guid.NewGuid().ToString("N"), true).Binding;
        Assert.True(binding.CanRun);
        Assert.Equal("S-1-5-18", binding.ServiceSid);
        Assert.Equal(@"C:\Backspace", binding.Installation);
        // The owner, and only the owner, may connect to its pipes.
        var descriptor = BackupServicePipe.SecurityDescriptor(binding.ServiceSid, Owner);
        Assert.Contains("O:S-1-5-18", descriptor);
        Assert.Contains(Owner, descriptor);
        Assert.DoesNotContain(";;;WD)", descriptor);
        Assert.DoesNotContain(";;;AU)", descriptor);
    }

    private static InteractiveSessionIdentity Session(long logon = 100) => new(2, logon, "PC\\ME");

    private static string QuitRecord(TempWorkspace ws, uint? boot = 7, long logon = 100)
    {
        var dir = ws.Sub("service");
        File.WriteAllText(SystemServiceLifetime.PathFor(dir),
            JsonSerializer.Serialize(new SystemServiceLifetime.QuitRecord(1, 2, logon, "PC\\ME", boot, DateTime.UtcNow)));
        return dir;
    }

    [Fact]
    public void Without_a_Quit_the_service_runs()
    {
        using var ws = new TempWorkspace();
        Assert.False(SystemServiceLifetime.StaysQuit(ws.Sub("service"), 7, _ => Session(), out _));
    }

    [Fact]
    public void After_Quit_it_stays_stopped_in_the_same_sign_in_including_after_sleep_or_hibernation()
    {
        using var ws = new TempWorkspace();
        var dir = QuitRecord(ws);
        Assert.True(SystemServiceLifetime.StaysQuit(dir, 7, _ => Session(), out var reason));
        Assert.Contains("quit", reason);
        Assert.True(File.Exists(SystemServiceLifetime.PathFor(dir)));
    }

    /// <summary>U121 (4 November 2026): opening 1.1.4 said scheduled tasks
    /// stayed paused because the Quit record was "being used by another
    /// process": the service reading it as it started, or Dropbox syncing it
    /// in the portable folder. Opening Backspace now waits out such a reader.</summary>
    [Fact]
    public async Task Opening_Backspace_removes_the_Quit_record_even_while_something_reads_it()
    {
        using var ws = new TempWorkspace();
        var dir = QuitRecord(ws);
        var path = SystemServiceLifetime.PathFor(dir);
        var held = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read); // like Dropbox: no delete sharing
        // Without waiting, Windows refuses (what the person saw).
        Assert.Throws<IOException>(() => File.Delete(path));
        var release = Task.Run(async () => { await Task.Delay(800); held.Dispose(); });
        SystemServiceLifetime.DeleteRecord(path);
        await release;
        Assert.False(File.Exists(path));
        SystemServiceLifetime.DeleteRecord(path); // already gone: nothing to do
        // A lasting lock is waited out until the operation is stopped (U135).
        var again = QuitRecord(ws);
        using (new FileStream(SystemServiceLifetime.PathFor(again), FileMode.Open, FileAccess.Read, FileShare.Read))
        using (var stop = new System.Threading.CancellationTokenSource(TimeSpan.FromMilliseconds(300)))
            Assert.ThrowsAny<OperationCanceledException>(() => SystemServiceLifetime.DeleteRecord(SystemServiceLifetime.PathFor(again), stop.Token));
    }

    [Fact]
    public void The_service_reading_the_Quit_record_does_not_stop_Backspace_from_removing_it()
    {
        using var ws = new TempWorkspace();
        var dir = QuitRecord(ws);
        // The service reads it this way while it starts.
        using var reading = new FileStream(SystemServiceLifetime.PathFor(dir), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        File.Delete(SystemServiceLifetime.PathFor(dir));
        Assert.False(File.Exists(SystemServiceLifetime.PathFor(dir)));
        // Removed between the check and the read: Backspace was just opened, so the service runs.
        Assert.False(SystemServiceLifetime.StaysQuit(dir, 7, _ => Session(), out _));
    }

    /// <summary>U131 (4 November 2026): after the PC went down during a
    /// backup, the notification said only "The background worker stopped
    /// unexpectedly". A run that Windows started after now says why.</summary>
    [Fact]
    public void A_backup_cut_short_by_a_restart_says_so()
    {
        var started = new DateTime(2026, 11, 4, 13, 6, 32, DateTimeKind.Utc);
        Assert.StartsWith("The computer restarted, shut down or lost power during this backup",
            SystemBackupService.InterruptionReason(started, started.AddHours(6.8)));
        // Windows was already running: the worker itself stopped, and the
        // general wording stays.
        Assert.Null(SystemBackupService.InterruptionReason(started, started.AddDays(-1)));
        // Resumed by itself (U131): recorded as interrupted, for either cause.
        Assert.StartsWith("Interrupted: the computer restarted", SystemBackupService.InterruptionReason(started, started.AddHours(6.8), resumes: true));
        Assert.StartsWith("Interrupted: Backspace's background service stopped", SystemBackupService.InterruptionReason(started, started.AddDays(-1), resumes: true));
    }

    [Fact]
    public void A_restart_ends_the_Quit()
    {
        using var ws = new TempWorkspace();
        var dir = QuitRecord(ws);
        Assert.False(SystemServiceLifetime.StaysQuit(dir, 8, _ => Session(), out _));
        Assert.False(File.Exists(SystemServiceLifetime.PathFor(dir)));
    }

    [Fact]
    public void Shut_down_with_Fast_Startup_ends_the_Quit_because_it_signs_everyone_out()
    {
        using var ws = new TempWorkspace();
        // Same Windows start (Fast Startup resumes it), but the session is gone.
        var dir = QuitRecord(ws);
        Assert.False(SystemServiceLifetime.StaysQuit(dir, 7, _ => null, out _));
        // Signed in again with the same session number: a new sign-in.
        dir = QuitRecord(ws);
        Assert.False(SystemServiceLifetime.StaysQuit(dir, 7, _ => Session(logon: 200), out _));
    }

    [Fact]
    public void An_unreadable_Quit_record_keeps_the_service_stopped()
    {
        using var ws = new TempWorkspace();
        var dir = ws.Sub("service");
        File.WriteAllText(SystemServiceLifetime.PathFor(dir), "{not json");
        Assert.True(SystemServiceLifetime.StaysQuit(dir, 7, _ => Session(), out _));
        Assert.True(SystemServiceLifetime.StaysQuit(QuitRecord(ws), 7, _ => throw new InvalidOperationException("no access"), out _));
    }

    private static AppConfig Config(Action<Backup>? change = null)
    {
        var destination = new Destination { Id = "d1", Name = "Disk", Kind = DestinationKind.LocalFolder, PathOrSubpath = @"D:\Backups" };
        var backup = new Backup
        {
            Id = "b1", Name = "Documents", Enabled = true, SourcePaths = [@"C:\Users\me\Documents"],
            Targets = [new BackupTarget { DestinationId = "d1" }], Schedule = new BackupSchedule(),
        };
        change?.Invoke(backup);
        return new AppConfig { Backups = [backup], Destinations = [destination] };
    }

    [Fact]
    public void The_service_runs_the_backups_as_saved()
    {
        var run = SystemServiceRuns.Authorize(Config(), "b1", "backup", ownerCommand: false);
        Assert.Equal("b1", run.Backup.Id);
        Assert.Equal(RunKind.Backup, run.Kind);
        // The owner may check or clean up on demand; the schedule only when planned.
        Assert.Equal(RunKind.Check, SystemServiceRuns.Authorize(Config(), "b1", "check", ownerCommand: true).Kind);
        Assert.Throws<System.Security.SecurityException>(() => SystemServiceRuns.Authorize(Config(), "b1", "check", ownerCommand: false));
        Assert.Throws<System.Security.SecurityException>(() => SystemServiceRuns.Authorize(Config(), "b1", "restore", ownerCommand: true));
    }

    [Fact]
    public void Run_now_of_a_manual_only_backup_goes_through_the_service_but_it_never_runs_on_its_own()
    {
        // U171: automatic backups off. The owner's Run now / Save and run /
        // named command goes to the service, so it gets a Windows snapshot.
        var manual = Config(b => b.Enabled = false);
        Assert.True(SystemServiceRuns.CanRun(manual.Backups[0], manual));
        Assert.True(ServiceCommandLineRun.RunsInService(manual, "b1"));
        Assert.Equal(RunKind.Backup, SystemServiceRuns.Authorize(manual, "b1", "backup", ownerCommand: true).Kind);
        Assert.Equal(RunKind.Check, SystemServiceRuns.Authorize(manual, "b1", "check", ownerCommand: true).Kind);
        Assert.Equal(RunKind.Prune, SystemServiceRuns.Authorize(manual, "b1", "prune", ownerCommand: true).Kind);

        // The service's schedule never plans it, and an automatic start is refused,
        // even with a check or clean-up schedule saved.
        manual.Backups[0].Checks = [new BackupCheck { Kind = CheckKind.Structure, Schedule = new BackupSchedule() }];
        manual.Backups[0].PruneSchedule = new BackupSchedule();
        Assert.False(SystemServiceRuns.RunsOnItsOwn(manual.Backups[0], manual));
        Assert.Empty(SchedulePlan.From(manual).Where(p => SystemServiceRuns.RunsOnItsOwn(p.Backup, manual)));
        foreach (var operation in new[] { "backup", "check", "prune" })
            Assert.Throws<System.Security.SecurityException>(() => SystemServiceRuns.Authorize(manual, "b1", operation, ownerCommand: false));

        // The same backup with automatic backups on is planned and started by the schedule.
        var automatic = Config(b => { b.Checks = [new BackupCheck { Kind = CheckKind.Structure, Schedule = new BackupSchedule() }]; b.PruneSchedule = new BackupSchedule(); });
        Assert.True(SystemServiceRuns.RunsOnItsOwn(automatic.Backups[0], automatic));
        Assert.Equal(3, SchedulePlan.From(automatic).Count(p => SystemServiceRuns.RunsOnItsOwn(p.Backup, automatic)));
        Assert.Equal(RunKind.Backup, SystemServiceRuns.Authorize(automatic, "b1", "backup", ownerCommand: false).Kind);
    }

    /// <summary>U434 (owner, 20 December 2026, on another computer): "it asked
    /// me to grant admin permission again". There is one service per Windows
    /// account, and Backspace looked only for the one of the account it was
    /// opened from.</summary>
    [Fact]
    public async Task A_service_set_up_from_another_Windows_account_is_not_asked_for_again()
    {
        const string other = "S-1-5-21-1111111111-2222222222-3333333333-1001";
        var subkey = @"Software\Backspace-tests-" + Guid.NewGuid().ToString("N");
        using var workspace = new TempWorkspace("other-account");
        var copy = workspace.Sub("Backspace");
        var setup = new WindowsBackgroundBackupSetup(copy, Path.Combine(copy, "Backspace.config"), _ => Assert.Fail("Windows was asked for approval"));
        using var services = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(subkey);
        void Register(string installation, int activated)
        {
            var name = SystemService.NameFor(other);
            using var service = services.CreateSubKey(name);
            service.SetValue("ObjectName", "LocalSystem");
            service.SetValue("ImagePath", SystemService.Command(Path.Combine(installation, "Backspace.exe"), name));
            using var parameters = service.CreateSubKey("Parameters");
            parameters.SetValue("Version", SystemService.Version);
            parameters.SetValue("OwnerSid", other);
            parameters.SetValue("Activated", activated);
        }
        SystemService.ServicesForTest = () => Microsoft.Win32.Registry.CurrentUser.OpenSubKey(subkey);
        try
        {
            Assert.Equal(BackgroundBackupState.Off, (await setup.InspectAsync()).State);

            Register(copy, 1);
            var state = await setup.InspectAsync();
            Assert.Equal(BackgroundBackupState.Ready, state.State);
            Assert.StartsWith("Set up from the Windows account " + other + ":", state.Detail);
            Assert.False(state.CanRemove);
            // Its window leaves the schedules to that service.
            Assert.True(ServiceScheduleRegistration.OwnsSchedules(copy));
            Assert.Equal("The background service runs this backup on schedule.", ServiceScheduleRegistration.Inspect(copy, "", "b1").Detail);
            var card = new Backspace.ViewModels.BackgroundBackupViewModel(setup);
            await card.RefreshAsync();
            Assert.False(card.HasAction);
            Assert.Equal("ok", card.StatusClass);

            // Unfinished there, or another copy of Backspace: this one is asked as before.
            Register(copy, 0);
            Assert.Equal(BackgroundBackupState.Off, (await setup.InspectAsync()).State);
            Register(workspace.Sub("Another copy"), 1);
            Assert.Equal(BackgroundBackupState.Off, (await setup.InspectAsync()).State);
            Assert.False(ServiceScheduleRegistration.OwnsSchedules(copy));
        }
        finally
        {
            SystemService.ServicesForTest = null;
            Microsoft.Win32.Registry.CurrentUser.DeleteSubKeyTree(subkey);
        }
    }

    /// <summary>U434: opened through a junction, Backspace took its own
    /// service for another copy's.</summary>
    [Fact]
    public void The_same_folder_under_another_name_is_the_same_copy()
    {
        using var workspace = new TempWorkspace("same-copy");
        var copy = workspace.Sub("Backspace");
        var another = workspace.Sub("Another");
        var junction = Path.Combine(workspace.Root, "Shortcut");
        using (var mklink = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("cmd.exe") { ArgumentList = { "/c", "mklink", "/J", junction, copy }, CreateNoWindow = true, UseShellExecute = false })!)
        {
            mklink.WaitForExit();
            Assert.Equal(0, mklink.ExitCode);
        }
        try
        {
            Assert.True(SystemService.SamePath(copy, junction));
            Assert.True(SystemService.SamePath(junction + "\\", copy.ToUpperInvariant()));
            Assert.False(SystemService.SamePath(another, junction));
            Assert.False(SystemService.SamePath(copy, Path.Combine(workspace.Root, "gone")));
            Assert.False(SystemService.SamePath(Path.Combine(workspace.Root, "gone"), Path.Combine(workspace.Root, "gone too")));
        }
        finally { Directory.Delete(junction); } // the link only
    }

    /// <summary>U171: with the service set up, every backup goes through it.
    /// Nothing is left for the window: a network share without its sign-in is
    /// handed to the service, whose run fails saying what to enter
    /// (ServiceNetworkSharesTests), and a backup the service can't run at all
    /// is refused with the reason instead of running without a snapshot.</summary>
    [Fact]
    public void With_the_service_set_up_nothing_is_left_for_the_window()
    {
        // A network share without a saved user name and password: the service runs it.
        var share = Config();
        share.Destinations[0] = new Destination { Id = "d1", Name = "NAS", Kind = DestinationKind.NetworkShare, PathOrSubpath = @"\\nas\backups" };
        Assert.True(SystemServiceRuns.CanRun(share.Backups[0], share));
        Assert.True(ServiceCommandLineRun.RunsInService(share, "b1"));
        Assert.True(SystemServiceRuns.RunsOnItsOwn(share.Backups[0], share));
        Assert.Equal(RunKind.Backup, SystemServiceRuns.Authorize(share, "b1", "backup", ownerCommand: false).Kind);
        // A drive-letter share too: the run explains it can't see the letter.
        share.Destinations[0].PathOrSubpath = @"Z:\backups";
        Assert.True(ServiceCommandLineRun.RunsInService(share, "b1"));

        // What the service can't run is refused with the reason, never handed back.
        Assert.Null(ServiceCommandLineRun.Refusal(Config(), "b1"));
        Assert.Equal("This backup isn't saved yet. Save it, then run it.", ServiceCommandLineRun.Refusal(Config(), "unsaved"));
        var noSources = Config(b => b.SourcePaths = []);
        Assert.False(SystemServiceRuns.CanRun(noSources.Backups[0], noSources));
        Assert.Equal("This backup has no folders to back up. Edit it and choose them.", ServiceCommandLineRun.Refusal(noSources, "b1"));
        var refused = Assert.Throws<NotSupportedException>(() => SystemServiceRuns.Authorize(noSources, "b1", "backup", ownerCommand: true));
        Assert.Equal("This backup has no folders to back up. Edit it and choose them.", refused.Message);
        var lostDestination = Config(b => b.Targets = [new BackupTarget { DestinationId = "gone" }]);
        Assert.Contains("no destination", ServiceCommandLineRun.Refusal(lostDestination, "b1"));
        Assert.Throws<InvalidDataException>(() => SystemServiceRuns.Authorize(Config(), "missing", "backup", ownerCommand: true));
    }

    /// <summary>U171: settings carry no engine arguments. The old free-text
    /// field (never passed to restic since 1.0) is gone: a saved value in
    /// config.json is ignored on load and dropped on the next save, and it no
    /// longer keeps a backup out of the service. The service reads settings
    /// strictly (unknown fields refused), and the owner's saved settings hold
    /// "extraBackupArgs": "" for every backup, so this load must keep working.</summary>
    [Fact]
    public void Settings_carry_no_engine_arguments()
    {
        Assert.Null(typeof(Backup).GetProperty("ExtraBackupArgs"));
        var json = System.Text.Json.JsonSerializer.Serialize(Config(b => b.Enabled = false), ServiceRunAuthorization.Json);
        var withArguments = json.Replace("\"enabled\":false", "\"enabled\":false,\"extraBackupArgs\":\"--password-command cmd.exe\"", StringComparison.OrdinalIgnoreCase);
        Assert.NotEqual(json, withArguments);
        var loaded = System.Text.Json.JsonSerializer.Deserialize<AppConfig>(withArguments, ServiceRunAuthorization.Json)!;
        Assert.True(ServiceCommandLineRun.RunsInService(loaded, "b1"));
        Assert.DoesNotContain("password-command", System.Text.Json.JsonSerializer.Serialize(loaded, ServiceRunAuthorization.Json));
        Assert.DoesNotContain("password-command", string.Join(" ", ResticEngine.BuildBackupFlags(loaded.Backups[0])));
    }
}
