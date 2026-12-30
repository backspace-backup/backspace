using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Backspace.Models;
using Backspace.Services;
using Backspace.Tests.TestHelpers;
using Xunit;

namespace Backspace.Tests.Services;

/// <summary>U330 (owner, 5 December 2026): "if someone hibernates his laptop,
/// it should not cause a running backup to fail. Make sure it just resumes
/// normally upon restart." The computer's sleep is simulated with the two
/// clocks SleepWake compares; the engine fails the way restic does when its
/// connection broke during the sleep.</summary>
[Collection(nameof(SleepWakeTests))]
public sealed class SleepWakeTests : IDisposable
{
    private static TimeSpan _asleep;
    private readonly Func<TimeSpan> _withSleep = SleepWake.WithSleep;
    private readonly Func<DateTime, DateTime, TimeSpan> _standby = SleepWake.Standby;
    private static TimeSpan _standbyTime;
    private readonly Func<bool> _network = BackupOrchestrator.WakeNetworkAvailable;
    private readonly TimeSpan _settle = BackupOrchestrator.WakeSettle;
    private readonly Func<Destination, bool?>? _needsNetwork = Backup.NeedsNetworkOverride;

    public SleepWakeTests()
    {
        _asleep = TimeSpan.Zero;
        SleepWake.WithSleep = () => SleepWake.Awake() + _asleep;
        _standbyTime = TimeSpan.Zero;
        SleepWake.Standby = (_, _) => _standbyTime;
        BackupOrchestrator.WakeSettle = TimeSpan.FromMilliseconds(20);
    }

    public void Dispose()
    {
        SleepWake.WithSleep = _withSleep;
        SleepWake.Standby = _standby;
        BackupOrchestrator.WakeNetworkAvailable = _network;
        BackupOrchestrator.WakeSettle = _settle;
        Backup.NeedsNetworkOverride = _needsNetwork;
    }

    /// <summary>U463: a backup whose counts didn't move for an hour was
    /// stopped as stuck also when the computer had slept through that hour, and
    /// read its source again from the start.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_sleep_is_no_time_without_progress(bool asleep)
    {
        await using var rig = new ResticRig("stall");
        await rig.BackUpAsync(TestContext.Current.CancellationToken);
        File.WriteAllBytes(Path.Combine(rig.Source, "large.bin"), System.Security.Cryptography.RandomNumberGenerator.GetBytes(60_000_000));
        var limit = ResticEngine.ProgressStallLimit;
        using var end = new CancellationTokenSource();
        try
        {
            rig.Backup.BandwidthLimitKBps = 8; // stands for a connection that doesn't answer
            ResticEngine.ProgressStallLimit = TimeSpan.FromSeconds(4);
            // Each look at the clocks finds another ten seconds asleep.
            if (asleep) { var looks = 0; SleepWake.WithSleep = () => SleepWake.Awake() + TimeSpan.FromSeconds(10 * Interlocked.Increment(ref looks)); end.CancelAfter(TimeSpan.FromSeconds(30)); }
            var run = rig.Engine.BackupPruneCheckAsync(rig.Backup, rig.Source, rig.Destination, "default", end.Token, rig.Log.Enqueue);
            if (asleep) Assert.NotEqual(BackupRunStatus.Success, (await run).Status); // by the test, half a minute later
            else await Assert.ThrowsAsync<EngineStalledException>(() => run);
            Assert.Equal(!asleep, rig.Log.Any(line => line.Contains("made no progress")));
            Assert.Equal(2, rig.Ran("backup").Length);
        }
        finally { ResticEngine.ProgressStallLimit = limit; }
    }

    [Theory]
    // Unreachable once awake: before, the source was skipped at once.
    [InlineData("dial tcp: connection refused")]
    // Any other failure: before, it used up its tries.
    [InlineData("Fatal: unable to save snapshot: connection reset by peer")]
    public async Task A_backup_the_computer_slept_through_goes_on_once_the_network_is_back(string failure)
    {
        using var workspace = new TempWorkspace();
        var (config, logs, backup) = Setup(workspace);
        var looks = 0;
        Backup.NeedsNetworkOverride = _ => true; // stands for a server or a cloud
        BackupOrchestrator.WakeNetworkAvailable = () => ++looks > 2; // Wi-Fi back on the third look
        var engine = DispatchProxy.Create<IBackupEngine, SleepingEngine>();
        var sleeping = (SleepingEngine)(object)engine;
        sleeping.Failure = failure;
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var run = await Orchestrator(config, logs, engine).RunBackupAsync(backup, deadline.Token);

        Assert.Equal(BackupRunStatus.Success, run.Status);
        Assert.Equal(2, sleeping.Calls); // the cut attempt, then the one that finished
        Assert.Equal(1, Assert.Single(run.Cells).AttemptsMade); // the sleep used no try
        Assert.True(looks >= 3); // it waited for the network
        Assert.Equal(BackupRunStatus.Success, config.Current.Backups.Single().LastRunStatus);
    }

