using System;
using System.IO;
using System.Runtime.InteropServices;
using Serilog;

namespace Backspace.Services.Fuse;

/// <summary>
/// The system's FUSE library, loaded at run time (U333; owner, 9 December
/// 2026: "do it extremely [well], failure is not an option"). Backspace serves
/// a mounted backup itself, as it does through WinFsp on Windows, instead of
/// through a WebDAV hop:
/// <list type="bullet">
/// <item>Linux: libfuse 3 (libfuse3.so.3, or .so.4 from 3.17), installed with
/// the fuse3 package.</item>
/// <item>macOS: FUSE-T's libfuse 3 (no kernel extension: it serves the file
/// system to macOS's own NFS client).</item>
/// </list>
/// Both are the same high-level libfuse 3 interface, called through function
/// pointers so nothing is linked at build time and a computer without FUSE
/// still starts. Linux's library versions its symbols: <c>fuse_new</c> has no
/// default version from 3.17, so each function is asked for by version
/// (dlvsym), the way a program built against libfuse 3.1 or 3.12 would bind.
/// FUSE-T's library exports the same functions under their own names.
/// </summary>
internal sealed class FuseLibrary
{
    private static ILogger _log => AppLogger.For<FuseLibrary>();

    // ---- the C interface, as the library expects it ----

