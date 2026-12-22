using System;
using System.Globalization;
using System.Threading;

namespace Backspace.Tests.TestHelpers;

/// <summary>Time limits of the scenarios that run restic dozens of times. On a
/// computer busy with other programs each start takes seconds, and a limit
/// that runs out says nothing about Backspace: BACKSPACE_TEST_SLOWNESS=4 gives
/// every one of them four times as long.</summary>
internal static class TestTime
{
    internal static double Slowness { get; } =
        double.TryParse(Environment.GetEnvironmentVariable("BACKSPACE_TEST_SLOWNESS"), NumberStyles.Float, CultureInfo.InvariantCulture, out var factor) && factor > 1
            ? Math.Min(factor, 20) : 1;

    internal static CancellationTokenSource Deadline(TimeSpan limit) => new(limit * Slowness);
}
