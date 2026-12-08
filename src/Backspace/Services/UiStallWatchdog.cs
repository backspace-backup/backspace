using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using Avalonia.Threading;

namespace Backspace.Services;

/// <summary>
/// U247 (owner, 13 November 2026: "it froze after relaunching with 1.1.42
/// update; after 20-30s it showed up normally. Something must have held it"):
/// a hang that clears by itself leaves nothing to look at. This watches the
/// window's thread from outside. When it hasn't answered for
/// <see cref="StallAfter"/>, the app log says so, and once per run a small
/// diagnostic snapshot of the threads (a .NET "triage" dump, no file contents
/// or memory of the backups) is saved in Backspace.config\logs\app, to see
/// what held the window. It is replaced by the next one, never piled up.
/// </summary>
internal static class UiStallWatchdog
{
    internal static TimeSpan StallAfter = TimeSpan.FromSeconds(8);

    /// <summary>The longest a snapshot may take.</summary>
    internal static TimeSpan SnapshotLimit = TimeSpan.FromSeconds(60);
    private static long _lastBeat = Environment.TickCount64;
    private static int _started;
    private static bool _dumped;

    internal static void Start()
    {
        if (Interlocked.Exchange(ref _started, 1) == 1) return;
        var thread = new Thread(Watch) { IsBackground = true, Name = "UI stall watchdog", Priority = ThreadPriority.BelowNormal };
        thread.Start();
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
            // computer slept. Not a freeze (the owner's logs had "49,114 s"),
            // and it no longer uses up the run's one snapshot.
            if (SleptThrough(Environment.TickCount64 - slept))
            {
                Interlocked.Exchange(ref _lastBeat, Environment.TickCount64);
                continue;
            }
            var silent = TimeSpan.FromMilliseconds(Environment.TickCount64 - Interlocked.Read(ref _lastBeat));
            if (silent < StallAfter)
            {
                if (reported) AppLogger.For(nameof(UiStallWatchdog)).Warning("The window is responding again");
                reported = false;
                continue;
            }
            if (reported) continue;
            reported = true;
            AppLogger.For(nameof(UiStallWatchdog)).Warning("The window has not responded for {Seconds:F0} s", silent.TotalSeconds);
            if (!_dumped)
            {
                _dumped = true;
                // Loading the snapshot library can fail outright: a Backspace.exe
                // replaced on disk while this one runs no longer holds it (the
                // owner's crash of 5 December 2026, during an update). A failed
                // snapshot must never end the program (U343).
                try { TrySnapshot(); }
                catch (Exception ex) when (ex is FileNotFoundException or FileLoadException or BadImageFormatException)
                {
                    AppLogger.For(nameof(UiStallWatchdog)).Information("No thread snapshot of the stall: {Error}", ex.Message);
                }
            }
        }
    }

    /// <summary>A one-second wait that took longer than a freeze would be
    /// reported after: the computer was asleep.</summary>
    internal static bool SleptThrough(long elapsedMs) => elapsedMs > StallAfter.TotalMilliseconds;

    /// <summary>A triage snapshot asked of the runtime through its diagnostics
    /// connection (TEMPORARY, U296: .NET 10's createdump no longer accepts a
    /// process to capture, so none was ever saved; removed once the freezes are
    /// explained).</summary>
    // Never inlined: the library is loaded when this method is compiled,
    // inside the caller's try.
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    internal static string? TrySnapshot(string? folder = null)
    {
        try
        {
            folder ??= AppPaths.AppLogsDir;
            Directory.CreateDirectory(folder);
            foreach (var old in Directory.EnumerateFiles(folder, "window-stall-*.dmp")) { try { File.Delete(old); } catch (IOException) { } }
            var path = Path.Combine(folder, $"window-stall-{DateTime.Now:yyyyMMdd-HHmmss}.dmp");
            // Bounded (U331): on macOS the runtime's dump helper never
            // finished, which held this thread, and its watch, for good.
            using var limit = new CancellationTokenSource(SnapshotLimit);
            var writing = new Microsoft.Diagnostics.NETCore.Client.DiagnosticsClient(Environment.ProcessId)
                .WriteDumpAsync(Microsoft.Diagnostics.NETCore.Client.DumpType.Triage, path, false, limit.Token);
            try
            {
                if (!writing.Wait(SnapshotLimit + TimeSpan.FromSeconds(5)))
                {
                    AppLogger.For(nameof(UiStallWatchdog)).Information("No thread snapshot of the stall: the runtime did not finish one in {Seconds:F0} s", SnapshotLimit.TotalSeconds);
                    return null;
                }
            }
            catch (AggregateException ex) when (ex.InnerException is OperationCanceledException)
            {
                AppLogger.For(nameof(UiStallWatchdog)).Information("No thread snapshot of the stall: the runtime did not finish one in {Seconds:F0} s", SnapshotLimit.TotalSeconds);
                return null;
            }
            // Said only when the file is there: the owner's log of 27 November
            // 2026 named a snapshot that had not been written.
            if (File.Exists(path))
            {
                AppLogger.For(nameof(UiStallWatchdog)).Warning("Saved a thread snapshot of the stall: {Path}", path);
                return path;
            }
            AppLogger.For(nameof(UiStallWatchdog)).Information("No thread snapshot of the stall: the runtime wrote none");
        }
        catch (Exception ex) { AppLogger.For(nameof(UiStallWatchdog)).Information(ex, "No thread snapshot of the stall"); }
        return null;
    }
}
