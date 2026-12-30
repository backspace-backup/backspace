using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Backspace.Services.WebDav;
using Serilog;

namespace Backspace.Services.Fuse;

/// <summary>
/// One backup mounted through FUSE (U333): the library's calls are answered
/// by a <see cref="FuseSnapshotFs"/>, on libfuse's own threads, until the
/// folder is unmounted. libfuse's thread pool is raised to 64 so reads
/// waiting for a download never hold up folder listings.
///
/// <para>Lifetime is what keeps this safe. The callbacks handed to libfuse,
/// the option strings and the operations table stay alive until the loop
/// thread has returned and the library has freed its file system. If the
/// loop never returns (a stuck system call), they stay alive for good
/// rather than risk a call into freed memory.</para>
/// </summary>
internal sealed class FuseMount : IDisposable
{
    private static ILogger _log => AppLogger.For<FuseMount>();

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int GetAttrFn(IntPtr path, IntPtr stat, IntPtr info);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int OpenFn(IntPtr path, IntPtr info);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int ReadFn(IntPtr path, IntPtr buffer, nuint size, long offset, IntPtr info);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int ReadDirFn(IntPtr path, IntPtr buffer, IntPtr filler, long offset, IntPtr info, int flags);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int FillerFn(IntPtr buffer, IntPtr name, IntPtr stat, long offset, int flags);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int AccessFn(IntPtr path, int mask);

    // Slots in libfuse 3's struct fuse_operations (identical in FUSE-T's).
    private const int SlotGetAttr = 0, SlotOpen = 12, SlotRead = 13, SlotRelease = 17, SlotReadDir = 24, SlotAccess = 29;
    // Up to lseek (libfuse 3.8): a longer table makes older libraries warn.
    private const int Slots = 43;
    // fuse_file_info: flags at 0, its bit fields at 4 (keep_cache is bit 2), fh at 16.
    private const int InfoFlags = 0, InfoBits = 4, InfoHandle = 16, KeepCache = 1 << 2;
    private const int ReadDirPlus = 1, FillDirPlus = 2;
    private const int MaxThreads = 64;

    private static readonly List<FuseMount> Abandoned = new();

    /// <summary>FUSE-T keeps a mount's NFS server, its monitor connection and
    /// its waiting thread in variables shared by the whole program: a second
    /// mount overwrites them, and unmounting either then ends the other's
    /// server (GitHub's Mac, 9 December 2026: the second folder never
    /// appeared). So a Mac serves one folder through FUSE at a time; the
    /// registry serves any other through WebDAV. Held from the mount until
    /// libfuse has freed it.</summary>
    private static readonly object MacSlotGate = new();
    private static FuseMount? _macHolder;
    internal const string MacBusy = "FUSE-T serves one backup at a time and another one is mounted";

    private readonly FuseLibrary _library;
    private readonly FuseSnapshotFs _fs;
    private readonly string _folder;
    private readonly List<Delegate> _callbacks = new();
    private readonly List<IntPtr> _allocations = new();
    private IntPtr _fuse;
    private Thread? _loop;
    private readonly ManualResetEventSlim _loopEnded = new();
    private readonly System.Threading.Tasks.TaskCompletionSource _ended = new(System.Threading.Tasks.TaskCreationOptions.RunContinuationsAsynchronously);
    /// <summary>Finished once nothing serves the folder any more: disposed, or
    /// ejected in the file manager.</summary>
    internal System.Threading.Tasks.Task Ended => _ended.Task;
    // The loop thread frees libfuse's file system under this lock, and
    // fuse_exit is only called under it while not yet freed.
    private readonly object _nativeGate = new();
    private bool _freed;
    private int _loopResult;
    private int _disposed;
    private FillerFn? _filler;
    private IntPtr _fillerPointer;
    private readonly object _fillerGate = new();

    public string Folder => _folder;
    public string LibraryPath => _library.Path;

    private FuseMount(FuseLibrary library, ISnapshotTreeProvider provider, string folder)
    {
        _library = library;
        _fs = new FuseSnapshotFs(provider);
        _folder = folder;
    }

