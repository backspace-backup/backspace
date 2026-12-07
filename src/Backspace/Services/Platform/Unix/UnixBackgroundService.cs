using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Security;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Backspace.Services.Platform.Unix;

/// <summary>
/// The background service on macOS and Linux (U332; owner, 7 December 2026:
/// "Address ALL the gaps"). As on Windows, scheduled backups then run whether
/// or not anyone is signed in and Backspace is open.
/// <list type="bullet">
/// <item>Linux: a systemd system service that runs this same program as the
/// person who set it up, with the right to read every file
/// (CAP_DAC_READ_SEARCH), as Windows' backup privilege does.</item>
/// <item>macOS: a launch daemon that runs it as that person. macOS keeps
/// Documents, Desktop and other protected folders from it until Backspace has
/// Full Disk Access (System Settings, Privacy &amp; Security).</item>
/// </list>
/// It is the portable program itself, with the settings beside it: nothing
/// is copied elsewhere. Setting it up and removing it are each one password
/// prompt (pkexec on Linux, macOS's administrator prompt).
/// </summary>
internal static class UnixBackgroundService
{
    internal const string Argument = "--background-service";

    /// <summary>Test-only: runs the root step without a prompt
    /// ("sudo -n" on GitHub's runners).</summary>
    internal static string[]? ElevateOverride;

