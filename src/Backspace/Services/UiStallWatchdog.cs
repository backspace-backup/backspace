using System;
using System.IO;
using System.Threading;
using Avalonia.Threading;

namespace Backspace.Services;

/// <summary>
/// U247 (owner, 13 November 2026: "it froze after relaunching with 1.1.42
/// update; after 20-30s it showed up normally. Something must have held it"):
/// a hang that clears by itself leaves nothing to look at. This watches the
/// window's thread from outside. When it hasn't answered for
/// <see cref="StallAfter"/>, the app log says so, and again when it answers,
/// with how long it was held.
/// <para>U296 (11 December 2026): the thread snapshots it used to save
/// explained the freezes. Most began as Windows made a shadow copy for a
/// backup, which holds writes to the drive for a few seconds; a snapshot is
/// itself a file written to that drive, so it waited for the same hold and
/// showed the window idle. The library that took them is gone, and the
/// snapshots left in the logs folder are removed.</para>
/// </summary>
internal static class UiStallWatchdog
{
    internal static TimeSpan StallAfter = TimeSpan.FromSeconds(8);

    private static long _lastBeat = Environment.TickCount64;
    private static int _started;

    internal static void Start()
    {
        if (Interlocked.Exchange(ref _started, 1) == 1) return;
        var thread = new Thread(Watch) { IsBackground = true, Name = "UI stall watchdog", Priority = ThreadPriority.BelowNormal };
        thread.Start();
        ThreadPool.QueueUserWorkItem(_ => RemoveOldSnapshots(AppPaths.AppLogsDir));
    }

    /// <summary>Snapshots saved by versions before U296's removal: about 3 MB
    /// each, of no use now.</summary>
    internal static int RemoveOldSnapshots(string folder)
    {
        var removed = 0;
        try
        {
            if (!Directory.Exists(folder)) return 0;
            foreach (var old in Directory.EnumerateFiles(folder, "window-stall-*.dmp"))
            {
                try { File.Delete(old); removed++; }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        return removed;
    }

    private static void Watch()
    {
        var reported = false;
        while (true)
        {
            // Asks the window's thread to note the time; a blocked thread can't.
            Dispatcher.UIThread.Post(() => Interlocked.Exchange(ref _lastBeat, Environment.TickCount64), DispatcherPriority.Send);
            var slept = Environment.TickCount64;
            Thread.Sleep(1000);
            // This thread itself was held far longer than its second: the
            // computer slept. Not a freeze (the owner's logs had "49,114 s").
            if (SleptThrough(Environment.TickCount64 - slept))
            {
                Interlocked.Exchange(ref _lastBeat, Environment.TickCount64);
                reported = false;
                continue;
            }
            var silent = TimeSpan.FromMilliseconds(Environment.TickCount64 - Interlocked.Read(ref _lastBeat));
            if (silent < StallAfter)
            {
                if (reported) AppLogger.For(nameof(UiStallWatchdog)).Warning("The window is responding again, after about {Seconds:F0} s", Interlocked.Exchange(ref _stalledFor, 0) / 1000.0);
                reported = false;
                continue;
            }
            Interlocked.Exchange(ref _stalledFor, (long)silent.TotalMilliseconds);
            if (reported) continue;
            reported = true;
            AppLogger.For(nameof(UiStallWatchdog)).Warning("The window has not responded for {Seconds:F0} s (it was {Doing})",
                silent.TotalSeconds, Volatile.Read(ref _doing) ?? "not in a step that says what it does");
        }
    }

    private static long _stalledFor;
    private static string? _doing;

    /// <summary>What the window's thread is doing, said if it stops
    /// responding (U420: Activity &amp; logs held the window for 616 s, and
    /// the log could not say why). Ends when disposed.</summary>
    internal static IDisposable Doing(string what) => new Step(Interlocked.Exchange(ref _doing, what));

    private sealed class Step(string? before) : IDisposable
    {
        public void Dispose() => Volatile.Write(ref _doing, before);
    }

    /// <summary>A one-second wait that took longer than a freeze would be
    /// reported after: the computer was asleep.</summary>
    internal static bool SleptThrough(long elapsedMs) => elapsedMs > StallAfter.TotalMilliseconds;
}