    /// <summary>U463: a laptop away from any network, backing up to its USB
    /// drive, waited 15 minutes after each wake for a network it doesn't use.</summary>
    [Fact]
    public async Task A_drive_on_this_computer_does_not_wait_for_a_network_after_a_wake()
    {
        using var workspace = new TempWorkspace();
        var (config, logs, backup) = Setup(workspace);
        BackupOrchestrator.WakeNetworkAvailable = () => false;
        var engine = DispatchProxy.Create<IBackupEngine, SleepingEngine>();
        var sleeping = (SleepingEngine)(object)engine;
        sleeping.Failure = "Fatal: unable to save snapshot: The device is not ready.";
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var run = await Orchestrator(config, logs, engine).RunBackupAsync(backup, deadline.Token);
        Assert.Equal((BackupRunStatus.Success, 2), (run.Status, sleeping.Calls));
    }

    [Fact]
    public async Task Without_sleep_the_same_failure_is_handled_as_before()
    {
        using var workspace = new TempWorkspace();
        var (config, logs, backup) = Setup(workspace);
        var engine = DispatchProxy.Create<IBackupEngine, SleepingEngine>();
        var sleeping = (SleepingEngine)(object)engine;
        sleeping.Failure = "dial tcp: connection refused";
        sleeping.Sleeps = false;
        var run = await Orchestrator(config, logs, engine).RunBackupAsync(backup, default);
        Assert.Equal(BackupRunStatus.Skipped, run.Status);
        Assert.Equal(1, sleeping.Calls);
    }

    /// <summary>U387: Windows' Modern Standby stops neither clock; its time
    /// comes from the System log. 30 minutes of standby with the clocks
    /// agreeing is 30 minutes asleep; before, it was none.</summary>
    [Fact]
    public void Modern_standby_counts_as_sleep_though_the_clocks_agree()
    {
        var mark = SleepWake.Now() with { AtUtc = DateTime.UtcNow.AddMinutes(-40) };
        Assert.Equal(TimeSpan.Zero, SleepWake.SleptSince(mark));
        _standbyTime = TimeSpan.FromMinutes(30);
        Assert.Equal(TimeSpan.FromMinutes(30), SleepWake.SleptSince(mark));
        // Both: the longer counts, not their sum (neither counts the other's time).
        _asleep = TimeSpan.FromMinutes(45);
        // Within the two real clocks' noise: Linux and macOS read them a few
        // hundred nanoseconds apart (GitHub, 14 December 2026: 45 min + 500 ns).
        Assert.InRange(SleepWake.SleptSince(mark), TimeSpan.FromMinutes(45) - TimeSpan.FromSeconds(1), TimeSpan.FromMinutes(45) + TimeSpan.FromSeconds(1));
    }

    /// <summary>U398 (owner, 14 December 2026: no unnecessary overhead): an
    /// attempt shorter than two minutes never reads the log; a longer one does.</summary>
    [Fact]
    public void The_log_is_read_only_after_an_attempt_long_enough_to_matter()
    {
        var asked = 0;
        SleepWake.Standby = (_, _) => { asked++; return TimeSpan.FromMinutes(1); };
        Assert.Equal(TimeSpan.Zero, SleepWake.SleptSince(SleepWake.Now()));
        Assert.Equal(0, asked);
        Assert.Equal(TimeSpan.FromMinutes(1), SleepWake.SleptSince(SleepWake.Now() with { AtUtc = DateTime.UtcNow.AddMinutes(-3) }));
        Assert.Equal(1, asked);
    }

