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
    // Runs of this process that were stopped for an update (U322). When the
    // update is then called off, Backspace stays open: they are cut short like
    // any other and resume at once (review, 28 December 2026, U463: one you
    // started waited for the next start of Backspace).
    private static readonly object s_gate = new();
    private static readonly HashSet<string> s_live = new(StringComparer.Ordinal), s_stopped = new(StringComparer.Ordinal), s_ended = new(StringComparer.Ordinal);

    /// <summary>Runs stopped for an update that isn't installed after all may
    /// resume: the schedule and the window look at <see cref="Abandoned"/> again.</summary>
    internal static event Action? Released;

    /// <summary>What runs here is about to be stopped for an update.</summary>
    internal static void StoppingForUpdate() { lock (s_gate) s_stopped.UnionWith(s_live); }

    /// <summary>The update is called off: what it stopped resumes. A run that
    /// is still stopping follows when it ends.</summary>
    internal static void UpdateCalledOff(string configRoot)
    {
        lock (s_gate)
        {
            if (s_ended.Count == 0) return;
            foreach (var id in s_ended) Release(configRoot, id);
            s_ended.Clear();
        }
        Released?.Invoke();
    }

    private static void Release(string configRoot, string backupId)
    {
        s_stopped.Remove(backupId);
        try { Abandon(configRoot, backupId); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        { AppLogger.For(nameof(DesktopRunMarker)).Warning(ex, "Could not note that this backup was stopped for an update; it resumes at the next start"); }
    }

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
        lock (s_gate) s_live.Add(backupId);
        return new Done(path, keep, configRoot, backupId);
    }

    private sealed class Done(string? path, Func<bool>? keep, string configRoot = "", string backupId = "") : IDisposable
    {
        public void Dispose()
        {
            if (path is null) return;
            bool stopped, calledOff;
            lock (s_gate)
            {
                s_live.Remove(backupId);
                stopped = s_stopped.Contains(backupId);
                calledOff = stopped && !ScheduleLoop.HeldForUpdate;
                if (calledOff) Release(configRoot, backupId);
                else if (stopped) s_ended.Add(backupId);
            }
            if (stopped || keep?.Invoke() == true)
            {
                // Quit is a clean stop: a resume it cut short resumes again.
                Delete(Path.ChangeExtension(path, ResumingExtension));
                if (calledOff) Released?.Invoke();
                return;
            }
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

    private const string ResumingExtension = ".resuming";

    private static string ResumingPath(string configRoot, string backupId) => Path.Combine(Directory(configRoot), backupId + ResumingExtension);

    /// <summary>A run of this backup cut short somewhere else, by the
    /// background service (U316): resumed like one cut short here.</summary>
    internal static void Abandon(string configRoot, string backupId)
    {
        System.IO.Directory.CreateDirectory(Directory(configRoot));
        // No process has number -1: it counts as gone at once.
        File.WriteAllText(PathFor(configRoot, backupId), JsonSerializer.Serialize(new Marker(-1, DateTime.MinValue, DateTime.UtcNow)));
    }

    /// <summary>The window is resuming this backup (U316). If that resume is
    /// cut short in turn, it isn't resumed again, unless Backspace stopped it
    /// cleanly: a backup that brings the computer down must not restart at
    /// every start (U131).</summary>
    internal static void MarkResuming(string configRoot, string backupId)
    {
        try
        {
            System.IO.Directory.CreateDirectory(Directory(configRoot));
            File.WriteAllText(ResumingPath(configRoot, backupId), DateTime.UtcNow.ToString("O"));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            AppLogger.For(nameof(DesktopRunMarker)).Warning(ex, "Could not note that this backup is being resumed");
        }
    }

    internal static bool WasResuming(string configRoot, string backupId) => File.Exists(ResumingPath(configRoot, backupId));

    /// <summary>A run of this backup ended (whatever its result): a resume
    /// is no longer pending.</summary>
    internal static void Finished(string configRoot, string backupId) => Delete(ResumingPath(configRoot, backupId));

    private static void Delete(string path)
    {
        try { File.Delete(path); }
        // Nothing was ever marked here (U379: a warning at each update said it couldn't delete a mark in a folder that didn't exist).
        catch (DirectoryNotFoundException) { }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            AppLogger.For(nameof(DesktopRunMarker)).Warning(ex, "Could not delete {Path}", path);
        }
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
        // Abandon's mark: no process. Asked for process -1, Linux doesn't say
        // "no such process" as Windows does, and the run was never resumed
        // there (U331).
        if (marker.ProcessId <= 0) return false;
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
