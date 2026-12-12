using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Backspace.Models;
using Backspace.Services;
using Backspace.Tests.TestHelpers;
using Xunit;

namespace Backspace.Tests.Services;

/// <summary>
/// U156 (7 November 2026): "Backups at once per destination" (default 1) and
/// "in total" (default 2). A backup waiting its turn says why ("Queued:
/// waiting for local_c (same destination)", "Queued: 2 backups already
/// running"); cleanup and checks wait for the destination alone.
/// </summary>
public sealed class BackupLimitsTests(ITestOutputHelper output)
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(20);

    private static string Gate() => BackupOrchestrator.MutexNameForDestination(Guid.NewGuid().ToString("N"), "default");

    private static Task<RepositoryAccess> Take(RepositoryAccess.Kind kind, string gate, string who, BackupLimits limits,
        ConcurrentQueue<string>? reasons = null, CancellationToken ct = default, bool prepared = true)
        => Prepared(RepositoryAccess.AcquireAsync(kind, gate, who, "Google Drive", limits, r => reasons?.Enqueue(who + ": " + r), ct), prepared);

    // Like the engine once the repository exists: the next backup may prepare.
    private static async Task<RepositoryAccess> Prepared(Task<RepositoryAccess> taking, bool prepared)
    {
        var access = await taking;
        if (prepared) using (access.Enter()) RepositoryAccess.SetupDone();
        return access;
    }

    [Fact]
    public async Task One_backup_at_a_time_prepares_a_repository()
    {
        var gate = Gate(); var limits = new BackupLimits { PerDestination = 2, Total = 8 }; var reasons = new ConcurrentQueue<string>();
        using var a = await Take(RepositoryAccess.Kind.Backup, gate, "A", limits, reasons, prepared: false).WaitAsync(Patience);
        var b = Take(RepositoryAccess.Kind.Backup, gate, "B", limits, reasons);
        await Settle();
        Assert.False(b.IsCompleted);
        Assert.Contains("B: waiting for A (same destination)", reasons);
        using (a.Enter()) RepositoryAccess.SetupDone();
        using var both = await b.WaitAsync(Patience); // A still backs up: they share it
    }

    private static async Task Settle() => await Task.Delay(RepositoryAccess.PollInterval * 3);

    [Fact]
    public void The_defaults_are_one_per_destination_and_two_in_total()
    {
        var limits = new AppConfig().Limits;
        Assert.Equal(1, limits.PerDestination);
        Assert.Equal(2, limits.Total);
        Assert.Equal(1, new BackupLimits { PerDestination = 0 }.PerDestinationClamped);
        Assert.Equal(BackupLimits.Maximum, new BackupLimits { Total = 99 }.TotalClamped);
    }

    [Fact]
    public void The_reasons_read_as_the_owner_asked()
    {
        Assert.Equal("waiting for local_c (same destination)", RepositoryAccess.DestinationReason(["local_c"], "Google Drive", cleanup: false));
        Assert.Equal("waiting for local_c and local_e (same destination)", RepositoryAccess.DestinationReason(["local_c", "local_e"], "Google Drive", cleanup: false));
        Assert.Equal("waiting for another backup to «Google Drive»", RepositoryAccess.DestinationReason([], "Google Drive", cleanup: false));
        Assert.Equal("waiting for local_d (same destination) before cleanup and checks", RepositoryAccess.DestinationReason(["local_d"], "Google Drive", cleanup: true));
        Assert.Equal("2 backups already running", RepositoryAccess.TotalReason(2));
        Assert.Equal("1 backup already running", RepositoryAccess.TotalReason(1));
    }

    [Fact]
    public async Task With_one_per_destination_the_second_backup_waits_naming_the_first_then_runs()
    {
        var gate = Gate(); var limits = new BackupLimits { PerDestination = 1, Total = 8 }; var reasons = new ConcurrentQueue<string>();
        var first = await Take(RepositoryAccess.Kind.Backup, gate, "local_c", limits, reasons);
        var second = Take(RepositoryAccess.Kind.Backup, gate, "local_d", limits, reasons);
        await Settle();
        Assert.False(second.IsCompleted);
        Assert.Contains("local_d: waiting for local_c (same destination)", reasons);
        first.Dispose();
        using var running = await second.WaitAsync(Patience);
        Assert.Equal("local_d: ", reasons.Last()); // "" clears "Queued" once it runs
        Assert.DoesNotContain(reasons, r => r.StartsWith("local_c", StringComparison.Ordinal)); // the first never queued
    }

    [Fact]
    public async Task With_two_per_destination_two_backups_share_it_and_a_third_waits()
    {
        var gate = Gate(); var limits = new BackupLimits { PerDestination = 2, Total = 8 }; var reasons = new ConcurrentQueue<string>();
        using var a = await Take(RepositoryAccess.Kind.Backup, gate, "A", limits, reasons).WaitAsync(Patience);
        var b = await Take(RepositoryAccess.Kind.Backup, gate, "B", limits, reasons).WaitAsync(Patience);
        Assert.Empty(reasons);
        var c = Take(RepositoryAccess.Kind.Backup, gate, "C", limits, reasons);
        await Settle();
        Assert.False(c.IsCompleted);
        Assert.Contains("C: waiting for A and B (same destination)", reasons);
        b.Dispose();
        using var third = await c.WaitAsync(Patience);
    }

    [Fact]
    public async Task The_total_limit_counts_every_destination_and_a_queued_backup_holds_no_total_slot()
    {
        var limits = new BackupLimits { PerDestination = 1, Total = 2 }; var reasons = new ConcurrentQueue<string>();
        var d1 = Gate(); var d2 = Gate(); var d3 = Gate();
        using var a = await Take(RepositoryAccess.Kind.Backup, d1, "A", limits, reasons).WaitAsync(Patience);
        // B waits for A's destination: it must not take the second total slot.
        var b = Take(RepositoryAccess.Kind.Backup, d1, "B", limits, reasons);
        await Settle();
        Assert.False(b.IsCompleted);
        // C, to another destination, runs alongside A.
        var c = await Take(RepositoryAccess.Kind.Backup, d2, "C", limits, reasons).WaitAsync(Patience);
        // D, to a third destination, waits for the total.
        var d = Take(RepositoryAccess.Kind.Backup, d3, "D", limits, reasons);
        await Settle();
        Assert.False(d.IsCompleted);
        Assert.Contains("D: 2 backups already running", reasons);
        Assert.DoesNotContain(reasons, r => r.StartsWith("C:", StringComparison.Ordinal) && r.Length > 3);
        c.Dispose();
        using var fourth = await d.WaitAsync(Patience);
        Assert.False(b.IsCompleted);
        a.Dispose();
        // A gone: B takes its destination and its total slot.
        using var second = await b.WaitAsync(Patience);
    }

    /// <summary>U267 (owner, 27 November 2026: "delaying a backup is much
    /// worse than not checking"; "OK for 1-4"): backups first. A backup
    /// arriving while a cleanup waits takes a free slot; with none free it
    /// waits, and the cleanup lets it go first.</summary>
    [Fact]
    public async Task A_cleanup_waits_for_the_backups_running_and_a_backup_arriving_after_it_waits_for_the_cleanup()
    {
        var gate = Gate(); var limits = new BackupLimits { PerDestination = 2, Total = 8 }; var reasons = new ConcurrentQueue<string>();
        var running = await Take(RepositoryAccess.Kind.Backup, gate, "local_d", limits, reasons).WaitAsync(Patience);
        var cleanup = Take(RepositoryAccess.Kind.Exclusive, gate, "local_c's data check", limits, reasons);
        await Settle();
        Assert.False(cleanup.IsCompleted);
        Assert.Contains("local_c's data check: waiting for local_d (same destination) before cleanup and checks", reasons);
        // A backup arriving now waits for the cleanup, although a slot is
        // free (U283): otherwise overlapping backups could hold it back forever.
        var late = Take(RepositoryAccess.Kind.Backup, gate, "local_e", limits, reasons);
        await Task.Delay(TimeSpan.FromSeconds(2.5));
        Assert.False(late.IsCompleted);
        Assert.Contains("local_e: waiting for local_c's data check to finish first (same destination)", reasons);
        running.Dispose();
        var alone = await cleanup.WaitAsync(Patience);
        await Settle();
        Assert.False(late.IsCompleted);
        alone.Dispose();
        using var after = await late.WaitAsync(Patience);
    }

    [Fact]
    public async Task With_one_per_destination_a_backup_already_waiting_goes_before_a_cleanup()
    {
        var gate = Gate(); var limits = new BackupLimits { PerDestination = 1, Total = 8 }; var reasons = new ConcurrentQueue<string>();
        var first = await Take(RepositoryAccess.Kind.Backup, gate, "local_c", limits, reasons).WaitAsync(Patience);
        // A backup waits, then the cleanup asks: the backup goes first.
        var second = Take(RepositoryAccess.Kind.Backup, gate, "local_d", limits, reasons);
        await Settle();
        var cleanup = Take(RepositoryAccess.Kind.Exclusive, gate, "cleanup", limits, reasons);
        // Long enough for the cleanup's reason to be told again.
        await Task.Delay(TimeSpan.FromSeconds(2.5));
        Assert.False(second.IsCompleted);
        Assert.Contains("cleanup: " + RepositoryAccess.BackupFirstReason("local_d", cleanup: true), reasons);
        first.Dispose();
        var backingUp = await second.WaitAsync(Patience);
        await Settle();
        Assert.False(cleanup.IsCompleted);
        backingUp.Dispose();
        using var alone = await cleanup.WaitAsync(Patience);
        // The negative case: nothing waiting, a cleanup goes straight in.
        alone.Dispose();
        using var free = await Take(RepositoryAccess.Kind.Exclusive, gate, "again", limits).WaitAsync(Patience);
    }

    [Fact]
    public async Task A_backups_own_cleanup_lets_a_waiting_backup_go_first()
    {
        var gate = Gate(); var limits = new BackupLimits { PerDestination = 1, Total = 8 };
        var a = await Take(RepositoryAccess.Kind.Backup, gate, "A", limits).WaitAsync(Patience);
        var b = Take(RepositoryAccess.Kind.Backup, gate, "B", limits);
        await Settle();
        Assert.False(b.IsCompleted);
        // A finishes its backup and cleans up: B, waiting, goes first.
        Task upgrade;
        using (a.Enter()) upgrade = RepositoryAccess.ExclusiveAsync(CancellationToken.None);
        var second = await b.WaitAsync(Patience);
        await Settle();
        Assert.False(upgrade.IsCompleted);
        second.Dispose();
        await upgrade.WaitAsync(Patience);
        a.Dispose();
    }

    [Fact]
    public async Task A_running_check_gives_way_to_a_backup_that_waits_and_not_otherwise()
    {
        var poll = RepositoryAccess.GiveWayPoll;
        RepositoryAccess.GiveWayPoll = TimeSpan.FromMilliseconds(100);
        try
        {
            var gate = Gate(); var limits = new BackupLimits { PerDestination = 1, Total = 8 };
            var check = await Take(RepositoryAccess.Kind.Exclusive, gate, "local_c", limits).WaitAsync(Patience);
            using var run = new CancellationTokenSource();
            using (check.GiveWayToBackups(run))
            {
                // Nothing waits: it keeps running.
                await Task.Delay(500);
                Assert.False(run.IsCancellationRequested);
                Assert.Null(check.GaveWayTo);
                // A backup on another destination does not count.
                using var elsewhere = await Take(RepositoryAccess.Kind.Backup, Gate(), "photos", limits).WaitAsync(Patience);
                await Task.Delay(400);
                Assert.False(run.IsCancellationRequested);
                var backup = Take(RepositoryAccess.Kind.Backup, gate, "local_d", limits);
                await WaitFor(() => run.IsCancellationRequested);
                Assert.Equal("local_d", check.GaveWayTo);
                check.Dispose();
                using var backingUp = await backup.WaitAsync(Patience);
            }
        }
        finally { RepositoryAccess.GiveWayPoll = poll; }
    }

    [Fact]
    public async Task A_waiting_backup_whose_name_is_not_saved_yet_is_named_or_still_given_way_to()
    {
        // Its gate is taken a moment before its name is saved beside it: the
        // check looked in between and said "another backup" (U331, full suite).
        var poll = RepositoryAccess.GiveWayPoll;
        RepositoryAccess.GiveWayPoll = TimeSpan.FromMilliseconds(100);
        try
        {
            var gate = Gate(); var limits = new BackupLimits { PerDestination = 1, Total = 8 };
            var check = await Take(RepositoryAccess.Kind.Exclusive, gate, "local_c", limits).WaitAsync(Patience);
            using var run = new CancellationTokenSource();
            using (check.GiveWayToBackups(run))
            {
                // A waiter without a name (one that could not be saved) is still
                // given way to, on a later look.
                using var unnamed = new CrossProcessGate(RepositoryAccess.WaitingName(gate, 0));
                Assert.True(unnamed.TryAcquire());
                await WaitFor(() => run.IsCancellationRequested);
                Assert.Equal(RepositoryAccess.UnnamedBackup, check.GaveWayTo);
            }
            check.Dispose();
        }
        finally { RepositoryAccess.GiveWayPoll = poll; }
    }

    [Fact]
    public async Task Two_backups_sharing_a_destination_both_reach_cleanup_without_deadlock()
    {
        var gate = Gate(); var limits = new BackupLimits { PerDestination = 2, Total = 8 }; var reasons = new ConcurrentQueue<string>();
        var a = await Take(RepositoryAccess.Kind.Backup, gate, "A", limits, reasons).WaitAsync(Patience);
        var b = await Take(RepositoryAccess.Kind.Backup, gate, "B", limits, reasons).WaitAsync(Patience);
        var alone = 0; var peak = 0;
        async Task CleanUp(RepositoryAccess access)
        {
            using (access.Enter()) await RepositoryAccess.ExclusiveAsync(CancellationToken.None);
            var now = Interlocked.Increment(ref alone);
            lock (reasons) peak = Math.Max(peak, now);
            await Task.Delay(300);
            Interlocked.Decrement(ref alone);
            access.Dispose();
        }
        await Task.WhenAll(CleanUp(a), CleanUp(b)).WaitAsync(Patience);
        Assert.Equal(1, peak);
    }

    [Fact]
    public async Task Cancelling_a_queued_wait_clears_its_queued_state_and_holds_nothing()
    {
        var gate = Gate(); var limits = new BackupLimits { PerDestination = 1, Total = 8 }; var reasons = new ConcurrentQueue<string>();
        var first = await Take(RepositoryAccess.Kind.Backup, gate, "first", limits, reasons);
        using var cancel = new CancellationTokenSource();
        var waiting = Take(RepositoryAccess.Kind.Backup, gate, "second", limits, reasons, cancel.Token);
        await Settle();
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting.WaitAsync(Patience));
        Assert.Equal("second: ", reasons.Last());
        first.Dispose();
        using var again = await Take(RepositoryAccess.Kind.Backup, gate, "third", limits).WaitAsync(Patience);
    }

    // ---- through the orchestrator ----

    private sealed class Rig : IDisposable
    {
        internal readonly TempWorkspace Workspace = new("u156-limits");
        internal readonly ConfigStore Config = new();
        internal readonly InMemoryBackupEngine Engine = new();
        internal readonly BackupOrchestrator Orchestrator;
        internal readonly ConcurrentQueue<(string Id, string Reason)> Queued = new();

        internal Rig(int perDestination, int total)
        {
            if (!ServiceLocator.Initialized) ServiceLocator.InitializeCore();
            Config.Load();
            Config.Update(c =>
            {
                c.Backups.Clear(); c.Destinations.Clear();
                c.Limits = new BackupLimits { PerDestination = perDestination, Total = total };
                c.Notifications.OnSuccess = new(); c.Notifications.OnFailure = new(); c.Notifications.OnSkipped = new();
            });
            var secrets = new SecretsStore();
            Orchestrator = new BackupOrchestrator(Config, secrets, Engine, new LogStore(),
                new HealthcheckService(Config, secrets), new MailService(Config, secrets), new NotificationService(Config), new BackupProgressService());
            Orchestrator.RunQueuedReasonChanged += (id, reason) => Queued.Enqueue((id, reason));
        }

        internal Destination Destination(string name)
        {
            var d = new Destination { Name = name, Kind = DestinationKind.LocalFolder, PathOrSubpath = Workspace.Sub("dest-" + name), Encrypted = false };
            Config.Update(c => c.Destinations.Add(d));
            return d;
        }

        internal Backup Backup(string name, Destination destination)
        {
            var source = Workspace.Sub("src-" + name);
            File.WriteAllText(Path.Combine(source, "file.txt"), name);
            var b = new Backup
            {
                Name = name, SourcePaths = { source }, UseVss = false, VssDisabledAcknowledged = true, AbortOnMeteredNetwork = false, Threads = 1,
                PruneSchedule = new BackupSchedule(), CheckSchedule = new BackupSchedule(),
                LastSuccessUtc = DateTime.UtcNow.AddDays(-1), // checks wait for a first backup (U257)
                Targets = { new BackupTarget { DestinationId = destination.Id, StorageName = "default" } },
            };
            Config.Update(c => c.Backups.Add(b));
            return b;
        }

        internal string[] ReasonsOf(Backup b) => Queued.Where(q => q.Id == b.Id).Select(q => q.Reason).ToArray();

        public void Dispose() => Workspace.Dispose();
    }

    [Fact]
    public async Task With_the_defaults_a_second_backup_to_the_same_destination_is_queued_another_destination_runs_and_a_third_waits_for_the_total()
    {
        using var rig = new Rig(perDestination: 1, total: 2);
        var drive = rig.Destination("Google Drive"); var nas = rig.Destination("NAS"); var usb = rig.Destination("USB");
        var localC = rig.Backup("local_c", drive); var localD = rig.Backup("local_d", drive);
        var photos = rig.Backup("photos", nas); var music = rig.Backup("music", usb);
        var release = new ConcurrentDictionary<string, TaskCompletionSource>();
        TaskCompletionSource Gate(string name) => release.GetOrAdd(name, _ => new(TaskCreationOptions.RunContinuationsAsynchronously));
        rig.Engine.HoldBackup = (b, ct) => Gate(b.Name).Task.WaitAsync(ct);

        var c = rig.Orchestrator.RunBackupAsync(localC, CancellationToken.None);
        await WaitFor(() => rig.Engine.Calls.Any(x => x.Contains("local_c")));
        var d = rig.Orchestrator.RunBackupAsync(localD, CancellationToken.None);
        await WaitFor(() => rig.ReasonsOf(localD).Contains("waiting for local_c (same destination)"));
        Assert.True(rig.Orchestrator.TryGetRunningRecord(localD.Id, out var queuedRecord));
        Assert.Equal("Queued: waiting for local_c (same destination)", queuedRecord!.Summary);

        // A backup to another destination runs alongside local_c (2 in total).
        var p = rig.Orchestrator.RunBackupAsync(photos, CancellationToken.None);
        await WaitFor(() => rig.Engine.Calls.Any(x => x.Contains("photos")));
        Assert.Empty(rig.ReasonsOf(photos));
        // A third waits for the total.
        var m = rig.Orchestrator.RunBackupAsync(music, CancellationToken.None);
        await WaitFor(() => rig.ReasonsOf(music).Contains("2 backups already running"));
        Assert.DoesNotContain(rig.Engine.Calls, x => x.Contains("music") || x.Contains("local_d"));
        Assert.Equal(TimeSpan.Zero, rig.Orchestrator.QueuedTime(localC.Id)); // never queued

        Gate("photos").SetResult();
        Assert.Equal(BackupRunStatus.Success, (await p.WaitAsync(Patience)).Status);
        await WaitFor(() => rig.Engine.Calls.Any(x => x.Contains("music")));
        Assert.Equal("", rig.ReasonsOf(music).Last());
        Assert.DoesNotContain(rig.Engine.Calls, x => x.Contains("local_d"));

        Gate("music").SetResult(); Gate("local_c").SetResult();
        await WaitFor(() => rig.Engine.Calls.Any(x => x.Contains("local_d")));
        Assert.Equal("", rig.ReasonsOf(localD).Last());
        // The time it waited is kept, and stops growing once it runs: the
        // card's "Running · N min" leaves it out.
        var waited = rig.Orchestrator.QueuedTime(localD.Id);
        Assert.True(waited > TimeSpan.FromMilliseconds(200), $"Waited {waited}.");
        await Task.Delay(400);
        Assert.Equal(waited, rig.Orchestrator.QueuedTime(localD.Id));
        Gate("local_d").SetResult();
        foreach (var run in new[] { c, d, m })
            Assert.Equal(BackupRunStatus.Success, (await run.WaitAsync(Patience)).Status);
        Assert.Empty(rig.Orchestrator.SnapshotRunningBackupIds());
    }

    [Fact]
    public async Task With_two_per_destination_two_backups_back_up_together_and_clean_up_one_at_a_time()
    {
        using var rig = new Rig(perDestination: 2, total: 2);
        var drive = rig.Destination("Shared");
        var a = rig.Backup("A", drive); var b = rig.Backup("B", drive);
        var bothRunning = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var inBackup = 0;
        rig.Engine.HoldBackup = async (_, ct) =>
        {
            if (Interlocked.Increment(ref inBackup) == 2) bothRunning.TrySetResult();
            await bothRunning.Task.WaitAsync(ct);
        };
        var cleaning = 0; var peakCleaning = 0;
        rig.Engine.HoldCleanup = async (_, ct) =>
        {
            var now = Interlocked.Increment(ref cleaning);
            lock (rig) peakCleaning = Math.Max(peakCleaning, now);
            await Task.Delay(400, ct);
            Interlocked.Decrement(ref cleaning);
        };
        RunRecord[] results;
        try
        {
            results = await Task.WhenAll(rig.Orchestrator.RunBackupAsync(a, CancellationToken.None),
                rig.Orchestrator.RunBackupAsync(b, CancellationToken.None)).WaitAsync(Patience);
        }
        catch (TimeoutException)
        {
            // Once on GitHub's Mac (12 December 2026): say what each waited for.
            var totals = string.Join(", ", Enumerable.Range(0, 4).Select(s => $"total {s}: {CrossProcessGate.Holders.Read(RepositoryAccess.TotalName(s)) ?? "free"}"));
            Assert.Fail($"Not done in {Patience.TotalSeconds:0}s. In backup: {inBackup}, cleaning: {cleaning}. Waited: "
                + string.Join("; ", rig.Queued.Select(q => (q.Id == a.Id ? "A" : q.Id == b.Id ? "B" : q.Id) + " «" + q.Reason + "»"))
                + $". {totals}. Engine: " + string.Join(", ", rig.Engine.Calls));
            throw;
        }
        Assert.All(results, r => Assert.Equal(BackupRunStatus.Success, r.Status));
        Assert.True(bothRunning.Task.IsCompleted, "Both backups were in their backup phase at the same time.");
        Assert.Equal(1, peakCleaning);
        // Each lets go of its destination before cleanup, so the other may be
        // named, or only the destination (U267).
        Assert.Contains(rig.Queued, q => q.Reason.EndsWith(" before cleanup and checks", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_standalone_check_waits_for_the_backup_running_on_its_destination()
    {
        using var rig = new Rig(perDestination: 2, total: 2);
        var drive = rig.Destination("Shared");
        var a = rig.Backup("A", drive); var check = rig.Backup("B", drive);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.Engine.HoldBackup = (_, ct) => release.Task.WaitAsync(ct);
        var backup = rig.Orchestrator.RunBackupAsync(a, CancellationToken.None);
        await WaitFor(() => rig.Engine.Calls.Any(x => x.StartsWith("BackupPruneCheck(A", StringComparison.Ordinal)));
        var checking = rig.Orchestrator.RunCheckAsync(check, CancellationToken.None);
        await WaitFor(() => rig.ReasonsOf(check).Contains("waiting for A (same destination) before cleanup and checks"));
        Assert.DoesNotContain(rig.Engine.Calls, x => x.StartsWith("RunCheckOnly", StringComparison.Ordinal));
        release.SetResult();
        await backup.WaitAsync(Patience);
        await checking.WaitAsync(Patience);
        Assert.Equal("", rig.ReasonsOf(check).Last());
    }

    /// <summary>U267 through the orchestrator: local_c's check is running when
    /// local_d's backup comes for the same destination. The check stops, says
    /// it was paused for local_d's backup, runs again after it and passes; no
    /// failed or stopped result is recorded.</summary>
    [Fact]
    public async Task A_check_paused_for_another_backup_runs_again_after_it_and_passes()
    {
        var poll = RepositoryAccess.GiveWayPoll;
        RepositoryAccess.GiveWayPoll = TimeSpan.FromMilliseconds(100);
        try
        {
            using var rig = new Rig(perDestination: 1, total: 2);
            var drive = rig.Destination("Google Drive");
            var localC = rig.Backup("local_c", drive); var localD = rig.Backup("local_d", drive);
            var checks = 0;
            rig.Engine.HoldCheck = async (_, ct) => { if (Interlocked.Increment(ref checks) == 1) await Task.Delay(Timeout.Infinite, ct); };
            var lines = new ConcurrentQueue<string>();
            rig.Engine.LineWritten += lines.Enqueue;
            var checking = rig.Orchestrator.RunCheckAsync(localC, CancellationToken.None);
            await WaitFor(() => rig.Engine.Calls.Any(x => x.StartsWith("RunCheckOnly(local_c", StringComparison.Ordinal)));
            var backup = await rig.Orchestrator.RunBackupAsync(localD, CancellationToken.None).WaitAsync(Patience);
            Assert.Equal(BackupRunStatus.Success, backup.Status);
            var checkRecord = await checking.WaitAsync(Patience);
            Assert.Equal(BackupRunStatus.Success, checkRecord.Status);
            var calls = rig.Engine.Calls.ToList();
            Assert.Equal(2, calls.Count(x => x.StartsWith("RunCheckOnly(local_c", StringComparison.Ordinal)));
            // In order: the check, stopped, local_d's backup, the check again.
            var stopped = calls.IndexOf("CheckStopped(local_c)");
            var backedUp = calls.FindIndex(x => x.StartsWith("BackupPruneCheck(local_d", StringComparison.Ordinal));
            var again = calls.FindLastIndex(x => x.StartsWith("RunCheckOnly(local_c", StringComparison.Ordinal));
            Assert.True(stopped >= 0 && stopped < backedUp && backedUp < again, string.Join(" | ", calls));
            foreach (var call in calls) output.WriteLine("engine: " + call);
            foreach (var line in lines.Where(l => l.Contains("paused", StringComparison.Ordinal))) output.WriteLine("log: " + line);
            foreach (var reason in rig.ReasonsOf(localC).Where(r => r.Length > 0)) output.WriteLine("local_c card: Queued: " + reason);
            Assert.Contains(lines, l => l.Contains("paused for local_d's backup; it runs again right after it", StringComparison.Ordinal));
            Assert.Contains(rig.ReasonsOf(localC), r => r.StartsWith("waiting for local_d", StringComparison.Ordinal));
            Assert.Single(checkRecord.Cells);
        }
        finally { RepositoryAccess.GiveWayPoll = poll; }
    }

    // ---- U283 (owner, 28 November 2026: "If backup is daily but backup
    // somehow takes more than 24h to complete, we need to ensure it doesn't
    // forever prevents checks from running"; "1-3 OK"): backups first, once.

    [Fact]
    public async Task A_cleanup_lets_the_backups_waiting_go_first_then_later_backups_wait_for_it()
    {
        var gate = Gate(); var limits = new BackupLimits { PerDestination = 1, Total = 8 }; var reasons = new ConcurrentQueue<string>();
        var first = await Take(RepositoryAccess.Kind.Backup, gate, "local_c", limits, reasons).WaitAsync(Patience);
        // A backup waiting when the check arrives goes first.
        var second = Take(RepositoryAccess.Kind.Backup, gate, "local_d", limits, reasons);
        await Settle();
        var cleanup = Take(RepositoryAccess.Kind.Exclusive, gate, "local_c's data check", limits, reasons);
        await Settle();
        // One that comes after it waits for the check: the check is not pushed back again.
        var third = Take(RepositoryAccess.Kind.Backup, gate, "local_e", limits, reasons);
        await Task.Delay(TimeSpan.FromSeconds(2.5));
        Assert.Contains("local_e: waiting for local_c's data check to finish first (same destination)", reasons);
        first.Dispose();
        var backingUp = await second.WaitAsync(Patience);
        await Settle();
        Assert.False(cleanup.IsCompleted);
        Assert.False(third.IsCompleted);
        backingUp.Dispose();
        var checking = await cleanup.WaitAsync(Patience);
        await Settle();
        Assert.False(third.IsCompleted);
        checking.Dispose();
        using var last = await third.WaitAsync(Patience);
    }

    /// <summary>Owner, 29 November 2026: "Make sure there is no risk of
    /// forever delaying the checks with this edge case. It is important."
    /// Three backups at once per destination, each starting while another
    /// runs: none that starts after the check asked goes before it.</summary>
    [Fact]
    public async Task Overlapping_backups_never_hold_a_check_back_forever()
    {
        var gate = Gate(); var limits = new BackupLimits { PerDestination = 3, Total = 8 }; var reasons = new ConcurrentQueue<string>();
        var a = await Take(RepositoryAccess.Kind.Backup, gate, "A", limits, reasons).WaitAsync(Patience);
        var b = await Take(RepositoryAccess.Kind.Backup, gate, "B", limits, reasons).WaitAsync(Patience);
        var check = Take(RepositoryAccess.Kind.Exclusive, gate, "local_c", limits, reasons);
        await Settle();
        // Backups keep coming, each while another still runs, with free slots.
        var later = new List<Task<RepositoryAccess>>();
        foreach (var who in new[] { "C", "D", "E" })
        {
            later.Add(Take(RepositoryAccess.Kind.Backup, gate, who, limits, reasons));
            await Settle();
        }
        Assert.All(later, t => Assert.False(t.IsCompleted));
        a.Dispose();
        await Settle();
        Assert.False(check.IsCompleted);
        Assert.All(later, t => Assert.False(t.IsCompleted));
        b.Dispose();
        var checking = await check.WaitAsync(Patience);
        await Settle();
        Assert.All(later, t => Assert.False(t.IsCompleted));
        checking.Dispose();
        foreach (var t in later) (await t.WaitAsync(Patience)).Dispose();
    }

    [Fact]
    public async Task A_running_check_gives_way_once_and_the_next_backup_waits_for_it()
    {
        var poll = RepositoryAccess.GiveWayPoll;
        RepositoryAccess.GiveWayPoll = TimeSpan.FromMilliseconds(100);
        try
        {
            using var rig = new Rig(perDestination: 1, total: 2);
            var drive = rig.Destination("Google Drive");
            var localC = rig.Backup("local_c", drive); var localD = rig.Backup("local_d", drive); var localE = rig.Backup("local_e", drive);
            var checks = 0;
            var secondCheck = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            rig.Engine.HoldCheck = async (_, ct) =>
            {
                if (Interlocked.Increment(ref checks) == 1) await Task.Delay(Timeout.Infinite, ct);
                else { secondCheck.TrySetResult(); await release.Task.WaitAsync(ct); }
            };
            var lines = new ConcurrentQueue<string>();
            rig.Engine.LineWritten += lines.Enqueue;
            var checking = rig.Orchestrator.RunCheckAsync(localC, CancellationToken.None);
            await WaitFor(() => rig.Engine.Calls.Any(x => x.StartsWith("RunCheckOnly(local_c", StringComparison.Ordinal)));
            // local_d's backup: the check gives way, once.
            Assert.Equal(BackupRunStatus.Success, (await rig.Orchestrator.RunBackupAsync(localD, CancellationToken.None).WaitAsync(Patience)).Status);
            await secondCheck.Task.WaitAsync(Patience);
            // local_e's backup comes during the second try: it waits for the check.
            var later = rig.Orchestrator.RunBackupAsync(localE, CancellationToken.None);
            await Task.Delay(TimeSpan.FromSeconds(2));
            Assert.False(later.IsCompleted);
            Assert.Contains(rig.ReasonsOf(localE), r => r.StartsWith("waiting for local_c", StringComparison.Ordinal));
            release.SetResult();
            Assert.Equal(BackupRunStatus.Success, (await checking.WaitAsync(Patience)).Status);
            Assert.Equal(BackupRunStatus.Success, (await later.WaitAsync(Patience)).Status);
            var calls = rig.Engine.Calls.ToList();
            foreach (var call in calls) output.WriteLine("engine: " + call);
            Assert.Equal(2, calls.Count(x => x.StartsWith("RunCheckOnly(local_c", StringComparison.Ordinal)));
            Assert.Single(calls, "CheckStopped(local_c)");
            Assert.True(calls.FindLastIndex(x => x.StartsWith("RunCheckOnly(local_c", StringComparison.Ordinal))
                < calls.FindIndex(x => x.StartsWith("BackupPruneCheck(local_e", StringComparison.Ordinal)), string.Join(" | ", calls));
            Assert.Contains(lines, l => l.Contains("this time backups wait for it", StringComparison.Ordinal));
        }
        finally { RepositoryAccess.GiveWayPoll = poll; }
    }

    [Fact]
    public async Task A_scheduled_check_that_never_ran_runs_right_after_the_first_backup_in_its_turn()
    {
        using var rig = new Rig(perDestination: 1, total: 2);
        var drive = rig.Destination("Google Drive");
        var b = rig.Backup("local_dropbox", drive);
        // A monthly check, not due for weeks (U283: local_dropbox's restore check).
        rig.Config.Update(c => c.Backups.Single(x => x.Id == b.Id).Checks =
            [new BackupCheck { Kind = CheckKind.Structure, Schedule = new BackupSchedule { Frequency = ScheduleFrequency.Monthly, TimeOfDay = TimeSpan.FromHours(21) } }]);
        b = rig.Config.Current.Backups.Single(x => x.Id == b.Id);
        Assert.Equal(BackupRunStatus.Success, (await rig.Orchestrator.RunBackupAsync(b, CancellationToken.None).WaitAsync(Patience)).Status);
        var calls = rig.Engine.Calls.ToList();
        foreach (var call in calls) output.WriteLine("engine: " + call);
        // It ran within the backup's turn: before RunBackupAsync returned.
        Assert.Single(calls, x => x.StartsWith("RunCheckOnly(local_dropbox", StringComparison.Ordinal));
        // The negative case: the next backup does not run it again; it waits for its month.
        Assert.Equal(BackupRunStatus.Success, (await rig.Orchestrator.RunBackupAsync(b, CancellationToken.None).WaitAsync(Patience)).Status);
        Assert.Single(rig.Engine.Calls.ToList(), x => x.StartsWith("RunCheckOnly(local_dropbox", StringComparison.Ordinal));
    }

    private static async Task WaitFor(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow + Patience;
        while (!condition())
        {
            if (DateTime.UtcNow > deadline) throw new TimeoutException("The expected state was not reached.");
            await Task.Delay(50);
        }
    }
}
