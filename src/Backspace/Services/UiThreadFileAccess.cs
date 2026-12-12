using System;
using System.IO;

namespace Backspace.Services;

/// <summary>
/// Finds files opened on the window's thread (U296: while Windows made a
/// shadow copy, opening a small file there froze the window for seconds).
/// With BACKSPACE_UI_IO_PROBE set to a file path, each such opening appends
/// its call stack there; otherwise it does nothing.
/// </summary>
internal static class UiThreadFileAccess
{
    private static readonly string? ProbeFile = Environment.GetEnvironmentVariable("BACKSPACE_UI_IO_PROBE");
    private static readonly object Gate = new();

    internal static void Note(string path)
    {
        if (ProbeFile is null || Avalonia.Application.Current is null) return;
        if (!Avalonia.Threading.Dispatcher.UIThread.CheckAccess()) return;
        lock (Gate)
            File.AppendAllText(ProbeFile, "=== " + path + Environment.NewLine + Environment.StackTrace + Environment.NewLine);
    }
}