    /// <summary>Mounts <paramref name="provider"/> at <paramref name="folder"/>
    /// and waits until the system shows it there. Throws
    /// <see cref="IOException"/> with the reason when it can't.</summary>
    public static async Task<FuseMount> MountAsync(FuseLibrary library, ISnapshotTreeProvider provider, string folder, string volumeName,
        Func<string, bool> isMountPoint, CancellationToken ct)
    {
        var mount = new FuseMount(library, provider, folder);
        if (library.IsMac)
            lock (MacSlotGate)
            {
                if (_macHolder is not null) throw new IOException(MacBusy + ".");
                _macHolder = mount;
            }
        try
        {
            mount.Start(volumeName);
            var since = Stopwatch.StartNew();
            while (!isMountPoint(folder))
            {
                if (mount._loopEnded.IsSet) throw new IOException($"FUSE stopped before the folder appeared (code {mount._loopResult}).");
                if (since.Elapsed > TimeSpan.FromSeconds(30)) throw new IOException("The folder didn't appear within 30 seconds.");
                await Task.Delay(50, ct).ConfigureAwait(false);
            }
            if (OperatingSystem.IsLinux()) mount._connection = Connection(folder);
            return mount;
        }
        catch
        {
            mount.Dispose();
            throw;
        }
    }

    /// <summary>The options handed to libfuse. Linux: read-only, unmounted
    /// by fusermount3 should Backspace end without unmounting, and the
    /// kernel keeps what it read (a backup never changes while mounted).
    /// macOS (FUSE-T): read-only, with the backup's name in Finder.</summary>
    /// <summary>FUSE-T's NFS tuning. A larger rwsize lets the Mac's NFS client
    /// read in bigger requests than its small default: at 1 MiB a 256 MiB file
    /// read three to six times faster on GitHub's Mac, but a folder listing
    /// waited 191 ms behind a 40 MB/s download (FuseTuningTests and E74,
    /// 9 December 2026), so a middle size is used. nonamedattr and noatime
    /// spare calls this read-only file system, which has no extended
    /// attributes, never answers.</summary>
    internal const string MacTuning = "rwsize=262144,nonamedattr,noatime";

    /// <summary>Tests: other FUSE-T tuning in place of <see cref="MacTuning"/>
    /// ("" for none), to compare them on GitHub's Mac.</summary>
    internal static string? MacTuningOverride { get; set; }

    /// <summary>Tests: how many of each call libfuse made (getattr, readdir,
    /// open, read, access), to see what a listing costs.</summary>
    internal static readonly long[] CallCounts = new long[5];

    internal static string Options(bool mac, string volumeName)
    {
        const string cache = "kernel_cache,entry_timeout=86400,attr_timeout=86400,negative_timeout=86400";
        if (!mac) return "ro,fsname=backspace,subtype=backspace,auto_unmount," + cache;
        // A comma or backslash would end or escape the option.
        var name = new StringBuilder();
        foreach (var c in volumeName) name.Append(c is ',' or '\\' or '\0' ? ' ' : c);
        var clean = name.ToString().Trim();
        var tuning = MacTuningOverride ?? MacTuning;
        return "ro,fsname=backspace,volname=" + (clean.Length == 0 ? "Backup" : clean) + "," + cache
            + (tuning.Length == 0 ? "" : "," + tuning);
    }

    private void Start(string volumeName)
    {
        var ops = Alloc(Slots * IntPtr.Size);
        Put(ops, SlotGetAttr, (GetAttrFn)GetAttr);
        Put(ops, SlotOpen, (OpenFn)Open);
        Put(ops, SlotRead, (ReadFn)Read);
        Put(ops, SlotRelease, (OpenFn)Release);
        Put(ops, SlotReadDir, (ReadDirFn)ReadDir);
        Put(ops, SlotAccess, (AccessFn)Access);

        var argv = new[] { "backspace", "-o", Options(_library.IsMac, volumeName) };
        var vector = Alloc((argv.Length + 1) * IntPtr.Size);
        for (var i = 0; i < argv.Length; i++) Marshal.WriteIntPtr(vector, i * IntPtr.Size, Utf8(argv[i]));
        var args = new FuseLibrary.Args { Argc = argv.Length, Argv = vector, Allocated = 0 };
        _fuse = _library.New(ref args, ops, (nuint)(Slots * IntPtr.Size), IntPtr.Zero);
        // The library may have copied the arguments while reading them.
        if (args.Allocated != 0) _library.FreeArgs?.Invoke(ref args);
        if (_fuse == IntPtr.Zero) throw new IOException("FUSE refused the file system's options (the app log has libfuse's message).");

        var mountpoint = Utf8(_folder);
        var mounted = _library.MountKeepingChildSignal(_fuse, mountpoint);
        if (mounted != 0)
        {
            _library.Destroy(_fuse);
            _fuse = IntPtr.Zero;
            throw new IOException($"FUSE could not mount the folder (code {mounted}; the app log has libfuse's message).");
        }

        _loop = new Thread(RunLoop) { IsBackground = true, Name = "FUSE " + Path.GetFileName(_folder) };
        _loop.Start();
    }

