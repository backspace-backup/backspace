using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Backspace.Models;
using Backspace.Services;
using Xunit;

namespace Backspace.Tests.Services;

/// <summary>
/// U303/U304 (owner, 4 December 2026): local_c waited 2m 38s because local_d,
/// due at the same 20:00, reached the shared Google Drive destination first.
/// Backups now show in an order the person sets (Move up / Move down), and
/// backups waiting for the same destination start in that order, even when a
/// later one in the list gets there first.
/// </summary>
public sealed class BackupOrderTests
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(20);
    private static readonly BackupLimits OnePerDestination = new() { PerDestination = 1, Total = 8 };

    private static string Gate() => BackupOrchestrator.MutexNameForDestination(Guid.NewGuid().ToString("N"), "default");

    private static async Task<RepositoryAccess> Take(string gate, string who, int rank, ConcurrentQueue<string>? reasons = null, CancellationToken ct = default)
    {
        var access = await RepositoryAccess.AcquireAsync(RepositoryAccess.Kind.Backup, gate, who, "Google Drive", OnePerDestination,
            r => reasons?.Enqueue(who + ": " + r), ct, rank);
        using (access.Enter()) RepositoryAccess.SetupDone();
        return access;
    }

    private static Task Settle() => Task.Delay(RepositoryAccess.PollInterval * 4);

    private static AppConfig Config(params string[] names)
        => new() { Backups = names.Select(n => new Backup { Id = "id-" + n, Name = n }).ToList() };

    [Fact]
    public void Backups_show_alphabetically_until_one_is_moved_then_in_the_saved_order()
    {
        var config = Config("local_d", "local_c", "Archive");
        Assert.Equal(["Archive", "local_c", "local_d"], BackupOrder.Of(config).Select(b => b.Name));
        Assert.Equal(1, BackupOrder.RankOf(config, "id-local_c"));

        Assert.False(BackupOrder.Move(config, "id-Archive", -1)); // Already first.
        Assert.False(BackupOrder.Move(config, "id-local_d", +1)); // Already last.
        Assert.False(BackupOrder.Move(config, "id-missing", -1));
        Assert.False(config.BackupsInSavedOrder);

        Assert.True(BackupOrder.Move(config, "id-local_d", -1));
        Assert.True(config.BackupsInSavedOrder);
        Assert.Equal(["Archive", "local_d", "local_c"], BackupOrder.Of(config).Select(b => b.Name));
        // The saved order stays, whatever the names: a rename moves nothing.
        config.Backups.Single(b => b.Id == "id-Archive").Name = "Zebra";
        Assert.Equal(["Zebra", "local_d", "local_c"], BackupOrder.Of(config).Select(b => b.Name));
        Assert.Equal(0, BackupOrder.RankOf(config, "id-Archive"));
        Assert.Equal(int.MaxValue, BackupOrder.RankOf(config, "id-missing"));
    }

    [Fact]
    public async Task Started_together_the_backup_earlier_in_Backups_goes_first_even_when_it_arrives_second()
    {
        // The owner's 3 December: local_c (first in Backups) took longer to
        // prepare its Windows snapshot, so local_d reached the destination first.
        var gate = Gate(); var reasons = new ConcurrentQueue<string>();
        using var cOnItsWay = RepositoryAccess.Intend([gate], "local_c", rank: 0);
        using var dOnItsWay = RepositoryAccess.Intend([gate], "local_d", rank: 1);

        var d = Take(gate, "local_d", 1, reasons);
        await Settle();
        Assert.False(d.IsCompleted); // The destination is free, but local_c is on its way.
        Assert.Contains("local_d: waiting for local_c, earlier in Backups (same destination)", reasons);

        var c = await Take(gate, "local_c", 0, reasons).WaitAsync(Patience);
        await Settle();
        Assert.False(d.IsCompleted); // One per destination: local_d now waits for local_c's backup.
        c.Dispose();
        using var dRuns = await d.WaitAsync(Patience);
    }

    [Fact]
    public async Task Of_two_backups_waiting_the_earlier_in_Backups_goes_first_whoever_asked_first()
    {
        var gate = Gate(); var reasons = new ConcurrentQueue<string>();
        var running = await Take(gate, "local_x", 5, reasons);
        var later = Take(gate, "local_d", 2, reasons);   // Asks first.
        await Settle();
        var earlier = Take(gate, "local_c", 0, reasons); // Asks second.
        await Settle();
        running.Dispose();
        using var first = await earlier.WaitAsync(Patience);
        await Settle();
        Assert.False(later.IsCompleted); // local_d asked first, yet local_c went first.
        first.Dispose();
        using var second = await later.WaitAsync(Patience);
    }

    [Fact]
    public async Task A_later_backup_never_holds_back_an_earlier_one_and_unknown_order_is_first_come()
    {
        var gate = Gate();
        using var laterOnItsWay = RepositoryAccess.Intend([gate], "local_z", rank: 9);
        using (await Take(gate, "local_c", 0).WaitAsync(Patience)) { } // Not held back by a later one on its way.
        using var earlierOnItsWay = RepositoryAccess.Intend([gate], "local_a", rank: 0);
        // A backup with no place in Backups (int.MaxValue) goes as before.
        using var unranked = await Take(gate, "check helper", int.MaxValue).WaitAsync(Patience);
    }

    [Fact]
    public async Task An_earlier_backup_that_never_arrives_holds_the_next_back_only_for_a_while()
    {
        var gate = Gate();
        var saved = RepositoryAccess.IntentPatience;
        RepositoryAccess.IntentPatience = TimeSpan.FromSeconds(1.5);
        try
        {
            // local_c started but is busy elsewhere (another destination, a
            // stuck snapshot): local_d waits for it no longer than the patience.
            using var cOnItsWay = RepositoryAccess.Intend([gate], "local_c", rank: 0);
            var started = DateTime.UtcNow;
            using var d = await Take(gate, "local_d", 1).WaitAsync(Patience);
            Assert.InRange(DateTime.UtcNow - started, TimeSpan.FromSeconds(1.2), TimeSpan.FromSeconds(10));
        }
        finally { RepositoryAccess.IntentPatience = saved; }
    }

    [Fact]
    public async Task Once_the_earlier_backup_has_the_destination_its_note_is_gone_and_its_end_frees_the_rest()
    {
        // Two per destination: once local_c has its turn, local_d shares the
        // destination at once rather than waiting for local_c to finish.
        var gate = Gate();
        var two = new BackupLimits { PerDestination = 2, Total = 8 };
        using var cOnItsWay = RepositoryAccess.Intend([gate], "local_c", rank: 0);
        var d = RepositoryAccess.AcquireAsync(RepositoryAccess.Kind.Backup, gate, "local_d", "Google Drive", two, _ => { }, CancellationToken.None, 1);
        await Settle();
        Assert.False(d.IsCompleted);
        using var c = await RepositoryAccess.AcquireAsync(RepositoryAccess.Kind.Backup, gate, "local_c", "Google Drive", two, _ => { }, CancellationToken.None, 0).WaitAsync(Patience);
        using (c.Enter()) RepositoryAccess.SetupDone();
        using var dToo = await d.WaitAsync(Patience);
    }

    /// <summary>E64 on GitHub's Mac (12 and 19 December 2026): local_c had
    /// backed up and waited to clean up, letting waiting backups go first,
    /// while still marked waiting (a mark left from arriving just as another
    /// probe looked at the check-first gate). local_d, later in Backups, then
    /// waited for local_c: both waited for each other for good. A backup that
    /// holds the destination for its cleanup is never waited for as an earlier
    /// one, so local_d backs up first and local_c's cleanup follows.</summary>
    [Fact]
    public async Task A_backup_at_its_cleanup_is_never_waited_for_as_an_earlier_one()
    {
        var gate = Gate();
        using var c = await Take(gate, "local_c", 0);
        // The mark local_c was left holding, as on the Mac.
        typeof(RepositoryAccess).GetMethod("MarkWaiting", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.Invoke(c, null);
        var reasons = new ConcurrentQueue<string>();
        var d = Take(gate, "local_d", 1, reasons);
        await Settle();
        Assert.False(d.IsCompleted); // local_c is backing up: one per destination
        Task cleanup;
        using (c.Enter()) cleanup = RepositoryAccess.ExclusiveAsync(CancellationToken.None);
        var dHas = await d.WaitAsync(Patience);
        await Settle();
        Assert.False(cleanup.IsCompleted); // local_d backs up first
        dHas.Dispose();
        await cleanup.WaitAsync(Patience);
        Assert.Contains(reasons, r => r.Contains("waiting for local_c, earlier in Backups", StringComparison.Ordinal));
    }
}
