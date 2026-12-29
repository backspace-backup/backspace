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
/// prompt (pkexec on Linux, macOS's administrator prompt). A snapshot helper runs
/// as root beside it (U338, <see cref="UnixFileSnapshots"/>).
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

    /// <summary>The snapshot helper (U338), which runs as root beside the service.</summary>
    internal static string HelperName(string executable, bool mac) => mac
        ? "app.backspace.snapshots." + Hash(executable) : "backspace-" + Hash(executable) + "-snapshots";

    internal static string HelperDefinitionPath(string executable, bool mac) => mac
        ? "/Library/LaunchDaemons/" + HelperName(executable, mac) + ".plist"
        : "/etc/systemd/system/" + HelperName(executable, mac) + ".service";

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

    /// <summary>The snapshot helper's unit: root, for this copy and its owner.</summary>
    internal static string HelperUnit(string executable, string user) =>
        "[Unit]\n" +
        "Description=Backspace snapshots (" + Path.GetDirectoryName(executable)!.Replace("%", "%%") + ")\n\n" +
        "[Service]\n" +
        "Type=simple\n" +
        "Environment=\"HOME=/root\"\n" +
        "ExecStart=/bin/sh -c \"exec \\\"$$1\\\" " + UnixFileSnapshots.HelperArgument + " \\\"$$2\\\" \\\"$$1\\\"\" backspace " + SystemdQuote(executable) + " " + SystemdQuote(user) + "\n" +
        "Restart=always\n" +
        "RestartSec=10\n\n" +
        "[Install]\n" +
        "WantedBy=multi-user.target\n";

    internal static string HelperPlist(string executable, string user)
    {
        static string X(string s) => SecurityElement.Escape(s);
        return "<?xml version=\"1.0\" encoding=\"UTF-8\"?>\n" +
            "<!DOCTYPE plist PUBLIC \"-//Apple//DTD PLIST 1.0//EN\" \"http://www.apple.com/DTDs/PropertyList-1.0.dtd\">\n" +
            "<plist version=\"1.0\">\n<dict>\n" +
            "\t<key>Label</key>\n\t<string>" + X(HelperName(executable, mac: true)) + "</string>\n" +
            "\t<key>ProgramArguments</key>\n\t<array>\n\t\t<string>" + X(executable) + "</string>\n\t\t<string>" + UnixFileSnapshots.HelperArgument +
            "</string>\n\t\t<string>" + X(user) + "</string>\n\t\t<string>" + X(executable) + "</string>\n\t</array>\n" +
            "\t<key>EnvironmentVariables</key>\n\t<dict>\n\t\t<key>HOME</key>\n\t\t<string>/var/root</string>\n\t</dict>\n" +
            "\t<key>RunAtLoad</key>\n\t<true/>\n" +
            "\t<key>KeepAlive</key>\n\t<true/>\n" +
            "\t<key>ThrottleInterval</key>\n\t<integer>10</integer>\n" +
            "</dict>\n</plist>\n";
    }

    internal static string? HelperDefinition(string executable, bool mac)
    {
        try { return File.ReadAllText(HelperDefinitionPath(executable, mac)); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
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
        // The service, then the snapshot helper beside it (U338).
        var parts = new[]
        {
            (Name: Name(executable, mac), Path: DefinitionPath(executable, mac), Text: mac ? Plist(executable, user, home) : Unit(executable, user, home)),
            (Name: HelperName(executable, mac), Path: HelperDefinitionPath(executable, mac), Text: mac ? HelperPlist(executable, user) : HelperUnit(executable, user)),
        };
        var script = new StringBuilder("set -e\n");
        foreach (var (name, path, text) in parts)
        {
            var content = Convert.ToBase64String(Encoding.UTF8.GetBytes(text));
            if (mac) script.Append($"launchctl bootout system/{name} 2>/dev/null || true\n");
            script.Append($"printf %s '{content}' | base64 --decode > '{path}.new'\n");
            if (mac) script.Append($"chown root:wheel '{path}.new'\n");
            script.Append($"chmod 644 '{path}.new'\nmv -f '{path}.new' '{path}'\n");
            if (mac) script.Append($"launchctl bootstrap system '{path}'\n");
        }
        if (!mac)
        {
            script.Append("systemctl daemon-reload\n");
            foreach (var (name, _, _) in parts)
                script.Append($"systemctl enable {name}.service\nsystemctl restart {name}.service\n");
        }
        return script.ToString();
    }

    internal static string RemoveScript(string executable, bool mac)
    {
        var script = new StringBuilder();
        foreach (var (name, path) in new[] { (Name(executable, mac), DefinitionPath(executable, mac)), (HelperName(executable, mac), HelperDefinitionPath(executable, mac)) })
            script.Append(mac
                ? $"launchctl bootout system/{name} 2>/dev/null || true\nrm -f '{path}'\n"
                : $"systemctl disable --now {name}.service 2>/dev/null || true\nrm -f '{path}'\n");
        if (!mac) script.Append("systemctl daemon-reload\n");
        return script.ToString();
    }

    /// <summary>Whether it is running now.</summary>
    internal static bool Running(string executable) => CommandRunning(executable + " " + Argument);

    /// <summary>Whether this copy's snapshot helper is running.</summary>
    internal static bool HelperRunning(string executable)
        => CommandRunning(executable + " " + UnixFileSnapshots.HelperArgument + " ", requireEnd: false);

    // Its own name: as Running(string, bool = true), Running(executable)
    // called itself until the stack overflowed (GitHub's Mac, 7 December).
    private static bool CommandRunning(string command, bool requireEnd = true)
    {
        var (code, output) = Run("/bin/ps", "-axww", "-o", "command=");
        if (code != 0) return false;
        foreach (var line in output.Split('\n'))
            if (requireEnd ? line.TrimEnd().EndsWith(command, StringComparison.Ordinal) : line.Contains(command, StringComparison.Ordinal)) return true;
        return false;
    }

    /// <summary>Runs a root step after one password prompt. Cancelling the
    /// prompt is an <see cref="OperationCanceledException"/>.</summary>
    /// <param name="reason">What the Mac's password prompt says Backspace wants to do.</param>
    /// <param name="failure">How an error message begins.</param>
    internal static async Task RunElevatedAsync(string script, bool mac,
        string reason = "change its background service", string failure = "The background service could not be changed", TimeSpan? limit = null)
    {
        string program; string[] args;
        if (ElevateOverride is { Length: > 0 } elevate) { program = elevate[0]; args = [.. elevate[1..], "/bin/sh", "-c", script]; }
        else if (mac)
        {
            var quoted = script.Replace("\\", "\\\\").Replace("\"", "\\\"");
            program = "/usr/bin/osascript";
            args = ["-e", $"do shell script \"{quoted}\" with prompt \"Backspace wants to {reason}.\" with administrator privileges"];
        }
        else
        {
            program = File.Exists("/usr/bin/pkexec") ? "/usr/bin/pkexec" : "pkexec";
            args = ["/bin/sh", "-c", script];
        }
        var (code, output) = await Task.Run(() => Run(program, args, limit ?? TimeSpan.FromMinutes(10))).ConfigureAwait(false);
        if (code == 0) return;
        // pkexec: 126 dismissed, 127 not allowed; osascript: -128 cancelled.
        if ((!mac && ElevateOverride is null && code == 126) || (mac && output.Contains("-128", StringComparison.Ordinal)))
            throw new OperationCanceledException("Nothing was changed: the password prompt was cancelled.");
        if (code == 127 && !mac && ElevateOverride is null && !File.Exists("/usr/bin/pkexec"))
            throw new IOException("The background service needs pkexec (polkit) to ask for your password, and it isn't installed.");
        if (code == 127 && !mac && ElevateOverride is null && output.Contains("authentication agent", StringComparison.OrdinalIgnoreCase))
            throw new IOException("Nothing was changed: no password prompt could be shown, as this session has no polkit authentication agent. Sign in to a desktop session and try again.");
        // pkexec: 127 when polkit refused, after a wrong password too.
        if (code == 127 && !mac && ElevateOverride is null)
            throw new IOException("Nothing was changed: the password wasn't accepted, or this account isn't allowed to make administrator changes.");
        throw new IOException(failure + ": " + (output.Trim().Length > 0 ? output.Trim() : "exit code " + code));
    }

    internal static (int Code, string Output) Run(string program, params string[] args) => Run(program, args, TimeSpan.FromSeconds(20));

    internal static (int Code, string Output) Run(string program, string[] args, TimeSpan limit)
    {
        try
        {
            var start = new ProcessStartInfo(program) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true };
            foreach (var a in args) start.ArgumentList.Add(a);
            using var p = Process.Start(start);
            if (p is null) return (-1, "");
            var output = p.StandardOutput.ReadToEndAsync();
            var error = p.StandardError.ReadToEndAsync();
            // pkexec runs as root: killing it can be refused (EPERM), which must
            // not turn a timeout into a crash.
            if (!p.WaitForExit(limit)) { try { p.Kill(true); } catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { } return (-1, "timed out"); }
            p.WaitForExit();
            return (p.ExitCode, output.Result + error.Result);
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException) { return (127, ex.Message); }
    }

    /// <summary>True in the service host itself.</summary>
    internal static bool IsHost { get; private set; }

    /// <summary>The service itself: runs this copy's schedules with no
    /// window until the system stops it. After Backspace updates itself it
    /// interrupts its runs and exits; the system starts the new version,
    /// which resumes them.</summary>

    internal static int Host()
    {
        IsHost = true;
        ServiceLocator.InitializeCore();
        var log = AppLogger.For(nameof(UnixBackgroundService));
        var executable = Environment.ProcessPath ?? "";
        log.Information("Background service started for {Executable}", executable);
        NativeLibraryCopies.RemoveUnused();
        using var stop = new ManualResetEventSlim();
        using var term = PosixSignalRegistration.Create(PosixSignal.SIGTERM, c => { c.Cancel = true; stop.Set(); });
        using var interrupt = PosixSignalRegistration.Create(PosixSignal.SIGINT, c => { c.Cancel = true; stop.Set(); });
        DateTime Stamp() { try { return File.GetLastWriteTimeUtc(executable); } catch (IOException) { return default; } }
        var started = Stamp();
        // No desktop here: alerts are saved for the window to show (U332).
        var alerts = UnixServiceNotifications.Queue();
        ServiceLocator.Notifier.DurableDelivery = notice => { alerts.Add(notice); return Task.CompletedTask; };
        DesktopSchedule.StartBackgroundService();
        ServiceLocator.Healthcheck.KeepSendingWaiting(default);
        // The window follows its runs, stops them and asks it to run (U332).
        using var activity = new UnixServiceActivity.Server(executable, ServiceLocator.Orchestrator, ServiceLocator.Progress,
            ServiceLocator.Engine, ServiceLocator.Logs, ServiceLocator.Config);
        while (!stop.Wait(TimeSpan.FromSeconds(30)))
        {
            if (Stamp() == started) continue;
            // As the Windows service stopped by an update (U322): its runs
            // are interrupted, not stopped, and resume in the new version.
            log.Information("Backspace was updated; the background service restarts with the new version");
            ScheduleLoop.HeldForUpdate = true;
            foreach (var id in ServiceLocator.Orchestrator.SnapshotRunningBackupIds())
                ServiceLocator.Orchestrator.CancelRun(id, Models.RunRecord.InterruptedForUpdateReason);
            break;
        }
        DesktopSchedule.Stop();
        activity.StopRuns();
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
        ? "The background service runs your scheduled backups whether or not you're logged in, and backups read open files from an APFS snapshot. " +
          "Give Backspace Full Disk Access (System Settings, Privacy & Security) so it can read Documents, Desktop and Mail."
        : "The background service runs your scheduled backups whether or not you're signed in, and reads every file on this computer. " +
          "Backups read open files from a snapshot where the disk has them (btrfs, ZFS, LVM with free space, or ext4 and xfs once blksnap is installed).";

    public Task<BackgroundBackupStatus> InspectAsync() => Task.Run(() =>
    {
        var text = UnixBackgroundService.Definition(executable, Mac);
        if (text is null)
            return BackgroundServiceRecord.WhyLost() is { } why
                ? new BackgroundBackupStatus(BackgroundBackupState.Off, why + "\n" + OffDetail, Lost: true)
                : new BackgroundBackupStatus(BackgroundBackupState.Off, OffDetail);
        if (!UnixBackgroundService.RunsThis(text, executable, Mac))
            return new BackgroundBackupStatus(BackgroundBackupState.SetupPending,
                "The background service runs Backspace from another folder. Finish setup to run this copy.", CanRemove: true);
        if (!UnixBackgroundService.Running(executable))
            return new BackgroundBackupStatus(BackgroundBackupState.SetupPending,
                "The background service is set up but isn't running. Finish setup to start it.", CanRemove: true);
        // U338: the snapshot helper beside it, added in 1.3.0.
        if (UnixBackgroundService.HelperDefinition(executable, Mac) is not { } helper
            || !helper.Contains(Mac ? "<string>" + SecurityElement.Escape(executable) + "</string>" : "backspace " + UnixBackgroundService.SystemdQuote(executable) + " ", StringComparison.Ordinal))
            return new BackgroundBackupStatus(BackgroundBackupState.SetupPending,
                "Snapshots of open files need one more approval. Finish setup to add them.", CanRemove: true);
        if (!UnixBackgroundService.HelperRunning(executable))
            return new BackgroundBackupStatus(BackgroundBackupState.SetupPending,
                "The snapshot helper is set up but isn't running. Finish setup to start it.", CanRemove: true);
        BackgroundServiceRecord.Seen();
        return new BackgroundBackupStatus(BackgroundBackupState.Ready, ReadyDetail, CanRemove: true);
    });

    public Task ApplyAsync() => UnixBackgroundService.RunElevatedAsync(
        UnixBackgroundService.InstallScript(executable, Environment.UserName, Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), Mac), Mac);

    /// <summary>It reads the settings beside it as they are saved: nothing
    /// to apply.</summary>
    public Task<QuietApplyOutcome> ApplyChangesQuietlyAsync() => Task.FromResult(new QuietApplyOutcome(QuietApplyResult.Applied));

    public async Task RemoveAsync()
    {
        await UnixBackgroundService.RunElevatedAsync(UnixBackgroundService.RemoveScript(executable, Mac), Mac).ConfigureAwait(false);
        BackgroundServiceRecord.Forget();
    }
}