    private void RunLoop()
    {
        var fuse = _fuse;
        IntPtr config = IntPtr.Zero;
        try
        {
            if (_library.LoopTakesOldConfig)
            {
                var old = Marshal.AllocHGlobal(Marshal.SizeOf<FuseLibrary.OldLoopConfig>());
                try
                {
                    Marshal.StructureToPtr(new FuseLibrary.OldLoopConfig { MaxIdleThreads = 10 }, old, false);
                    _loopResult = _library.Loop(fuse, old);
                }
                finally { Marshal.FreeHGlobal(old); }
                _log.Information("FUSE loop for {Folder} ended ({Code})", _folder, _loopResult);
                return;
            }
            if (_library.LoopTakesConfig)
            {
                config = _library.ConfigCreate!();
                if (config != IntPtr.Zero) _library.ConfigSetMaxThreads?.Invoke(config, MaxThreads);
            }
            _loopResult = _library.Loop(fuse, config);
            _log.Information("FUSE loop for {Folder} ended ({Code})", _folder, _loopResult);
        }
        catch (Exception ex) { _log.Error(ex, "FUSE loop for {Folder} failed", _folder); _loopResult = -1; }
        finally
        {
            lock (_nativeGate)
            {
                try
                {
                    if (config != IntPtr.Zero) _library.ConfigDestroy?.Invoke(config);
                    _library.Unmount(fuse);
                    _library.Destroy(fuse);
                }
                catch (Exception ex) { _log.Warning(ex, "Freeing FUSE for {Folder} failed", _folder); }
                _freed = true;
                ReleaseMacSlot();
                _loopEnded.Set();
                _ended.TrySetResult();
            }
        }
    }

    // ---- libfuse's calls ----

    private int GetAttr(IntPtr path, IntPtr stat, IntPtr info)
    {
        Interlocked.Increment(ref CallCounts[0]);
        try
        {
            var result = _fs.GetAttr(PathOf(path), out var entry);
            if (result == 0) WriteStat(stat, entry!);
            return result;
        }
        catch (Exception ex) { return Failed(ex); }
    }

    private int Access(IntPtr path, int mask)
    {
        Interlocked.Increment(ref CallCounts[4]);
        try { return _fs.Access(PathOf(path), mask); }
        catch (Exception ex) { return Failed(ex); }
    }

    private int Open(IntPtr path, IntPtr info)
    {
        Interlocked.Increment(ref CallCounts[2]);
        try
        {
            var result = _fs.Open(PathOf(path), Marshal.ReadInt32(info, InfoFlags), out var handle);
            if (result != 0) return result;
            Marshal.WriteInt64(info, InfoHandle, (long)handle);
            // The backup can't change while mounted: what the kernel read
            // stays valid for every later open.
            Marshal.WriteInt32(info, InfoBits, Marshal.ReadInt32(info, InfoBits) | KeepCache);
            return 0;
        }
        catch (Exception ex) { return Failed(ex); }
    }

    private int Read(IntPtr path, IntPtr buffer, nuint size, long offset, IntPtr info)
    {
        Interlocked.Increment(ref CallCounts[3]);
        try
        {
            var handle = (ulong)Marshal.ReadInt64(info, InfoHandle);
            var length = (int)Math.Min(size, int.MaxValue);
            var managed = System.Buffers.ArrayPool<byte>.Shared.Rent(length);
            try
            {
                var read = _fs.Read(handle, managed.AsSpan(0, length), offset);
                if (read > 0) Marshal.Copy(managed, 0, buffer, read);
                return read;
            }
            finally { System.Buffers.ArrayPool<byte>.Shared.Return(managed); }
        }
        catch (Exception ex) { return Failed(ex); }
    }

