using System;
using System.Diagnostics;
using System.Threading;
using Backspace.Services;

namespace Backspace.Tests.TestHelpers;

/// <summary>
/// Says who was held when a window test saw something late: the window's thread,
/// or the whole computer. A thread of its own only sleeps; when it wakes late by
/// as much as the window was held, the computer had no time for the test. When it
/// wakes on time, the window's thread itself waited for something, which would be
/// a fault of the app (E42 on GitHub's Windows, 24 December 2026: the window
/// noticed a restore after 28 s that restic had reported after 1 s).
/// </summary>
internal sealed class HoldWatch : IDisposable
{
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private readonly UiStallWatchdog.Activity _before = UiStallWatchdog.Activity.Now();
    private readonly ManualResetEventSlim _done = new();
    private double _computer, _computerAt, _window, _windowAt;
    private string _step = "";

    internal HoldWatch()
        => new Thread(() =>
        {
            for (var last = _clock.Elapsed.TotalSeconds; !_done.Wait(50);)
            {
                var now = _clock.Elapsed.TotalSeconds;
                if (now - last - 0.05 > _computer) (_computer, _computerAt) = (now - last - 0.05, last);
                last = now;
            }
        }) { IsBackground = true, Name = "Hold watch", Priority = ThreadPriority.AboveNormal }.Start();

    /// <summary>Runs one step on the window's thread and remembers the longest.</summary>
    internal void Step(string name, Action step)
    {
        var from = _clock.Elapsed.TotalSeconds;
        step();
        var took = _clock.Elapsed.TotalSeconds - from;
        if (took > _window) (_window, _windowAt, _step) = (took, from, name);
    }

    public override string ToString() => FormattableString.Invariant(
        $"the window's longest step was {_window:0.0}s ({_step}, at {_windowAt:0.0}s), a thread that only sleeps was held {_computer:0.0}s at most (at {_computerAt:0.0}s); in {_clock.Elapsed.TotalSeconds:0.0}s the test used {UiStallWatchdog.Activity.Now().Since(_before)}");

    public void Dispose() => _done.Set();
}