    /// <summary>The periods are read from Kernel-Power's events 506 and 507,
    /// in XML whatever Windows' language, and cut to the attempt.</summary>
    [Fact]
    public void Standby_periods_are_read_from_the_system_log_and_cut_to_the_attempt()
    {
        static string Event(int id, string at) =>
            $"<Event xmlns='http://schemas.microsoft.com/win/2004/08/events/event'><System><Provider Name='Microsoft-Windows-Kernel-Power'/>" +
            $"<EventID>{id}</EventID><TimeCreated SystemTime='{at}'/></System></Event>";
        var xml = Event(506, "2026-12-11T09:00:00.000Z") + Event(507, "2026-12-11T10:10:00.000Z") // starts before the attempt
            + Event(506, "2026-12-11T11:00:00.0000000Z") + Event(507, "2026-12-11T11:28:00.0000000Z")
            + Event(507, "2026-12-11T11:40:00.000Z") // an exit without its entry
            + Event(506, "2026-12-11T12:00:00.000Z"); // still entering at the end: not counted
        var events = WindowsModernStandby.Parse(xml);
        Assert.Equal(6, events.Count);
        var from = new DateTime(2026, 12, 11, 10, 0, 0, DateTimeKind.Utc);
        var to = new DateTime(2026, 12, 11, 13, 0, 0, DateTimeKind.Utc);
        Assert.Equal(TimeSpan.FromMinutes(10 + 28), WindowsModernStandby.Total(events, from, to));
        Assert.Empty(WindowsModernStandby.Parse("not xml <"));
    }

    /// <summary>On Windows, the real System log is read without error (on a
    /// computer without Modern Standby it gives zero).</summary>
    [Fact]
    public void The_system_log_can_be_read_here()
    {
        if (!OperatingSystem.IsWindows()) return;
        var since = DateTime.UtcNow - TimeSpan.FromMilliseconds(Environment.TickCount64);
        var standby = WindowsModernStandby.Between(since, DateTime.UtcNow);
        Assert.True(standby >= TimeSpan.Zero && standby <= DateTime.UtcNow - since);
    }

    [Fact]
    public void A_few_seconds_between_the_clocks_is_not_sleep()
    {
        var mark = SleepWake.Now();
        _asleep = TimeSpan.FromSeconds(3);
        Assert.Equal(TimeSpan.Zero, SleepWake.SleptSince(mark));
        _asleep = TimeSpan.FromMinutes(40);
        Assert.True(SleepWake.SleptSince(mark) > TimeSpan.FromMinutes(39));
    }

    /// <summary>U330 (owner, 6 December 2026): "make sure it works equally well on
    /// linux and macos". Each system's two clocks are read (the cross-platform
    /// workflow runs this on Windows, macOS and Linux), not one clock twice,
    /// which would see no sleep.</summary>
    [Fact]
    public void This_system_s_two_clocks_are_read()
    {
        Assert.True(SleepWake.NativeClocks, "This system's clock pair could not be read: a sleep would go unseen.");
        var (with, awake) = (SleepWake.DefaultWithSleep(), SleepWake.DefaultAwake());
        Assert.True(with > TimeSpan.Zero && awake > TimeSpan.Zero);
        Assert.True(awake <= with + TimeSpan.FromSeconds(1), $"Awake {awake} is longer than with sleep {with}.");
        Thread.Sleep(300);
        var advanced = SleepWake.DefaultAwake() - awake;
        Assert.InRange(advanced, TimeSpan.FromMilliseconds(250), TimeSpan.FromSeconds(10));
        if (OperatingSystem.IsLinux())
        {
            // /proc/uptime counts time asleep, like CLOCK_BOOTTIME.
            var uptime = double.Parse(File.ReadAllText("/proc/uptime").Split(' ')[0], System.Globalization.CultureInfo.InvariantCulture);
            Assert.InRange((SleepWake.DefaultWithSleep() - TimeSpan.FromSeconds(uptime)).Duration(), TimeSpan.Zero, TimeSpan.FromSeconds(2));
        }
    }

