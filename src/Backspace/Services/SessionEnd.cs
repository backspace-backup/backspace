using System;
using System.Runtime.CompilerServices;
using Avalonia.Controls.ApplicationLifetimes;
using Backspace.Models;

namespace Backspace.Services;

/// <summary>
/// The computer shuts down or restarts, or you sign out, while Backspace is
/// open (U438). Backspace used to refuse, then quit as if you had chosen Quit:
/// it opened its window, asked about running work and stopped the background
/// service, so Windows said Backspace was preventing the restart, and macOS
/// cancelled it. It now leaves at once and asks nothing. Work in its window is
/// recorded as interrupted, and resumes by itself at the next start; the
/// background service is not told to stop, the system ends it.
/// </summary>
internal static class SessionEnd
{
    /// <summary>How long runs may take to record that they were interrupted:
    /// Windows waits five seconds for an answer.</summary>
    internal static readonly TimeSpan RecordLimit = TimeSpan.FromSeconds(3);

    internal const string Reason = RunRecord.InterruptedReason + " as the computer shut down or signed out";

    /// <summary>Whether the request to close comes from the system ending the
    /// session. On Windows and Linux it always does (WM_QUERYENDSESSION, the X
    /// session manager); macOS also asks when you choose Quit in the Dock.</summary>
    internal static bool Is(ShutdownRequestedEventArgs request)
    {
        if (!OperatingSystem.IsMacOS()) return true;
        try { return SystemShutsDown(request); }
        catch (MissingMethodException) { return false; }
    }

    /// <summary>Avalonia knows, but only tells windows as they close.</summary>
    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "get_IsOSShutdown")]
    internal static extern bool SystemShutsDown(ShutdownRequestedEventArgs request);

    /// <summary>Stops the work of this window, recorded as interrupted.</summary>
    internal static void InterruptWork()
    {
        try
        {
            ServiceLocator.Orchestrator.CancelAndRecordRunsAsync(() => Views.MainWindow.CancelEverything(Reason), RecordLimit, Reason)
                .Wait(RecordLimit + TimeSpan.FromSeconds(1));
        }
        catch (Exception ex) { AppLogger.For(nameof(SessionEnd)).Warning(ex, "Could not record the interrupted work as the session ended"); }
        AppLogger.For(nameof(SessionEnd)).Information("The computer is shutting down or signing out: Backspace closes");
    }
}
