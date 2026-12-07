using System;
using System.Runtime.InteropServices;
using System.Threading;

namespace Backspace.Services.Platform.Unix;

/// <summary>
/// Whether macOS considers the connection metered (U335; owner, 7 December
/// 2026: "Address ALL the gaps"). macOS tells programs only through its
/// Network framework: a path is "expensive" (a phone's hotspot, cellular) or
/// "constrained" (Low Data Mode, set per network in System Settings). Either
/// one is what Windows calls metered.
///
/// The framework answers through a callback block. A block with nothing
/// captured is a fixed structure (Apple's block ABI): the global-block class,
/// flags, the function to call and a size descriptor, built here once in
/// unmanaged memory and never freed. The monitor runs for the life of the
/// process on its own dispatch queue; <see cref="Metered"/> reads its latest
/// answer.
/// </summary>
internal static class MacNetworkPath
{
    private const string Network = "/System/Library/Frameworks/Network.framework/Network";
    private const string System = "/usr/lib/libSystem.B.dylib";

    [DllImport(Network)] private static extern IntPtr nw_path_monitor_create();
    [DllImport(Network)] private static extern void nw_path_monitor_set_queue(IntPtr monitor, IntPtr queue);
    [DllImport(Network)] private static extern void nw_path_monitor_set_update_handler(IntPtr monitor, IntPtr handler);
    [DllImport(Network)] private static extern void nw_path_monitor_start(IntPtr monitor);
    [DllImport(Network)] [return: MarshalAs(UnmanagedType.U1)] private static extern bool nw_path_is_expensive(IntPtr path);
    [DllImport(Network)] [return: MarshalAs(UnmanagedType.U1)] private static extern bool nw_path_is_constrained(IntPtr path);
    [DllImport(Network)] private static extern int nw_path_get_status(IntPtr path);
    [DllImport(System)] private static extern IntPtr dispatch_queue_create(string label, IntPtr attributes);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void PathHandler(IntPtr block, IntPtr path);

    private const int BlockIsGlobal = 1 << 28;
    private const int StatusSatisfied = 1;

    private static readonly object Gate = new();
    private static readonly ManualResetEventSlim FirstAnswer = new(false);
    private static PathHandler? _handler; // Kept alive: the framework calls it for the life of the process.
    private static IntPtr _monitor;
    private static volatile int _answer = -1; // -1 none yet, 0 not metered, 1 metered
    private static string _detail = "";

    /// <summary>What the last answer was based on, for the log.</summary>
    internal static string Detail => _detail;

    /// <summary>Metered now; null when the framework can't be used or hasn't
    /// answered within two seconds of the first question.</summary>
    internal static bool? Metered()
    {
        if (!OperatingSystem.IsMacOS()) return null;
        if (!Start()) return null;
        FirstAnswer.Wait(TimeSpan.FromSeconds(2));
        return _answer switch { 0 => false, 1 => true, _ => null };
    }

    private static bool Start()
    {
        lock (Gate)
        {
            if (_monitor != IntPtr.Zero) return true;
            try
            {
                var globalBlockClass = NativeLibrary.GetExport(NativeLibrary.Load(System), "_NSConcreteGlobalBlock");
                _handler = OnPath;
                // struct Block_descriptor { unsigned long reserved; unsigned long size; }
                var descriptor = Marshal.AllocHGlobal(2 * IntPtr.Size);
                Marshal.WriteInt64(descriptor, 0, 0);
                Marshal.WriteInt64(descriptor, 8, 32);
                // struct Block_literal { void *isa; int flags; int reserved; void *invoke; struct Block_descriptor *descriptor; }
                var block = Marshal.AllocHGlobal(32);
                Marshal.WriteIntPtr(block, 0, globalBlockClass);
                Marshal.WriteInt32(block, 8, BlockIsGlobal);
                Marshal.WriteInt32(block, 12, 0);
                Marshal.WriteIntPtr(block, 16, Marshal.GetFunctionPointerForDelegate(_handler));
                Marshal.WriteIntPtr(block, 24, descriptor);

                var monitor = nw_path_monitor_create();
                if (monitor == IntPtr.Zero) return false;
                nw_path_monitor_set_queue(monitor, dispatch_queue_create("app.backspace.network-path", IntPtr.Zero));
                nw_path_monitor_set_update_handler(monitor, block);
                nw_path_monitor_start(monitor);
                _monitor = monitor;
                return true;
            }
            catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
            {
                return false;
            }
        }
    }

    private static void OnPath(IntPtr block, IntPtr path)
    {
        try
        {
            var expensive = nw_path_is_expensive(path);
            var constrained = nw_path_is_constrained(path);
            var connected = nw_path_get_status(path) == StatusSatisfied;
            _detail = !connected ? "no connection"
                : expensive && constrained ? "an expensive connection in Low Data Mode"
                : expensive ? "an expensive connection (a phone's hotspot or cellular)"
                : constrained ? "Low Data Mode is on for this network"
                : "an ordinary connection";
            _answer = connected && (expensive || constrained) ? 1 : 0;
        }
        catch { _answer = -1; }
        finally { FirstAnswer.Set(); }
    }
}
