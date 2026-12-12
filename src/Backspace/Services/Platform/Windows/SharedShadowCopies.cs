using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Backspace.Services.Platform.Windows;

/// <summary>
/// One shadow copy for the backups that start together (U382). The owner's
/// three backups at 20:00 each made their own shadow copy of C:; Windows holds
/// writes to the drive while it makes one, and the window froze for each
/// (U296). The background service now makes it, through a
/// <see cref="ShadowCopyHolder"/>, and gives the same one to every backup it
/// runs that asks within <see cref="SharedShadowCopy.SharingWindow"/>. It is
/// removed when the last backup reading it lets it go.
///
/// <para>Its backups ask over a pipe only Windows' own account (the service
/// and its backups) can open, and keep the connection while they read:
/// closing it, or ending, lets the shadow copy go.</para>
/// </summary>
internal sealed class SharedShadowCopies
{
    internal interface IShadowCopy : IDisposable
    {
        string Volume { get; }
        string Device { get; }
        DateTime MadeUtc { get; }
        bool Usable { get; }
    }

    internal sealed class Entry(IShadowCopy copy)
    {
        internal readonly IShadowCopy Copy = copy;
        internal int Readers;
    }

    private readonly Func<string, CancellationToken, Task<IShadowCopy>> _make;
    private readonly Func<DateTime> _now;
    private readonly object _gate = new();
    private readonly List<Entry> _entries = [];
    // One made at a time: a backup that waits finds the new one.
    private readonly SemaphoreSlim _making = new(1, 1);

    internal SharedShadowCopies(Func<string, CancellationToken, Task<IShadowCopy>> make, Func<DateTime>? now = null)
    {
        _make = make; _now = now ?? (() => DateTime.UtcNow);
    }

    /// <summary>Shadow copies being read now (tests).</summary>
    internal int Count { get { lock (_gate) return _entries.Count; } }

    internal sealed class Lease : IDisposable
    {
        private SharedShadowCopies? _owner;
        private readonly Entry _entry;
        internal Lease(SharedShadowCopies owner, Entry entry, bool shared) { _owner = owner; _entry = entry; Shared = shared; }
        internal IShadowCopy Copy => _entry.Copy;
        internal bool Shared { get; }
        public void Dispose() => Interlocked.Exchange(ref _owner, null)?.Release(_entry);
    }

