using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Backspace.Services;
using Backspace.Services.Platform.Unix;
using Backspace.Tests.TestHelpers;
using Xunit;

namespace Backspace.Tests.Services;

/// <summary>U332 (owner, 7 December 2026: "Address ALL the gaps"): the
/// background service on macOS and Linux. On GitHub's Mac and Linux runners
/// (passwordless sudo) it is really set up as a launch daemon or a systemd
/// service, runs Backspace's own service host as the person who set it up,
/// and is removed again.</summary>
public sealed class UnixBackgroundServiceTests
{
    private const string Exe = "/opt/Bob's 100% $Apps/Backspace";

    [Fact]
    public void The_linux_service_runs_this_copy_as_its_owner_and_reads_every_file()
    {
        var unit = UnixBackgroundService.Unit(Exe, "bob", "/home/bob");
        Assert.Contains("User=bob\n", unit);
        Assert.Contains("Environment=\"HOME=/home/bob\"\n", unit);
        // systemd's own escapes: % and $ doubled, the quote kept.
        // The path as an argument of sh: systemd refuses it as the program.
        Assert.Contains("ExecStart=/bin/sh -c \"exec \\\"$$1\\\" --background-service\" backspace \"/opt/Bob's 100%% $$Apps/Backspace\"\n", unit);
        Assert.Contains("AmbientCapabilities=CAP_DAC_READ_SEARCH\n", unit);
        Assert.Contains("Restart=always\n", unit);
        Assert.Contains("WantedBy=multi-user.target", unit);
        Assert.True(UnixBackgroundService.RunsThis(unit, Exe, mac: false));
        Assert.False(UnixBackgroundService.RunsThis(unit, "/opt/Other/Backspace", mac: false));
        Assert.StartsWith("/etc/systemd/system/backspace-", UnixBackgroundService.DefinitionPath(Exe, mac: false));
        Assert.NotEqual(UnixBackgroundService.Name(Exe), UnixBackgroundService.Name("/opt/Other/Backspace"));
    }

    [Fact]
    public void The_macos_daemon_runs_this_copy_as_its_owner()
    {
        var plist = UnixBackgroundService.Plist(Exe, "bob", "/Users/bob");
        Assert.Contains("<key>UserName</key>\n\t<string>bob</string>", plist);
        Assert.Contains("<string>/opt/Bob&apos;s 100% $Apps/Backspace</string>\n\t\t<string>--background-service</string>", plist);
        Assert.Contains("<key>KeepAlive</key>\n\t<true/>", plist);
        Assert.True(UnixBackgroundService.RunsThis(plist, Exe, mac: true));
        Assert.False(UnixBackgroundService.RunsThis(plist, "/opt/Other/Backspace", mac: true));
        Assert.StartsWith("/Library/LaunchDaemons/", UnixBackgroundService.DefinitionPath(Exe, mac: true));
        if (OperatingSystem.IsMacOS())
        {
            using var ws = new TempWorkspace("service-plist");
            var file = Path.Combine(ws.Root, "service.plist");
            File.WriteAllText(file, plist);
            Assert.Contains("OK", UnixBackgroundService.Run("/usr/bin/plutil", "-lint", file).Output);
        }
    }