    private int Release(IntPtr path, IntPtr info)
    {
        try { return _fs.Release((ulong)Marshal.ReadInt64(info, InfoHandle)); }
        catch (Exception ex) { return Failed(ex); }
    }

    private int ReadDir(IntPtr path, IntPtr buffer, IntPtr filler, long offset, IntPtr info, int flags)
    {
        Interlocked.Increment(ref CallCounts[1]);
        try
        {
            var result = _fs.ReadDir(PathOf(path), out var children);
            if (result != 0) return result;
            var fill = Filler(filler);
            var plus = (flags & ReadDirPlus) != 0 ? FillDirPlus : 0;
            var stat = Marshal.AllocHGlobal(StatSize);
            var name = IntPtr.Zero;
            var nameSize = 0;
            try
            {
                // "." and "..": every Unix folder lists them.
                ZeroStat(stat);
                WriteMode(stat, directory: true);
                if (Add(".") != 0 || Add("..") != 0) return 0;
                foreach (var child in children)
                {
                    WriteStat(stat, child);
                    if (Add(FuseSnapshotFs.Leaf(child), plus) != 0) break;
                }
                return 0;
            }
            finally
            {
                Marshal.FreeHGlobal(stat);
                if (name != IntPtr.Zero) Marshal.FreeHGlobal(name);
            }

            int Add(string leaf, int fillFlags = 0)
            {
                var bytes = Encoding.UTF8.GetByteCount(leaf) + 1;
                if (bytes > nameSize)
                {
                    if (name != IntPtr.Zero) Marshal.FreeHGlobal(name);
                    nameSize = Math.Max(bytes, 512);
                    name = Marshal.AllocHGlobal(nameSize);
                }
                var encoded = Encoding.UTF8.GetBytes(leaf);
                Marshal.Copy(encoded, 0, name, encoded.Length);
                Marshal.WriteByte(name, encoded.Length, 0);
                return fill(buffer, name, stat, 0, fillFlags);
            }
        }
        catch (Exception ex) { return Failed(ex); }
    }

    private FillerFn Filler(IntPtr pointer)
    {
        // libfuse passes the same filler every time.
        lock (_fillerGate)
        {
            if (_filler is null || _fillerPointer != pointer)
            {
                _filler = Marshal.GetDelegateForFunctionPointer<FillerFn>(pointer);
                _fillerPointer = pointer;
            }
            return _filler;
        }
    }

    private int Failed(Exception ex)
    {
        _log.Warning(ex, "A FUSE call on {Folder} failed", _folder);
        return -FuseSnapshotFs.EIO;
    }

    private static string PathOf(IntPtr path) => Marshal.PtrToStringUTF8(path) ?? "/";

    // ---- struct stat ----

    private int StatSize => _library.StatLayout == FuseLibrary.Layout.LinuxArm64 ? 128 : 144;

    private static readonly byte[] Zeros = new byte[144];

    private void ZeroStat(IntPtr stat) => Marshal.Copy(Zeros, 0, stat, StatSize);

    private const int S_IFDIR = 0x4000, S_IFREG = 0x8000;

    private void WriteMode(IntPtr stat, bool directory)
    {
        // Ordinary permissions, so copies taken out are ordinary files; the
        // mount itself refuses writes, and FUSE lets only this account in.
        var mode = directory ? S_IFDIR | 0b111_101_101 : S_IFREG | 0b110_100_100;
        var links = directory ? 2 : 1;
        switch (_library.StatLayout)
        {
            case FuseLibrary.Layout.LinuxX64:
                Marshal.WriteInt64(stat, 16, links);
                Marshal.WriteInt32(stat, 24, mode);
                Marshal.WriteInt32(stat, 28, (int)_library.UserId);
                Marshal.WriteInt32(stat, 32, (int)_library.GroupId);
                break;
            case FuseLibrary.Layout.LinuxArm64:
                Marshal.WriteInt32(stat, 16, mode);
                Marshal.WriteInt32(stat, 20, links);
                Marshal.WriteInt32(stat, 24, (int)_library.UserId);
                Marshal.WriteInt32(stat, 28, (int)_library.GroupId);
                break;
            default:
                Marshal.WriteInt16(stat, 4, (short)mode);
                Marshal.WriteInt16(stat, 6, (short)links);
                Marshal.WriteInt32(stat, 16, (int)_library.UserId);
                Marshal.WriteInt32(stat, 20, (int)_library.GroupId);
                break;
        }
    }

