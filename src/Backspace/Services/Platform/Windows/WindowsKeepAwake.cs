using System;
using System.Runtime.InteropServices;

namespace Backspace.Services.Platform.Windows;

/// <summary>A Windows power request that keeps the computer from sleeping by
/// itself while a backup runs (U387): <c>PowerRequestSystemRequired</c>,
/// listed by <c>powercfg /requests</c> with its reason. Like any such
/// request, it holds off only the sleep Windows starts when the computer is
/// idle: closing the lid, the power button and Start, Sleep still sleep. On
/// battery, Windows on Modern Standby computers ends such requests five
/// minutes after the sleep timeout; Backspace only asks on mains power.</summary>
internal sealed class WindowsKeepAwake : IDisposable
{
    private const int PowerRequestSystemRequired = 1;
    private const uint PowerRequestContextVersion = 0;
    private const uint PowerRequestContextSimpleString = 0x1;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ReasonContext
    {
        public uint Version;
        public uint Flags;
        [MarshalAs(UnmanagedType.LPWStr)] public string SimpleReasonString;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr PowerCreateRequest(ref ReasonContext context);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool PowerSetRequest(IntPtr request, int type);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool PowerClearRequest(IntPtr request, int type);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr handle);

    private IntPtr _request;

    private WindowsKeepAwake(IntPtr request) => _request = request;

    /// <summary>The request, made and set; null when Windows refused it.</summary>
    internal static WindowsKeepAwake? Start(string reason)
    {
        var context = new ReasonContext { Version = PowerRequestContextVersion, Flags = PowerRequestContextSimpleString, SimpleReasonString = reason };
        var request = PowerCreateRequest(ref context);
        if (request == IntPtr.Zero || request == new IntPtr(-1)) return null;
        if (!PowerSetRequest(request, PowerRequestSystemRequired)) { CloseHandle(request); return null; }
        return new WindowsKeepAwake(request);
    }

    public void Dispose()
    {
        var request = _request;
        _request = IntPtr.Zero;
        if (request == IntPtr.Zero) return;
        PowerClearRequest(request, PowerRequestSystemRequired);
        CloseHandle(request);
    }
}
