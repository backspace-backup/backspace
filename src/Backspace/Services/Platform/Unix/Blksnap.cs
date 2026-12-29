using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace Backspace.Services.Platform.Unix;

/// <summary>
/// Snapshots of ext4 and xfs without LVM, Ubuntu's and Debian's default
/// (U338; owner, 9 December 2026: "OK build this"), through Veeam's blksnap
/// kernel module (open source, GPL-2.0, github.com/veeam/blksnap), as Veeam
/// Agent for Linux does. <see cref="BlksnapInstaller"/> installs it on
/// request; this class drives it from the root snapshot helper.
/// <para>blksnap copies each block about to be overwritten into its
/// difference storage, so a snapshot image (/dev/vbsnapN) shows the disk as
/// it was when the snapshot was taken; the filesystem is frozen for that
/// instant, as LVM does. The difference storage is a file on the same
/// filesystem, preallocated before the snapshot: blksnap is given the
/// disk blocks the file occupies (its extents, FIEMAP) and writes there
/// directly, bypassing the filesystem and its own filter. The file stays
/// linked under <see cref="UnixFileSnapshots.BtrfsFolder"/> while the
/// snapshot exists, so its blocks can never be handed to another file even if
/// the helper is killed; the backup leaves that folder out. When the
/// storage runs low, blksnap asks for more and another portion is added,
/// up to half the free space.</para>
/// </summary>
internal static class Blksnap
{
    internal const string ControlDevice = "/dev/veeamblksnap";
    internal const string FilterDevice = "/dev/bdevfilter";
    internal const string ModuleName = "veeamblksnap";
    internal const string FilterModuleName = "bdevfilter";
    private const string FilterName = "blksnap";

    // ── ioctl numbers (Linux _IOC: dir << 30 | size << 16 | type << 8 | nr) ──
    internal static uint Ioc(uint dir, char type, uint nr, uint size) => (dir << 30) | (size << 16) | ((uint)type << 8) | nr;
    private const uint W = 1, R = 2, RW = 3;
    internal static readonly uint FilterAttach = Ioc(RW, 'F', 140, 56);
    internal static readonly uint FilterDetach = Ioc(RW, 'F', 141, 40);
    internal static readonly uint FilterCtl = Ioc(RW, 'F', 142, 56);
    internal static readonly uint Version = Ioc(R, 'V', 0, 8);
    internal static readonly uint Create = Ioc(RW, 'V', 1, 32);
    internal static readonly uint Destroy = Ioc(W, 'V', 2, 16);
    internal static readonly uint Take = Ioc(W, 'V', 3, 16);
    internal static readonly uint Collect = Ioc(R, 'V', 4, 16);
    internal static readonly uint WaitEvent = Ioc(R, 'V', 5, 4096);
    internal static readonly uint AppendStorage = Ioc(W, 'V', 34, 40);
    internal static readonly uint ChunkSize = Ioc(RW, 'V', 35, 20);
    internal static readonly uint Fiemap = Ioc(RW, 'f', 11, 32);
    private const uint CtlSnapshotAdd = 3, CtlSnapshotInfo = 4;
    internal const uint EventCorrupted = 0, EventNoSpace = 1, EventLowFreeSpace = 2;

    private const int ENOENT = 2, EINTR = 4, EALREADY = 114;
    private const int O_RDONLY = 0, O_RDWR = 2, O_CREAT = 0x40, O_EXCL = 0x80, O_CLOEXEC = 0x80000;

    [DllImport("libc", SetLastError = true)] private static extern int open(string path, int flags, int mode);
    [DllImport("libc", SetLastError = true)] private static extern int close(int fd);
    [DllImport("libc", SetLastError = true)] private static extern int ioctl(int fd, nuint request, IntPtr arg);
    [DllImport("libc", SetLastError = true)] private static extern int fallocate(int fd, int mode, long offset, long len);
    [DllImport("libc", SetLastError = true)] private static extern int fsync(int fd);
    [DllImport("libc")] private static extern IntPtr strerror(int errnum);

    private static string Error(int errno) => Marshal.PtrToStringUTF8(strerror(errno)) ?? "error " + errno;