    /// <summary>U387 (owner, 12 December 2026, a 7-hour backup to Google
    /// Drive): restic stopped itself when it could not renew its lock on the
    /// storage, and the backup ended as skipped, "by Windows or another
    /// program", never tried again. It is now tried again after a wait.</summary>
    [Fact]
    public async Task A_backup_whose_restic_lost_its_lock_on_the_storage_is_tried_again()
    {
        using var workspace = new TempWorkspace();
        var (config, logs, backup) = Setup(workspace);
        var wait = BackupOrchestrator.LockLostWait;
        BackupOrchestrator.LockLostWait = TimeSpan.FromMilliseconds(300);
        BackupOrchestrator.WakeNetworkAvailable = () => true;
        try
        {
            var engine = DispatchProxy.Create<IBackupEngine, SleepingEngine>();
            var cut = (SleepingEngine)(object)engine;
            cut.Failure = ResticEngine.LockLostText + " Fatal: unable to save snapshot: context canceled (restic exit code 13)";
            cut.Sleeps = false; cut.LockLost = true; cut.ExitCode = ResticRunner.LockLostExitCode;
            var watch = System.Diagnostics.Stopwatch.StartNew();
            var run = await Orchestrator(config, logs, engine).RunBackupAsync(backup, default);
            Assert.Equal(BackupRunStatus.Success, run.Status);
            Assert.Equal(2, cut.Calls);
            Assert.Equal(1, Assert.Single(run.Cells).AttemptsMade); // the lost lock used no try
            Assert.True(watch.Elapsed >= TimeSpan.FromMilliseconds(300), "It tried again at once, before the connection had time to come back.");

            // Lost every time: four runs of restic, then failed (not skipped) with the reason.
            var always = DispatchProxy.Create<IBackupEngine, SleepingEngine>();
            var lost = (SleepingEngine)(object)always;
            lost.Failure = cut.Failure; lost.Sleeps = false; lost.FailEvery = true; lost.LockLost = true; lost.ExitCode = ResticRunner.LockLostExitCode;
            var failed = await Orchestrator(config, logs, always).RunBackupAsync(backup, default);
            Assert.Equal(BackupRunStatus.Failed, failed.Status);
            Assert.Equal(4, lost.Calls);
            Assert.Equal(ResticEngine.LockLostText, Assert.Single(failed.Cells).Summary);
        }
        finally { BackupOrchestrator.LockLostWait = wait; }
    }

    /// <summary>U387 (owner, 13 December 2026: "Computer might have been put
    /// to sleep in the middle. But you'd see this in the log"): a backup the
    /// computer slept through says so in its log even when it finishes, so a
    /// slow backup is told apart from one that waited for the computer.</summary>
    [Fact]
    public async Task A_backup_the_computer_slept_through_says_so_in_its_log()
    {
        using var workspace = new TempWorkspace();
        var (config, logs, backup) = Setup(workspace);
        var engine = DispatchProxy.Create<IBackupEngine, SleepingEngine>();
        var sleeping = (SleepingEngine)(object)engine;
        sleeping.SucceedsAfterSleep = true;
        var lines = new System.Collections.Concurrent.ConcurrentQueue<string>();
        engine.LineWritten += lines.Enqueue;
        var run = await Orchestrator(config, logs, engine).RunBackupAsync(backup, default);
        Assert.Equal(BackupRunStatus.Success, run.Status);
        Assert.Contains("[orchestrator] the computer slept for 2h during this attempt", lines);
        // Awake throughout: nothing said.
        lines.Clear();
        var awake = DispatchProxy.Create<IBackupEngine, SleepingEngine>();
        awake.LineWritten += lines.Enqueue;
        Assert.Equal(BackupRunStatus.Success, (await Orchestrator(config, logs, awake).RunBackupAsync(backup, default)).Status);
        Assert.DoesNotContain(lines, l => l.Contains("slept", StringComparison.Ordinal));
    }

    public class SleepingEngine : DispatchProxy
    {
        public bool SucceedsAfterSleep { get; set; }
        private readonly InMemoryBackupEngine _other = new();
        public string Failure { get; set; } = "";
        public bool Sleeps { get; set; } = true;
        public bool FailEvery { get; set; }
        public bool LockLost { get; set; }
        public int? ExitCode { get; set; }
        public int Calls { get; private set; }
        protected override object? Invoke(MethodInfo? method, object?[]? args)
        {
            if (method!.Name != nameof(IBackupEngine.BackupPruneCheckAsync)) return method.Invoke(_other, args);
            if (SucceedsAfterSleep && ++Calls == 1) _asleep += TimeSpan.FromHours(2) + TimeSpan.FromSeconds(20); // told in whole minutes
            if (SucceedsAfterSleep || Failure.Length == 0) return Task.FromResult(new RunRecord { Status = BackupRunStatus.Success, Summary = "done" });
            if (++Calls == 1 || FailEvery)
            {
                if (Sleeps) _asleep += TimeSpan.FromHours(2); // hibernated during the upload
                var cut = new RunRecord { Status = BackupRunStatus.Failed, Summary = Failure, EngineExitCode = ExitCode, EngineLockLost = LockLost };
                cut.Errors.Add(Failure);
                return Task.FromResult(cut);
            }
            return Task.FromResult(new RunRecord { Status = BackupRunStatus.Success, Summary = "done" });
        }
    }

