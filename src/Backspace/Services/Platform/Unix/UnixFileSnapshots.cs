using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace Backspace.Services.Platform.Unix;

/// <summary>
/// Snapshots of open files on Linux and macOS (U338; owner, 7 December 2026:
/// "Go for both. The threat model is the same than on Windows"), as shadow
/// copies do on Windows: a backup reads its files from a read-only snapshot
/// taken as it starts, so a file that changes meanwhile is saved whole, as it was.
/// <list type="bullet">
/// <item>Linux: a btrfs snapshot of the subvolume (Fedora's and openSUSE's
/// default), a ZFS snapshot of the dataset (Ubuntu's ZFS install, Proxmox,
/// NixOS), or an LVM snapshot of the logical volume (ext4, xfs). These are
/// what Linux backup tools use (Timeshift and Snapper: btrfs and LVM;
/// zfs-auto-snapshot and Sanoid: ZFS). ext4 and xfs without LVM, Ubuntu's
/// and Debian's default, have none of their own: they are snapshotted through
/// Veeam's open-source blksnap kernel module (<see cref="Blksnap"/>), which
/// Settings installs on request (<see cref="BlksnapInstaller"/>). Without it
/// their files are read as they are, and the run says so.</item>
/// <item>macOS: an APFS snapshot (as Time Machine makes) of the volume.</item>
/// </list>
/// Making and mounting snapshots needs root: a small helper, this same program
/// with <see cref="HelperArgument"/>, runs as root beside the background
/// service and is set up with it (<see cref="UnixBackgroundService"/>). It
/// listens on a socket only the owner can reach. A backup asks it for a
/// snapshot of its source and keeps the connection open while restic reads;
/// the snapshot is removed when the connection closes, even if the backup
/// crashed. restic reads the snapshot in place of the source and records the
/// source's own paths (engine/restic patch 0005, <c>--snapshot-map</c>).
/// </summary>
internal static class UnixFileSnapshots
{
    internal const string HelperArgument = "--snapshot-helper";

    /// <summary>Test-only: the helper's folder (tests run their own helper).</summary>
    internal static string? RunDirectoryOverride;

    /// <summary>The helper's folder: its socket (owner only) and the snapshots' mounts.</summary>
    internal static string RunDirectory(string executable)
        => RunDirectoryOverride ?? (OperatingSystem.IsMacOS() ? "/private/var/run/" : "/run/") + UnixBackgroundService.Name(executable, mac: false);

    internal static string SocketPath(string executable) => Path.Combine(RunDirectory(executable), "socket", "snapshots.sock");
    internal static string MountRoot(string executable) => Path.Combine(RunDirectory(executable), "mnt");

    /// <summary>Where btrfs snapshots are made, at the top of the filesystem.</summary>
    internal const string BtrfsFolder = ".backspace-snapshots";

    /// <summary>This copy, as its helper knows it. Tests set it to the program
    /// their helper serves.</summary>
    internal static string? Program = Environment.ProcessPath;

    /// <summary>Whether this copy's helper is listening (it is set up with
    /// the background service).</summary>
    internal static bool Reachable(string? executable)
        => !string.IsNullOrEmpty(executable) && (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())
           && File.Exists(SocketPath(executable));

