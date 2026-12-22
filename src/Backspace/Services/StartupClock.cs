using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace Backspace.Services;

/// <summary>
/// What a start took, step by step, in one line of the log (U433: the owner's
/// starts took from 6 to over 60 seconds, and nothing said where). Each time
/// is counted from the start of the program.
/// </summary>
internal static class StartupClock
{
    private static readonly List<(string Step, double Seconds)> Steps = [];
    private static bool _said;

    /// <summary>Notes that a step of the start has ended.</summary>
    internal static void Mark(string step)
    {
        lock (Steps)
        {
            if (_said) return;
            using var self = System.Diagnostics.Process.GetCurrentProcess();
            Steps.Add((step, (DateTime.Now - self.StartTime).TotalSeconds));
        }
    }

    /// <summary>The last step: the line is written, once.</summary>
    internal static void Finish(string step)
    {
        Mark(step);
        lock (Steps)
        {
            if (_said) return;
            _said = true;
            AppLogger.For("Startup").Information("Backspace started: {Steps}. It used {Activity}", string.Join(", ",
                Steps.Select(s => s.Step + " after " + s.Seconds.ToString("0.0", CultureInfo.InvariantCulture) + " s")), UiStallWatchdog.Activity.Now().Since(default));
        }
    }
}
