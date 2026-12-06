using System;
using System.Runtime.InteropServices;

namespace Backspace.Services;

/// <summary>
/// Whether the computer slept or hibernated, without relying on a
/// notification (U330, owner, 5 December 2026: "if someone hibernates his
/// laptop, it should not cause a running backup to fail. Make sure it just
/// resumes normally upon restart"). Windows keeps two clocks since it started:
/// one that also counts the time asleep (GetTickCount64) and one that doesn't
/// (QueryUnbiasedInterruptTime). Their difference grows by exactly the time
/// asleep. Elsewhere both clocks skip sleep, so nothing is ever seen asleep and
/// a run behaves as before.
/// </summary>
internal static class SleepWake
{
    /// <summary>Time since start, sleep and hibernation included.</summary>
    internal static Func<TimeSpan> WithSleep = () => TimeSpan.FromMilliseconds(Environment.TickCount64);

    /// <summary>Time since start the computer was awake.</summary>
    internal static Func<TimeSpan> Awake = DefaultAwake;

    /// <summary>A moment, to ask later whether the computer slept since.</summary>
    internal readonly record struct Mark(TimeSpan Asleep);

    internal static Mark Now() => new(Asleep());

    /// <summary>How long the computer slept since <paramref name="mark"/>.</summary>
    internal static TimeSpan SleptSince(Mark mark)
    {
        var slept = Asleep() - mark.Asleep;
        // The two clocks tick at slightly different moments: a few seconds
        // is noise, not sleep.
        return slept > TimeSpan.FromSeconds(5) ? slept : TimeSpan.Zero;
    }

    private static TimeSpan Asleep() => WithSleep() - Awake();

    private static TimeSpan DefaultAwake()
    {
        if (OperatingSystem.IsWindows() && QueryUnbiasedInterruptTime(out var ticks)) return TimeSpan.FromTicks((long)ticks);
        return TimeSpan.FromMilliseconds(Environment.TickCount64);
    }

    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryUnbiasedInterruptTime(out ulong unbiasedTime);
}
