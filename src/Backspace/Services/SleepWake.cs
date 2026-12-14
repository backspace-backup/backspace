using System;
using System.Runtime.InteropServices;

namespace Backspace.Services;

/// <summary>
/// Whether the computer slept or hibernated, without relying on a
/// notification (U330, owner, 5 December 2026: "if someone hibernates his
/// laptop, it should not cause a running backup to fail. Make sure it just
/// resumes normally upon restart"; 6 December: "make sure it works equally well
/// on linux and macos"). Each system keeps two clocks since it started: one that
/// also counts the time asleep and one that doesn't. Their difference grows by
/// exactly the time asleep.
/// <list type="bullet">
/// <item>Windows: GetTickCount64 and QueryUnbiasedInterruptTime.</item>
/// <item>Linux: CLOCK_BOOTTIME and CLOCK_MONOTONIC.</item>
/// <item>macOS: CLOCK_MONOTONIC (counts sleep there) and CLOCK_UPTIME_RAW.</item>
/// </list>
/// Should a clock be unreadable, both fall back to one clock: nothing is seen
/// asleep, and failures are retried as before.
/// <para>Windows' Modern Standby (S0 low power idle, most laptops since 2020)
/// stops neither clock: its time is read from the System log instead
/// (<see cref="WindowsModernStandby"/>, U387). Linux's s2idle suspends the
/// clocks like any other sleep, and macOS's dark wakes are time awake.</para>
/// </summary>
internal static class SleepWake
{
    /// <summary>Time since start, sleep and hibernation included.</summary>
    internal static Func<TimeSpan> WithSleep = DefaultWithSleep;

    /// <summary>Time since start the computer was awake.</summary>
    internal static Func<TimeSpan> Awake = DefaultAwake;

    /// <summary>Time in Windows' Modern Standby between two moments (UTC);
    /// zero elsewhere. Tests replace it.</summary>
    internal static Func<DateTime, DateTime, TimeSpan> Standby = DefaultStandby;

    private static TimeSpan DefaultStandby(DateTime fromUtc, DateTime toUtc)
        => OperatingSystem.IsWindows() ? WindowsModernStandby.Between(fromUtc, toUtc) : TimeSpan.Zero;

    /// <summary>The shortest attempt after which Windows' log of Modern
    /// Standby is read.</summary>
    internal static readonly TimeSpan StandbyWorthAsking = TimeSpan.FromMinutes(2);

    /// <summary>A moment, to ask later whether the computer slept since.</summary>
    internal readonly record struct Mark(TimeSpan Asleep, DateTime AtUtc);

    internal static Mark Now() => new(Asleep(), DateTime.UtcNow);

    /// <summary>How long the computer slept since <paramref name="mark"/>:
    /// sleep and hibernation by the clocks, or Modern Standby by the log, the
    /// longer of the two (a computer can do both; neither counts the other).</summary>
    internal static TimeSpan SleptSince(Mark mark)
    {
        var slept = Asleep() - mark.Asleep;
        // The log is asked only after an attempt long enough for standby to
        // matter (U398, owner, 14 December 2026: no unnecessary overhead):
        // most attempts take a few minutes and never ask it.
        var now = DateTime.UtcNow;
        var standby = now - mark.AtUtc >= StandbyWorthAsking ? Standby(mark.AtUtc, now) : TimeSpan.Zero;
        if (standby > slept) slept = standby;
        // The two clocks tick at slightly different moments: a few seconds
        // is noise, not sleep.
        return slept > TimeSpan.FromSeconds(5) ? slept : TimeSpan.Zero;
    }

    private static TimeSpan Asleep() => WithSleep() - Awake();

    /// <summary>Both of this system's clocks can be read.</summary>
    internal static bool NativeClocks =>
        OperatingSystem.IsWindows() ? QueryUnbiasedInterruptTime(out _)
        : OperatingSystem.IsLinux() ? Unix(LinuxBoottime) is not null && Unix(LinuxMonotonic) is not null
        : OperatingSystem.IsMacOS() && Unix(MacMonotonic) is not null && Unix(MacUptimeRaw) is not null;

    private const int LinuxMonotonic = 1, LinuxBoottime = 7, MacMonotonic = 6, MacUptimeRaw = 8;

    internal static TimeSpan DefaultWithSleep()
    {
        if (OperatingSystem.IsLinux() && Unix(LinuxBoottime) is { } linux) return linux;
        if (OperatingSystem.IsMacOS() && Unix(MacMonotonic) is { } mac) return mac;
        return TimeSpan.FromMilliseconds(Environment.TickCount64);
    }

    internal static TimeSpan DefaultAwake()
    {
        if (OperatingSystem.IsWindows() && QueryUnbiasedInterruptTime(out var ticks)) return TimeSpan.FromTicks((long)ticks);
        // Both from the same source, or neither: a pair mixing two sources
        // would see a difference that isn't sleep.
        if (OperatingSystem.IsLinux() && Unix(LinuxBoottime) is not null && Unix(LinuxMonotonic) is { } linux) return linux;
        if (OperatingSystem.IsMacOS() && Unix(MacMonotonic) is not null && Unix(MacUptimeRaw) is { } mac) return mac;
        return OperatingSystem.IsWindows() ? TimeSpan.FromMilliseconds(Environment.TickCount64) : DefaultWithSleep();
    }

    private static TimeSpan? Unix(int clock)
    {
        try
        {
            if (OperatingSystem.IsMacOS())
            {
                var ns = clock_gettime_nsec_np(clock);
                return ns == 0 ? null : TimeSpan.FromTicks((long)(ns / 100));
            }
            return clock_gettime(clock, out var t) == 0 ? TimeSpan.FromTicks((long)t.Seconds * TimeSpan.TicksPerSecond + (long)t.Nanoseconds / 100) : null;
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException) { return null; }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Timespec { public nint Seconds; public nint Nanoseconds; }

    [DllImport("libc", SetLastError = true)]
    private static extern int clock_gettime(int clock, out Timespec time);

    [DllImport("libc")]
    private static extern ulong clock_gettime_nsec_np(int clock);

    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryUnbiasedInterruptTime(out ulong unbiasedTime);
}
