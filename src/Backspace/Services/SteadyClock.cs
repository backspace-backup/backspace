using System;

namespace Backspace.Services;

/// <summary>The time for measuring how long something takes: it starts as the
/// computer's clock and then only goes forward, whatever the clock is set to.
/// Set back during a backup (a computer whose clock battery is dead, or that
/// also runs another system), the clock gave the progress a negative time,
/// whose error ended the backup; set ahead by an hour, a backup without
/// progress for an hour (review, 30 December 2026, U463).</summary>
internal static class SteadyClock
{
    private static readonly DateTime Start = DateTime.UtcNow;
    private static readonly long StartTick = Environment.TickCount64;
    internal static DateTime UtcNow => Start.AddMilliseconds(Environment.TickCount64 - StartTick);
}
