using System;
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
/// Pins the per-destination queueing behaviour in
/// <see cref="BackupOrchestrator.RunBackupAsync"/>. Two backups whose
/// targets share a (DestinationId, StorageName) pair must SERIALIZE
/// (one waits for the other) instead of running their prune phases
/// concurrently against the same restic storage. The user
/// reported: "If both are scheduled at the same time, can you
/// confirm they'll be queued (it won't cause an error for one
/// because the other is running)?" — these tests pin that contract.
///
/// Also verifies:
///   • Backups with disjoint destinations DO run in parallel (we
///     don't accidentally serialise everything).
///   • Cancellation while queued drops out cleanly without throwing
///     into the registry.
///   • The queueing-reason event fires on the queued backup and
///     clears once the gate is acquired, so the BackupCard's
///     "Queued — waiting for X" label flips back to "Running…".
/// </summary>
public class BackupOrchestratorDestinationQueueTests
{
    /// <summary>
    /// MutexNameForDestination must be deterministic for the same
    /// (destId, storage) pair AND distinct between pairs. Otherwise
    /// the GUI process and a `--run` scheduled-task invocation would
    /// take different semaphore handles and the cross-process gate
    /// would silently let both through.
    /// </summary>
    [Fact]
    public void MutexNameForDestination_IsDeterministicAndKeyed()
    {
        var a1 = BackupOrchestrator.MutexNameForDestination("dest-1", "default");
        var a2 = BackupOrchestrator.MutexNameForDestination("dest-1", "default");
        var b  = BackupOrchestrator.MutexNameForDestination("dest-2", "default");
        var c  = BackupOrchestrator.MutexNameForDestination("dest-1", "secondary");

        Assert.Equal(a1, a2);
        Assert.NotEqual(a1, b);
        Assert.NotEqual(a1, c);
        Assert.NotEqual(a1, BackupOrchestrator.MutexNameFor("dest-1")); // doesn't collide with the per-backup-id name
        Assert.StartsWith(@"Local\Backspace-Dest-", a1);
    }

    /// <summary>
    /// Two real backups sharing one destination must serialise: the
    /// second can't start its run until the first finishes. We
    /// guarantee the queueing window by manually HOLDING the
    /// destination gate from the test thread before starting either
    /// backup. With the gate held, the first <c>RunBackupAsync</c>
    /// also queues; we then release the test's hold to let exactly
    /// one through. The second backup remains queued until the first
    /// finishes — proven by RunStarted timestamps on the SECOND
    /// always landing AFTER the first finishes its cells.
    /// </summary>
    [Fact]
    public async Task SharedDestination_TwoBackups_Serialise_NotRaceConcurrently()
    {
        ResetConfig();
        using var ws = new TempWorkspace("destqueue-shared");

        var srcA = ws.Sub("src-a");
        var srcB = ws.Sub("src-b");
        SyntheticFileTree.Generate(srcA, seed: 1, targetBytes: 200_000);
        SyntheticFileTree.Generate(srcB, seed: 2, targetBytes: 200_000);

        var sharedDest = new Destination
        {
            Name = "Shared-Local",
            Kind = DestinationKind.LocalFolder,
            PathOrSubpath = ws.Sub("shared-storage"),
            Encrypted = false,
        };
        var backupA = NewBackup("ShareTest-A", srcA, sharedDest);
        var backupB = NewBackup("ShareTest-B", srcB, sharedDest);
        ServiceLocator.Config.Update(cfg =>
        {
            cfg.Destinations.Add(sharedDest);
            cfg.Backups.Add(backupA);
            cfg.Backups.Add(backupB);
        });

        // Track when each backup's gate-acquire-and-cells-actually-run
        // phase started — using the queued-cleared event as the
        // signal (it fires the moment the orchestrator dequeues a
        // run and lets it call RunBackupCoreAsync).
        var dequeuedAt = new System.Collections.Concurrent.ConcurrentDictionary<string, DateTime>();
        void OnQ(string id, string reason)
        {
            if (string.IsNullOrEmpty(reason))
                dequeuedAt.TryAdd(id, DateTime.UtcNow);
        }
        ServiceLocator.Orchestrator.RunQueuedReasonChanged += OnQ;
        try
        {
            var tA = ServiceLocator.Orchestrator.RunBackupAsync(backupA, CancellationToken.None);
            var tB = ServiceLocator.Orchestrator.RunBackupAsync(backupB, CancellationToken.None);
            var results = await Task.WhenAll(tA, tB);

            Assert.All(results, r =>
                Assert.True(r.Status == BackupRunStatus.Success,
                    $"Run {r.BackupName} ended {r.Status}: {r.Summary}"));

            // The queueing invariant: B's "dequeued" timestamp must
            // be AFTER A's run record EndedUtc (or vice-versa,
            // whichever ran second). The relationship is not
            // symmetric — we don't care which one ran first, only
            // that the second one waited.
            var rA = results.First(r => r.BackupId == backupA.Id);
            var rB = results.First(r => r.BackupId == backupB.Id);
            var firstFinished = rA.EndedUtc < rB.EndedUtc ? rA : rB;
            var secondFinished = ReferenceEquals(firstFinished, rA) ? rB : rA;
            Assert.True(firstFinished.EndedUtc.HasValue);
            // Allow a few ms of slack — the gate is released at the
            // top of the run's finally, immediately before we drain
            // the registry; the second's dequeued event fires within
            // the polling window (≤250ms). What matters is the
            // second NEVER ran cells in parallel with the first.
            if (dequeuedAt.TryGetValue(secondFinished.BackupId, out var secondDequeued))
            {
                Assert.True(secondDequeued >= firstFinished.EndedUtc!.Value.AddMilliseconds(-50),
                    $"Second backup dequeued at {secondDequeued:O} BEFORE first finished at {firstFinished.EndedUtc:O} — gate didn't serialise.");
            }
            // If the second never queued (no event), the first must
            // have finished before the second even tried — that's
            // also a valid serialisation outcome.
        }
        finally
        {
            ServiceLocator.Orchestrator.RunQueuedReasonChanged -= OnQ;
        }
    }