    private void WriteStat(IntPtr stat, WebDavEntry entry)
    {
        ZeroStat(stat);
        WriteMode(stat, entry.IsDirectory);
        var size = entry.IsDirectory ? 0 : Math.Max(0, entry.SizeBytes);
        var blocks = (size + 511) / 512;
        var when = new DateTimeOffset(DateTime.SpecifyKind(entry.LastWriteUtc, DateTimeKind.Utc));
        var seconds = when.ToUnixTimeSeconds();
        var nanoseconds = (when.UtcTicks % TimeSpan.TicksPerSecond) * 100;
        if (nanoseconds < 0) { nanoseconds += 1_000_000_000; seconds--; }
        void Time(int at) { Marshal.WriteInt64(stat, at, seconds); Marshal.WriteInt64(stat, at + 8, nanoseconds); }
        switch (_library.StatLayout)
        {
            case FuseLibrary.Layout.LinuxX64:
                Marshal.WriteInt64(stat, 48, size);
                Marshal.WriteInt64(stat, 56, 4096);
                Marshal.WriteInt64(stat, 64, blocks);
                Time(72); Time(88); Time(104);
                break;
            case FuseLibrary.Layout.LinuxArm64:
                Marshal.WriteInt64(stat, 48, size);
                Marshal.WriteInt32(stat, 56, 4096);
                Marshal.WriteInt64(stat, 64, blocks);
                Time(72); Time(88); Time(104);
                break;
            default:
                Time(32); Time(48); Time(64); Time(80);
                Marshal.WriteInt64(stat, 96, size);
                Marshal.WriteInt64(stat, 104, blocks);
                Marshal.WriteInt32(stat, 112, 4096);
                break;
        }
    }

    // ---- memory kept for libfuse ----

    private IntPtr Alloc(int bytes)
    {
        var p = Marshal.AllocHGlobal(bytes);
        _allocations.Add(p);
        Marshal.Copy(new byte[bytes], 0, p, bytes);
        return p;
    }

    private IntPtr Utf8(string text)
    {
        var bytes = Encoding.UTF8.GetBytes(text);
        var p = Alloc(bytes.Length + 1);
        Marshal.Copy(bytes, 0, p, bytes.Length);
        return p;
    }

    private void Put(IntPtr ops, int slot, Delegate callback)
    {
        _callbacks.Add(callback);
        Marshal.WriteIntPtr(ops, slot * IntPtr.Size, Marshal.GetFunctionPointerForDelegate(callback));
    }

    // ---- unmounting ----