    /// <summary>A shadow copy of <paramref name="volume"/>: one made in the
    /// last <see cref="SharedShadowCopy.SharingWindow"/> that Windows still
    /// has, or a new one.</summary>
    internal async Task<Lease> AcquireAsync(string volume, CancellationToken ct)
    {
        await _making.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            lock (_gate)
            {
                var now = _now();
                var recent = _entries.LastOrDefault(e => string.Equals(e.Copy.Volume, volume, StringComparison.OrdinalIgnoreCase)
                    && now - e.Copy.MadeUtc <= SharedShadowCopy.SharingWindow && e.Copy.Usable);
                if (recent is not null) { recent.Readers++; return new Lease(this, recent, shared: true); }
            }
            var copy = await _make(volume, ct).ConfigureAwait(false);
            lock (_gate)
            {
                var entry = new Entry(copy) { Readers = 1 };
                _entries.Add(entry);
                return new Lease(this, entry, shared: false);
            }
        }
        finally { _making.Release(); }
    }

    private void Release(Entry entry)
    {
        bool last;
        lock (_gate)
        {
            last = --entry.Readers == 0;
            if (last) _entries.Remove(entry);
        }
        if (last) entry.Copy.Dispose();
    }

    /// <summary>Lets every shadow copy go (the service stops).</summary>
    internal void Clear()
    {
        List<Entry> all;
        lock (_gate) { all = [.. _entries]; _entries.Clear(); }
        foreach (var entry in all) entry.Copy.Dispose();
    }

    // ───────────────────────── where a source is ─────────────────────────

    /// <summary>The volume holding <paramref name="source"/> ("C:\", or a
    /// drive mounted in a folder) and the source's path below it, or why its
    /// backup makes its own shadow copy instead.</summary>
    internal static (string? Volume, string Below, string? Reason) Locate(string source)
    {
        if (source.StartsWith(@"\\", StringComparison.Ordinal)) return (null, "", "a network folder has no shadow copy here");
        var full = Path.GetFullPath(source);
        var buffer = new StringBuilder(1024);
        if (!GetVolumePathName(full, buffer, buffer.Capacity)) return (null, "", "its drive was not found (" + Marshal.GetLastPInvokeErrorMessage() + ")");
        var volume = buffer.ToString();
        if (!volume.EndsWith('\\')) volume += "\\";
        if (!full.StartsWith(volume, StringComparison.OrdinalIgnoreCase) && !(full + "\\").Equals(volume, StringComparison.OrdinalIgnoreCase))
            return (null, "", "its drive could not be told apart");
        // restic's own shadow copies cover drives mounted inside the source too.
        foreach (var mounted in MountedFolders(volume))
            if (Under(mounted, full)) return (null, "", "another drive is mounted inside it, at " + mounted.TrimEnd('\\'));
        var below = full.Length >= volume.Length ? full[(volume.Length - 1)..] : "\\";
        return (volume, below.Length == 0 ? "\\" : below, null);
    }

    /// <summary>Where the source is in the shadow copy.</summary>
    internal static string Target(string device, string below) => device.TrimEnd('\\') + below;

    private static bool Under(string mounted, string folder)
    {
        var f = folder.TrimEnd('\\') + "\\";
        return mounted.StartsWith(f, StringComparison.OrdinalIgnoreCase) && mounted.Length > f.Length;
    }

    /// <summary>Folders of <paramref name="volume"/> where another drive is mounted.</summary>
    internal static List<string> MountedFolders(string volume)
    {
        var list = new List<string>();
        var name = new StringBuilder(64);
        if (!GetVolumeNameForVolumeMountPoint(volume, name, name.Capacity)) return list;
        var point = new StringBuilder(1024);
        var find = FindFirstVolumeMountPoint(name.ToString(), point, point.Capacity);
        if (find == new IntPtr(-1)) return list;
        try
        {
            do list.Add(volume + point.ToString());
            while (FindNextVolumeMountPoint(find, point, point.Capacity));
        }
        finally { FindVolumeMountPointClose(find); }
        return list;
    }

    // ───────────────────────── the service's pipe ─────────────────────────

    internal const string PipeSuffix = "-shadow-copies";

    /// <summary>Only Windows' own account: the service and its backups.</summary>
    internal const string PipeSecurity = "O:SYG:SYD:P(A;;GA;;;SY)";

    internal sealed class Request { public List<string>? Paths { get; set; } }
    internal sealed class Reply
    {
        public List<string[]>? Maps { get; set; }
        public DateTime MadeUtc { get; set; }
        public bool Shared { get; set; }
        public string? Error { get; set; }
    }

    /// <summary>Serves the service's backups until <paramref name="stop"/>.</summary>
    internal async Task ServeAsync(string serviceName, string serviceSid, CancellationToken stop)
    {
        var name = serviceName + PipeSuffix;
        var serving = new List<Task>();
        var first = true;
        try
        {
            while (!stop.IsCancellationRequested)
            {
                NamedPipeServerStream listener;
                try { listener = BackupServicePipe.CreateListener(name, serviceSid, serviceSid, first, instances: 64, descriptor: PipeSecurity); }
                catch (Exception ex) when (ex is IOException or Win32Exception or UnauthorizedAccessException)
                {
                    AppLogger.For<SharedShadowCopies>().Warning(ex, "The shared shadow copy pipe could not be opened yet; trying again");
                    await Task.Delay(TimeSpan.FromSeconds(5), stop).ConfigureAwait(false);
                    continue;
                }
                first = false;
                try { await listener.WaitForConnectionAsync(stop).ConfigureAwait(false); }
                catch (Exception ex) when (ex is IOException or OperationCanceledException)
                {
                    listener.Dispose();
                    if (stop.IsCancellationRequested) break;
                    await Task.Delay(100, stop).ConfigureAwait(false);
                    continue;
                }
                serving.Add(Task.Run(() => ServeOneAsync(listener, stop), CancellationToken.None));
                serving.RemoveAll(t => t.IsCompleted);
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        finally
        {
            try { await Task.WhenAll(serving).WaitAsync(TimeSpan.FromSeconds(30), CancellationToken.None).ConfigureAwait(false); }
            catch (Exception) { }
            Clear();
        }
    }

    /// <summary>One backup's request: answered, then held until it closes.</summary>
    internal async Task ServeOneAsync(Stream pipe, CancellationToken stop)
    {
        var leases = new List<Lease>();
        try
        {
            using (pipe)
            {
                var request = JsonSerializer.Deserialize<Request>(await BackupServicePipe.ReadMessageAsync(pipe, TimeSpan.FromSeconds(10), stop).ConfigureAwait(false));
                var reply = new Reply { Maps = [] };
                try
                {
                    foreach (var source in (request?.Paths ?? []).Distinct(StringComparer.OrdinalIgnoreCase))
                    {
                        var (volume, below, reason) = Locate(source);
                        if (volume is null) throw new IOException(source + ": " + reason + ".");
                        var lease = await AcquireAsync(volume, stop).ConfigureAwait(false);
                        leases.Add(lease);
                        reply.Maps.Add([source, Target(lease.Copy.Device, below)]);
                    }
                    if (leases.Count == 0) throw new IOException("No folder was given.");
                    reply.MadeUtc = leases.Min(l => l.Copy.MadeUtc);
                    reply.Shared = leases.Any(l => l.Shared);
                }
                catch (Exception ex) when (ex is IOException or VssException or InvalidOperationException or UnauthorizedAccessException or ArgumentException)
                {
                    reply = new Reply { Error = ex.Message };
                    foreach (var lease in leases) lease.Dispose();
                    leases.Clear();
                }
                await BackupServicePipe.WriteMessageAsync(pipe, JsonSerializer.SerializeToUtf8Bytes(reply), TimeSpan.FromSeconds(10), stop).ConfigureAwait(false);
                if (leases.Count == 0) return;
                // Held until the backup closes the connection, or ends.
                var sink = new byte[64];
                while (await pipe.ReadAsync(sink, stop).ConfigureAwait(false) > 0) { }
            }
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or JsonException or InvalidDataException or UnauthorizedAccessException)
        { if (!stop.IsCancellationRequested) AppLogger.For<SharedShadowCopies>().Warning(ex, "A shared shadow copy request ended early"); }
        finally { foreach (var lease in leases) lease.Dispose(); }
    }

    /// <summary>The service's maker: one holder at a time across Backspace
    /// (<see cref="VssSnapshotGate"/>), as restic's own shadow copies take turns.</summary>
    internal static Func<string, CancellationToken, Task<IShadowCopy>> HolderMaker(string executable)
        => async (volume, ct) =>
        {
            using var turn = await VssSnapshotGate.AcquireAsync("shared shadow copy", null, ct).ConfigureAwait(false);
            return await ShadowCopyHolder.StartAsync(executable, volume, ct).ConfigureAwait(false);
        };

    // ───────────────────────── a backup's side ─────────────────────────

    /// <summary>What a service's backup asks with (set by the worker).</summary>
    internal sealed class Client(string serviceName) : ISharedShadowCopies
    {
        public async Task<SharedShadowCopy> OpenAsync(string sourcePath, CancellationToken ct)
        {
            NamedPipeClientStream pipe;
            try { pipe = await BackupServicePipe.ConnectAsync(serviceName + PipeSuffix, SystemService.LocalSystemSid, TimeSpan.FromSeconds(15), ct).ConfigureAwait(false); }
            catch (Exception ex) when (ex is Win32Exception or UnauthorizedAccessException or System.Security.SecurityException
                or OperationCanceledException && !ct.IsCancellationRequested)
            { throw new IOException("The background service's shadow copies could not be reached: " + ex.Message, ex); }
            return await AskAsync(pipe, sourcePath, ct).ConfigureAwait(false);
        }

        /// <summary>Asks over <paramref name="pipe"/>, which then holds the
        /// shadow copy until the answer is disposed.</summary>
        internal static async Task<SharedShadowCopy> AskAsync(Stream pipe, string sourcePath, CancellationToken ct)
        {
            try
            {
                await BackupServicePipe.WriteMessageAsync(pipe, JsonSerializer.SerializeToUtf8Bytes(new Request { Paths = [sourcePath] }),
                    TimeSpan.FromSeconds(10), ct).ConfigureAwait(false);
                // Making one waits its turn and may take minutes (restic gives it 30).
                using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
                limit.CancelAfter(ShadowCopyHolder.MakeTimeout + TimeSpan.FromMinutes(5));
                Reply? reply;
                try { reply = JsonSerializer.Deserialize<Reply>(await BackupServicePipe.ReadMessageAsync(pipe, Timeout.InfiniteTimeSpan, limit.Token).ConfigureAwait(false)); }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested) { throw new IOException("The background service did not make the shadow copy in time."); }
                catch (EndOfStreamException) { throw new IOException("The background service ended the request without an answer."); }
                if (reply?.Maps is not { Count: > 0 } maps) throw new IOException(reply?.Error ?? "The background service made no shadow copy.");
                return new SharedShadowCopy(maps.Where(m => m.Length == 2).Select(m => (m[0], m[1])).ToList(), reply.MadeUtc, reply.Shared, pipe);
            }
            catch { pipe.Dispose(); throw; }
        }
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)] private static extern bool GetVolumePathName(string path, StringBuilder volume, int length);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)] private static extern bool GetVolumeNameForVolumeMountPoint(string mountPoint, StringBuilder name, int length);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr FindFirstVolumeMountPoint(string volume, StringBuilder mountPoint, int length);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)] private static extern bool FindNextVolumeMountPoint(IntPtr find, StringBuilder mountPoint, int length);
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)] private static extern bool FindVolumeMountPointClose(IntPtr find);
}
