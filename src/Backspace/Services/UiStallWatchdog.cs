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

    /// <summary>What the process did while the window was held: compiling its
    /// code, clearing its memory and using the processor each point elsewhere
    /// (U433: the owner's freezes of 8 to 44 s named no step). Little of any of
    /// them means it was waiting: for a file, another program or a busy disk.</summary>
    internal readonly record struct Activity(TimeSpan Processor, TimeSpan Compiling, TimeSpan Collecting)
    {
        internal static Activity Now()
        {
            TimeSpan processor;
            try { processor = Environment.CpuUsage.TotalTime; }
            catch (PlatformNotSupportedException) { processor = default; }
            return new(processor, System.Runtime.JitInfo.GetCompilationTime(), GC.GetTotalPauseDuration());
        }

        internal string Since(Activity before)
        {
            var memory = GC.GetGCMemoryInfo();
            var load = memory.TotalAvailableMemoryBytes > 0 ? 100.0 * memory.MemoryLoadBytes / memory.TotalAvailableMemoryBytes : 0;
            return FormattableString.Invariant($"{(Processor - before.Processor).TotalSeconds:F1} s of processor time, {(Compiling - before.Compiling).TotalSeconds:F1} s compiling code, {(Collecting - before.Collecting).TotalSeconds:F1} s clearing memory; the computer's memory was {load:F0}% used");
        }
    }

    private static void Watch()
    {
        var reported = false;
        var answered = Activity.Now(); // as the window last answered
        var silence = new Silence();
        while (true)
        {
            // Asks the window's thread to note the time; a blocked thread can't.
            var slept = Environment.TickCount64;
            Dispatcher.UIThread.Post(() => Interlocked.Exchange(ref _lastBeat, Environment.TickCount64), DispatcherPriority.Send);
            // Nobody waits for a window that isn't shown: looked at less often,
            // so the process sleeps.
            var pause = BackgroundServiceActivity.WindowShown || reported ? 1000 : 5000;
            Thread.Sleep(pause);
            // This thread itself was held far longer than its second: the
            // computer slept. Not a freeze (the owner's logs had "49,114 s").
            if (SleptThrough(Environment.TickCount64 - slept - pause))
            {
                Interlocked.Exchange(ref _lastBeat, Environment.TickCount64);
                silence = new();
                reported = false;
                continue;
            }
            var silent = TimeSpan.FromMilliseconds(silence.After(slept, Interlocked.Read(ref _lastBeat), Environment.TickCount64));
            if (silent < StallAfter)
            {
                var now = Activity.Now();
                if (reported) AppLogger.For(nameof(UiStallWatchdog)).Warning("The window is responding again, after about {Seconds:F0} s. Backspace used {Activity}",
                    Interlocked.Exchange(ref _stalledFor, 0) / 1000.0, now.Since(answered));
                reported = false;
                answered = now;
                continue;
            }
            Interlocked.Exchange(ref _stalledFor, (long)silent.TotalMilliseconds);
            if (reported) continue;
            reported = true;
            AppLogger.For(nameof(UiStallWatchdog)).Warning("The window{Hidden} has not responded for {Seconds:F0} s (it was {Doing}). Backspace used {Activity}",
                BackgroundServiceActivity.WindowShown ? "" : ", which is not shown,", silent.TotalSeconds, Volatile.Read(ref _doing) ?? "not in a step that says what it does", Activity.Now().Since(answered));
        }
    }

    /// <summary>How long the window has left a question unanswered. Only that
    /// counts (U462): this thread waking late, or looking every 5 s while the
    /// window is hidden, was taken for silence of a window that had answered.</summary>
    internal struct Silence
    {
        private long? _since;

        /// <param name="asked">When it was last asked.</param>
        /// <param name="lastBeat">When it last answered.</param>
        internal long After(long asked, long lastBeat, long now)
        {
            if (lastBeat >= asked) { _since = null; return 0; }
            return now - (_since ??= asked);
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
