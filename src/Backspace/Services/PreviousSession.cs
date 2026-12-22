using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using Serilog;

namespace Backspace.Services;

/// <summary>
/// U343 (owner, 7 December 2026: "check logs to see if it crashed today"):
/// a session that ends without its "Shutting down." line left no trace of
/// why. Each process keeps a small marker beside its log while it runs and
/// removes it when it closes normally. At the next start, a marker whose
/// process is gone means that session ended abruptly (a crash, or ended from
/// Task Manager / a kill); the log says so with what the system recorded
/// about it: Windows' Application log, macOS's crash reports, Linux's
/// systemd-coredump.
/// </summary>
internal static class PreviousSession
{
    private const string Prefix = "session-";
    private const string Suffix = ".open";
    private static string? _own;

    /// <summary>Reports the earlier sessions of this log folder that ended
    /// abruptly, then marks this one as running.</summary>
    internal static void Begin(string logDir, ILogger log)
    {
        try
        {
            Directory.CreateDirectory(logDir);
            foreach (var marker in Directory.GetFiles(logDir, Prefix + "*" + Suffix))
            {
                if (!TryRead(marker, out var pid, out var started, out var boot)) { TryDelete(marker); continue; }
                if (pid == Environment.ProcessId || IsRunning(pid, started)) continue;
                var system = SystemCrashRecords(started, out var crashed);
                // Not a crash: the computer shut down or restarted under it.
                if (!crashed && boot is not null && BootId() is { } now && now != boot)
                    log.Information("The session started {Started:yyyy-MM-dd HH:mm:ss} (process {Pid}) was still open when the computer shut down or restarted. {System}",
                        started.ToLocalTime(), pid, system);
                else log.Warning("The session started {Started:yyyy-MM-dd HH:mm:ss} (process {Pid}) ended without closing normally: it crashed or was ended from outside Backspace. {System}",
                    started.ToLocalTime(), pid, system);
                TryDelete(marker);
            }
            var process = Process.GetCurrentProcess();
            _own = Path.Combine(logDir, $"{Prefix}{Environment.ProcessId}{Suffix}");
            File.WriteAllText(_own, $"{Environment.ProcessId}\n{process.StartTime.ToUniversalTime():O}\n{BootId()}\n");
        }
        catch (Exception ex) { log.Debug(ex, "Could not check how the previous session ended"); }
    }

    /// <summary>This session closes normally.</summary>
    internal static void End()
    {
        if (_own is { } own) TryDelete(own);
        _own = null;
    }

    /// <summary>Which start of the computer this is; null when unknown.</summary>
    internal static uint? BootId()
    {
#if WINDOWS
        if (OperatingSystem.IsWindows()) return Platform.Windows.WindowsInteractiveSessionReader.CurrentBootId();
#endif
        return new Platform.Unix.UnixSessionReader().BootId();
    }

    private static bool TryRead(string marker, out int pid, out DateTime started, out uint? boot)
    {
        pid = 0; started = default; boot = null;
        try
        {
            var lines = File.ReadAllLines(marker);
            // Not in markers of versions before 1.25.
            if (lines.Length >= 3 && uint.TryParse(lines[2], out var id)) boot = id;
            return lines.Length >= 2 && int.TryParse(lines[0], out pid)
                && DateTime.TryParse(lines[1], CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out started);
        }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
    }

    /// <summary>The same process, not a later one given its number.</summary>
    private static bool IsRunning(int pid, DateTime started)
    {
        try
        {
            using var p = Process.GetProcessById(pid);
            return !p.HasExited && Math.Abs((p.StartTime.ToUniversalTime() - started.ToUniversalTime()).TotalSeconds) < 2;
        }
        catch (Exception) { return false; }
    }

    private static void TryDelete(string path)
    {
        try { File.Delete(path); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    /// <summary>What the system itself recorded about Backspace ending
    /// since <paramref name="since"/>, or a sentence saying there is none.</summary>
    /// <param name="crashed">The system recorded a crash.</param>
    internal static string SystemCrashRecords(DateTime since, out bool crashed)
    {
        crashed = false;
        try
        {
            if (OperatingSystem.IsWindows())
            {
                // Application Error (1000), Application Hang (1002: closed
                // because it didn't respond), .NET Runtime (1026), Windows Error Reporting (1001).
                var query = $"*[System[(EventID=1000 or EventID=1002 or EventID=1026 or EventID=1001) and TimeCreated[@SystemTime>='{since.ToUniversalTime():yyyy-MM-ddTHH:mm:ss.fffZ}']]]";
                var text = Run(Path.Combine(Environment.SystemDirectory, "wevtutil.exe"), "qe", "Application", "/q:" + query, "/f:text", "/c:40");
                var events = text.Split("Event[", StringSplitOptions.RemoveEmptyEntries)
                    .Where(IsAboutBackspace).Take(3).Select(e => "Event[" + e.Trim()).ToList();
                crashed = events.Count > 0;
                return events.Count == 0 ? "Windows' Application log has no crash record for Backspace since then."
                    : "Windows' Application log:\n" + string.Join("\n", events);
            }
            if (OperatingSystem.IsMacOS())
            {
                var folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Library", "Logs", "DiagnosticReports");
                var reports = Directory.Exists(folder)
                    ? new DirectoryInfo(folder).GetFiles("Backspace*").Where(f => f.LastWriteTimeUtc >= since.ToUniversalTime()).Select(f => f.FullName).ToList()
                    : [];
                crashed = reports.Count > 0;
                return reports.Count == 0 ? "macOS has no crash report for Backspace since then."
                    : "macOS's crash reports: " + string.Join(", ", reports);
            }
            var dumps = Run("coredumpctl", "--no-pager", "--no-legend", "list", "--since=" + since.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture));
            var ours = dumps.Split('\n').Where(l => l.Contains("Backspace", StringComparison.OrdinalIgnoreCase)).ToList();
            crashed = ours.Count > 0;
            return ours.Count == 0 ? "systemd-coredump has no record of Backspace crashing since then (or isn't installed)."
                : "systemd-coredump:\n" + string.Join("\n", ours);
        }
        catch (Exception ex) { return "The system's crash records couldn't be read: " + ex.Message; }
    }

    /// <summary>An Application log event about Backspace itself: its program
    /// named (Backspace.exe) or its own code in the stack. Not any program whose
    /// path merely contains the word, such as a tool run from a folder named
    /// Backspace (U391: the owner's log quoted another program's crash).</summary>
    internal static bool IsAboutBackspace(string eventText)
        => eventText.Contains("Backspace.exe", StringComparison.OrdinalIgnoreCase)
            || eventText.Contains(" at Backspace.", StringComparison.Ordinal);

    private static string Run(string program, params string[] args)
    {
        var start = new ProcessStartInfo(program) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = true, CreateNoWindow = true };
        foreach (var a in args) start.ArgumentList.Add(a);
        using var p = Process.Start(start);
        if (p is null) return "";
        p.StandardInput.Close();
        var output = p.StandardOutput.ReadToEndAsync();
        _ = p.StandardError.ReadToEndAsync();
        if (!p.WaitForExit(10_000)) { try { p.Kill(true); } catch (Exception) { } return ""; }
        return output.Result;
    }
}