    private static (ConfigStore Config, LogStore Logs, Backup Backup) Setup(TempWorkspace workspace)
    {
        var config = new ConfigStore(); config.Load();
        var destination = new Destination { Name = "Disposable repository", Kind = DestinationKind.LocalFolder,
            PathOrSubpath = workspace.Sub("repository"), Encrypted = false };
        var backup = new Backup { Name = "Laptop", AbortOnMeteredNetwork = false, UseVss = false,
            VssDisabledAcknowledged = true, CheckSchedule = new(), PruneSchedule = new(),
            SourcePaths = { workspace.Sub("source") }, Targets = { new() { DestinationId = destination.Id, StorageName = "default" } } };
        File.WriteAllText(Path.Combine(backup.SourcePaths.Single(), "notes.txt"), "Backed up across a hibernation.");
        config.Update(c => { c.Backups.Add(backup); c.Destinations.Add(destination);
            c.Notifications.OnSuccess = new(); c.Notifications.OnSkipped = new(); c.Notifications.OnFailure = new(); });
        return (config, new LogStore(), backup);
    }

    private static BackupOrchestrator Orchestrator(ConfigStore config, LogStore logs, IBackupEngine engine)
    {
        var secrets = new SecretsStore();
        return new(config, secrets, engine, logs, new HealthcheckService(config, secrets), new MailService(config, secrets),
            new NotificationService(config), new BackupProgressService());
    }

    /// <summary>U418 (owner, 18 December 2026): local_c entered Modern Standby
    /// three minutes into its backup; Backspace's listing of C: ran out of time
    /// and was never started again, so the run showed no total, no changes and
    /// no time left for 1h 53m. A listing the computer slept or stood by through
    /// is started again; one that is simply too slow is not.</summary>
    [Theory]
    [InlineData("sleep")]
    [InlineData("standby")]
    public void A_listing_the_computer_slept_through_is_started_again(string how)
    {
        using var ws = new TempWorkspace("change-plan-sleep");
        var source = ws.Sub("src");
        File.WriteAllText(Path.Combine(source, "a.txt"), "hello");
        var store = new ChangePlanStore(ws.Sub("lists"));
        var rules = new SourceSizeRules(null, false);
        var first = ChangePlanner.Start(store, "plan", source, rules, previousSnapshotId: null, CancellationToken.None);
        first.SaveAsync("snap-1", (1_000, 1_000_000)).Wait();
        File.WriteAllText(Path.Combine(source, "b.txt"), "new file");

        var listings = 0;
        var planner = ChangePlanner.Start(store, "plan", source, rules, "snap-1", CancellationToken.None, listing =>
        {
            listings = listing;
            if (listing > 6) return TimeSpan.FromMinutes(3);
            // The first six listings run out of time while the computer
            // sleeps: each is started again, with no limit on how often.
            if (how == "sleep") _asleep += TimeSpan.FromMinutes(40);
            else _standbyTime = TimeSpan.FromMinutes(40);
            return TimeSpan.FromSeconds(-1);
        });

        Assert.True(SpinWait.SpinUntil(() => planner.Plan is not null, 10_000));
        Assert.Equal(7, listings);
        Assert.Equal((2L, 13L), planner.Listed);
        Assert.Equal(1, planner.Plan!.ChangedFiles);
    }

    [Fact]
    public void A_listing_that_is_only_too_slow_is_not_started_again()
    {
        using var ws = new TempWorkspace("change-plan-slow");
        var source = ws.Sub("src");
        File.WriteAllText(Path.Combine(source, "a.txt"), "hello");
        var listings = 0;
        var planner = ChangePlanner.Start(new ChangePlanStore(ws.Sub("lists")), "plan", source, new SourceSizeRules(null, false), "snap-1",
            CancellationToken.None, listing => { listings = listing; return TimeSpan.FromSeconds(-1); });
        Assert.True(SpinWait.SpinUntil(() => listings == 1, 10_000));
        Thread.Sleep(500);
        Assert.Equal(1, listings);
        Assert.Null(planner.Listed);
        Assert.Null(planner.Plan);
    }
}

[CollectionDefinition(nameof(SleepWakeTests), DisableParallelization = true)]
public sealed class SleepWakeTestsCollection;