    /// <summary>After an update the helper ends and the system starts the new
    /// version some ten seconds later: a backup resumed meanwhile waits for
    /// it, instead of reading files as they are and asking for administrator
    /// access it has (U463).</summary>
    internal static async Task WaitForHelperAsync(string? executable, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(executable) || !(OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())) return;
        if (!Reachable(executable) && !File.Exists(UnixBackgroundService.HelperDefinitionPath(executable, OperatingSystem.IsMacOS()))) return;
        // Not there a moment ago either: it doesn't come back by itself.
        if (Environment.TickCount64 - Interlocked.Read(ref s_gaveUp) is >= 0 and < 600_000 && s_gaveUp != 0) return;
        for (var waited = System.Diagnostics.Stopwatch.StartNew(); waited.Elapsed < HelperWait; await Task.Delay(500, ct).ConfigureAwait(false))
        {
            if (!Reachable(executable)) continue;
            using var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            try { await socket.ConnectAsync(new UnixDomainSocketEndPoint(SocketPath(executable)), ct).ConfigureAwait(false); return; }
            // Its socket is there and nothing listens: it ended a moment ago.
            catch (SocketException ex) when (ex.SocketErrorCode is SocketError.ConnectionRefused or SocketError.AddressNotAvailable or SocketError.ConnectionReset or SocketError.NotSocket) { }
            catch (SocketException) { return; }
        }
        Interlocked.Exchange(ref s_gaveUp, Environment.TickCount64);
    }

    private static long s_gaveUp;

    internal static TimeSpan HelperWait = TimeSpan.FromSeconds(60);

    // ───────────────────────── the backup's side ─────────────────────────

    /// <summary>What a snapshot of a source gave: restic's options, and what
    /// is read as it is (a filesystem without snapshots, a disk inside the source).</summary>
    internal sealed class Session : IDisposable
    {
        private readonly Socket? _socket;
        internal Session(Socket? socket, IReadOnlyList<(string Source, string Target)> maps, IReadOnlyList<string> notes, IReadOnlyList<string> errors, string mountRoot,
            bool shared = false, DateTime madeUtc = default)
        {
            _socket = socket; Maps = maps; Notes = notes; Errors = errors; MountRoot = mountRoot; Shared = shared; MadeUtc = madeUtc;
        }
        /// <summary>Made for a backup that started with this one (U382).</summary>
        internal bool Shared { get; }
        /// <summary>When the oldest snapshot read was made.</summary>
        internal DateTime MadeUtc { get; }
        internal IReadOnlyList<(string Source, string Target)> Maps { get; }
        /// <summary>Parts read as they are because they can't be snapshotted.</summary>
        internal IReadOnlyList<string> Notes { get; }
        /// <summary>Snapshots that should have worked and failed.</summary>
        internal IReadOnlyList<string> Errors { get; }
        internal string MountRoot { get; }
        /// <summary>Whether any of the source is read from a snapshot.</summary>
        internal bool Snapshotted => Maps.Any(m => m.Source != m.Target);

        /// <summary>restic's options: each mapped folder, and the snapshots'
        /// own mounts left out where the source includes them.</summary>
        internal IEnumerable<string> Flags
        {
            get
            {
                foreach (var (source, target) in Maps) { yield return "--snapshot-map"; yield return Escape(source) + "=" + Escape(target); }
                // The snapshots themselves, where the source shows them: their
                // mounts, and btrfs's folder at the top of the filesystem.
                if (Maps.Count > 0) { yield return "--exclude"; yield return MountRoot; yield return "--exclude"; yield return BtrfsFolder; }
                // A snapshot made earlier for another backup: dated when it was made (U382).
                if (Shared && MadeUtc != default)
                {
                    yield return "--time";
                    yield return MadeUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
                }
            }
        }

        /// <summary>Why the snapshot stopped being readable while it was read,
        /// or null: asked when files could not be read.</summary>
        internal async Task<string?> FailureAsync()
        {
            if (_socket is null) return null;
            try
            {
                using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(30));
                await _socket.SendAsync("?\n"u8.ToArray(), SocketFlags.None, limit.Token).ConfigureAwait(false);
                return await ReadLineAsync(_socket, limit.Token).ConfigureAwait(false) is { } line
                    && JsonSerializer.Deserialize<Reply>(line)?.Errors is { Count: > 0 } errors ? string.Join(" ", errors) : null;
            }
            catch (Exception ex) when (ex is SocketException or ObjectDisposedException or JsonException or IOException or OperationCanceledException) { return null; }
        }

        /// <summary>Closing the connection removes the snapshot.</summary>
        public void Dispose()
        {
            try { _socket?.Shutdown(SocketShutdown.Both); } catch (SocketException) { } catch (ObjectDisposedException) { }
            _socket?.Dispose();
        }
    }

    /// <summary>restic's <c>--snapshot-map</c> writes '=' and '\' in a path as '\=' and '\\'.</summary>
    internal static string Escape(string path) => path.Replace("\\", "\\\\").Replace("=", "\\=");

    /// <summary>Asks this copy's helper for a snapshot of <paramref name="source"/>.
    /// Throws <see cref="IOException"/> when the helper can't be reached or answered nothing.</summary>
    internal static async Task<Session> OpenAsync(string executable, string source, CancellationToken ct)
    {
        var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        try
        {
            await socket.ConnectAsync(new UnixDomainSocketEndPoint(SocketPath(executable)), ct).ConfigureAwait(false);
            var request = JsonSerializer.Serialize(new Request { Paths = [source] }) + "\n";
            await socket.SendAsync(Encoding.UTF8.GetBytes(request), SocketFlags.None, ct).ConfigureAwait(false);
            // Making a snapshot takes seconds (LVM freezes the filesystem briefly).
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
            limit.CancelAfter(TimeSpan.FromMinutes(5));
            var line = await ReadLineAsync(socket, limit.Token).ConfigureAwait(false)
                ?? throw new IOException("The snapshot helper closed the connection without answering.");
            var reply = JsonSerializer.Deserialize<Reply>(line) ?? throw new IOException("The snapshot helper's answer was empty.");
            var maps = (reply.Maps ?? []).Where(m => m.Length == 2).Select(m => (m[0], m[1])).ToList();
            return new Session(socket, maps, reply.Notes ?? [], reply.Errors ?? [], MountRoot(executable), reply.Shared, reply.MadeUtc);
        }
        catch (Exception ex) when (ex is SocketException or JsonException or OperationCanceledException && !ct.IsCancellationRequested)
        {
            socket.Dispose();
            throw new IOException(ex is OperationCanceledException ? "The snapshot helper didn't answer within 5 minutes." : "The snapshot helper couldn't be reached: " + ex.Message, ex);
        }
        catch { socket.Dispose(); throw; }
    }

    private static async Task<string?> ReadLineAsync(Socket socket, CancellationToken ct)
    {
        var buffer = new List<byte>();
        var chunk = new byte[4096];
        while (true)
        {
            var n = await socket.ReceiveAsync(chunk, SocketFlags.None, ct).ConfigureAwait(false);
            if (n == 0) return buffer.Count == 0 ? null : Encoding.UTF8.GetString(buffer.ToArray());
            for (var i = 0; i < n; i++)
            {
                if (chunk[i] == (byte)'\n') return Encoding.UTF8.GetString(buffer.ToArray());
                buffer.Add(chunk[i]);
            }
            if (buffer.Count > 1 << 20) throw new IOException("The snapshot request was too long.");
        }
    }

    internal sealed class Request { public List<string>? Paths { get; set; } }
    internal sealed class Reply
    {
        public List<string[]>? Maps { get; set; }
        public List<string>? Notes { get; set; }
        public List<string>? Errors { get; set; }
        public bool Shared { get; set; }
        public DateTime MadeUtc { get; set; }
    }

    /// <summary>Whether a snapshot of this folder is possible here, as far as
    /// a program without root can tell: on Linux btrfs, or ext4 and xfs on
    /// LVM; on macOS APFS. Decides whether the run asks for administrator access.</summary>
    internal static bool Possible(string path)
    {
        try
        {
            if (OperatingSystem.IsLinux())
            {
                var real = RealPath(path);
                var mount = LinuxMount.Containing(LinuxMount.Read(), real);
                if (mount is null) return false;
                if (mount.Type is "btrfs" or "zfs") return true;
                return mount.Type is "ext4" or "ext3" or "ext2" or "xfs" && (IsLvm(mount.Source) || Blksnap.Available());
            }
            if (OperatingSystem.IsMacOS())
                return MacMount.Containing(MacMount.Read(), RealPath(path)) is { Type: "apfs" } m && m.MountPoint != "/";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        return false;
    }

    /// <summary>Linux: whether the block device is an LVM logical volume
    /// (device mapper, uuid "LVM-…"), readable without root.</summary>
    internal static bool IsLvm(string device)
    {
        try
        {
            var real = RealPath(device);
            if (!real.StartsWith("/dev/dm-", StringComparison.Ordinal)) return false;
            return File.ReadAllText("/sys/block/" + Path.GetFileName(real) + "/dm/uuid").StartsWith("LVM-", StringComparison.Ordinal);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    /// <summary>The path with every symbolic link resolved, as realpath(3).</summary>
    internal static string RealPath(string path)
    {
        var parts = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        var current = "/";
        var hops = 0;
        var queue = new Queue<string>(parts);
        while (queue.Count > 0)
        {
            var part = queue.Dequeue();
            if (part == ".") continue;
            if (part == "..") { current = Path.GetDirectoryName(current.TrimEnd('/')) ?? "/"; if (current.Length == 0) current = "/"; continue; }
            var next = current == "/" ? "/" + part : current + "/" + part;
            var info = new FileInfo(next);
            if (info.LinkTarget is { } target)
            {
                if (++hops > 40) throw new IOException("Too many symbolic links: " + path);
                var rest = queue.ToArray();
                queue.Clear();
                foreach (var p in target.Split('/', StringSplitOptions.RemoveEmptyEntries).Concat(rest)) queue.Enqueue(p);
                if (target.StartsWith('/')) current = "/";
                continue;
            }
            current = next;
        }
        return current;
    }

    // ───────────────────────── mounts ─────────────────────────

    internal sealed record LinuxMount(string MountPoint, string Root, string Type, string Source)
    {
        /// <summary>/proc/self/mountinfo: id, parent, major:minor, root,
        /// mount point, options, optional fields, "-", type, source, options.</summary>
        internal static List<LinuxMount> Parse(string text)
        {
            var list = new List<LinuxMount>();
            foreach (var line in text.Split('\n'))
            {
                var fields = line.Split(' ');
                var dash = Array.IndexOf(fields, "-");
                if (fields.Length < 7 || dash < 6 || dash + 2 >= fields.Length) continue;
                list.Add(new LinuxMount(Unescape(fields[4]), Unescape(fields[3]), fields[dash + 1], Unescape(fields[dash + 2])));
            }
            return list;
        }

        internal static List<LinuxMount> Read() => Parse(File.ReadAllText("/proc/self/mountinfo"));

        /// <summary>The mount a path is on: the last one listed at its
        /// deepest mount point (a later mount hides an earlier one).</summary>
        internal static LinuxMount? Containing(IEnumerable<LinuxMount> mounts, string path)
            => mounts.Where(m => Under(path, m.MountPoint)).Select((m, i) => (m, i))
                .OrderByDescending(x => x.m.MountPoint.Length).ThenByDescending(x => x.i).Select(x => x.m).FirstOrDefault();

        /// <summary>mountinfo writes space, tab, newline and backslash as \ooo.</summary>
        internal static string Unescape(string s) => Regex.Replace(s, @"\\([0-7]{3})",
            m => ((char)Convert.ToInt32(m.Groups[1].Value, 8)).ToString());
    }

    internal sealed record MacMount(string Device, string MountPoint, string Type)
    {
        private static readonly Regex Line = new(@"^(.+?) on (.+) \(([^,)]+)", RegexOptions.CultureInvariant);

        /// <summary>mount(8)'s list: "/dev/disk3s5 on /System/Volumes/Data (apfs, local, …)".</summary>
        internal static List<MacMount> Parse(string text)
            => text.Split('\n').Select(l => Line.Match(l)).Where(m => m.Success)
                .Select(m => new MacMount(m.Groups[1].Value, m.Groups[2].Value, m.Groups[3].Value)).ToList();

        internal static List<MacMount> Read()
        {
            var (code, output) = UnixBackgroundService.Run("/sbin/mount");
            return code == 0 ? Parse(output) : [];
        }

        /// <summary>The volume holding a path. The firmlinked folders of the
        /// data volume (/Users, /Applications, /private/var, …) appear at the
        /// top of the system volume but are on /System/Volumes/Data.</summary>
        internal static MacMount? Containing(IReadOnlyList<MacMount> mounts, string path)
        {
            var direct = mounts.Where(m => Under(path, m.MountPoint)).OrderByDescending(m => m.MountPoint.Length).FirstOrDefault();
            if (direct is { MountPoint: "/" } && mounts.FirstOrDefault(m => m.MountPoint == DataVolume) is { } data && FirmLinked(path))
                return data;
            return direct;
        }

        internal const string DataVolume = "/System/Volumes/Data";

        /// <summary>Whether a path is below one of the data volume's firmlinks
        /// (/usr/share/firmlinks: "/Users	Users").</summary>
        internal static bool FirmLinked(string path, string? firmlinks = null)
        {
            try
            {
                firmlinks ??= File.ReadAllText("/usr/share/firmlinks");
                return firmlinks.Split('\n').Select(l => l.Split('\t')[0].Trim()).Where(l => l.StartsWith('/'))
                    .Any(link => Under(path, link));
            }
            catch (IOException) { return false; }
        }
    }

    /// <summary>Whether <paramref name="path"/> is <paramref name="folder"/> or below it.</summary>
    internal static bool Under(string path, string folder)
        => folder == "/" || path == folder || path.StartsWith(folder.TrimEnd('/') + "/", StringComparison.Ordinal);

    /// <summary>The path of <paramref name="path"/> relative to <paramref name="folder"/>, "" for itself.</summary>
    internal static string Below(string path, string folder)
        => path == folder ? "" : folder == "/" ? path : path[folder.TrimEnd('/').Length..];

    /// <summary><paramref name="folder"/> followed by a <see cref="Below"/> part.</summary>
    internal static string Join(string folder, string below)
        => below.Length == 0 ? folder : folder.TrimEnd('/') + below;

    // ───────────────────────── the helper (root) ─────────────────────────

    /// <summary>The helper: runs as root until the system stops it, serving
    /// the owner's backups. <paramref name="executable"/> names this copy
    /// (its folder under /run), as the backups compute it from their own path.</summary>
    internal static int Host(string owner, string executable)
    {
        if (!executable.StartsWith('/')) throw new ArgumentException("The program's path must be absolute.");
        Environment.SetEnvironmentVariable("PATH", "/usr/local/sbin:/usr/local/bin:/usr/sbin:/usr/bin:/sbin:/bin");
        NativeLibraryCopies.RemoveUnused();
        var helper = new Helper(executable, owner, Console.Error.WriteLine);
        using var stop = new CancellationTokenSource();
        using var term = PosixSignalRegistration.Create(PosixSignal.SIGTERM, c => { c.Cancel = true; stop.Cancel(); });
        using var interrupt = PosixSignalRegistration.Create(PosixSignal.SIGINT, c => { c.Cancel = true; stop.Cancel(); });
        try { helper.RunAsync(stop.Token).GetAwaiter().GetResult(); }
        catch (OperationCanceledException) { }
        return 0;
    }

    internal sealed class Helper(string executable, string owner, Action<string> log)
    {
        private readonly object _gate = new();
        private readonly HashSet<string> _active = new(StringComparer.Ordinal);
        private int _sessions;
        // Snapshots backups read now, shared with the backups that start within
        // SharedShadowCopy.SharingWindow (U382), under _gate.
        private readonly List<Made> _shared = [];

        /// <summary>Sessions, and the sessions whose snapshots another still reads:
        /// the leftovers' cleanup keeps what carries their names.</summary>
        private IEnumerable<string> ActiveIds => _active.Concat(_shared.Select(m => m.Creator));

        /// <summary>A snapshot (or the mount it is made on) that backups read,
        /// removed when the last lets it go (U382).</summary>
        internal sealed class Made(string key, string creator, Stack<(string, Func<(int, string)>)> saved, Made? outer)
        {
            internal readonly string Key = key;
            internal readonly string Creator = creator;
            internal object? Value;
            /// <summary>Why it can't be read any more, or null.</summary>
            internal Func<string?>? Broken;
            internal string? Check;
            internal DateTime MadeUtc;
            internal int Readers;
            internal readonly Stack<(string, Func<(int, string)>)> Undo = new();
            /// <summary>What it was made on (a btrfs snapshot, on its filesystem's top mounted).</summary>
            internal readonly List<Made> On = [];
            internal readonly Stack<(string, Func<(int, string)>)> Saved = saved;
            internal readonly Made? Outer = outer;
        }
        /// <summary>A snapshot is only read: a removable disk's programs that
        /// run as root, and its device files, must not start working because
        /// its snapshot is mounted here without the disk's own limits.</summary>
        internal const string Unprivileged = "nosuid,nodev";
        private readonly string _prefix = "bs" + UnixBackgroundService.Name(executable, mac: false)["backspace-".Length..];

        internal static TimeSpan ProgramLookedAtEvery = TimeSpan.FromSeconds(30);

        internal async Task RunAsync(CancellationToken ct)
        {
            var run = RunDirectory(executable);
            var socketDir = Path.GetDirectoryName(SocketPath(executable))!;
            var mnt = MountRoot(executable);
            Directory.CreateDirectory(run);
            File.SetUnixFileMode(run, (UnixFileMode)0b111_101_101);
            Directory.CreateDirectory(mnt);
            // The owner reads the snapshots, other accounts don't: what keeps
            // them out of a disk (the folder it is mounted under) isn't above
            // its snapshot here.
            var (known, group) = Cmd("id", "-g", owner);
            if (known == 0 && Cmd("chgrp", group.Trim(), mnt).Code == 0) File.SetUnixFileMode(mnt, (UnixFileMode)0b111_101_000);
            else File.SetUnixFileMode(mnt, (UnixFileMode)0b111_101_101);
            UnmountLeftovers(mnt);
            if (OperatingSystem.IsLinux()) RemoveBlockSnapshotsLeft();
            // Kept when there: the background service's own socket is beside
            // this one (U332). Made the owner's, only theirs, each time.
            if (File.GetAttributes(run).HasFlag(FileAttributes.ReparsePoint)) throw new IOException(run + " is a link");
            if (Directory.Exists(socketDir) && new DirectoryInfo(socketDir).LinkTarget is not null) Directory.Delete(socketDir);
            Directory.CreateDirectory(socketDir);
            Check(Cmd("chown", owner, socketDir), "chown");
            File.SetUnixFileMode(socketDir, (UnixFileMode)0b111_000_000);
            // Made under another name, in this folder only root changes, and
            // given to the owner before it appears under its own: a client
            // never finds it still root's, and nothing can be put in its place
            // while it is given away.
            var making = Path.Combine(run, "snapshots.sock.new");
            foreach (var stale in new[] { SocketPath(executable), SocketPath(executable) + ".new", making })
                if (File.Exists(stale)) File.Delete(stale);
            using var listener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            listener.Bind(new UnixDomainSocketEndPoint(making));
            Check(Cmd("chown", owner, making), "chown");
            File.SetUnixFileMode(making, (UnixFileMode)0b110_000_000);
            listener.Listen(16);
            File.Move(making, SocketPath(executable));
            log($"Snapshot helper listening for {owner} at {SocketPath(executable)}");
            var serving = new List<Task>();
            try
            {
                DateTime Stamp() { try { return File.GetLastWriteTimeUtc(executable); } catch (IOException) { return default; } }
                var started = Stamp();
                Task<Socket>? next = null;
                while (!ct.IsCancellationRequested)
                {
                    next ??= listener.AcceptAsync(ct).AsTask();
                    if (await Task.WhenAny(next, Task.Delay(ProgramLookedAtEvery, ct)).ConfigureAwait(false) != next)
                    {
                        // Backspace was updated: the system starts the new
                        // version, as it does the background service; not
                        // while a backup reads a snapshot (U463).
                        serving.RemoveAll(t => t.IsCompleted);
                        if (serving.Count > 0 || Stamp() == started) continue;
                        log("Backspace was updated; the snapshot helper restarts with the new version");
                        break;
                    }
                    var client = await next.ConfigureAwait(false);
                    next = null;
                    serving.Add(Task.Run(() => ServeAsync(client, ct), CancellationToken.None));
                    serving.RemoveAll(t => t.IsCompleted);
                }
            }
            finally
            {
                try { await Task.WhenAll(serving).WaitAsync(TimeSpan.FromSeconds(60), CancellationToken.None).ConfigureAwait(false); }
                catch (Exception) { }
                try { File.Delete(SocketPath(executable)); } catch (IOException) { }
            }
        }

        private async Task ServeAsync(Socket client, CancellationToken ct)
        {
            var undo = new Stack<(string What, Func<(int Code, string Output)> Step)>();
            var holding = new List<Made>();
            var id = Interlocked.Increment(ref _sessions).ToString(CultureInfo.InvariantCulture) + "-" + Environment.TickCount64.ToString("x", CultureInfo.InvariantCulture);
            try
            {
                using (client)
                {
                    var line = await ReadLineAsync(client, ct).ConfigureAwait(false);
                    if (line is null) return;
                    var request = JsonSerializer.Deserialize<Request>(line);
                    Reply reply;
                    lock (_gate) { _active.Add(id); reply = Create(request?.Paths ?? [], id, undo, holding); }
                    await client.SendAsync(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(reply) + "\n"), SocketFlags.None, ct).ConfigureAwait(false);
                    // Held until the backup closes the connection.
                    var sink = new byte[256];
                    while (await client.ReceiveAsync(sink, SocketFlags.None, ct).ConfigureAwait(false) > 0)
                    {
                        // Asked whether what it reads is still good.
                        var broken = new Reply { Errors = holding.Select(m => m.Broken?.Invoke()).OfType<string>().Distinct().ToList() };
                        await client.SendAsync(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(broken) + "\n"), SocketFlags.None, ct).ConfigureAwait(false);
                    }
                }
            }
            catch (Exception ex) when (ex is SocketException or JsonException or IOException or OperationCanceledException) { log("Snapshot session " + id + ": " + ex.Message); }
            finally
            {
                lock (_gate)
                {
                    while (undo.Count > 0)
                    {
                        var (what, step) = undo.Pop();
                        var (code, output) = step();
                        if (code != 0) log($"Removing the snapshot ({what}) failed: {output.Trim()}");
                    }
                    for (var i = holding.Count - 1; i >= 0; i--) Release(holding[i]);
                    _active.Remove(id);
                }
            }
        }

        /// <summary>Snapshots for each path, recorded in <paramref name="undo"/>.</summary>
        internal Reply Create(IReadOnlyList<string> paths, string id, Stack<(string, Func<(int, string)>)> undo, List<Made>? holding = null)
        {
            var maps = new List<string[]>(); var notes = new List<string>(); var errors = new List<string>();
            var context = new Context(id, undo, notes, errors, holding ?? []);
            foreach (var source in paths.Distinct(StringComparer.Ordinal))
            {
                if (!source.StartsWith('/') || !(Directory.Exists(source) || File.Exists(source)))
                { notes.Add($"{source} isn't a folder on this computer, so it isn't snapshotted."); continue; }
                if (new FileInfo(source).LinkTarget is not null)
                { notes.Add($"{source} is a link, read as it is."); continue; }
                try
                {
                    var real = RealPath(source);
                    if (OperatingSystem.IsMacOS()) MacSnapshot(source, real, maps, context);
                    else LinuxSnapshot(source, real, maps, context);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
                { errors.Add($"The snapshot of {source} failed: {ex.Message}"); }
            }
            var read = context.Holding.Count > 0 ? context.Holding.Min(m => m.MadeUtc) : DateTime.UtcNow;
            return new Reply { Maps = maps, Notes = notes, Errors = errors, Shared = context.Shared, MadeUtc = read };
        }

        private sealed class Context(string id, Stack<(string, Func<(int, string)>)> undo, List<string> notes, List<string> errors, List<Made> holding)
        {
            internal readonly string Id = id;
            internal Stack<(string, Func<(int, string)>)> Undo = undo;
            internal readonly List<string> Notes = notes;
            internal readonly List<string> Errors = errors;
            /// <summary>Shared snapshots this session reads.</summary>
            internal readonly List<Made> Holding = holding;
            /// <summary>The one being made: what it is made on goes with it.</summary>
            internal Made? Making;
            /// <summary>Reads one made for another backup.</summary>
            internal bool Shared;
            internal int Count;
            /// <summary>Nested subvolumes read as they are, being too many.</summary>
            internal int Live;
            internal readonly Dictionary<string, string?> Made = new(StringComparer.Ordinal);
            internal string Next() => Id + "-" + (++Count).ToString(CultureInfo.InvariantCulture);
        }

        // ── shared snapshots (U382) ──

        /// <summary>One made for <paramref name="key"/> in the last
        /// <see cref="SharedShadowCopy.SharingWindow"/> that another backup
        /// still reads, now read by this one too.</summary>
        private Made? Reuse(string key, Context c)
        {
            var now = DateTime.UtcNow;
            var made = _shared.LastOrDefault(m => m.Key == key && now - m.MadeUtc <= SharedShadowCopy.SharingWindow
                && (m.Check is null || Directory.Exists(m.Check)));
            if (made is null) return null;
            made.Readers++;
            Hold(made, c);
            c.Shared = true;
            return made;
        }

        private static void Hold(Made made, Context c)
        {
            if (c.Making is { } outer) outer.On.Add(made); else c.Holding.Add(made);
        }

        /// <summary>Its steps to remove it are kept with it from here.</summary>
        private static Made Begin(string key, Context c)
        {
            var made = new Made(key, c.Id, c.Undo, c.Making);
            c.Undo = made.Undo;
            c.Making = made;
            return made;
        }

        private void Done(Made made, Context c, object value, string check)
        {
            made.Value = value; made.Check = check; made.MadeUtc = DateTime.UtcNow; made.Readers = 1;
            c.Undo = made.Saved; c.Making = made.Outer;
            Hold(made, c);
            _shared.Add(made);
        }

        /// <summary>Not shared after all (failed, or nothing to read): its steps
        /// go back to the session, before what it was made on.</summary>
        private static void Abandon(Made made, Context c)
        {
            c.Undo = made.Saved; c.Making = made.Outer;
            foreach (var step in made.Undo.Reverse()) c.Undo.Push(step);
            foreach (var on in made.On) Hold(on, c);
        }

        private void Release(Made made)
        {
            if (--made.Readers > 0) return;
            _shared.Remove(made);
            while (made.Undo.Count > 0)
            {
                var (what, step) = made.Undo.Pop();
                var (code, output) = step();
                if (code != 0) log($"Removing the snapshot ({what}) failed: {output.Trim()}");
            }
            for (var i = made.On.Count - 1; i >= 0; i--) Release(made.On[i]);
        }

        // ── Linux ──

        private void LinuxSnapshot(string source, string real, List<string[]> maps, Context c)
        {
            var mounts = LinuxMount.Read();
            var mount = LinuxMount.Containing(mounts, real) ?? throw new IOException("its filesystem wasn't found");
            var root = LinuxRoot(mount, real, c);
            if (root is { } r) maps.Add([source, Join(r.Snapshot, Below(real, r.Live))]);
            foreach (var (live, snapshot) in root?.Nested ?? [])
                if (Under(live, real) && live != real) maps.Add([Join(source, Below(live, real)), snapshot]);
            // Other filesystems mounted inside the source: their own snapshot,
            // or read as they are (they are empty folders in this snapshot).
            if (root is null) return;
            foreach (var inner in mounts.Where(m => m.MountPoint != real && Under(m.MountPoint, real) && !Under(m.MountPoint, MountRoot(executable)))
                         .GroupBy(m => m.MountPoint).Select(g => g.Last()).OrderBy(m => m.MountPoint.Length))
            {
                var at = Join(source, Below(inner.MountPoint, real));
                if (Pseudo(inner.Type)) { maps.Add([at, inner.MountPoint]); continue; }
                Root? innerRoot;
                // One that can't be snapshotted (mounted read-only, say) is read
                // as it is: this disk, and every one after it, was an empty
                // folder in the backup (review, 28 December 2026, U463).
                try { innerRoot = LinuxRoot(inner, inner.MountPoint, c); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
                {
                    innerRoot = null;
                    c.Errors.Add($"The snapshot of {inner.MountPoint} failed, so its files are read as they are: {ex.Message}");
                }
                maps.Add([at, innerRoot is { } ir ? Join(ir.Snapshot, Below(inner.MountPoint, ir.Live)) : inner.MountPoint]);
                foreach (var (live, snapshot) in innerRoot?.Nested ?? [])
                    if (Under(live, inner.MountPoint)) maps.Add([Join(source, Below(live, real)), snapshot]);
            }
        }

        private static bool Pseudo(string type) => type is "proc" or "sysfs" or "tmpfs" or "devtmpfs" or "devpts" or "cgroup" or "cgroup2"
            or "securityfs" or "debugfs" or "tracefs" or "pstore" or "bpf" or "mqueue" or "hugetlbfs" or "configfs" or "fusectl"
            or "autofs" or "binfmt_misc" or "efivarfs" or "ramfs" or "overlay" or "squashfs" or "nsfs" or "rpc_pipefs";

        private sealed record Root(string Live, string Snapshot, List<(string Live, string Snapshot)> Nested);

        /// <summary>A read-only snapshot of the filesystem holding <paramref name="real"/>:
        /// where its live folder <c>Live</c> appears in the snapshot.</summary>
        private Root? LinuxRoot(LinuxMount mount, string real, Context c)
        {
            if (mount.Type == "btrfs") return Btrfs(mount, real, c);
            if (mount.Type == "zfs") return Zfs(mount, c);
            if (mount.Type is "ext4" or "ext3" or "ext2" or "xfs")
            {
                if (IsLvm(mount.Source)) return Lvm(mount, c);
                if (Blksnap.Available()) return Block(mount, c);
                c.Notes.Add($"{mount.MountPoint} is {mount.Type} without LVM: snapshotting it needs the blksnap module, which Settings installs under Administrator access. Its files are read as they are.");
                return null;
            }
            if (!Pseudo(mount.Type)) c.Notes.Add($"{mount.MountPoint} is {mount.Type}, which Backspace can't snapshot: its files are read as they are.");
            return null;
        }

        private Root? Btrfs(LinuxMount mount, string real, Context c)
        {
            // The subvolume holding the path: its highest folder on the same
            // device (each btrfs subvolume has its own device number).
            var chain = new List<string> { real };
            for (var d = real; d != mount.MountPoint && Path.GetDirectoryName(d) is { } parent; d = parent) chain.Add(parent);
            var (code, output) = Cmd("stat", ["-c", "%d", .. chain]);
            Check((code, output), "stat");
            var devices = output.Split('\n', StringSplitOptions.RemoveEmptyEntries);
            var subvolume = real;
            for (var i = 1; i < chain.Count && i < devices.Length && devices[i] == devices[0]; i++) subvolume = chain[i];
            var key = "btrfs:" + subvolume;
            if (c.Made.TryGetValue(key, out var done)) return done is null ? null : new Root(subvolume, done, []);
            if (Reuse(key, c) is { Value: Root shared }) { c.Made[key] = shared.Snapshot; return shared; }
            var made = Begin(key, c);
            try
            {
                var top = TopLevel(mount, c);
                var folder = Path.Combine(top, BtrfsFolder);
                if (Directory.Exists(folder) && new DirectoryInfo(folder).LinkTarget is not null) throw new IOException(folder + " is a link");
                Directory.CreateDirectory(folder);
                RemoveBtrfsLeftovers(folder);
                var nested = new List<(string, string)>();
                var snapshot = BtrfsSnapshot(subvolume, folder, c, nested, depth: 0);
                c.Made[key] = snapshot;
                var root = new Root(subvolume, snapshot, nested);
                Done(made, c, root, snapshot);
                return root;
            }
            catch { Abandon(made, c); throw; }
        }

        internal const int MostNested = 100;

        private string BtrfsSnapshot(string subvolume, string folder, Context c, List<(string, string)> nested, int depth)
        {
            var target = Path.Combine(folder, _prefix + "-" + c.Next());
            Check(Cmd("btrfs", "subvolume", "snapshot", "-r", subvolume, target), "btrfs subvolume snapshot");
            c.Undo.Push(("btrfs " + target, () => Cmd("btrfs", "subvolume", "delete", target)));
            // A subvolume inside it is an empty folder in the snapshot:
            // snapshotted too, or read as it is where that isn't possible (a
            // great many of them, or one that fails): its files were missing
            // from the backup, and nothing said so (U463).
            {
                var self = Cmd("btrfs", "subvolume", "show", subvolume);
                var children = Cmd("btrfs", "subvolume", "list", "-o", subvolume);
                if (self.Code == 0 && children.Code == 0)
                {
                    var selfPath = self.Output.Split('\n')[0].Trim();
                    if (selfPath is "/" || selfPath.Contains("FS_TREE", StringComparison.Ordinal)) selfPath = "";
                    foreach (var child in BtrfsListPaths(children.Output))
                    {
                        var relative = selfPath.Length == 0 ? child : child.StartsWith(selfPath + "/", StringComparison.Ordinal) ? child[(selfPath.Length + 1)..] : null;
                        if (relative is null || relative == BtrfsFolder || relative.StartsWith(BtrfsFolder + "/", StringComparison.Ordinal)) continue;
                        var live = subvolume.TrimEnd('/') + "/" + relative;
                        if (!Directory.Exists(live)) continue;
                        var from = live;
                        if (depth < 8 && nested.Count < MostNested)
                            try { from = BtrfsSnapshot(live, folder, c, nested, depth + 1); }
                            catch (IOException ex) { c.Errors.Add($"The snapshot of {live} failed, so its files are read as they are: {ex.Message}"); }
                        else if (c.Live++ == 0)
                            c.Notes.Add($"{subvolume} holds more than {MostNested} subvolumes: the rest, {live} first, are read as they are.");
                        nested.Add((live, from));
                    }
                }
                else c.Errors.Add($"The subvolumes inside {subvolume} couldn't be listed, so their files may be missing from this backup: {(self.Code != 0 ? self : children).Output.Trim()}");
            }
            return target;
        }

        /// <summary>"ID 260 gen 21 top level 256 path home/bob/sub" → "home/bob/sub".</summary>
        internal static IEnumerable<string> BtrfsListPaths(string output)
        {
            foreach (var line in output.Split('\n'))
            {
                var at = line.IndexOf(" path ", StringComparison.Ordinal);
                if (at < 0) continue;
                var path = line[(at + 6)..].Trim();
                if (path.StartsWith("<FS_TREE>/", StringComparison.Ordinal)) path = path["<FS_TREE>/".Length..];
                if (path.Length > 0) yield return path;
            }
        }

        /// <summary>The filesystem's top level (subvolume id 5), mounted for
        /// this session: snapshots are made there, out of the person's folders.</summary>
        private string TopLevel(LinuxMount mount, Context c)
        {
            var key = "top:" + mount.Source;
            if (c.Made.TryGetValue(key, out var made) && made is not null)
            {
                // This backup's next snapshot is read through the same mount,
                // so it holds it too: another backup reading only that snapshot
                // lost the mount, and its files, when this one ended first
                // (review, 29 December 2026, U463).
                if (_shared.LastOrDefault(m => m.Key == key && made.Equals(m.Value)) is { } top) { top.Readers++; Hold(top, c); }
                return made;
            }
            if (Reuse(key, c) is { Value: string shared }) { c.Made[key] = shared; return shared; }
            var entry = Begin(key, c);
            try
            {
                var dir = Path.Combine(MountRoot(executable), "top-" + c.Next());
                Directory.CreateDirectory(dir);
                c.Undo.Push(("folder " + dir, () => { try { Directory.Delete(dir); return (0, ""); } catch (IOException ex) { return (1, ex.Message); } }));
                Check(Cmd("mount", "-t", "btrfs", "-o", "subvolid=5," + Unprivileged, mount.Source, dir), "mount");
                c.Undo.Push(("mount " + dir, () => Cmd("umount", dir)));
                c.Made[key] = dir;
                Done(entry, c, dir, dir);
                return dir;
            }
            catch { Abandon(entry, c); throw; }
        }

        private void RemoveBtrfsLeftovers(string folder)
        {
            foreach (var old in Directory.EnumerateDirectories(folder, _prefix + "-*"))
            {
                var name = Path.GetFileName(old)[(_prefix.Length + 1)..];
                if (ActiveIds.Any(a => name.StartsWith(a + "-", StringComparison.Ordinal))) continue;
                var (code, output) = Cmd("btrfs", "subvolume", "delete", old);
                log(code == 0 ? "Removed a leftover snapshot " + old : "A leftover snapshot couldn't be removed: " + output.Trim());
            }
        }

        private Root? Lvm(LinuxMount mount, Context c)
        {
            var key = "lvm:" + mount.Source;
            if (c.Made.TryGetValue(key, out var done)) return done is null ? null : new Root(mount.MountPoint, done + (mount.Root == "/" ? "" : mount.Root), []);
            if (Reuse(key, c) is { Value: string shared }) { c.Made[key] = shared; return new Root(mount.MountPoint, shared + (mount.Root == "/" ? "" : mount.Root), []); }
            var info = Cmd("lvs", "--noheadings", "--nosuffix", "--units", "b", "--separator", "|", "-o", "vg_name,lv_name,segtype,vg_free,vg_extent_size", mount.Source);
            Check(info, "lvs");
            var f = info.Output.Trim().Split('|').Select(s => s.Trim()).ToArray();
            if (f.Length < 5) throw new IOException("lvs: " + info.Output.Trim());
            var (vg, lv, segtype) = (f[0], f[1], f[2]);
            RemoveLvmLeftovers();
            var name = _prefix + "-" + c.Next();
            if (segtype != "thin"
                && (!long.TryParse(f[3], NumberStyles.Integer, CultureInfo.InvariantCulture, out var free) || !long.TryParse(f[4], NumberStyles.Integer, CultureInfo.InvariantCulture, out var extent) || free < 4 * extent))
            {
                c.Errors.Add($"The volume group {vg} has no free space for a snapshot of {mount.MountPoint}: its files are read as they are. Leave some space unallocated in {vg} for snapshots.");
                c.Made[key] = null;
                return null;
            }
            var made = Begin(key, c);
            try
            {
                // Half the free space holds the changes made while the backup reads.
                Check(segtype == "thin" ? Cmd("lvcreate", "-s", "-kn", "-n", name, vg + "/" + lv)
                    : Cmd("lvcreate", "-s", "-l", "50%FREE", "-n", name, vg + "/" + lv), "lvcreate");
                c.Undo.Push(("lvm " + vg + "/" + name, () => Cmd("lvremove", "-f", vg + "/" + name)));
                // The fifth letter of its attributes: I (or S, suspended) once it overflowed.
                made.Broken = () => Cmd("lvs", "--noheadings", "-o", "lv_attr", vg + "/" + name) is (0, var attributes)
                    && attributes.Trim() is { Length: > 4 } a && a[4] is 'I' or 'S'
                        ? RanOut(mount.MountPoint, $"the volume group {vg}") : null;
                var dir = Path.Combine(MountRoot(executable), "lvm-" + c.Next());
                Directory.CreateDirectory(dir);
                c.Undo.Push(("folder " + dir, () => { try { Directory.Delete(dir); return (0, ""); } catch (IOException ex) { return (1, ex.Message); } }));
                var options = "ro," + Unprivileged + (mount.Type == "xfs" ? ",nouuid,norecovery" : "");
                Check(Cmd("mount", "-t", mount.Type, "-o", options, "/dev/" + vg + "/" + name, dir), "mount");
                c.Undo.Push(("mount " + dir, () => Cmd("umount", dir)));
                c.Made[key] = dir;
                Done(made, c, dir, dir);
                return new Root(mount.MountPoint, dir + (mount.Root == "/" ? "" : mount.Root), []);
            }
            catch { Abandon(made, c); throw; }
        }

        private static string RanOut(string mountPoint, string where)
            => $"The snapshot of {mountPoint} ran out of room while the backup read it: more changed on that disk than half the free space of {where} holds. The files it had not read by then are missing from this backup. Free some space there, or back up when less is changing.";

        /// <summary>ext4 or xfs on a plain partition: a blksnap snapshot of
        /// the block device (<see cref="Blksnap"/>), its image mounted read-only.</summary>
        private Root? Block(LinuxMount mount, Context c)
        {
            var key = "blksnap:" + mount.Source;
            if (c.Made.TryGetValue(key, out var done)) return done is null ? null : new Root(mount.MountPoint, done + (mount.Root == "/" ? "" : mount.Root), []);
            if (Reuse(key, c) is { Value: string shared }) { c.Made[key] = shared; return new Root(mount.MountPoint, shared + (mount.Root == "/" ? "" : mount.Root), []); }
            var device = RealPath(mount.Source);
            if (!device.StartsWith("/dev/", StringComparison.Ordinal) || !File.Exists(device))
            {
                c.Notes.Add($"{mount.MountPoint} isn't on a disk Backspace can snapshot ({mount.Source}): its files are read as they are.");
                c.Made[key] = null;
                return null;
            }
            // blksnap keeps one snapshot of a disk at a time. Another backup
            // still reads one too old to share: it was called "another backup
            // program" (review, 29 December 2026, U463).
            if (_shared.Any(m => m.Key == key))
            {
                c.Errors.Add($"Another Backspace backup still reads its snapshot of {mount.MountPoint}, and this disk can have only one at a time, so its files are read as they are. Schedule the two backups at different times to avoid this.");
                c.Made[key] = null;
                return null;
            }
            // The storage file lives on the filesystem itself, in the folder
            // the backup leaves out. Its top: a bind mount may show a folder
            // inside it, and any folder of the filesystem will do.
            var folder = Path.Combine(mount.MountPoint, BtrfsFolder);
            if (Directory.Exists(folder) && new DirectoryInfo(folder).LinkTarget is not null) throw new IOException(folder + " is a link");
            Directory.CreateDirectory(folder);
            File.SetUnixFileMode(folder, (UnixFileMode)0b111_000_000);
            RemoveBlockLeftovers(folder);
            var free = new DriveInfo(mount.MountPoint).AvailableFreeSpace;
            var storage = Path.Combine(folder, _prefix + "-" + c.Next() + ".diff");
            Blksnap.Snapshot snapshot;
            try { snapshot = new Blksnap.Snapshot(device, storage, free, log, Remember); }
            catch (IOException ex)
            {
                c.Errors.Add($"The snapshot of {mount.MountPoint} failed, so its files are read as they are: {ex.Message}");
                c.Made[key] = null;
                return null;
            }
            var made = Begin(key, c);
            try
            {
                c.Undo.Push(("blksnap " + device, () => { snapshot.Dispose(); Forget(snapshot.Id); return (0, ""); }));
                made.Broken = () => snapshot.RanOut ? RanOut(mount.MountPoint, mount.MountPoint)
                    : snapshot.Failure is { } why ? $"The snapshot of {mount.MountPoint} broke while the backup read it ({why}). The files it had not read by then are missing from this backup." : null;
                var dir = Path.Combine(MountRoot(executable), "blk-" + c.Next());
                Directory.CreateDirectory(dir);
                c.Undo.Push(("folder " + dir, () => { try { Directory.Delete(dir); return (0, ""); } catch (IOException ex) { return (1, ex.Message); } }));
                var options = "ro," + Unprivileged + (mount.Type == "xfs" ? ",nouuid,norecovery" : "");
                Check(Cmd("mount", "-t", mount.Type, "-o", options, snapshot.Image, dir), "mount");
                c.Undo.Push(("mount " + dir, () => Cmd("umount", dir)));
                c.Made[key] = dir;
                Done(made, c, dir, dir);
                return new Root(mount.MountPoint, dir + (mount.Root == "/" ? "" : mount.Root), []);
            }
            catch { Abandon(made, c); throw; }
        }

        /// <summary>blksnap snapshots this helper made and hasn't removed yet,
        /// kept in a file so a helper killed with one open removes it when it
        /// starts again. Under /run: none outlive a restart of the computer.</summary>
        internal sealed class BlockRecord
        {
            public Guid Id { get; set; }
            public string Device { get; set; } = "";
            public string Storage { get; set; } = "";
            public bool Attached { get; set; }
        }

        private string RecordsPath => Path.Combine(RunDirectory(executable), "blksnap.json");

        private List<BlockRecord> Records()
        {
            try { return File.Exists(RecordsPath) ? JsonSerializer.Deserialize<List<BlockRecord>>(File.ReadAllText(RecordsPath)) ?? [] : []; }
            catch (Exception ex) when (ex is IOException or JsonException) { return []; }
        }

        private void SaveRecords(List<BlockRecord> records)
        {
            var temp = RecordsPath + ".new";
            File.WriteAllText(temp, JsonSerializer.Serialize(records));
            File.Move(temp, RecordsPath, overwrite: true);
        }

        private void Remember(Guid id, string device, string storage, bool attached)
        {
            var records = Records();
            records.Add(new BlockRecord { Id = id, Device = device, Storage = storage, Attached = attached });
            SaveRecords(records);
        }

        private void Forget(Guid id)
        {
            var records = Records();
            if (records.RemoveAll(r => r.Id == id) > 0) SaveRecords(records);
        }

        /// <summary>At start, after leftover mounts are gone: removes the
        /// snapshots a killed helper left, then their storage.</summary>
        private void RemoveBlockSnapshotsLeft()
        {
            var records = Records();
            if (records.Count == 0) return;
            var kept = new List<BlockRecord>();
            foreach (var r in records)
            {
                if (!Blksnap.DestroyLeftover(r.Id, log)) { kept.Add(r); continue; }
                if (r.Attached) Blksnap.Detach(r.Device, log);
                try { if (File.Exists(r.Storage)) File.Delete(r.Storage); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { log("A leftover snapshot storage couldn't be deleted: " + ex.Message); }
            }
            SaveRecords(kept);
        }

        /// <summary>Storage files of this copy's snapshots that no longer exist:
        /// never one a recorded snapshot may still write to.</summary>
        private void RemoveBlockLeftovers(string folder)
        {
            var recorded = Records().Select(r => r.Storage).ToHashSet(StringComparer.Ordinal);
            foreach (var old in Directory.EnumerateFiles(folder, _prefix + "-*.diff"))
            {
                if (recorded.Contains(old)) continue;
                var name = Path.GetFileName(old)[(_prefix.Length + 1)..];
                if (ActiveIds.Any(a => name.StartsWith(a + "-", StringComparison.Ordinal))) continue;
                try { File.Delete(old); log("Removed a leftover snapshot storage " + old); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { log("A leftover snapshot storage couldn't be deleted: " + ex.Message); }
            }
        }

        /// <summary>A ZFS snapshot of the dataset mounted here, read where ZFS
        /// shows it: the dataset's hidden .zfs/snapshot folder, mounted on
        /// first access and read-only. Datasets mounted inside the source are
        /// mounts of their own, each snapshotted in turn.</summary>
        private Root? Zfs(LinuxMount mount, Context c)
        {
            var dataset = mount.Source;
            var key = "zfs:" + dataset;
            var inside = mount.Root == "/" ? "" : mount.Root;
            if (c.Made.TryGetValue(key, out var done)) return done is null ? null : new Root(mount.MountPoint, done + inside, []);
            if (Reuse(key, c) is { Value: string shared }) { c.Made[key] = shared; return new Root(mount.MountPoint, shared + inside, []); }
            RemoveZfsLeftovers(dataset);
            var name = _prefix + "-" + c.Next();
            var made = Begin(key, c);
            try
            {
                Check(Cmd("zfs", "snapshot", dataset + "@" + name), "zfs snapshot");
                c.Undo.Push(("zfs " + dataset + "@" + name, () => Cmd("zfs", "destroy", dataset + "@" + name)));
                var shown = Path.Combine(mount.MountPoint, ".zfs", "snapshot", name);
                if (!Directory.Exists(shown)) throw new IOException($"the snapshot {dataset}@{name} doesn't show at {shown}");
                c.Made[key] = shown;
                Done(made, c, shown, shown);
                return new Root(mount.MountPoint, shown + inside, []);
            }
            catch { Abandon(made, c); throw; }
        }

        private void RemoveZfsLeftovers(string dataset)
        {
            var list = Cmd("zfs", "list", "-H", "-t", "snapshot", "-o", "name", "-d", "1", dataset);
            if (list.Code != 0) return;
            foreach (var line in list.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                var at = line.IndexOf('@');
                if (at < 0 || !line[(at + 1)..].StartsWith(_prefix + "-", StringComparison.Ordinal)) continue;
                var rest = line[(at + 1 + _prefix.Length + 1)..];
                if (ActiveIds.Any(a => rest.StartsWith(a + "-", StringComparison.Ordinal))) continue;
                var (code, output) = Cmd("zfs", "destroy", line);
                log(code == 0 ? "Removed a leftover snapshot " + line : "A leftover snapshot couldn't be removed: " + output.Trim());
            }
        }

        private void RemoveLvmLeftovers()
        {
            var list = Cmd("lvs", "--noheadings", "--separator", "|", "-o", "vg_name,lv_name");
            if (list.Code != 0) return;
            foreach (var line in list.Output.Split('\n'))
            {
                var f = line.Trim().Split('|');
                if (f.Length < 2 || !f[1].StartsWith(_prefix + "-", StringComparison.Ordinal)) continue;
                var rest = f[1][(_prefix.Length + 1)..];
                if (ActiveIds.Any(a => rest.StartsWith(a + "-", StringComparison.Ordinal))) continue;
                var (code, output) = Cmd("lvremove", "-f", f[0] + "/" + f[1]);
                log(code == 0 ? "Removed a leftover snapshot " + f[1] : "A leftover snapshot couldn't be removed: " + output.Trim());
            }
        }

        private void UnmountLeftovers(string mnt)
        {
            IEnumerable<string> points = OperatingSystem.IsMacOS()
                ? MacMount.Read().Select(m => m.MountPoint)
                : LinuxMount.Read().Select(m => m.MountPoint);
            foreach (var point in points.Where(p => p != mnt && Under(p, mnt)).OrderByDescending(p => p.Length))
            {
                var (code, output) = OperatingSystem.IsMacOS() ? Cmd("umount", "-f", point) : Cmd("umount", "-l", point);
                log(code == 0 ? "Unmounted a leftover snapshot " + point : "A leftover snapshot couldn't be unmounted: " + output.Trim());
            }
            foreach (var dir in Directory.EnumerateDirectories(mnt))
                try { Directory.Delete(dir); } catch (IOException) { }
        }

        // ── macOS ──

        private static readonly object MacSnapshotGate = new();
        private static readonly Regex SnapshotDate = new(@"\d{4}-\d{2}-\d{2}-\d{6}", RegexOptions.CultureInvariant);

        private void MacSnapshot(string source, string real, List<string[]> maps, Context c)
        {
            var mounts = MacMount.Read();
            var volume = MacMount.Containing(mounts, real) ?? throw new IOException("its volume wasn't found");
            var root = MacRoot(volume, c);
            if (root is null) return;
            var inVolume = Under(real, volume.MountPoint) && volume.MountPoint != "/" ? Below(real, volume.MountPoint) : real;
            maps.Add([source, Join(root, inVolume)]);
            // Other volumes mounted inside the source are read as they are.
            foreach (var inner in mounts.Where(m => m.MountPoint != real && Under(m.MountPoint, real) && m.MountPoint != volume.MountPoint
                                                   && !Under(m.MountPoint, MountRoot(executable))))
                maps.Add([Join(source, Below(inner.MountPoint, real)), inner.MountPoint]);
        }

        /// <summary>The volume's APFS snapshot, mounted read-only: where its root appears.</summary>
        private string? MacRoot(MacMount volume, Context c)
        {
            var key = "apfs:" + volume.Device;
            if (c.Made.TryGetValue(key, out var made)) return made;
            if (Reuse(key, c) is { Value: string shared }) { c.Made[key] = shared; return shared; }
            if (volume.Type != "apfs" || volume.MountPoint == "/")
            {
                // The system volume is read-only already.
                if (volume.MountPoint != "/") c.Notes.Add($"{volume.MountPoint} is {volume.Type}, which has no snapshots: its files are read as they are.");
                c.Made[key] = null;
                return null;
            }
            var entry = Begin(key, c);
            try
            {
                string date;
                lock (MacSnapshotGate)
                {
                    // One a second at most: snapshots are named by the second.
                    Thread.Sleep(1100);
                    var made2 = Cmd("tmutil", "localsnapshot");
                    Check(made2, "tmutil localsnapshot");
                    date = SnapshotDate.Match(made2.Output) is { Success: true } m ? m.Value : throw new IOException("tmutil didn't name the snapshot: " + made2.Output.Trim());
                }
                c.Undo.Push(("snapshot " + date, () => Cmd("tmutil", "deletelocalsnapshots", date)));
                var name = "com.apple.TimeMachine." + date + ".local";
                var listed = Cmd("tmutil", "listlocalsnapshots", volume.MountPoint);
                if (listed.Code != 0 || !listed.Output.Contains(name, StringComparison.Ordinal))
                {
                    c.Notes.Add($"macOS made no snapshot of {volume.MountPoint} (only volumes Time Machine may back up get one): its files are read as they are.");
                    c.Made[key] = null;
                    // Nothing to share: removed with this session.
                    Abandon(entry, c);
                    return null;
                }
                var dir = Path.Combine(MountRoot(executable), "apfs-" + c.Next());
                Directory.CreateDirectory(dir);
                c.Undo.Push(("folder " + dir, () => { try { Directory.Delete(dir); return (0, ""); } catch (IOException ex) { return (1, ex.Message); } }));
                Check(Cmd("mount_apfs", "-o", "rdonly,nobrowse," + Unprivileged, "-s", name, volume.Device, dir), "mount_apfs");
                c.Undo.Push(("mount " + dir, () => Cmd("umount", "-f", dir)));
                c.Made[key] = dir;
                Done(entry, c, dir, dir);
                return dir;
            }
            catch when (c.Making == entry) { Abandon(entry, c); throw; }
        }

        private static (int Code, string Output) Cmd(string program, params string[] args)
            => UnixBackgroundService.Run(program, args, TimeSpan.FromMinutes(5));

        private static void Check((int Code, string Output) result, string what)
        {
            if (result.Code != 0) throw new IOException(what + ": " + (result.Output.Trim().Length > 0 ? result.Output.Trim() : "exit code " + result.Code));
        }
    }
}