    private static string Hash(string executable)
        => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(executable)))[..10].ToLowerInvariant();

    /// <summary>One service per copy of Backspace, named for where it is.</summary>
    internal static string Name(string executable) => Name(executable, OperatingSystem.IsMacOS());
    internal static string Name(string executable, bool mac) => mac
        ? "app.backspace.service." + Hash(executable) : "backspace-" + Hash(executable);

    internal static string DefinitionPath(string executable, bool mac) => mac
        ? "/Library/LaunchDaemons/" + Name(executable, mac) + ".plist"
        : "/etc/systemd/system/" + Name(executable, mac) + ".service";

    /// <summary>systemd's quoting: backslash and quote escaped; % and $ doubled.</summary>
    internal static string SystemdQuote(string value)
        => "\"" + value.Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("%", "%%").Replace("$", "$$") + "\"";

    internal static string Unit(string executable, string user, string home) =>
        "[Unit]\n" +
        "Description=Backspace backups (" + Path.GetDirectoryName(executable)!.Replace("%", "%%") + ")\n" +
        "Wants=network-online.target\n" +
        "After=network-online.target\n\n" +
        "[Service]\n" +
        "Type=simple\n" +
        "User=" + user + "\n" +
        "Environment=" + SystemdQuote("HOME=" + home) + "\n" +
        // Through sh: systemd refuses a program path with a quote or other
        // special characters, but not an argument. exec keeps one process.
        "ExecStart=/bin/sh -c \"exec \\\"$$1\\\" " + Argument + "\" backspace " + SystemdQuote(executable) + "\n" +
        // Reads every file, as Windows' backup privilege does.
        "AmbientCapabilities=CAP_DAC_READ_SEARCH\n" +
        // Exits after an update so the new version starts.
        "Restart=always\n" +
        "RestartSec=10\n" +
        "Nice=10\n" +
        "IOSchedulingClass=idle\n\n" +
        "[Install]\n" +
        "WantedBy=multi-user.target\n";

    internal static string Plist(string executable, string user, string home)
    {
        static string X(string s) => SecurityElement.Escape(s);
        return "<?xml version=\"1.0\" encoding=\"UTF-8\"?>\n" +
            "<!DOCTYPE plist PUBLIC \"-//Apple//DTD PLIST 1.0//EN\" \"http://www.apple.com/DTDs/PropertyList-1.0.dtd\">\n" +
            "<plist version=\"1.0\">\n<dict>\n" +
            "\t<key>Label</key>\n\t<string>" + X(Name(executable, mac: true)) + "</string>\n" +
            "\t<key>ProgramArguments</key>\n\t<array>\n\t\t<string>" + X(executable) + "</string>\n\t\t<string>" + Argument + "</string>\n\t</array>\n" +
            "\t<key>UserName</key>\n\t<string>" + X(user) + "</string>\n" +
            "\t<key>EnvironmentVariables</key>\n\t<dict>\n\t\t<key>HOME</key>\n\t\t<string>" + X(home) + "</string>\n\t</dict>\n" +
            "\t<key>RunAtLoad</key>\n\t<true/>\n" +
            "\t<key>KeepAlive</key>\n\t<true/>\n" +
            "\t<key>ThrottleInterval</key>\n\t<integer>10</integer>\n" +
            "\t<key>ProcessType</key>\n\t<string>Background</string>\n" +
            "\t<key>LowPriorityIO</key>\n\t<true/>\n" +
            "</dict>\n</plist>\n";
    }

    /// <summary>What it runs, read back from its definition: null when there
    /// is none.</summary>
    internal static string? Definition(string executable, bool mac)
    {
        try { return File.ReadAllText(DefinitionPath(executable, mac)); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    /// <summary>The service runs this copy's schedules, so its window does
    /// not run them too.</summary>
    internal static bool OwnsSchedules(string? executable)
        => !string.IsNullOrEmpty(executable) && (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())
           && Definition(executable, OperatingSystem.IsMacOS()) is { } text && RunsThis(text, executable, OperatingSystem.IsMacOS());

    internal static bool RunsThis(string definition, string executable, bool mac)
        => definition.Contains(mac ? "<string>" + SecurityElement.Escape(executable) + "</string>" : "\" backspace " + SystemdQuote(executable) + "\n", StringComparison.Ordinal);

    internal static string InstallScript(string executable, string user, string home, bool mac)
    {
        var path = DefinitionPath(executable, mac);
        var content = Convert.ToBase64String(Encoding.UTF8.GetBytes(mac ? Plist(executable, user, home) : Unit(executable, user, home)));
        var write = $"printf %s '{content}' | base64 --decode > '{path}.new'\n";
        return mac
            ? "set -e\n" +
              $"launchctl bootout system/{Name(executable, mac)} 2>/dev/null || true\n" + write +
              $"chown root:wheel '{path}.new'\nchmod 644 '{path}.new'\nmv -f '{path}.new' '{path}'\n" +
              $"launchctl bootstrap system '{path}'\n"
            : "set -e\n" + write +
              $"chmod 644 '{path}.new'\nmv -f '{path}.new' '{path}'\n" +
              "systemctl daemon-reload\n" +
              $"systemctl enable {Name(executable, mac)}.service\n" +
              $"systemctl restart {Name(executable, mac)}.service\n";
    }

    internal static string RemoveScript(string executable, bool mac)
    {
        var path = DefinitionPath(executable, mac);
        return mac
            ? $"launchctl bootout system/{Name(executable, mac)} 2>/dev/null || true\nrm -f '{path}'\n"
            : $"systemctl disable --now {Name(executable, mac)}.service 2>/dev/null || true\nrm -f '{path}'\nsystemctl daemon-reload\n";
    }

    /// <summary>Whether it is running now.</summary>
    internal static bool Running(string executable)
    {
        var (code, output) = Run("/bin/ps", "-axww", "-o", "command=");
        if (code != 0) return false;
        foreach (var line in output.Split('\n'))
            if (line.TrimEnd().EndsWith(executable + " " + Argument, StringComparison.Ordinal)) return true;
        return false;
    }

    /// <summary>Runs a root step after one password prompt. Cancelling the
    /// prompt is an <see cref="OperationCanceledException"/>.</summary>
    internal static async Task RunElevatedAsync(string script, bool mac)
    {
        string program; string[] args;
        if (ElevateOverride is { Length: > 0 } elevate) { program = elevate[0]; args = [.. elevate[1..], "/bin/sh", "-c", script]; }
        else if (mac)
        {
            var quoted = script.Replace("\\", "\\\\").Replace("\"", "\\\"");
            program = "/usr/bin/osascript";
            args = ["-e", $"do shell script \"{quoted}\" with prompt \"Backspace wants to change its background service.\" with administrator privileges"];
        }
        else
        {
            program = File.Exists("/usr/bin/pkexec") ? "/usr/bin/pkexec" : "pkexec";
            args = ["/bin/sh", "-c", script];
        }
        var (code, output) = await Task.Run(() => Run(program, args, TimeSpan.FromMinutes(10))).ConfigureAwait(false);
        if (code == 0) return;
        // pkexec: 126 dismissed, 127 not allowed; osascript: -128 cancelled.
        if ((!mac && ElevateOverride is null && code == 126) || (mac && output.Contains("-128", StringComparison.Ordinal)))
            throw new OperationCanceledException("Nothing was changed: the password prompt was cancelled.");
        if (code == 127 && !mac && ElevateOverride is null && !File.Exists("/usr/bin/pkexec"))
            throw new IOException("The background service needs pkexec (polkit) to ask for your password, and it isn't installed.");
        throw new IOException("The background service could not be changed: " + (output.Trim().Length > 0 ? output.Trim() : "exit code " + code));
    }

    internal static (int Code, string Output) Run(string program, params string[] args) => Run(program, args, TimeSpan.FromSeconds(20));

    private static (int Code, string Output) Run(string program, string[] args, TimeSpan limit)
    {
        try
        {
            var start = new ProcessStartInfo(program) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true };
            foreach (var a in args) start.ArgumentList.Add(a);
            using var p = Process.Start(start);
            if (p is null) return (-1, "");
            var output = p.StandardOutput.ReadToEndAsync();
            var error = p.StandardError.ReadToEndAsync();
            if (!p.WaitForExit(limit)) { try { p.Kill(true); } catch (InvalidOperationException) { } return (-1, "timed out"); }
            p.WaitForExit();
            return (p.ExitCode, output.Result + error.Result);
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException) { return (127, ex.Message); }
    }

    /// <summary>The service itself: runs this copy's schedules with no
    /// window until the system stops it. After Backspace updates itself it
    /// exits between runs, and the system starts the new version.</summary>
    internal static int Host()
    {
        ServiceLocator.InitializeCore();
        var log = AppLogger.For(nameof(UnixBackgroundService));
        var executable = Environment.ProcessPath ?? "";
        log.Information("Background service started for {Executable}", executable);
        using var stop = new ManualResetEventSlim();
        using var term = PosixSignalRegistration.Create(PosixSignal.SIGTERM, c => { c.Cancel = true; stop.Set(); });
        using var interrupt = PosixSignalRegistration.Create(PosixSignal.SIGINT, c => { c.Cancel = true; stop.Set(); });
        DateTime Stamp() { try { return File.GetLastWriteTimeUtc(executable); } catch (IOException) { return default; } }
        var started = Stamp();
        DesktopSchedule.StartBackgroundService();
        while (!stop.Wait(TimeSpan.FromSeconds(30)))
        {
            if (Stamp() == started || ServiceLocator.Orchestrator.AnyRunning) continue;
            log.Information("Backspace was updated; the background service restarts with the new version");
            break;
        }
        DesktopSchedule.Stop();
        var until = DateTime.UtcNow.AddSeconds(30);
        while (ServiceLocator.Orchestrator.AnyRunning && DateTime.UtcNow < until) Thread.Sleep(250);
        log.Information("Background service stopped");
        return 0;
    }
}