    /// <summary>Whether the module is loaded, or installed and loadable.</summary>
    internal static bool Available()
    {
        if (!OperatingSystem.IsLinux()) return false;
        if (File.Exists(ControlDevice) && File.Exists(FilterDevice)) return true;
        return Installed();
    }

    /// <summary>Whether the module is installed for the running kernel.</summary>
    internal static bool Installed()
    {
        if (!OperatingSystem.IsLinux()) return false;
        if (Directory.Exists("/sys/module/" + ModuleName)) return true;
        try
        {
            var release = File.ReadAllText("/proc/sys/kernel/osrelease").Trim();
            var dir = "/lib/modules/" + release;
            if (!Directory.Exists(dir)) return false;
            return Directory.EnumerateFiles(dir, ModuleName + ".ko*", SearchOption.AllDirectories).Any();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    /// <summary>Loads the modules if they aren't (root only).</summary>
    internal static void Load()
    {
        if (File.Exists(ControlDevice) && File.Exists(FilterDevice)) return;
        foreach (var module in new[] { FilterModuleName, ModuleName })
        {
            var (code, output) = UnixBackgroundService.Run("modprobe", [module], TimeSpan.FromMinutes(1));
            if (code != 0) throw new IOException("the blksnap module couldn't be loaded: " + (output.Trim().Length > 0 ? output.Trim() : "modprobe " + module + " failed")
                + (output.Contains("Key was rejected", StringComparison.OrdinalIgnoreCase) ? " (Secure Boot: the module's key isn't enrolled yet)" : ""));
        }
        for (var i = 0; i < 50 && !(File.Exists(ControlDevice) && File.Exists(FilterDevice)); i++) Thread.Sleep(100);
        if (!File.Exists(ControlDevice)) throw new IOException("the blksnap module loaded without its control device " + ControlDevice);
    }

    // ── structures ──

    internal static byte[] Utf8Z(string s) { var b = Encoding.UTF8.GetBytes(s); Array.Resize(ref b, b.Length + 1); return b; }

    private static byte[] NameField()
    {
        var name = new byte[32];
        Encoding.ASCII.GetBytes(FilterName).CopyTo(name, 0);
        return name;
    }

    /// <summary>struct bdevfilter_attach {u64 devpath; u8 name[32]; u64 opt; u32 optlen;}: 56 bytes.</summary>
    internal static byte[] AttachArgs(long devpath)
    {
        var b = new byte[56];
        BinaryPrimitives.WriteInt64LittleEndian(b, devpath);
        NameField().CopyTo(b, 8);
        return b;
    }

    /// <summary>struct bdevfilter_name {u64 devpath; u8 name[32];}: 40 bytes.</summary>
    internal static byte[] NameArgs(long devpath)
    {
        var b = new byte[40];
        BinaryPrimitives.WriteInt64LittleEndian(b, devpath);
        NameField().CopyTo(b, 8);
        return b;
    }

    /// <summary>struct bdevfilter_ctl {u64 devpath; u8 name[32]; u32 cmd; u32 optlen; u64 opt;}: 56 bytes.</summary>
    internal static byte[] CtlArgs(long devpath, uint cmd, uint optlen, long opt)
    {
        var b = new byte[56];
        BinaryPrimitives.WriteInt64LittleEndian(b, devpath);
        NameField().CopyTo(b, 8);
        BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(40), cmd);
        BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(44), optlen);
        BinaryPrimitives.WriteInt64LittleEndian(b.AsSpan(48), opt);
        return b;
    }

