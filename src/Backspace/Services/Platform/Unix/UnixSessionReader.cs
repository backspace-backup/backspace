using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;

namespace Backspace.Services.Platform.Unix;

/// <summary>
/// The sign-in session Quit pauses, on macOS and Linux (U332; owner,
/// 7 December 2026: "Address ALL the gaps"). As on Windows, Quit stops
/// automatic backups, the background service's included, until this sign-in
/// session ends, the computer restarts, or Backspace is opened again.
/// <list type="bullet">
/// <item>Linux: the kernel's login session number (/proc/self/sessionid);
/// the session is over when no process belongs to it any more.</item>
/// <item>macOS: the console user's login window, started at each sign-in;
/// the session is over when it is gone or was started again.</item>
/// </list>
/// Which start of the computer it is (the system's own identifier for it) is
/// part of the identity, so a restart ends every pause. Not the start's time:
/// that changes whenever the clock is set (U463).
/// </summary>
internal sealed class UnixSessionReader : IInteractiveSessionReader
{
    private const uint Unset = uint.MaxValue;
    internal static string ProcRoot = "/proc";

    public bool Supported => OperatingSystem.IsLinux() || OperatingSystem.IsMacOS();

    public string AccountId => Environment.UserName;

    public uint? BootId() => BootSession() is { } boot ? (uint)(boot & 0xFFFFFFFF) : null;

    public InteractiveSessionIdentity? Current()
    {
        if (OperatingSystem.IsLinux())
            return LinuxSession(Path.Combine(ProcRoot, "self", "sessionid")) is { } id && BootSession() is { } boot
                ? new((int)id, boot, AccountId) : null;
        if (OperatingSystem.IsMacOS())
            return MacLoginWindow() is { } login ? new(login.Pid, login.Started, AccountId) : null;
        return null;
    }

    public InteractiveSessionIdentity? Read(int sessionId)
    {
        if (OperatingSystem.IsLinux())
        {
            if (BootSession() is not { } boot) return null;
            foreach (var process in SafeDirectories(ProcRoot))
                if (int.TryParse(Path.GetFileName(process), out _)
                    && LinuxSession(Path.Combine(process, "sessionid")) is { } id && (int)id == sessionId)
                    return new(sessionId, boot, AccountId);
            return null;
        }
        if (OperatingSystem.IsMacOS())
            return MacLoginWindow() is { } login && login.Pid == sessionId ? new(login.Pid, login.Started, AccountId) : null;
        return null;
    }

    /// <summary>A process's login session; null when it has none (a system
    /// service).</summary>
    internal static uint? LinuxSession(string file)
    {
        try
        {
            return uint.TryParse(File.ReadAllText(file).Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var id) && id != Unset ? id : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    private static string[] SafeDirectories(string root)
    {
        try { return Directory.GetDirectories(root); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return []; }
    }

    /// <summary>Which start of the computer this is: the random identifier
    /// Linux and macOS give each one. When it was, on a system without: that
    /// moves with the clock (a Linux computer with no clock of its own sets it
    /// minutes after it starts), and Quit's pause ended there (U463).</summary>
    internal static long? BootSession()
    {
        try
        {
            var id = OperatingSystem.IsLinux() ? File.ReadAllText(Path.Combine(ProcRoot, "sys", "kernel", "random", "boot_id"))
                : OperatingSystem.IsMacOS() ? Run("/usr/sbin/sysctl", "-n", "kern.bootsessionuuid") : null;
            if (ParseBootSession(id) is { } session) return session;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        return BootTime();
    }

    internal static long? ParseBootSession(string? text)
        => Guid.TryParse(text?.Trim(), out var id) && id != Guid.Empty ? BitConverter.ToInt64(id.ToByteArray()) & long.MaxValue : null;

    /// <summary>Seconds since 1970 when the computer started.</summary>
    internal static long? BootTime()
    {
        try
        {
            if (OperatingSystem.IsLinux())
                return ParseLinuxBootTime(File.ReadAllText(Path.Combine(ProcRoot, "stat")));
            if (OperatingSystem.IsMacOS() && Run("/usr/sbin/sysctl", "-n", "kern.boottime") is { } text)
                return ParseMacBootTime(text);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        return null;
    }

    /// <summary>The "btime" line of /proc/stat.</summary>
    internal static long? ParseLinuxBootTime(string stat)
    {
        var line = stat.Split('\n').FirstOrDefault(l => l.StartsWith("btime ", StringComparison.Ordinal));
        return line is not null && long.TryParse(line[6..].Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var seconds) ? seconds : null;
    }

    /// <summary>"{ sec = 1733512345, usec = 123 } Sat Dec  6 ..."</summary>
    internal static long? ParseMacBootTime(string text)
    {
        var at = text.IndexOf("sec = ", StringComparison.Ordinal);
        if (at < 0) return null;
        var digits = new string(text[(at + 6)..].TakeWhile(char.IsDigit).ToArray());
        return long.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out var seconds) ? seconds : null;
    }

    /// <summary>This account's login window on macOS: its process and when it
    /// started (a new one at every sign-in).</summary>
    private (int Pid, long Started)? MacLoginWindow()
    {
        var uid = Run("/usr/bin/id", "-u")?.Trim();
        if (uid is null || Run("/bin/ps", "-axo", "pid=,uid=,lstart=,comm=") is not { } table) return null;
        return ParseMacLoginWindow(table, uid);
    }

    internal static (int Pid, long Started)? ParseMacLoginWindow(string table, string uid)
    {
        foreach (var line in table.Split('\n'))
        {
            var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            // pid uid Day Mon dd hh:mm:ss yyyy command...
            if (parts.Length < 8 || parts[1] != uid || !parts[^1].EndsWith("loginwindow", StringComparison.Ordinal)) continue;
            if (!int.TryParse(parts[0], out var pid)) continue;
            var started = string.Join(' ', parts[3..7]);
            if (DateTime.TryParseExact(started, ["MMM d HH:mm:ss yyyy", "MMM dd HH:mm:ss yyyy"], CultureInfo.InvariantCulture,
                    DateTimeStyles.AllowWhiteSpaces, out var when))
                return (pid, when.Ticks);
            return (pid, 0);
        }
        return null;
    }

    private static string? Run(string program, params string[] args)
    {
        try
        {
            var start = new ProcessStartInfo(program) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true };
            foreach (var a in args) start.ArgumentList.Add(a);
            using var p = Process.Start(start);
            if (p is null) return null;
            var output = p.StandardOutput.ReadToEndAsync();
            _ = p.StandardError.ReadToEndAsync();
            if (!p.WaitForExit(5000)) { try { p.Kill(); } catch (InvalidOperationException) { } return null; }
            return p.ExitCode == 0 ? output.Result : null;
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException) { return null; }
    }
}
