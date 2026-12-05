using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text.Json;

namespace Backspace.Services;

/// <summary>
/// A backup the window runs itself, while it runs (U312, 5 December 2026).
/// A tester's first backup, started with Run now while the background service
/// was being set up again, was cut short at 59% by Windows restarting at
/// 2:42 AM, and nothing resumed it until its next scheduled time, 8 PM.
/// Scheduled runs were already resumed (U131); this marker does the same for
/// a run started from the window. It is removed when the run ends, whatever
/// its outcome, so one left behind by a process that is gone means the run
/// was cut short: the schedule that runs the backup (the window's or the
/// background service's) resumes it once.
/// </summary>
internal static class DesktopRunMarker
{
    private sealed record Marker(int ProcessId, DateTime ProcessStartedUtc, DateTime StartedUtc);

    internal static string Directory(string configRoot) => Path.Combine(configRoot, "desktop-runs");

    private static string PathFor(string configRoot, string backupId) => Path.Combine(Directory(configRoot), backupId + ".json");

    /// <summary>Marks <paramref name="backupId"/> as running in this process.
    /// Disposing removes the mark, unless <paramref name="keep"/> says the
    /// run was cut short by Backspace quitting, which resumes too.</summary>
    internal static IDisposable Begin(string configRoot, string backupId, Func<bool>? keep = null)
    {
        var path = PathFor(configRoot, backupId);
        try
        {
            System.IO.Directory.CreateDirectory(Directory(configRoot));
            using var self = Process.GetCurrentProcess();
            var marker = new Marker(self.Id, self.StartTime.ToUniversalTime(), DateTime.UtcNow);
            var temp = path + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(marker));
            File.Move(temp, path, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The run goes ahead; only its resume after a crash is lost.
            AppLogger.For(nameof(DesktopRunMarker)).Warning(ex, "Could not note that this backup runs, to resume it if it is cut short");
            return new Done(null, keep);
        }
        return new Done(path, keep);
    }

    private sealed class Done(string? path, Func<bool>? keep) : IDisposable
    {
        public void Dispose()
        {
            if (path is null || keep?.Invoke() == true) return;
            try { File.Delete(path); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                AppLogger.For(nameof(DesktopRunMarker)).Warning(ex, "Could not note that this backup ended; it may run again once at the next start");
            }
        }
    }

    /// <summary>The backups whose marker was left by a process that has
    /// ended (or by Backspace quitting): their run was cut short.</summary>
    internal static IReadOnlyList<string> Abandoned(string configRoot)
    {
        var found = new List<string>();
        var dir = Directory(configRoot);
        if (!System.IO.Directory.Exists(dir)) return found;
        foreach (var file in System.IO.Directory.EnumerateFiles(dir, "*.json"))
        {
            Marker? marker = null;
            try { marker = JsonSerializer.Deserialize<Marker>(File.ReadAllText(file)); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { }
            // Unreadable: written half-way by a process that was cut short.
            if (marker is null || !Alive(marker)) found.Add(Path.GetFileNameWithoutExtension(file));
        }
        return found;
    }

    /// <summary>Forgets a marker once its backup is resumed.</summary>
    internal static void Claim(string configRoot, string backupId)
    {
        var path = PathFor(configRoot, backupId);
        if (File.Exists(path)) File.Delete(path);
    }

    /// <summary>The process that wrote it still runs (the same process, not
    /// another that got its number later).</summary>
    private static bool Alive(Marker marker)
    {
        try
        {
            using var process = Process.GetProcessById(marker.ProcessId);
            if (process.HasExited) return false;
            return Math.Abs((process.StartTime.ToUniversalTime() - marker.ProcessStartedUtc).TotalSeconds) < 2;
        }
        catch (ArgumentException) { return false; } // No such process.
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException)
        {
            // Can't be told (another user's process): treat it as running,
            // so a backup is never run twice at once.
            return true;
        }
    }
}