/// <summary>Administrator access on macOS and Linux: sets up, checks and
/// removes <see cref="UnixBackgroundService"/> for this copy.</summary>
internal sealed class UnixBackgroundBackupSetup(string executable) : IBackgroundBackupSetup
{
    private static bool Mac => OperatingSystem.IsMacOS();

    internal static string OffDetail => "Scheduled backups run while you're signed in and Backspace is open. " +
        "With access on, a background service runs them even before you sign in, and reads every file on this computer.";

    internal static string ReadyDetail => Mac
        ? "The background service runs your scheduled backups whether or not you're logged in. " +
          "Give Backspace Full Disk Access (System Settings, Privacy & Security) so it can read Documents, Desktop and Mail."
        : "The background service runs your scheduled backups whether or not you're signed in, and reads every file on this computer.";

    public Task<BackgroundBackupStatus> InspectAsync() => Task.Run(() =>
    {
        var text = UnixBackgroundService.Definition(executable, Mac);
        if (text is null) return new BackgroundBackupStatus(BackgroundBackupState.Off, OffDetail);
        if (!UnixBackgroundService.RunsThis(text, executable, Mac))
            return new BackgroundBackupStatus(BackgroundBackupState.SetupPending,
                "The background service runs Backspace from another folder. Finish setup to run this copy.", CanRemove: true);
        if (!UnixBackgroundService.Running(executable))
            return new BackgroundBackupStatus(BackgroundBackupState.SetupPending,
                "The background service is set up but isn't running. Finish setup to start it.", CanRemove: true);
        return new BackgroundBackupStatus(BackgroundBackupState.Ready, ReadyDetail, CanRemove: true);
    });

    public Task ApplyAsync() => UnixBackgroundService.RunElevatedAsync(
        UnixBackgroundService.InstallScript(executable, Environment.UserName, Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), Mac), Mac);

    /// <summary>It reads the settings beside it as they are saved: nothing
    /// to apply.</summary>
    public Task<QuietApplyOutcome> ApplyChangesQuietlyAsync() => Task.FromResult(new QuietApplyOutcome(QuietApplyResult.Applied));

    public Task RemoveAsync() => UnixBackgroundService.RunElevatedAsync(UnixBackgroundService.RemoveScript(executable, Mac), Mac);
}