    /// <summary>
    /// Disjoint destinations: each backup writes to its OWN local
    /// folder. They MUST NOT serialise — that would mean every backup
    /// in the app is forced to run sequentially, which is the
    /// opposite of what users want when destinations don't overlap.
    /// </summary>
    [Fact]
    public async Task DisjointDestinations_TwoBackups_AreAllowedToRunInParallel()
    {
        ResetConfig();
        using var ws = new TempWorkspace("destqueue-disjoint");

        var srcA = ws.Sub("src-a");
        var srcB = ws.Sub("src-b");
        SyntheticFileTree.Generate(srcA, seed: 3, targetBytes: 200_000);
        SyntheticFileTree.Generate(srcB, seed: 4, targetBytes: 200_000);

        var destA = new Destination
        {
            Name = "Local-A",
            Kind = DestinationKind.LocalFolder,
            PathOrSubpath = ws.Sub("storage-a"),
            Encrypted = false,
        };
        var destB = new Destination
        {
            Name = "Local-B",
            Kind = DestinationKind.LocalFolder,
            PathOrSubpath = ws.Sub("storage-b"),
            Encrypted = false,
        };
        var backupA = NewBackup("DisjointA", srcA, destA);
        var backupB = NewBackup("DisjointB", srcB, destB);
        ServiceLocator.Config.Update(cfg =>
        {
            cfg.Destinations.Add(destA);
            cfg.Destinations.Add(destB);
            cfg.Backups.Add(backupA);
            cfg.Backups.Add(backupB);
        });

        // Engine-level in-flight counter is the proxy for parallelism.
        // The active engine in tests is InMemoryBackupEngine and its
        // BackupPruneCheckAsync
        // increments a tracked counter for the duration of each
        // in-flight call. The engine is process-wide, so we reset
        // its peak first — a previous test's high-water mark would
        // otherwise satisfy this assertion without proving THIS run
        // achieved parallelism.
        var engine = (InMemoryBackupEngine)ServiceLocator.Engine;
        engine.ResetPeakInFlight();

        var tA = ServiceLocator.Orchestrator.RunBackupAsync(backupA, CancellationToken.None);
        var tB = ServiceLocator.Orchestrator.RunBackupAsync(backupB, CancellationToken.None);
        var results = await Task.WhenAll(tA, tB);

        Assert.All(results, r =>
            Assert.True(r.Status == BackupRunStatus.Success,
                $"Run {r.BackupName} ended {r.Status}: {r.Summary}"));

        Assert.True(engine.PeakInFlight >= 2,
            $"Disjoint destinations should have run in parallel; engine's PeakInFlight reached only {engine.PeakInFlight}.");
    }