    /// <summary>Unmounts and frees everything. Reads waiting for a download
    /// answer at once; a folder still in use is detached (it disappears now
    /// and is freed when the last program lets go).</summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _fs.Stop();
        if (_fuse != IntPtr.Zero && _loop is not null)
        {
            // macOS: unmounted while FUSE-T's NFS server still answers. Ended
            // first, the server leaves a folder in use mounted with nobody
            // behind it, and everything that looks at it waits for ever
            // (GitHub's Mac, 9 December 2026).
            if (_library.IsMac && !_loopEnded.IsSet && !UnmountFolder(_folder, true)) ForceUnmount(_folder, true);
            // Not once the loop has freed it (the folder was ejected in the
            // file manager, say).
            lock (_nativeGate)
                if (!_freed)
                    try { _library.Exit(_fuse); } catch (Exception ex) { _log.Warning(ex, "fuse_exit failed for {Folder}", _folder); }
            // A folder in use (a terminal open in it) is detached at once.
            if (!_loopEnded.IsSet && !UnmountFolder(_folder, _library.IsMac)) ForceUnmount(_folder, _library.IsMac);
            // Linux: a folder detached while a program still has a file open
            // stays served until that program lets go. Ending the connection
            // answers it with an error instead, so unmounting doesn't wait.
            if (!_loopEnded.Wait(TimeSpan.FromSeconds(3)) && _connection is { } connection) Abort(connection);
            if (!_loopEnded.Wait(TimeSpan.FromSeconds(10)))
            {
                ForceUnmount(_folder, _library.IsMac);
                if (!_loopEnded.Wait(TimeSpan.FromSeconds(10)))
                {
                    // Never free what libfuse may still call.
                    _log.Warning("FUSE for {Folder} did not stop; its memory is kept until Backspace quits", _folder);
                    lock (Abandoned) Abandoned.Add(this);
                    return;
                }
            }
        }
        if (_library.IsMac && _fuse != IntPtr.Zero && Platform.Unix.UnixSnapshotMountRegistry.IsMountPoint(_folder))
        {
            ForceUnmount(_folder, true);
            if (Platform.Unix.UnixSnapshotMountRegistry.IsMountPoint(_folder)) Run("/usr/sbin/diskutil", "unmount", "force", _folder);
            if (Platform.Unix.UnixSnapshotMountRegistry.IsMountPoint(_folder)) _log.Warning("{Folder} is still mounted after FUSE stopped", _folder);
        }
        // Never mounted: nothing of FUSE-T's is in use.
        if (_loop is null) ReleaseMacSlot();
        _fs.Dispose();
        foreach (var p in _allocations) Marshal.FreeHGlobal(p);
        _allocations.Clear();
        _callbacks.Clear();
        _loopEnded.Dispose();
    }

    private void ReleaseMacSlot()
    {
        lock (MacSlotGate) if (ReferenceEquals(_macHolder, this)) _macHolder = null;
    }

    private string? _connection;

    /// <summary>Linux: the FUSE connection behind the folder (its device's
    /// minor number, as /proc/self/mountinfo lists it).</summary>
    internal static string? Connection(string folder)
    {
        try
        {
            var full = System.IO.Path.GetFullPath(folder).TrimEnd('/');
            foreach (var line in File.ReadLines("/proc/self/mountinfo"))
            {
                var fields = line.Split(' ');
                if (fields.Length < 5 || Unescape(fields[4]) != full) continue;
                var device = fields[2].Split(':');
                if (device.Length == 2) return device[1];
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        return null;
    }

    private static string Unescape(string field) => System.Text.RegularExpressions.Regex.Replace(field, @"\\([0-7]{3})",
        m => ((char)Convert.ToInt32(m.Groups[1].Value, 8)).ToString());

    private void Abort(string connection)
    {
        try
        {
            File.WriteAllText("/sys/fs/fuse/connections/" + connection + "/abort", "1");
            _log.Information("Ended the FUSE connection of {Folder}: a program still had it open", _folder);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { _log.Warning(ex, "Could not end the FUSE connection of {Folder}", _folder); }
    }

    internal static bool UnmountFolder(string folder, bool mac)
    {
        if (mac) return Run("/sbin/umount", folder);
        return Run("fusermount3", "-u", folder) || Run("fusermount", "-u", folder);
    }

    private static void ForceUnmount(string folder, bool mac)
    {
        if (mac) Run("/sbin/umount", "-f", folder);
        else if (!Run("fusermount3", "-uz", folder)) Run("fusermount", "-uz", folder);
    }

    private static bool Run(string program, params string[] args)
    {
        try
        {
            var start = new ProcessStartInfo(program) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true };
            foreach (var a in args) start.ArgumentList.Add(a);
            using var p = Process.Start(start);
            if (p is null) return false;
            var output = p.StandardOutput.ReadToEndAsync();
            var error = p.StandardError.ReadToEndAsync();
            if (!p.WaitForExit(15_000)) { try { p.Kill(); } catch (InvalidOperationException) { } return false; }
            if (p.ExitCode != 0) _log.Debug("{Program} {Args}: {Code} {Error}", program, string.Join(' ', args), p.ExitCode, error.Result.Trim());
            return p.ExitCode == 0;
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or IOException or InvalidOperationException)
        {
            return false;
        }
    }
}