    /// <summary>struct blksnap_snapshot_append_storage {uuid id; u64 devpath; u32 count; u64 ranges;}: 40 bytes.</summary>
    internal static byte[] AppendArgs(Guid id, long devpath, int count, long ranges)
    {
        var b = new byte[40];
        IdBytes(id).CopyTo(b, 0);
        BinaryPrimitives.WriteInt64LittleEndian(b.AsSpan(16), devpath);
        BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(24), (uint)count);
        BinaryPrimitives.WriteInt64LittleEndian(b.AsSpan(32), ranges);
        return b;
    }

    /// <summary>The 16 bytes of the module's uuid, as it gave them.</summary>
    internal static byte[] IdBytes(Guid id) => id.ToByteArray(bigEndian: true);
    internal static Guid IdOf(ReadOnlySpan<byte> bytes) => new(bytes[..16], bigEndian: true);

    /// <summary>A disk range, in 512-byte sectors.</summary>
    internal readonly record struct Range(ulong Offset, ulong Count);

    /// <summary>FIEMAP extents → ranges of the device for blksnap: in sectors,
    /// each cut to whole chunks. An extent that isn't plainly on the disk
    /// (inline, delayed, encoded, shared, unaligned) can't be given to it.</summary>
    internal static List<Range> Ranges(IEnumerable<(ulong Physical, ulong Length, uint Flags)> extents, uint chunkBytes)
    {
        const uint Unusable = 0x2 | 0x4 | 0x8 | 0x80 | 0x100 | 0x200 | 0x400 | 0x2000;
        var chunk = Math.Max(1UL, chunkBytes / 512UL);
        var result = new List<Range>();
        foreach (var (physical, length, flags) in extents)
        {
            if ((flags & Unusable) != 0 || physical % 512 != 0) continue;
            var count = length / 512 / chunk * chunk;
            if (count == 0) continue;
            result.Add(new Range(physical / 512, count));
        }
        return result;
    }

    /// <summary>How much difference storage a snapshot may use, in bytes:
    /// half the free space, at most 64 GiB; null when under 1 GiB is free to
    /// give (the disk is too full for a snapshot).</summary>
    internal static long? Limit(long freeBytes)
    {
        var half = freeBytes / 2;
        if (half < 1L << 30) return null;
        return Math.Min(half, 64L << 30);
    }

    /// <summary>The first portion: 2 GiB, or the whole limit if smaller.</summary>
    internal static long FirstPortion(long limit) => Math.Min(limit, 2L << 30);

    // ── the snapshot ──

    /// <summary>One snapshot of one block device, its image mounted read-only
    /// by the caller. Dispose stops the watcher, destroys the snapshot,
    /// detaches the filter if this attached it, and deletes the storage file.</summary>
    internal sealed class Snapshot : IDisposable
    {
        private readonly Action<string> _log;
        private readonly int _control;
        private int _storage = -1;
        private readonly string _device;
        private readonly bool _attached;
        private readonly long _limit;
        private long _allocated;
        private uint _chunk;
        private Thread? _watcher;
        private volatile bool _stopping;
        private bool _created;
        private readonly object _gate = new();
        internal Guid Id { get; private set; }
        internal string StoragePath { get; }
        internal string Image { get; private set; } = "";
        /// <summary>Set when blksnap reported the snapshot broken (overflow, I/O error).</summary>
        internal string? Failure { get; private set; }
        internal bool RanOut { get; private set; }

        /// <summary>Takes the snapshot of <paramref name="device"/>, with its
        /// difference storage in <paramref name="storagePath"/> on the same filesystem.</summary>
        internal Snapshot(string device, string storagePath, long freeBytes, Action<string> log, Action<Guid, string, string, bool> record)
        {
            _device = device; StoragePath = storagePath; _log = log;
            _limit = Limit(freeBytes) ?? throw new IOException("there isn't enough free space for a snapshot (it needs at least 2 GiB free)");
            Load();
            _control = open(ControlDevice, O_RDWR | O_CLOEXEC, 0);
            if (_control < 0) throw new IOException("couldn't open " + ControlDevice + ": " + Error(Marshal.GetLastWin32Error()));
            try
            {
                _attached = Attach();
                CreateSnapshot();
                record(Id, device, storagePath, _attached);
                AddDevice();
                _chunk = QueryChunkSize();
                _storage = open(storagePath, O_RDWR | O_CREAT | O_EXCL | O_CLOEXEC, 0x180);
                if (_storage < 0) throw new IOException("couldn't create the snapshot's storage " + storagePath + ": " + Error(Marshal.GetLastWin32Error()));
                Grow(FirstPortion(_limit));
                // The module's first request for storage was answered above.
                Drain();
                using (var take = new Native(IdBytes(Id))) Check(ioctl(_control, Take, take.Address), "take the snapshot");
                Image = "/dev/" + QueryImage();
                for (var i = 0; i < 50 && !File.Exists(Image); i++) Thread.Sleep(100);
                if (!File.Exists(Image)) throw new IOException("the snapshot image " + Image + " didn't appear");
                _watcher = new Thread(Watch) { IsBackground = true, Name = "blksnap " + Id };
                _watcher.Start();
            }
            catch { Dispose(); throw; }
        }

        private bool Attach()
        {
            using var dev = new Native(Utf8Z(_device));
            var code = Ioctl(FilterDevice, FilterAttach, AttachArgs(dev.Address));
            if (code == 0) return true;
            if (code == EALREADY) return false;
            throw new IOException("couldn't attach blksnap to " + _device + ": " + Error(code));
        }

        private void CreateSnapshot()
        {
            var args = new byte[32];
            BinaryPrimitives.WriteUInt64LittleEndian(args, (ulong)(_limit / 512));
            using var buffer = new Native(args);
            Check(ioctl(_control, Create, buffer.Address), "create the snapshot");
            Id = IdOf(buffer.Read(32).AsSpan(16));
            _created = true;
        }

        private void AddDevice()
        {
            using var dev = new Native(Utf8Z(_device));
            using var id = new Native(IdBytes(Id));
            var code = Ioctl(FilterDevice, FilterCtl, CtlArgs(dev.Address, CtlSnapshotAdd, 16, id.Address));
            if (code != 0) throw new IOException("couldn't add " + _device + " to the snapshot: " + (code == 16 ? "it is in another snapshot already (another backup program?)" : Error(code)));
        }

        private uint QueryChunkSize()
        {
            var args = new byte[20];
            IdBytes(Id).CopyTo(args, 0);
            using var buffer = new Native(args);
            Check(ioctl(_control, ChunkSize, buffer.Address), "read the snapshot's chunk size");
            return BinaryPrimitives.ReadUInt32LittleEndian(buffer.Read(20).AsSpan(16));
        }

        private string QueryImage()
        {
            using var dev = new Native(Utf8Z(_device));
            using var info = new Native(new byte[36]);
            var code = Ioctl(FilterDevice, FilterCtl, CtlArgs(dev.Address, CtlSnapshotInfo, 36, info.Address));
            if (code != 0) throw new IOException("couldn't read the snapshot image's name: " + Error(code));
            var bytes = info.Read(36);
            var error = BinaryPrimitives.ReadInt32LittleEndian(bytes);
            if (error != 0) throw new IOException("the snapshot failed: " + Error(-error));
            var name = Encoding.ASCII.GetString(bytes, 4, 32).TrimEnd('\0');
            if (name.Length == 0 || name.Contains('/') || name.Contains("..", StringComparison.Ordinal)) throw new IOException("the snapshot has no image");
            return name;
        }

        /// <summary>Adds <paramref name="bytes"/> to the storage file and gives
        /// blksnap the disk blocks of the part added.</summary>
        private void Grow(long bytes)
        {
            lock (_gate)
            {
                if (_storage < 0) return;
                bytes = Math.Min(bytes, _limit - _allocated);
                var chunk = Math.Max(_chunk, 4096u);
                bytes = bytes / chunk * chunk;
                if (bytes <= 0) return;
                var from = _allocated;
                var code = fallocate(_storage, 0, from, bytes);
                if (code != 0) throw new IOException("couldn't reserve space for the snapshot: " + Error(Marshal.GetLastWin32Error()));
                fsync(_storage);
                _allocated += bytes;
                var ranges = Ranges(Extents(_storage, from, bytes), _chunk);
                if (ranges.Count == 0) throw new IOException("the snapshot's storage has no usable disk blocks");
                var raw = new byte[ranges.Count * 16];
                for (var i = 0; i < ranges.Count; i++)
                {
                    BinaryPrimitives.WriteUInt64LittleEndian(raw.AsSpan(i * 16), ranges[i].Offset);
                    BinaryPrimitives.WriteUInt64LittleEndian(raw.AsSpan(i * 16 + 8), ranges[i].Count);
                }
                using var dev = new Native(Utf8Z(_device));
                using var list = new Native(raw);
                using var args = new Native(AppendArgs(Id, dev.Address, ranges.Count, list.Address));
                Check(ioctl(_control, AppendStorage, args.Address), "give the snapshot its storage");
            }
        }

        /// <summary>Events already waiting, without blocking.</summary>
        private void Drain()
        {
            while (Next(0) is { } e) Handle(e.Code, e.Requested);
        }

        private (uint Code, ulong Requested)? Next(uint timeoutMs)
        {
            var args = new byte[4096];
            IdBytes(Id).CopyTo(args, 0);
            BinaryPrimitives.WriteUInt32LittleEndian(args.AsSpan(16), timeoutMs);
            using var buffer = new Native(args);
            if (ioctl(_control, WaitEvent, buffer.Address) != 0)
            {
                var errno = Marshal.GetLastWin32Error();
                if (errno is ENOENT or EINTR) return null;
                throw new IOException("couldn't read the snapshot's events: " + Error(errno));
            }
            var bytes = buffer.Read(48);
            return (BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(20)), BinaryPrimitives.ReadUInt64LittleEndian(bytes.AsSpan(32)));
        }

        private void Handle(uint code, ulong requested)
        {
            switch (code)
            {
                case EventLowFreeSpace:
                    // Before the snapshot is taken the first portion already covers it.
                    if (_allocated >= _limit) break;
                    if (Image.Length == 0 && _allocated > 0) break;
                    try { Grow(Math.Max((long)Math.Min(requested, (ulong)long.MaxValue / 1024) * 512, 1L << 30)); }
                    catch (IOException ex) { _log("blksnap: adding storage failed: " + ex.Message); }
                    break;
                case EventNoSpace:
                    RanOut = true;
                    Failure = "the snapshot ran out of space: more changed on the disk during the backup than half its free space";
                    _log("blksnap: " + Failure);
                    break;
                case EventCorrupted:
                    Failure ??= "blksnap reported the snapshot broken";
                    _log("blksnap: " + Failure);
                    break;
            }
        }

        private void Watch()
        {
            while (!_stopping)
            {
                try { if (Next(500) is { } e) Handle(e.Code, e.Requested); }
                catch (IOException ex) { if (!_stopping) _log("blksnap: " + ex.Message); return; }
            }
        }

        public void Dispose()
        {
            _stopping = true;
            if (_watcher is { } w && w != Thread.CurrentThread) w.Join(TimeSpan.FromSeconds(5));
            if (_created)
            {
                _created = false;
                if (ioctl(_control, Destroy, Pin(IdBytes(Id), out var h)) != 0)
                    _log("blksnap: destroying snapshot " + Id + " failed: " + Error(Marshal.GetLastWin32Error()));
                h.Dispose();
            }
            if (_attached) Detach(_device, _log);
            lock (_gate)
            {
                if (_storage >= 0) { close(_storage); _storage = -1; }
            }
            try { if (File.Exists(StoragePath)) File.Delete(StoragePath); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { _log("blksnap: the storage file " + StoragePath + " couldn't be deleted: " + ex.Message); }
            if (_control >= 0) close(_control);
        }

        private void Check(int result, string what)
        {
            if (result != 0) throw new IOException("couldn't " + what + ": " + Error(Marshal.GetLastWin32Error()));
        }
    }

    /// <summary>Destroys a snapshot this helper recorded and never removed (it was killed).</summary>
    internal static bool DestroyLeftover(Guid id, Action<string> log)
    {
        if (!File.Exists(ControlDevice)) return true;
        var control = open(ControlDevice, O_RDWR | O_CLOEXEC, 0);
        if (control < 0) return false;
        try
        {
            if (!Collected(control).Contains(id)) return true;
            var ok = ioctl(control, Destroy, Pin(IdBytes(id), out var h)) == 0;
            var errno = Marshal.GetLastWin32Error();
            h.Dispose();
            log(ok ? "Removed a leftover blksnap snapshot " + id : "A leftover blksnap snapshot couldn't be removed: " + Error(errno));
            return ok;
        }
        finally { close(control); }
    }

    /// <summary>The snapshots blksnap holds now, of every program using it.</summary>
    private static HashSet<Guid> Collected(int control)
    {
        var set = new HashSet<Guid>();
        var args = new byte[16];
        using (var count = new Native(args))
        {
            if (ioctl(control, Collect, count.Address) != 0) return set;
            var n = BinaryPrimitives.ReadUInt32LittleEndian(count.Read(4));
            if (n == 0) return set;
            using var ids = new Native(new byte[n * 16]);
            var request = new byte[16];
            BinaryPrimitives.WriteUInt32LittleEndian(request, n);
            BinaryPrimitives.WriteInt64LittleEndian(request.AsSpan(8), ids.Address);
            using var call = new Native(request);
            if (ioctl(control, Collect, call.Address) != 0) return set;
            var got = BinaryPrimitives.ReadUInt32LittleEndian(call.Read(4));
            var raw = ids.Read((int)n * 16);
            for (var i = 0; i < Math.Min(got, n); i++) set.Add(IdOf(raw.AsSpan(i * 16)));
        }
        return set;
    }

    internal static void Detach(string device, Action<string> log)
    {
        using var dev = new Native(Utf8Z(device));
        var code = Ioctl(FilterDevice, FilterDetach, NameArgs(dev.Address));
        if (code != 0 && code != ENOENT) log("blksnap: detaching from " + device + " failed: " + Error(code));
    }

    /// <summary>One ioctl on a device opened for it; 0 or the errno.</summary>
    private static int Ioctl(string device, uint request, byte[] args)
    {
        var fd = open(device, O_RDWR | O_CLOEXEC, 0);
        if (fd < 0) return Marshal.GetLastWin32Error();
        try
        {
            using var buffer = new Native(args);
            return ioctl(fd, request, buffer.Address) == 0 ? 0 : Marshal.GetLastWin32Error();
        }
        finally { close(fd); }
    }

    private static int ioctl(int fd, uint request, long arg) => ioctl(fd, (nuint)request, (IntPtr)arg);

    private static long Pin(byte[] bytes, out Native native) { native = new Native(bytes); return native.Address; }

    /// <summary>The extents of a file range, from FIEMAP (synced first).</summary>
    private static List<(ulong Physical, ulong Length, uint Flags)> Extents(int fd, long from, long length)
    {
        const int Max = 256;
        var result = new List<(ulong, ulong, uint)>();
        var start = (ulong)from; var end = (ulong)(from + length);
        while (start < end)
        {
            var args = new byte[32 + Max * 56];
            BinaryPrimitives.WriteUInt64LittleEndian(args, start);
            BinaryPrimitives.WriteUInt64LittleEndian(args.AsSpan(8), end - start);
            BinaryPrimitives.WriteUInt32LittleEndian(args.AsSpan(16), 1); // FIEMAP_FLAG_SYNC
            BinaryPrimitives.WriteUInt32LittleEndian(args.AsSpan(24), Max);
            using var buffer = new Native(args);
            if (ioctl(fd, (nuint)Fiemap, (IntPtr)buffer.Address) != 0)
                throw new IOException("couldn't read where the snapshot's storage is on the disk: " + Error(Marshal.GetLastWin32Error()));
            var bytes = buffer.Read(args.Length);
            var mapped = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(20));
            if (mapped == 0) break;
            var last = false;
            for (var i = 0; i < mapped; i++)
            {
                var e = bytes.AsSpan(32 + i * 56);
                var logical = BinaryPrimitives.ReadUInt64LittleEndian(e);
                var physical = BinaryPrimitives.ReadUInt64LittleEndian(e[8..]);
                var len = BinaryPrimitives.ReadUInt64LittleEndian(e[16..]);
                var flags = BinaryPrimitives.ReadUInt32LittleEndian(e[40..]);
                // Only the part inside the range asked for.
                if (logical < start) { var cut = start - logical; if (cut >= len) continue; physical += cut; len -= cut; logical = start; }
                if (logical + len > end) len = end - logical;
                result.Add((physical, len, flags));
                start = logical + len;
                last |= (flags & 1) != 0;
            }
            if (last) break;
        }
        return result;
    }

    /// <summary>Unmanaged memory holding a copy of some bytes, freed on dispose.</summary>
    private sealed class Native : IDisposable
    {
        private IntPtr _p;
        internal Native(byte[] bytes) { _p = Marshal.AllocHGlobal(Math.Max(bytes.Length, 1)); Marshal.Copy(bytes, 0, _p, bytes.Length); }
        internal long Address => _p.ToInt64();
        internal byte[] Read(int length) { var b = new byte[length]; Marshal.Copy(_p, b, 0, length); return b; }
        public void Dispose() { if (_p != IntPtr.Zero) { Marshal.FreeHGlobal(_p); _p = IntPtr.Zero; } }
    }

    internal static string Describe(Guid id) => id.ToString("D", CultureInfo.InvariantCulture);
}