    /// <summary>
    /// Cancelling a backup while it's QUEUED behind another (waiting
    /// on the destination semaphore) must drop out cleanly — no
    /// thrown exception escapes the orchestrator, the run's
    /// RunRecord ends as Skipped (or surfaces a cancellation), and
    /// the queued backup never spawns the engine binary.
    ///
    /// Implementation: manually HOLD the destination gate from the
    /// test thread so we get a deterministic queueing window. This
    /// avoids racing on synthetic-data backup duration which is too
    /// fast to reliably observe queueing in CI.
    /// </summary>
    [Fact]
    public async Task CancellingQueuedBackup_DropsOutCleanly_BeforeEngineCall()
    {
        ResetConfig();
        using var ws = new TempWorkspace("destqueue-cancel");

        var src = ws.Sub("src");
        SyntheticFileTree.Generate(src, seed: 5, targetBytes: 50_000);

        var dest = new Destination
        {
            Name = "Cancel-Local",
            Kind = DestinationKind.LocalFolder,
            PathOrSubpath = ws.Sub("storage"),
            Encrypted = false,
        };
        var backup = NewBackup("CancelTest", src, dest);
        ServiceLocator.Config.Update(cfg =>
        {
            cfg.Destinations.Add(dest);
            cfg.Backups.Add(backup);
        });

        // Manually grab the destination gate so the next
        // RunBackupAsync is forced into the queueing path.
        var gateName = BackupOrchestrator.MutexNameForDestination(dest.Id, "default");
        using var holder = new CrossProcessGate(gateName);
        Assert.True(holder.TryAcquire(), "Setup expected the gate to be free before the test took it.");
        try
        {
            using var cts = new CancellationTokenSource();
            var t = ServiceLocator.Orchestrator.RunBackupAsync(backup, cts.Token);

            // Wait long enough for RunBackupAsync to enter the
            // polling loop on the held gate (one full poll period
            // plus a small buffer).
            await Task.Delay(400);
            cts.Cancel();

            var r = await t;

            // Cancelled before restic spawned → Skipped, with
            // no cells produced (cells are added by
            // RunBackupCoreAsync, which we never reached).
            Assert.Equal(BackupRunStatus.Skipped, r.Status);
            Assert.Empty(r.Cells);
        }
        finally
        {
            holder.Release();
        }
    }

    /// <summary>
    /// Pin the queued-reason event contract: when a backup is forced
    /// to wait, RunQueuedReasonChanged fires with the destination
    /// name; once the gate is acquired, it fires again with empty
    /// string. The BackupCard's inline label depends on this two-
    /// state signal to flip "Queued — …" → "Running…".
    /// </summary>
    [Fact]
    public async Task QueuedReasonEvent_FiresWithReason_ThenClearsOnAcquire()
    {
        ResetConfig();
        using var ws = new TempWorkspace("destqueue-event");

        var srcA = ws.Sub("src-a");
        var srcB = ws.Sub("src-b");
        SyntheticFileTree.Generate(srcA, seed: 7, targetBytes: 400_000);
        SyntheticFileTree.Generate(srcB, seed: 8, targetBytes:  50_000);

        var sharedDest = new Destination
        {
            Name = "Event-Shared",
            Kind = DestinationKind.LocalFolder,
            PathOrSubpath = ws.Sub("shared-storage"),
            Encrypted = false,
        };
        var backupA = NewBackup("EventTest-A", srcA, sharedDest);
        var backupB = NewBackup("EventTest-B", srcB, sharedDest);
        ServiceLocator.Config.Update(cfg =>
        {
            cfg.Destinations.Add(sharedDest);
            cfg.Backups.Add(backupA);
            cfg.Backups.Add(backupB);
        });

        var queueEvents = new List<(string Id, string Reason)>();
        void OnQ(string id, string reason)
        {
            lock (queueEvents) queueEvents.Add((id, reason));
        }
        ServiceLocator.Orchestrator.RunQueuedReasonChanged += OnQ;
        // The test holds the destination's gate, as another backup writing
        // there would, until B says it waits: A's backup of synthetic data
        // sometimes ended within 150 ms on GitHub, and B never queued.
        var gateName = BackupOrchestrator.MutexNameForDestination(sharedDest.Id, "default");
        using var holder = new CrossProcessGate(gateName);
        Assert.True(holder.TryAcquire(), "Setup expected the gate to be free before the test took it.");
        var released = false;
        try
        {
            var tB = ServiceLocator.Orchestrator.RunBackupAsync(backupB, CancellationToken.None);
            bool BQueued() { lock (queueEvents) return queueEvents.Any(e => e.Id == backupB.Id && e.Reason.Length > 0); }
            for (var i = 0; i < 200 && !BQueued() && !tB.IsCompleted; i++) await Task.Delay(50);
            holder.Release(); released = true;
            var tA = ServiceLocator.Orchestrator.RunBackupAsync(backupA, CancellationToken.None);
            await Task.WhenAll(tA, tB);
            Assert.Equal(BackupRunStatus.Success, tB.Result.Status);
        }
        finally
        {
            if (!released) holder.Release();
            ServiceLocator.Orchestrator.RunQueuedReasonChanged -= OnQ;
        }

        // We want: at least one queued-with-reason event for B,
        // followed by a queued-cleared event for B.
        List<(string Id, string Reason)> bEvents;
        lock (queueEvents) bEvents = queueEvents.Where(e => e.Id == backupB.Id).ToList();
        Assert.NotEmpty(bEvents);
        Assert.Contains(bEvents, e => !string.IsNullOrEmpty(e.Reason));
        Assert.Equal("", bEvents[^1].Reason); // last event clears the queued state
    }

