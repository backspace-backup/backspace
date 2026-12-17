using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using Backspace.Services.Platform.Unix;
using Backspace.Tests.TestHelpers;
using Xunit;

namespace Backspace.Tests.Services;

/// <summary>U336 (owner, 7 December 2026: "Address ALL the gaps"): no
/// right-click "Restore an older version" on macOS and Linux. Each entry is
/// run here the way its file manager runs it, with a stand-in Backspace that
/// writes down the arguments it got.</summary>
public sealed class UnixShellIntegrationTests
{
    private static string Run(string program, string workingDirectory, params string[] args)
    {
        var start = new ProcessStartInfo(program) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, WorkingDirectory = workingDirectory };
        foreach (var a in args) start.ArgumentList.Add(a);
        return Start(start);
    }

    private static string Start(ProcessStartInfo start)
    {
        using var p = Process.Start(start)!;
        var output = p.StandardOutput.ReadToEndAsync();
        var error = p.StandardError.ReadToEndAsync();
        Assert.True(p.WaitForExit(60_000), "timed out");
        return output.Result + error.Result;
    }

    /// <summary>A stand-in Backspace, in a folder with a quote and a space in
    /// its name, that records its arguments one per line.</summary>
    private static (string Executable, string Record) StandIn(TempWorkspace ws)
    {
        var folder = Path.Combine(ws.Root, "Bob's Apps");
        Directory.CreateDirectory(folder);
        var record = Path.Combine(ws.Root, "args.txt");
        var exe = Path.Combine(folder, "Backspace");
        File.WriteAllText(exe, $"#!/bin/sh\nfor a in \"$@\"; do printf '%s\\n' \"$a\"; done > '{record}'\n");
        File.SetUnixFileMode(exe, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return (exe, record);
    }

    [Fact]
    public void Linux_entries_are_written_removed_and_pass_the_chosen_file()
    {
        using var ws = new TempWorkspace("shell-linux");
        var saved = UnixShellIntegration.Home;
        try
        {
            UnixShellIntegration.Home = Path.Combine(ws.Root, "home");
            var exe = OperatingSystem.IsWindows() ? @"/opt/Bob's Apps/Backspace" : StandIn(ws).Executable;
            Assert.False(UnixShellIntegration.IsInstalled(mac: false));
            UnixShellIntegration.Install(exe, mac: false);
            Assert.True(UnixShellIntegration.IsInstalled(mac: false));
            foreach (var entry in UnixShellIntegration.Entries(mac: false)) Assert.True(File.Exists(entry), entry);

            var dolphin = File.ReadAllText(UnixShellIntegration.DolphinMenu);
            Assert.Contains("Exec=\"" + exe + "\" --restore-prompt %f", dolphin);
            Assert.Contains("Name=Older versions", dolphin);
            Assert.Contains("Exec=\"" + exe + "\" --restore-prompt %F", File.ReadAllText(UnixShellIntegration.NemoAction));
            Assert.Equal("\"a\\$b\\\"c\"", UnixShellIntegration.DesktopQuote("a$b\"c"));

            if (!OperatingSystem.IsWindows())
            {
                Assert.True(File.GetUnixFileMode(UnixShellIntegration.NautilusScript).HasFlag(UnixFileMode.UserExecute));
                Assert.True(File.GetUnixFileMode(UnixShellIntegration.DolphinMenu).HasFlag(UnixFileMode.UserExecute));
                var record = Path.Combine(ws.Root, "args.txt");
                // GNOME Files: the selection, one path per line, in its variable.
                var chosen = Path.Combine(ws.Root, "My \"Tax\" $files", "2025.pdf");
                var start = new ProcessStartInfo(UnixShellIntegration.NautilusScript) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, WorkingDirectory = ws.Root };
                start.Environment["NAUTILUS_SCRIPT_SELECTED_FILE_PATHS"] = chosen + "\n" + Path.Combine(ws.Root, "other.txt") + "\n";
                Start(start);
                Assert.Equal(["--restore-prompt", chosen], File.ReadAllLines(record));
                // Nothing selected: the folder the window shows.
                File.Delete(record);
                Run(UnixShellIntegration.CajaScript, ws.Root);
                // The shell's pwd is the real path: /var is /private/var on macOS.
                var got = File.ReadAllLines(record);
                Assert.Equal("--restore-prompt", got[0]);
                Assert.Contains(got[1], new[] { ws.Root, "/private" + ws.Root });
            }

            // Something else of the person's in the same folder stays.
            var mine = Path.Combine(Path.GetDirectoryName(UnixShellIntegration.NautilusScript)!, "my own script");
            File.WriteAllText(mine, "#!/bin/sh\n");
            Assert.True(UnixShellIntegration.Uninstall(mac: false));
            foreach (var entry in UnixShellIntegration.Entries(mac: false)) Assert.False(File.Exists(entry), entry);
            Assert.True(File.Exists(mine));
        }
        finally { UnixShellIntegration.Home = saved; }
    }

    /// <summary>The Finder Quick Action: on GitHub's Mac, plutil accepts both
    /// files and Automator itself runs the workflow with a chosen file, which
    /// reaches Backspace as --restore-prompt and the path.</summary>
    [Fact]
    public void Macos_quick_action_runs_with_the_chosen_file()
    {
        using var ws = new TempWorkspace("shell-mac");
        var saved = UnixShellIntegration.Home;
        try
        {
            UnixShellIntegration.Home = Path.Combine(ws.Root, "home");
            var exe = OperatingSystem.IsWindows() ? "/Applications/Bob's Apps/Backspace.app/Contents/MacOS/Backspace" : StandIn(ws).Executable;
            UnixShellIntegration.Install(exe, mac: true);
            var contents = Path.Combine(UnixShellIntegration.MacWorkflow, "Contents");
            Assert.EndsWith(Path.Combine("Library", "Services", "Older versions.workflow"), UnixShellIntegration.MacWorkflow);
            var info = File.ReadAllText(Path.Combine(contents, "Info.plist"));
            Assert.Contains("<string>Older versions</string>", info);
            Assert.Contains("<string>public.item</string>", info);
            var document = File.ReadAllText(Path.Combine(contents, "document.wflow"));
            Assert.Contains("com.apple.Automator.servicesMenu", document);
            // The quote in "Bob's Apps" survives the shell and the XML.
            Assert.Contains("Bob&apos;\\&apos;&apos;s Apps", document);

            if (OperatingSystem.IsMacOS())
            {
                Assert.Contains("OK", Run("plutil", ws.Root, "-lint", Path.Combine(contents, "Info.plist")));
                Assert.Contains("OK", Run("plutil", ws.Root, "-lint", Path.Combine(contents, "document.wflow")));
                var chosen = Path.Combine(ws.Root, "Tax 2025.pdf");
                File.WriteAllText(chosen, "");
                var output = Run("/usr/bin/automator", ws.Root, "-i", chosen, UnixShellIntegration.MacWorkflow);
                var record = Path.Combine(ws.Root, "args.txt");
                Assert.True(File.Exists(record), "Automator didn't run the step: " + output);
                Assert.Equal(["--restore-prompt", chosen], File.ReadAllLines(record));
            }
            Assert.True(UnixShellIntegration.Uninstall(mac: true));
            Assert.False(Directory.Exists(UnixShellIntegration.MacWorkflow));
        }
        finally { UnixShellIntegration.Home = saved; }
    }

    /// <summary>U410 (owner, 16 December 2026): "Please make sure it respects
    /// chosen language." GNOME Files, Caja and Finder show the file's name, so
    /// the entries are named in the language shown, and named again when it
    /// changes; another copy's entries are left as they are.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Entries_are_named_in_the_language_shown_and_renamed_when_it_changes(bool mac)
    {
        using var ws = new TempWorkspace("shell-language");
        var saved = UnixShellIntegration.Home;
        var culture = System.Globalization.CultureInfo.CurrentUICulture;
        try
        {
            UnixShellIntegration.Home = Path.Combine(ws.Root, "home");
            const string exe = "/opt/Bob's Apps/Backspace";
            System.Globalization.CultureInfo.CurrentUICulture = System.Globalization.CultureInfo.GetCultureInfo("fr");
            UnixShellIntegration.Install(exe, mac);
            var french = UnixShellIntegration.Entries(mac);
            Assert.Contains(french, e => e.Contains("Versions antérieures", StringComparison.Ordinal));
            if (mac) Assert.Contains("<string>Versions antérieures</string>", File.ReadAllText(Path.Combine(UnixShellIntegration.MacWorkflow, "Contents", "Info.plist")));
            else Assert.Contains("Name=Versions antérieures", File.ReadAllText(UnixShellIntegration.DolphinMenu));

            System.Globalization.CultureInfo.CurrentUICulture = System.Globalization.CultureInfo.GetCultureInfo("en");
            Assert.True(UnixShellIntegration.IsInstalled(mac)); // Found under its French name.
            Assert.False(UnixShellIntegration.Relabel("/elsewhere/Backspace", mac)); // Another copy's: left.
            Assert.All(french, e => Assert.True(File.Exists(e) || Directory.Exists(e), e));

            Assert.True(UnixShellIntegration.Relabel(exe, mac));
            foreach (var e in UnixShellIntegration.Entries(mac)) Assert.True(File.Exists(e) || Directory.Exists(e), e);
            foreach (var e in french.Except(UnixShellIntegration.Entries(mac))) Assert.False(File.Exists(e) || Directory.Exists(e), e);
            Assert.EndsWith("Older versions" + (mac ? ".workflow" : ""), UnixShellIntegration.Entries(mac)[0]);
            if (!mac) Assert.Contains("Name=Older versions", File.ReadAllText(UnixShellIntegration.NemoAction));
            Assert.False(UnixShellIntegration.Relabel(exe, mac)); // Already so.

            // Removing finds every language's entry.
            System.Globalization.CultureInfo.CurrentUICulture = System.Globalization.CultureInfo.GetCultureInfo("de");
            Assert.True(UnixShellIntegration.Uninstall(mac));
            Assert.Empty(Directory.EnumerateFileSystemEntries(UnixShellIntegration.Home, "*", SearchOption.AllDirectories).Select(p => Path.GetRelativePath(UnixShellIntegration.Home, p)).Where(p => p.Contains("versions", StringComparison.OrdinalIgnoreCase) || p.Contains("Backspace") || p.Contains("backspace-restore")));
        }
        finally
        {
            UnixShellIntegration.Home = saved;
            System.Globalization.CultureInfo.CurrentUICulture = culture;
        }
    }
    /// <summary>U410: 1.18.1 named the entry "... (Backspace)"; an update
    /// replaces it with the short name. A script of the person's own that
    /// happens to have the short name is neither counted nor removed.</summary>
    [Fact]
    public void Entries_named_by_1_18_1_are_replaced_and_a_persons_own_script_is_left()
    {
        using var ws = new TempWorkspace("shell-earlier-name");
        var saved = UnixShellIntegration.Home;
        var culture = System.Globalization.CultureInfo.CurrentUICulture;
        try
        {
            UnixShellIntegration.Home = Path.Combine(ws.Root, "home");
            const string exe = "/opt/Backspace/Backspace";
            System.Globalization.CultureInfo.CurrentUICulture = System.Globalization.CultureInfo.GetCultureInfo("en");
            var scripts = Path.GetDirectoryName(UnixShellIntegration.NautilusScript)!;
            Directory.CreateDirectory(scripts);
            var earlier = Path.Combine(scripts, "Restore an older version (Backspace)");
            File.WriteAllText(earlier, "#!/bin/sh\n'" + exe + "' --restore-prompt \"$1\"\n");

            Assert.True(UnixShellIntegration.IsInstalled(false));
            Assert.True(UnixShellIntegration.Relabel(exe, false));
            Assert.False(File.Exists(earlier));
            Assert.True(File.Exists(UnixShellIntegration.NautilusScript));
            Assert.EndsWith("Older versions", UnixShellIntegration.NautilusScript);

            // The person's own "Older versions" script in Caja's folder.
            Assert.True(UnixShellIntegration.Uninstall(false));
            var own = UnixShellIntegration.CajaScript;
            Directory.CreateDirectory(Path.GetDirectoryName(own)!);
            File.WriteAllText(own, "#!/bin/sh\nmy-own-tool \"$@\"\n");
            Assert.False(UnixShellIntegration.IsInstalled(false));
            Assert.False(UnixShellIntegration.Relabel(exe, false));
            Assert.True(UnixShellIntegration.Uninstall(false));
            Assert.Equal("#!/bin/sh\nmy-own-tool \"$@\"\n", File.ReadAllText(own));
        }
        finally
        {
            UnixShellIntegration.Home = saved;
            System.Globalization.CultureInfo.CurrentUICulture = culture;
        }
    }
}
