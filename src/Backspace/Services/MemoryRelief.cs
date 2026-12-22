using System;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Backspace.Services;

/// <summary>
/// U435 (owner, 20 December 2026: "when no backup or check is running, it
/// should use almost no RAM. And if window is not showing up, it should also
/// free up all related RAM"). Once nothing runs and the window is not shown,
/// the memory the process no longer uses goes back to the system: the .NET
/// heap is compacted and its free memory released, and on Windows the pages
/// the process kept are given back (they come back from the system's cache
/// if the window opens again). On Linux the C library also gives back its
/// free memory; macOS returns it with the heap.
/// </summary>
internal static class MemoryRelief
{
    /// <summary>Returns unused memory to the system and logs how much the
    /// process held before and after. Call it only while nothing runs: it
    /// pauses the process for a moment.</summary>
    internal static (long Before, long After) Release(string why)
    {
        var before = InUse();
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
        GC.WaitForPendingFinalizers();
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
        try
        {
            using var self = Process.GetCurrentProcess();
            if (OperatingSystem.IsWindows()) EmptyWorkingSet(self.Handle);
            else if (OperatingSystem.IsLinux()) MallocTrim(0);
        }
        // A C library without malloc_trim (musl) has nothing more to give back.
        catch (Exception ex) when (ex is EntryPointNotFoundException or DllNotFoundException) { }
        // In RAM is what the task manager shows; it is low right after, and
        // grows again to what is used. Allocated is what the process can use
        // of the computer's memory: the honest figure (U438).
        long after, allocated;
        using (var process = Process.GetCurrentProcess()) { after = process.WorkingSet64; allocated = process.PrivateMemorySize64; }
        AppLogger.For(nameof(MemoryRelief)).Information("Memory given back ({Why}): {Before} MB in RAM before, {After} MB after; {Allocated} MB allocated",
            why, before / (1024 * 1024), after / (1024 * 1024), allocated / (1024 * 1024));
        return (before, after);
    }

    /// <summary>The memory this process holds in RAM, as the system's task
    /// manager shows it.</summary>
    internal static long InUse()
    {
        using var process = Process.GetCurrentProcess();
        return process.WorkingSet64;
    }

    [DllImport("psapi.dll", EntryPoint = "EmptyWorkingSet", SetLastError = true)]
    private static extern bool EmptyWorkingSet(IntPtr process);

    [DllImport("libc", EntryPoint = "malloc_trim")]
    private static extern int MallocTrim(nuint pad);
}
