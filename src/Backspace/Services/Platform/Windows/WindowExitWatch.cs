using System;
using System.Collections.Concurrent;
using System.ComponentModel;
using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Win32.SafeHandles;

namespace Backspace.Services.Platform.Windows;

/// <summary>
/// How Backspace's window ended, in the background service's log (U433, owner,
/// 20 December 2026: "window just disappeared. Investigate."). A process ended
/// from outside, or by a fault Windows doesn't record, leaves nothing in its
/// own log; its exit code says which, and only a process that was already
/// watching it can read that. The window keeps a request open with the
/// service, so the service knows it.
/// </summary>
[SupportedOSPlatform("windows")]
internal static class WindowExitWatch
{
    private static readonly ConcurrentDictionary<uint, Process> Followed = new();

    /// <summary>Follows the process at the other end of <paramref name="pipe"/>,
    /// once; its end is logged unless it closed normally.</summary>
    internal static void Follow(NamedPipeServerStream pipe)
    {
        try
        {
            if (GetNamedPipeClientProcessId(pipe.SafePipeHandle, out var pid)) Follow(pid, code =>
                AppLogger.For(nameof(WindowExitWatch)).Warning("Backspace's window (process {Pid}) ended without closing normally: {How}", pid, Describe(code)));
        }
        catch (Exception ex) when (ex is ObjectDisposedException or InvalidOperationException) { }
    }

    /// <param name="abrupt">Called with the exit code when it isn't 0.</param>
    internal static void Follow(uint pid, Action<int> abrupt)
    {
        if (pid == 0 || Followed.ContainsKey(pid)) return;
        try
        {
            var process = Process.GetProcessById((int)pid);
            if (!Followed.TryAdd(pid, process)) { process.Dispose(); return; }
            process.Exited += (_, _) =>
            {
                Followed.TryRemove(pid, out _);
                try { if (process.ExitCode is not 0 and var code) abrupt(code); }
                catch (Exception ex) when (ex is InvalidOperationException or Win32Exception) { }
                process.Dispose();
            };
            process.EnableRaisingEvents = true; // opens the process: its code can be read once it has ended
        }
        // Gone already, or not ours to open.
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or Win32Exception) { Followed.TryRemove(pid, out _); }
    }

    internal static string Describe(int code) => $"code 0x{code:X8}, " + unchecked((uint)code) switch
    {
        0xC0000005 => "it used memory it may not (access violation)",
        0xC0000409 => "it stopped itself on a fatal fault (fail fast)",
        0xC00000FD => "its stack was full (stack overflow)",
        0xC0000374 => "its memory was damaged (heap corruption)",
        0xC0000017 or 0xC000012D => "the computer had no memory left for it",
        0xE0434352 => "an error in Backspace itself; Windows' Application log has it (.NET Runtime)",
        0xCFFFFFFF => "it was closed because it wasn't responding",
        0x40010004 => "Windows ended it, signing out or shutting down",
        0xC000013A => "it was interrupted from a console",
        1 or 0xFFFFFFFF => "it was ended from outside, as Task Manager and other programs do",
        _ => "an unusual end",
    };

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetNamedPipeClientProcessId(SafePipeHandle pipe, out uint clientProcessId);
}