    [Fact]
    public void The_install_script_writes_the_definition_it_shows()
    {
        foreach (var mac in new[] { false, true })
        {
            var script = UnixBackgroundService.InstallScript(Exe, "bob", "/home/bob", mac);
            var encoded = script.Split('\'')[1];
            var written = System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(encoded));
            Assert.Equal(mac ? UnixBackgroundService.Plist(Exe, "bob", "/home/bob") : UnixBackgroundService.Unit(Exe, "bob", "/home/bob"), written);
            Assert.Contains(mac ? "launchctl bootstrap system" : "systemctl enable", script);
            Assert.Contains(mac ? "launchctl bootout" : "systemctl disable --now", UnixBackgroundService.RemoveScript(Exe, mac));
        }
    }

    [Fact]
    public void Settings_say_what_the_service_does_on_this_system()
    {
        Assert.True(new Backspace.ViewModels.BackgroundBackupViewModel(new UnavailableBackgroundBackupSetup()).Supported);
        if (OperatingSystem.IsWindows() || Backspace.ViewModels.BackgroundBackupViewModel.SetupOverride is not null) return;
        Assert.IsType<UnixBackgroundBackupSetup>(Backspace.ViewModels.BackgroundBackupViewModel.DefaultSetup());
        Assert.Equal("Backups run only while you're signed in", Backspace.ViewModels.BackgroundBackupViewModel.OffTitle);
        Assert.DoesNotContain("Windows", UnixBackgroundBackupSetup.OffDetail + UnixBackgroundBackupSetup.ReadyDetail);
    }

    private static string? Which(string program)
        => (Environment.GetEnvironmentVariable("PATH") ?? "").Split(':').Select(d => Path.Combine(d, program)).FirstOrDefault(File.Exists);

    /// <summary>The real thing, on GitHub's runners: set up with one root
    /// step, the service starts Backspace's own host as this account (with
    /// the right to read every file on Linux), the window then leaves the
    /// schedules to it, and removing it stops it.</summary>
    [Fact]
    public async Task Set_up_runs_the_service_host_as_this_account_and_remove_stops_it()
    {
        if (OperatingSystem.IsWindows()) return;
        if (Environment.GetEnvironmentVariable("CI") != "true" || UnixBackgroundService.Run("sudo", "-n", "true").Code != 0)
            Assert.Skip("Needs a disposable computer with passwordless sudo (GitHub's runners).");
        var root = Environment.GetEnvironmentVariable("DOTNET_ROOT");
        var dotnet = !string.IsNullOrEmpty(root) && File.Exists(Path.Combine(root, "dotnet")) ? Path.Combine(root, "dotnet") : Which("dotnet")!;
        dotnet = new FileInfo(dotnet).ResolveLinkTarget(returnFinalTarget: true)?.FullName ?? dotnet;
        using var ws = new TempWorkspace("unix-service");
        var record = Path.Combine(ws.Root, "service.txt");
        var folder = Path.Combine(ws.Root, "Bob's Backspace");
        Directory.CreateDirectory(folder);
        var exe = Path.Combine(folder, "Backspace");
        var dll = typeof(UnixBackgroundService).Assembly.Location;
        // A stand-in for the program: says who and what it runs as, then
        // starts Backspace's real service host on the test settings.
        File.WriteAllText(exe, "#!/bin/sh\n" +
            // The service only: the snapshot helper (root, U338) runs it too.
            $"[ \"$1\" = {UnixBackgroundService.Argument} ] && {{ id -un; echo \"$HOME\"; echo \"$1\"; grep CapAmb /proc/self/status 2>/dev/null; }} > '{record}'\n" +
            $"BACKSPACE_CONFIG_ROOT='{ws.ConfigRoot}' DOTNET_ROOT='{Path.GetDirectoryName(dotnet)}' '{dotnet}' '{dll}' \"$@\"\n");
        File.SetUnixFileMode(exe, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute
            | UnixFileMode.GroupRead | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
        var setup = new UnixBackgroundBackupSetup(exe);
        var saved = UnixBackgroundService.ElevateOverride;
        UnixBackgroundService.ElevateOverride = ["sudo", "-n"];
        try
        {
            Assert.Equal(BackgroundBackupState.Off, (await setup.InspectAsync()).State);
            Assert.False(UnixBackgroundService.OwnsSchedules(exe));
            if (OperatingSystem.IsLinux())
            {
                // systemd's own reading of the unit, named so it is found.
                var unit = Path.Combine(ws.Root, UnixBackgroundService.Name(exe) + ".service");
                File.WriteAllText(unit, UnixBackgroundService.Unit(exe, Environment.UserName, Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)));
                var verify = UnixBackgroundService.Run("systemd-analyze", "verify", unit);
                Assert.True(verify.Code == 0 && !verify.Output.Contains(UnixBackgroundService.Name(exe), StringComparison.Ordinal),
                    "systemd-analyze: " + verify.Output);
            }
            await setup.ApplyAsync();
            Assert.True(UnixBackgroundService.OwnsSchedules(exe));
            var deadline = DateTime.UtcNow.AddSeconds(90);
            string[] lines = [];
            string log = "";
            while (DateTime.UtcNow < deadline)
            {
                lines = File.Exists(record) ? File.ReadAllLines(record) : [];
                var logs = Path.Combine(ws.ConfigRoot, "logs");
                log = Directory.Exists(logs) ? string.Join("\n", Directory.GetFiles(logs, "*.log", SearchOption.AllDirectories).Select(ReadShared)) : "";
                if (lines.Length >= 3 && log.Contains("Background service started", StringComparison.Ordinal)) break;
                await Task.Delay(500, TestContext.Current.CancellationToken);
            }
            Assert.True(lines.Length >= 3, "The service didn't start the program: " + string.Join(" | ", lines));
            Assert.Equal(Environment.UserName, lines[0]);
            Assert.Equal(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), lines[1]);
            Assert.Equal(UnixBackgroundService.Argument, lines[2]);
            // CAP_DAC_READ_SEARCH is capability 2.
            if (OperatingSystem.IsLinux()) Assert.Equal("CapAmb:\t0000000000000004", lines[3]);
            Assert.Contains("Background service started", log);
            Assert.Equal(BackgroundBackupState.Ready, (await setup.InspectAsync()).State);
            Assert.True((await setup.InspectAsync()).CanRemove);

            await setup.RemoveAsync();
            Assert.Equal(BackgroundBackupState.Off, (await setup.InspectAsync()).State);
            Assert.False(UnixBackgroundService.OwnsSchedules(exe));
            var gone = DateTime.UtcNow.AddSeconds(30);
            while (UnixBackgroundService.Running(exe) && DateTime.UtcNow < gone) await Task.Delay(250, TestContext.Current.CancellationToken);
            Assert.False(UnixBackgroundService.Running(exe));
        }
        finally
        {
            try { await setup.RemoveAsync(); } catch (IOException) { }
            UnixBackgroundService.ElevateOverride = saved;
        }
    }

    private static string ReadShared(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        return new StreamReader(stream).ReadToEnd();
    }

    [Fact]
    public void Session_reader_parses_the_start_time_and_login_window()
    {
        Assert.Equal(1733512345, UnixSessionReader.ParseLinuxBootTime("cpu 1 2 3\nbtime 1733512345\nprocesses 9\n"));
        Assert.Null(UnixSessionReader.ParseLinuxBootTime("cpu 1 2 3\n"));
        Assert.Equal(1733512345, UnixSessionReader.ParseMacBootTime("{ sec = 1733512345, usec = 815396 } Fri Dec  6 19:12:25 2026\n"));
        var table = "  1   0 Fri Dec  6 09:00:00 2026 /sbin/launchd\n" +
                    "412 501 Fri Dec  6 09:01:07 2026 /System/Library/CoreServices/loginwindow.app/Contents/MacOS/loginwindow\n";
        var login = UnixSessionReader.ParseMacLoginWindow(table, "501");
        Assert.Equal(412, login!.Value.Pid);
        Assert.Equal(new DateTime(2026, 12, 6, 9, 1, 7).Ticks, login.Value.Started);
        Assert.Null(UnixSessionReader.ParseMacLoginWindow(table, "502"));
    }

    /// <summary>The start's time moves when the clock is set, and Quit's
    /// pause ended there (U463).</summary>
    [Fact]
    public void Which_start_of_the_computer_it_is_does_not_depend_on_the_clock()
    {
        var one = UnixSessionReader.ParseBootSession("6b7f0a52-6a4e-4b1c-9f8f-3a1f0c9d2e11\n");
        Assert.NotNull(one);
        Assert.Equal(one, UnixSessionReader.ParseBootSession("6B7F0A52-6A4E-4B1C-9F8F-3A1F0C9D2E11"));
        Assert.NotEqual(one, UnixSessionReader.ParseBootSession("7b7f0a52-6a4e-4b1c-9f8f-3a1f0c9d2e11"));
        Assert.Null(UnixSessionReader.ParseBootSession(""));
        Assert.Null(UnixSessionReader.ParseBootSession(null));
        if (!OperatingSystem.IsWindows()) Assert.NotEqual(UnixSessionReader.BootTime(), UnixSessionReader.BootSession());
    }

    [Fact]
    public void Session_reader_finds_this_session_again()
    {
        if (OperatingSystem.IsWindows()) return;
        var reader = new UnixSessionReader();
        Assert.True(reader.Supported);
        Assert.NotNull(reader.BootId());
        var current = reader.Current();
        if (current is null) Assert.Skip("This test runs outside a sign-in session.");
        Assert.Equal(current, reader.Read(current!.SessionId));
        Assert.Null(reader.Read(current.SessionId + 100_000));
    }
}