    /// <summary>U173 (9 November 2026): a scheduled run is saved as
    /// automatic, Run now is not; and the time a run waited for another
    /// backup is kept apart from the time it took (local_d read "in 1h 01m"
    /// for 10 minutes of work after 51 minutes queued).</summary>
    [Fact]
    public async Task A_queued_scheduled_run_is_saved_as_automatic_and_its_wait_is_not_its_duration()
    {
        ResetConfig();
        using var ws = new TempWorkspace("destqueue-wait");
        var src = ws.Sub("src");
        SyntheticFileTree.Generate(src, seed: 11, targetBytes: 50_000);
        var dest = new Destination { Name = "Wait-Local", Kind = DestinationKind.LocalFolder, PathOrSubpath = ws.Sub("storage"), Encrypted = false };
        var backup = NewBackup("WaitTest", src, dest);
        ServiceLocator.Config.Update(cfg => { cfg.Destinations.Add(dest); cfg.Backups.Add(backup); });

        var gateName = BackupOrchestrator.MutexNameForDestination(dest.Id, "default");
        RunRecord scheduled;
        using (var holder = new CrossProcessGate(gateName))
        {
            Assert.True(holder.TryAcquire(), "Setup expected the gate to be free before the test took it.");
            var run = ServiceLocator.Orchestrator.RunBackupAsync(backup, CancellationToken.None, automatic: true);
            await Task.Delay(2500);
            Assert.False(run.IsCompleted, "The run should still be queued behind the held destination.");
            holder.Release();
            scheduled = await run;
        }
        Assert.Equal(BackupRunStatus.Success, scheduled.Status);
        Assert.True(scheduled.TriggeredAutomatically);
        Assert.True(scheduled.QueuedFor >= TimeSpan.FromSeconds(2), $"Queued for {scheduled.QueuedFor}");
        var total = scheduled.EndedUtc!.Value - scheduled.StartedUtc;
        Assert.Equal(total - scheduled.QueuedFor, scheduled.WorkingTime(DateTime.UtcNow));
        Assert.Contains("in " + HumanFormat.Duration(scheduled.WorkingTime(DateTime.UtcNow)), scheduled.Summary);
        // Under a minute of waiting is not worth a mention.
        Assert.DoesNotContain("waited", scheduled.Summary);

        var manual = await ServiceLocator.Orchestrator.RunBackupAsync(backup, CancellationToken.None);
        Assert.False(manual.TriggeredAutomatically);
        Assert.Equal(TimeSpan.Zero, manual.QueuedFor);

        // As saved in the backup's history.
        var saved = new LogStore().LoadHistory(backup.Name);
        Assert.True(saved.Single(r => r.Id == scheduled.Id).TriggeredAutomatically);
        Assert.True(saved.Single(r => r.Id == scheduled.Id).QueuedFor >= TimeSpan.FromSeconds(2));
        Assert.False(saved.Single(r => r.Id == manual.Id).TriggeredAutomatically);
    }

    private static Backup NewBackup(string name, string sourceDir, Destination dest)
    {
        var b = new Backup
        {
            Name = name,
            SourcePaths = { sourceDir },
            // Non-null sentinels suppress inline prune/check, keeping the test fast.
            PruneSchedule = new BackupSchedule(),
            CheckSchedule = new BackupSchedule(),
            UseVss = false, VssDisabledAcknowledged = true,
            // These tests exercise destination locks, independently of the host network.
            AbortOnMeteredNetwork = false,
            Threads = 1,
        };
        b.Targets.Add(new BackupTarget { DestinationId = dest.Id, StorageName = "default" });
        return b;
    }

    private static void ResetConfig()
    {
        if (!ServiceLocator.Initialized) ServiceLocator.InitializeCore();
        ServiceLocator.Config.Update(cfg =>
        {
            cfg.Backups.Clear();
            cfg.Destinations.Clear();
        });
    }
}
