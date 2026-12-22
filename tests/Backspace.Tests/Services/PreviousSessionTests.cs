using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using Backspace.Services;
using Serilog;
using Xunit;

namespace Backspace.Tests.Services;

/// <summary>U343 (owner, 7 December 2026: "check logs to see if it crashed
/// today"): a session that ended without closing normally is named in the
/// next session's log, with what the system recorded; one that is still
/// running, or closed normally, is not.</summary>
public sealed class PreviousSessionTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "bs-session-" + Guid.NewGuid().ToString("N")[..8]);

    public void Dispose() { PreviousSession.End(); try { Directory.Delete(_dir, true); } catch (IOException) { } }

    private List<string> Begin()
    {
        var lines = new List<string>();
        using (AppLogger.CaptureForTests(lines.Add))
            PreviousSession.Begin(_dir, AppLogger.Log);
        return lines;
    }

    [Fact]
    public void A_session_whose_process_ended_without_closing_is_reported_once()
    {
        // A process that has ended: its marker stayed, as after a crash.
        using var ended = Process.Start(new ProcessStartInfo(OperatingSystem.IsWindows() ? "cmd.exe" : "/bin/sh") { ArgumentList = { OperatingSystem.IsWindows() ? "/c" : "-c", "exit 0" }, UseShellExecute = false, CreateNoWindow = true })!;
        ended.WaitForExit();
        Directory.CreateDirectory(_dir);
        var started = DateTime.UtcNow.AddMinutes(-3);
        File.WriteAllText(Path.Combine(_dir, $"session-{ended.Id}.open"), $"{ended.Id}\n{started:O}\n");

        var lines = Begin();
        var report = Assert.Single(lines, l => l.Contains("ended without closing normally", StringComparison.Ordinal));
        Assert.Contains($"process {ended.Id}", report);
        // What the system recorded, or that it recorded nothing: never silent.
        Assert.Matches(OperatingSystem.IsWindows() ? "Windows' Application log" : OperatingSystem.IsMacOS() ? "macOS" : "systemd-coredump", report);
        Assert.False(File.Exists(Path.Combine(_dir, $"session-{ended.Id}.open")));
        // This session's own marker, removed when it closes normally.
        var own = Path.Combine(_dir, $"session-{Environment.ProcessId}.open");
        Assert.True(File.Exists(own));
        PreviousSession.End();
        Assert.False(File.Exists(own));
        // Reported once: the next start has nothing to say.
        Assert.DoesNotContain(Begin(), l => l.Contains("ended without closing normally", StringComparison.Ordinal));
    }

    [Fact]
    public void A_session_open_when_the_computer_restarted_is_not_called_a_crash()
    {
        // U433: the owner's log said "it crashed or was ended from outside" for
        // a window that was simply open when the computer restarted.
        Assert.NotNull(PreviousSession.BootId());
        using var ended = Process.Start(new ProcessStartInfo(OperatingSystem.IsWindows() ? "cmd.exe" : "/bin/sh") { ArgumentList = { OperatingSystem.IsWindows() ? "/c" : "-c", "exit 0" }, UseShellExecute = false, CreateNoWindow = true })!;
        ended.WaitForExit();
        Directory.CreateDirectory(_dir);
        var marker = Path.Combine(_dir, $"session-{ended.Id}.open");
        // Nothing crashed since this moment, whatever this computer's log holds.
        var started = DateTime.UtcNow.AddSeconds(-1);
        File.WriteAllText(marker, $"{ended.Id}\n{started:O}\n{PreviousSession.BootId() - 1}\n");
        var lines = Begin();
        Assert.Single(lines, l => l.Contains("was still open when the computer shut down or restarted", StringComparison.Ordinal));
        Assert.DoesNotContain(lines, l => l.Contains("ended without closing normally", StringComparison.Ordinal));
        Assert.False(File.Exists(marker));
        PreviousSession.End();

        // In this same start of the computer, it still counts as abrupt.
        File.WriteAllText(marker, $"{ended.Id}\n{started:O}\n{PreviousSession.BootId()}\n");
        Assert.Single(Begin(), l => l.Contains("ended without closing normally", StringComparison.Ordinal));
    }

    [Fact]
    public void Only_crash_records_of_Backspace_itself_are_quoted()
    {
        // U391: the owner's service log quoted a test tool's crash, run from a
        // folder whose path contains "Backspace".
        Assert.False(PreviousSession.IsAboutBackspace("Source: .NET Runtime\nApplication: dotnet.exe\nException Info: System.UnauthorizedAccessException: Access to the path is denied.\n   at Program.<Main>$(String[] args) in C:\\Projects\\Backspace\\temp\\probe\\Program.cs:line 18"));
        Assert.True(PreviousSession.IsAboutBackspace("Source: .NET Runtime\nApplication: Backspace.exe\nException Info: System.InvalidOperationException"));
        Assert.True(PreviousSession.IsAboutBackspace("Source: Application Error\nFaulting application name: Backspace.exe, version: 1.10.0.0"));
        Assert.True(PreviousSession.IsAboutBackspace("Application: dotnet.exe\n   at Backspace.Services.ResticRunner.RunAsync()"));
    }

    [Fact]
    public void A_session_still_running_is_not_reported()
    {
        // A live process (this test host) under another marker name.
        using var self = Process.GetCurrentProcess();
        var parent = Process.GetProcesses().FirstOrDefault(p => { try { return p.Id != Environment.ProcessId && p.StartTime < DateTime.Now; } catch { return false; } });
        Assert.NotNull(parent);
        Directory.CreateDirectory(_dir);
        File.WriteAllText(Path.Combine(_dir, $"session-{parent!.Id}.open"), $"{parent.Id}\n{parent.StartTime.ToUniversalTime():O}\n");
        Assert.DoesNotContain(Begin(), l => l.Contains("ended without closing normally", StringComparison.Ordinal));
        Assert.True(File.Exists(Path.Combine(_dir, $"session-{parent.Id}.open")));
    }
}
