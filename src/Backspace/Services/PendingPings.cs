using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace Backspace.Services;

/// <summary>Final pings to Healthchecks.io still unsent for want of a network
/// (U399), kept in <c>pending-pings.json</c>: the program a backup runs in on
/// Windows, and a command line, end with their run, and took the ping they
/// were still trying with them (review, 28 December 2026, U463). Whichever
/// Backspace stays open sends them. One per check: a newer ping replaces it.</summary>
internal sealed class PendingPings(string path)
{
    internal const string FileName = "pending-pings.json";

    internal sealed class Ping
    {
        public string Address { get; set; } = "";
        public string Suffix { get; set; } = "";
        public string? Body { get; set; }
        public DateTime SinceUtc { get; set; }
        public DateTime TriedUtc { get; set; }
    }

    internal static PendingPings ForOwner() => new(Path.Combine(AppPaths.ConfigRoot, FileName));

    /// <summary>Forgets it in every folder the window and the background
    /// service of this Backspace keep theirs in: an old failure kept by one
    /// was sent after the other's newer success (U463).</summary>
    internal static void ForgetEverywhere(string address)
    {
        foreach (var records in MaintenanceRecords.Files())
            new PendingPings(Path.Combine(Path.GetDirectoryName(records)!, FileName)).Forget(address);
    }

    /// <summary>Something waits; no more than a look at the folder.</summary>
    internal bool Any => File.Exists(path);

    internal bool Waits(string address) => Any && Change(pings => pings.Any(p => Same(p.Address, address)));

    internal void Keep(Ping ping) => Change(pings =>
    {
        pings.RemoveAll(p => Same(p.Address, ping.Address));
        pings.Add(ping);
        return true;
    });

    /// <summary>A newer ping of the check is on its way: the one waiting is never sent after it.</summary>
    internal void Forget(string address)
    {
        if (Any) Change(pings => pings.RemoveAll(p => Same(p.Address, address)));
    }

    /// <summary>The pings to try now (<paramref name="address"/>'s only, when
    /// given), noted as tried first, so two Backspaces never send one twice.
    /// Those older than <paramref name="keptFor"/> are dropped.</summary>
    internal IReadOnlyList<Ping> Take(DateTime now, TimeSpan every, TimeSpan keptFor, string? address = null)
    {
        if (!Any) return [];
        return Change(pings =>
        {
            pings.RemoveAll(p => now - p.SinceUtc > keptFor);
            var due = pings.Where(p => (address is null || Same(p.Address, address)) && (now - p.TriedUtc >= every || p.TriedUtc > now)).ToList();
            foreach (var ping in due) ping.TriedUtc = now;
            return due;
        });
    }

    /// <summary>Sent, or refused for good: gone, unless a newer one took its place.</summary>
    internal void Done(Ping ping) => Change(pings => pings.RemoveAll(p => Same(p.Address, ping.Address) && p.SinceUtc == ping.SinceUtc));

    private static bool Same(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    private T Change<T>(Func<List<Ping>, T> change)
    {
        using var transaction = StateFileLock.Acquire(path);
        List<Ping> pings;
        try { pings = File.Exists(path) ? JsonSerializer.Deserialize<List<Ping>>(FileAccessRetry.Get(() => File.ReadAllText(path), path)) ?? [] : []; }
        // Only pings of the last day are in it: started afresh.
        catch (JsonException ex) { AppLogger.For<PendingPings>().Warning(ex, "The pings waiting for the network could not be read"); pings = []; }
        var before = JsonSerializer.Serialize(pings);
        var result = change(pings);
        if (pings.Count == 0) { if (File.Exists(path)) FileAccessRetry.Run(() => File.Delete(path), path); }
        else if (JsonSerializer.Serialize(pings) != before) TestRestoreContext.WriteAtomic(path, pings);
        return result;
    }
}