    [StructLayout(LayoutKind.Sequential)]
    internal struct Args
    {
        public int Argc;
        public IntPtr Argv;
        public int Allocated;
    }

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] internal delegate IntPtr NewFn(ref Args args, IntPtr operations, nuint size, IntPtr userData);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] internal delegate int MountFn(IntPtr fuse, IntPtr mountpoint);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] internal delegate int LoopFn(IntPtr fuse, IntPtr config);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] internal delegate void FuseFn(IntPtr fuse);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] internal delegate IntPtr ConfigCreateFn();
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] internal delegate void ConfigSetFn(IntPtr config, uint value);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] internal delegate void FreeArgsFn(ref Args args);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] internal delegate void SetLogFn(IntPtr function);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] internal delegate void LogFn(int level, IntPtr format, IntPtr arguments);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate uint IdFn();
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int SigactionFn(int signal, IntPtr action, IntPtr previous);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int KillFn(int pid, int signal);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int PidFn();
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int FormatFn(byte[] buffer, nuint size, IntPtr format, IntPtr arguments);

    /// <summary>Where <c>struct stat</c>'s fields are: they differ between
    /// Linux on Intel, Linux on ARM and macOS.</summary>
    internal enum Layout { LinuxX64, LinuxArm64, Darwin }

    public required string Path { get; init; }
    public required Layout StatLayout { get; init; }
    public required NewFn New { get; init; }
    public required MountFn Mount { get; init; }
    public required LoopFn Loop { get; init; }
    /// <summary>Which loop: 3.12's takes a configuration made by
    /// <see cref="ConfigCreate"/>, or none.</summary>
    public bool LoopTakesConfig { get; init; }
    /// <summary>The loop of libfuse 3.2 to 3.11 reads the
    /// <see cref="OldLoopConfig"/> it is given without looking whether there
    /// is one: given none, Backspace crashed at every Mount on Ubuntu 22.04
    /// (libfuse 3.10; review, 30 December 2026, U463).</summary>
    public bool LoopTakesOldConfig { get; init; }

    /// <summary>libfuse 3.2's <c>struct fuse_loop_config</c>.</summary>
    [StructLayout(LayoutKind.Sequential)]
    internal struct OldLoopConfig
    {
        public int CloneFd;
        public uint MaxIdleThreads;
    }
    public required FuseFn Unmount { get; init; }
    public required FuseFn Destroy { get; init; }
    public required FuseFn Exit { get; init; }
    public ConfigCreateFn? ConfigCreate { get; init; }
    public ConfigSetFn? ConfigSetMaxThreads { get; init; }
    public FuseFn? ConfigDestroy { get; init; }
    public FreeArgsFn? FreeArgs { get; init; }
    public uint UserId { get; init; }
    public uint GroupId { get; init; }
    private SigactionFn? Sigaction { get; init; }
    private KillFn? Kill { get; init; }
    private PidFn? ProcessId { get; init; }
    private static readonly object _mountLock = new();

    /// <summary>fuse_mount, leaving the program's SIGCHLD handler as it was.
    /// FUSE-T's fuse_mount sets SIGCHLD to its default before starting its
    /// NFS server, and .NET learns that a process it started has ended only
    /// through its own SIGCHLD handler: without it every process started
    /// afterwards (restic reading a file, a mount check) seemed to run
    /// forever, and the mounted folder hung on GitHub's Mac (U333). The
    /// handler is put back as soon as fuse_mount returns, and SIGCHLD is sent
    /// once so .NET looks at any process that ended meanwhile. Linux's libfuse
    /// leaves the signal alone; restoring it there changes nothing.</summary>
    internal int MountKeepingChildSignal(IntPtr fuse, IntPtr mountpoint)
    {
        var signal = IsMac ? 20 : 17; // SIGCHLD
        var saved = Marshal.AllocHGlobal(512); // larger than struct sigaction anywhere
        try
        {
            lock (_mountLock)
            {
                for (var i = 0; i < 512; i += 8) Marshal.WriteInt64(saved, i, 0);
                var kept = Sigaction is not null && Sigaction(signal, IntPtr.Zero, saved) == 0;
                try { return Mount(fuse, mountpoint); }
                finally
                {
                    if (kept)
                    {
                        if (Sigaction!(signal, saved, IntPtr.Zero) != 0) _log.Warning("SIGCHLD's handler could not be put back after mounting");
                        else if (Kill is not null && ProcessId is not null) Kill(ProcessId(), signal);
                    }
                }
            }
        }
        finally { Marshal.FreeHGlobal(saved); }
    }

    internal bool IsMac => StatLayout == Layout.Darwin;

    /// <summary>FUSE-T's library on a Mac: installed for all accounts, or
    /// for this one only.</summary>
    internal static string[] MacCandidates => MacCandidatesOverride ??
    [
        "/Library/Application Support/fuse-t/lib/libfuse3.4.dylib",
        System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Library/Application Support/fuse-t/lib/libfuse3.4.dylib"),
    ];

    /// <summary>Tests: another Mac library in place of FUSE-T's (macFUSE's
    /// libfuse3, to compare its FSKit backend, U333).</summary>
    internal static string[]? MacCandidatesOverride;

    /// <summary>Tests: forget the loaded library, so another one is loaded.</summary>
    internal static void ForgetForTests() { lock (Gate) { _loaded = null; _why = null; } }

    private static readonly object Gate = new();
    private static FuseLibrary? _loaded;
    private static string? _why;

    /// <summary>Tests: pretend the library is missing.</summary>
    internal static bool Disabled;

    /// <summary>The library, or null with the reason it can't be used.</summary>
    internal static FuseLibrary? TryLoad(out string? why)
    {
        if (Disabled) { why = "FUSE is turned off for this test."; return null; }
        lock (Gate)
        {
            // A library that loaded stays loaded; one that didn't is looked
            // for again (it may have been installed since).
            if (_loaded is null) (_loaded, _why) = Load();
            why = _why;
            return _loaded;
        }
    }

    /// <summary>True when this computer has the library (installed or not
    /// yet loaded), without loading it.</summary>
    internal static bool Present()
    {
        if (OperatingSystem.IsMacOS()) return Array.Exists(MacCandidates, File.Exists);
        return TryLoad(out _) is not null;
    }

    private static (FuseLibrary?, string?) Load()
    {
        try
        {
            if (OperatingSystem.IsLinux()) return LoadLinux();
            if (OperatingSystem.IsMacOS()) return LoadMac();
            return (null, "FUSE is used on macOS and Linux only.");
        }
        catch (Exception ex)
        {
            _log.Warning(ex, "The FUSE library could not be loaded");
            return (null, "The FUSE library could not be loaded: " + ex.Message);
        }
    }

    private static (FuseLibrary?, string?) LoadLinux()
    {
        IntPtr handle = IntPtr.Zero;
        string? path = null;
        foreach (var name in new[] { "libfuse3.so.3", "libfuse3.so.4", "libfuse3.so" })
            if (NativeLibrary.TryLoad(name, out handle)) { path = name; break; }
        if (path is null) return (null, "libfuse 3 isn't installed (the fuse3 package).");

        var libc = NativeLibrary.TryLoad("libc.so.6", out var c) ? c : IntPtr.Zero;
        var dlvsym = Export(libc, "dlvsym");
        if (dlvsym == IntPtr.Zero && NativeLibrary.TryLoad("libdl.so.2", out var dl)) dlvsym = Export(dl, "dlvsym");
        var versioned = dlvsym == IntPtr.Zero ? null : Marshal.GetDelegateForFunctionPointer<VersionedFn>(dlvsym);

        IntPtr Find(string name, params string[] versions)
        {
            if (versioned is not null)
                foreach (var version in versions)
                {
                    var p = versioned(handle, name, version);
                    if (p != IntPtr.Zero) return p;
                }
            // musl has no symbol versions: the plain name is the only one.
            return Export(handle, name);
        }

        var newFn = Find("fuse_new", "FUSE_3.1", "FUSE_3.0");
        var loop312 = versioned is null ? IntPtr.Zero : versioned(handle, "fuse_loop_mt", "FUSE_3.12");
        // 3.0's takes a number, 0 here; 3.2's a structure.
        var loop30 = versioned is null ? IntPtr.Zero : versioned(handle, "fuse_loop_mt", "FUSE_3.0");
        var loop = loop312 != IntPtr.Zero ? loop312 : loop30 != IntPtr.Zero ? loop30 : Find("fuse_loop_mt", "FUSE_3.2");
        var newerWithoutVersions = Export(handle, "fuse_loop_cfg_create") != IntPtr.Zero;
        var library = Build(path, handle, ProcessLayout(), newFn, Find("fuse_mount", "FUSE_3.0"), loop, loop312 != IntPtr.Zero,
            loop312 == IntPtr.Zero && loop30 == IntPtr.Zero && !newerWithoutVersions,
            Find("fuse_unmount", "FUSE_3.0"), Find("fuse_destroy", "FUSE_3.0"), Find("fuse_exit", "FUSE_3.0"),
            Find("fuse_loop_cfg_create", "FUSE_3.12"), Find("fuse_loop_cfg_set_max_threads", "FUSE_3.12"), Find("fuse_loop_cfg_destroy", "FUSE_3.12"),
            Find("fuse_opt_free_args", "FUSE_3.0"), Find("fuse_set_log_func", "FUSE_3.7"), libc);
        return library is null ? (null, "This libfuse 3 lacks functions Backspace needs.") : (library, null);
    }

    private static (FuseLibrary?, string?) LoadMac()
    {
        foreach (var path in MacCandidates)
        {
            if (!File.Exists(path) || !NativeLibrary.TryLoad(path, out var handle)) continue;
            NativeLibrary.TryLoad("/usr/lib/libSystem.B.dylib", out var libc);
            var loop312 = Export(handle, "fuse_loop_mt_312");
            var library = Build(path, handle, Layout.Darwin, Export(handle, "fuse_new_31"), Export(handle, "fuse_mount"),
                loop312 != IntPtr.Zero ? loop312 : Export(handle, "fuse_loop_mt_32"), loop312 != IntPtr.Zero, loop312 == IntPtr.Zero,
                Export(handle, "fuse_unmount"), Export(handle, "fuse_destroy"), Export(handle, "fuse_exit"),
                Export(handle, "fuse_loop_cfg_create"), Export(handle, "fuse_loop_cfg_set_max_threads"), Export(handle, "fuse_loop_cfg_destroy"),
                Export(handle, "fuse_opt_free_args"), Export(handle, "fuse_set_log_func"), libc);
            if (library is not null) return (library, null);
            return (null, "FUSE-T's library at " + path + " lacks functions Backspace needs.");
        }
        return (null, "FUSE-T isn't installed.");
    }

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate IntPtr VersionedFn(IntPtr handle, [MarshalAs(UnmanagedType.LPUTF8Str)] string name, [MarshalAs(UnmanagedType.LPUTF8Str)] string version);

    private static IntPtr Export(IntPtr library, string name) =>
        library != IntPtr.Zero && NativeLibrary.TryGetExport(library, name, out var p) ? p : IntPtr.Zero;

    private static Layout ProcessLayout() => RuntimeInformation.ProcessArchitecture switch
    {
        Architecture.X64 => Layout.LinuxX64,
        Architecture.Arm64 => Layout.LinuxArm64,
        var other => throw new PlatformNotSupportedException("Backspace's FUSE file system knows Linux on x64 and ARM64, not " + other + "."),
    };

    private static FuseLibrary? Build(string path, IntPtr handle, Layout layout, IntPtr newFn, IntPtr mount, IntPtr loop, bool loopTakesConfig, bool loopTakesOldConfig,
        IntPtr unmount, IntPtr destroy, IntPtr exit, IntPtr cfgCreate, IntPtr cfgMax, IntPtr cfgDestroy, IntPtr freeArgs, IntPtr setLog, IntPtr libc)
    {
        if (newFn == IntPtr.Zero || mount == IntPtr.Zero || loop == IntPtr.Zero || unmount == IntPtr.Zero || destroy == IntPtr.Zero || exit == IntPtr.Zero)
        {
            _log.Warning("FUSE library {Path} lacks a function: new {New}, mount {Mount}, loop {Loop}, unmount {Unmount}, destroy {Destroy}, exit {Exit}",
                path, newFn != IntPtr.Zero, mount != IntPtr.Zero, loop != IntPtr.Zero, unmount != IntPtr.Zero, destroy != IntPtr.Zero, exit != IntPtr.Zero);
            return null;
        }
        T? Optional<T>(IntPtr p) where T : Delegate => p == IntPtr.Zero ? null : Marshal.GetDelegateForFunctionPointer<T>(p);
        var getuid = Optional<IdFn>(Export(libc, "getuid"));
        var getgid = Optional<IdFn>(Export(libc, "getgid"));
        var library = new FuseLibrary
        {
            Path = path,
            StatLayout = layout,
            New = Marshal.GetDelegateForFunctionPointer<NewFn>(newFn),
            Mount = Marshal.GetDelegateForFunctionPointer<MountFn>(mount),
            Loop = Marshal.GetDelegateForFunctionPointer<LoopFn>(loop),
            LoopTakesConfig = loopTakesConfig && cfgCreate != IntPtr.Zero && cfgDestroy != IntPtr.Zero,
            LoopTakesOldConfig = loopTakesOldConfig,
            Unmount = Marshal.GetDelegateForFunctionPointer<FuseFn>(unmount),
            Destroy = Marshal.GetDelegateForFunctionPointer<FuseFn>(destroy),
            Exit = Marshal.GetDelegateForFunctionPointer<FuseFn>(exit),
            ConfigCreate = Optional<ConfigCreateFn>(cfgCreate),
            ConfigSetMaxThreads = Optional<ConfigSetFn>(cfgMax),
            ConfigDestroy = Optional<FuseFn>(cfgDestroy),
            FreeArgs = Optional<FreeArgsFn>(freeArgs),
            Sigaction = Optional<SigactionFn>(Export(libc, "sigaction")),
            Kill = Optional<KillFn>(Export(libc, "kill")),
            ProcessId = Optional<PidFn>(Export(libc, "getpid")),
            UserId = getuid?.Invoke() ?? 0,
            GroupId = getgid?.Invoke() ?? 0,
        };
        InstallLog(setLog, Export(libc, "vsnprintf"));
        _log.Information("FUSE library {Path} loaded ({Loop})", path, library.LoopTakesConfig ? "threads configurable" : "older loop");
        return library;
    }

    // libfuse's own messages (a refused option, a failed mount) go to the
    // app log instead of a terminal nobody sees.
    private static LogFn? _logFunction;
    private static FormatFn? _format;

    private static void InstallLog(IntPtr setLog, IntPtr vsnprintf)
    {
        if (setLog == IntPtr.Zero || vsnprintf == IntPtr.Zero || _logFunction is not null) return;
        _format = Marshal.GetDelegateForFunctionPointer<FormatFn>(vsnprintf);
        _logFunction = LogMessage;
        Marshal.GetDelegateForFunctionPointer<SetLogFn>(setLog)(Marshal.GetFunctionPointerForDelegate(_logFunction));
    }

    private static void LogMessage(int level, IntPtr format, IntPtr arguments)
    {
        try
        {
            var buffer = new byte[1024];
            var n = _format!(buffer, (nuint)buffer.Length, format, arguments);
            var text = System.Text.Encoding.UTF8.GetString(buffer, 0, Math.Clamp(n, 0, buffer.Length - 1)).TrimEnd();
            // FUSE_LOG_ERR is 3, FUSE_LOG_WARNING 4, FUSE_LOG_DEBUG 7.
            if (level <= 4) _log.Warning("libfuse: {Message}", text);
            else _log.Debug("libfuse: {Message}", text);
        }
        catch (Exception) { }
    }
}
