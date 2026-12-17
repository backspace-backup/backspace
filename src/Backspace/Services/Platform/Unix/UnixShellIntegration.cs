using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security;
using System.Text;

namespace Backspace.Services.Platform.Unix;

/// <summary>
/// "Older versions" in the file manager's right-click
/// menu on macOS and Linux (U336; owner, 7 December 2026: "Address ALL the
/// gaps"). As on Windows, the entry starts Backspace with
/// <c>--restore-prompt &lt;path&gt;</c>, which a running Backspace receives
/// from the second start and answers on its Restore page. Everything is
/// written in the person's own home folder; nothing needs an administrator.
/// <list type="bullet">
/// <item>macOS: a Quick Action (a Services workflow) in ~/Library/Services,
/// shown under Quick Actions in Finder's menu. It runs a shell command with
/// the selected item.</item>
/// <item>Linux: one entry per file manager, each in its own documented
/// place: a GNOME Files (Nautilus) script, a KDE Dolphin service menu, a
/// Cinnamon Nemo action and a MATE Caja script.</item>
/// </list>
/// Only these files are created and removed; nothing else in those folders
/// is touched.
/// </summary>
internal static class UnixShellIntegration
{
    /// <summary>The entry's name in the language Backspace shows (U410).
    /// GNOME Files, Caja and Finder show a file's name, so the files are
    /// named so too.</summary>
    internal static string Label => Backspace.Localization.Tr.Get(LabelKey);
    private const string LabelKey = "Code_ShellIntegration_MenuEntry";

    /// <summary>The name in every language Backspace has, and the current one:
    /// entries written in another language are found and replaced.</summary>
    internal static IEnumerable<string> Labels => Backspace.Localization.Tr.Languages
        .Select(l => Backspace.Localization.Tr.In(LabelKey, System.Globalization.CultureInfo.GetCultureInfo(l.Code)))
        .Append(Label).Concat(EarlierLabels).Distinct(StringComparer.Ordinal);

    /// <summary>The names 1.18.1 and earlier gave the entry, so an update
    /// replaces it (U410: the name no longer ends with "(Backspace)").</summary>
    private static readonly string[] EarlierLabels =
    [
        "Restore an older version (Backspace)",
        "Restaurer une version antérieure (Backspace)",
        "Ältere Version wiederherstellen (Backspace)",
        "Restaurar una versión anterior (Backspace)",
        "Ripristina una versione precedente (Backspace)",
        "Restaurar uma versão anterior (Backspace)",
    ];

    /// <summary>The home folder; tests point it at a folder of their own.</summary>
    internal static string Home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

    internal static string MacWorkflow => MacWorkflowNamed(Label);
    internal static string NautilusScript => NautilusScriptNamed(Label);
    internal static string CajaScript => CajaScriptNamed(Label);
    private static string MacWorkflowNamed(string label) => Path.Combine(Home, "Library", "Services", label + ".workflow");
    private static string NautilusScriptNamed(string label) => Path.Combine(Home, ".local", "share", "nautilus", "scripts", label);
    private static string CajaScriptNamed(string label) => Path.Combine(Home, ".config", "caja", "scripts", label);
    internal static string DolphinMenu => Path.Combine(Home, ".local", "share", "kio", "servicemenus", "backspace-restore.desktop");
    internal static string NemoAction => Path.Combine(Home, ".local", "share", "nemo", "actions", "backspace-restore.nemo_action");

    /// <summary>The files this integration consists of here.</summary>
    internal static IReadOnlyList<string> Entries(bool mac) => mac
        ? [MacWorkflow]
        : [NautilusScript, CajaScript, DolphinMenu, NemoAction];

    /// <summary>These, and the same entries named in another language.</summary>
    internal static IReadOnlyList<string> AllEntries(bool mac) => mac
        ? [.. Labels.Select(MacWorkflowNamed)]
        : [.. Labels.Select(NautilusScriptNamed), .. Labels.Select(CajaScriptNamed), DolphinMenu, NemoAction];

    internal static bool IsInstalled(bool? mac = null)
    {
        foreach (var entry in AllEntries(mac ?? OperatingSystem.IsMacOS()))
            if (IsBackspaces(entry)) return true;
        return false;
    }

    /// <summary>True when the entry is there and was written by Backspace:
    /// its command asks for --restore-prompt. The names are ordinary words
    /// now, so a script of the person's own with the same name is left
    /// alone.</summary>
    internal static bool IsBackspaces(string entry)
    {
        try
        {
            var file = Directory.Exists(entry) ? Path.Combine(entry, "Contents", "document.wflow") : entry;
            return File.Exists(file) && File.ReadAllText(file).Contains("--restore-prompt", StringComparison.Ordinal);
        }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
    }

    /// <summary>Writes the entries for <paramref name="executable"/>.</summary>
    internal static void Install(string executable, bool? mac = null)
    {
        if (mac ?? OperatingSystem.IsMacOS())
        {
            var contents = Path.Combine(MacWorkflow, "Contents");
            Directory.CreateDirectory(contents);
            File.WriteAllText(Path.Combine(contents, "Info.plist"), MacInfoPlist(), Utf8);
            File.WriteAllText(Path.Combine(contents, "document.wflow"), MacWorkflowDocument(executable), Utf8);
            return;
        }
        Script(NautilusScript, ShellScript(executable, "NAUTILUS_SCRIPT_SELECTED_FILE_PATHS"));
        Script(CajaScript, ShellScript(executable, "CAJA_SCRIPT_SELECTED_FILE_PATHS"));
        Script(DolphinMenu, DolphinServiceMenu(executable));
        Write(NemoAction, NemoActionFile(executable));
    }

    /// <summary>Removes the entries; true when none is left.</summary>
    internal static bool Uninstall(bool? mac = null)
    {
        foreach (var entry in AllEntries(mac ?? OperatingSystem.IsMacOS()))
        {
            if (!IsBackspaces(entry)) continue;
            if (Directory.Exists(entry)) Directory.Delete(entry, recursive: true);
            else if (File.Exists(entry)) File.Delete(entry);
        }
        return !IsInstalled(mac);
    }

    /// <summary>Writes the entries again in the language Backspace now shows
    /// (U410), when they are there, start <paramref name="executable"/> and
    /// are named otherwise. Another copy's entries are left as they are.</summary>
    internal static bool Relabel(string executable, bool? mac = null)
    {
        var onMac = mac ?? OperatingSystem.IsMacOS();
        if (!IsInstalled(onMac)) return false;
        var current = Entries(onMac);
        var present = AllEntries(onMac).Where(IsBackspaces).ToList();
        if (present.Count == current.Count && present.All(current.Contains)
            && (onMac || File.ReadAllText(DolphinMenu).Contains("Name=" + Label + "\n", StringComparison.Ordinal))) return false;
        var mine = present.Any(e => Directory.Exists(e)
            ? File.Exists(Path.Combine(e, "Contents", "document.wflow")) && File.ReadAllText(Path.Combine(e, "Contents", "document.wflow")).Contains(SecurityElement.Escape(ShellQuote(executable)) ?? "", StringComparison.Ordinal)
            : File.ReadAllText(e) is var text && (text.Contains(ShellQuote(executable), StringComparison.Ordinal) || text.Contains(DesktopQuote(executable), StringComparison.Ordinal)));
        if (!mine) return false;
        Uninstall(onMac);
        Install(executable, onMac);
        return true;
    }

    private static readonly UTF8Encoding Utf8 = new(false);

    private static void Write(string path, string text)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text, Utf8);
    }

    /// <summary>File managers run these only when they are executable (KDE
    /// 6 requires it of service menus too).</summary>
    private static void Script(string path, string text)
    {
        Write(path, text);
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(path, File.GetUnixFileMode(path) | UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute);
    }

    /// <summary>Single quotes for the shell: 'it'\''s'.</summary>
    internal static string ShellQuote(string text) => "'" + text.Replace("'", "'\\''") + "'";

    /// <summary>Nautilus and Caja give the selection, one absolute path per
    /// line, in an environment variable; the first argument and then the
    /// folder the window shows are the fallbacks.</summary>
    internal static string ShellScript(string executable, string selectionVariable) =>
        "#!/bin/sh\n" +
        "# " + Label + ": written by Backspace (Settings, Startup and tray); remove it there.\n" +
        $"target=$(printf '%s\\n' \"${selectionVariable}\" | head -n 1)\n" +
        "[ -n \"$target\" ] || target=\"$1\"\n" +
        "[ -n \"$target\" ] || target=$(pwd)\n" +
        $"exec {ShellQuote(executable)} --restore-prompt \"$target\"\n";

    /// <summary>Desktop-entry Exec quoting: the program in double quotes with
    /// \ " ` $ escaped.</summary>
    internal static string DesktopQuote(string text)
    {
        var b = new StringBuilder("\"");
        foreach (var c in text)
        {
            if (c is '\\' or '"' or '`' or '$') b.Append('\\');
            b.Append(c);
        }
        return b.Append('"').ToString();
    }

    internal static string DolphinServiceMenu(string executable) =>
        "[Desktop Entry]\n" +
        "Type=Service\n" +
        "X-KDE-ServiceTypes=KonqPopupMenu/Plugin\n" +
        "MimeType=application/octet-stream;inode/directory;all/allfiles;\n" +
        "Actions=restore;\n" +
        "X-KDE-Priority=TopLevel\n\n" +
        "[Desktop Action restore]\n" +
        "Name=" + Label + "\n" +
        "Icon=document-revert\n" +
        "Exec=" + DesktopQuote(executable) + " --restore-prompt %f\n";

    internal static string NemoActionFile(string executable) =>
        "[Nemo Action]\n" +
        "Name=" + Label + "\n" +
        "Comment=Choose an older version of this file or folder to restore\n" +
        "Exec=" + DesktopQuote(executable) + " --restore-prompt %F\n" +
        "Icon-Name=document-revert\n" +
        "Selection=s\n" +
        "Extensions=any;dir;\n";

    internal static string MacInfoPlist() => $"""
        <?xml version="1.0" encoding="UTF-8"?>
        <!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
        <plist version="1.0">
        <dict>
        	<key>NSServices</key>
        	<array>
        		<dict>
        			<key>NSBackgroundColorName</key>
        			<string>background</string>
        			<key>NSIconName</key>
        			<string>NSActionTemplate</string>
        			<key>NSMenuItem</key>
        			<dict>
        				<key>default</key>
        				<string>{SecurityElement.Escape(Label)}</string>
        			</dict>
        			<key>NSMessage</key>
        			<string>runWorkflowAsService</string>
        			<key>NSRequiredContext</key>
        			<dict>
        				<key>NSApplicationIdentifier</key>
        				<string>com.apple.finder</string>
        			</dict>
        			<key>NSSendFileTypes</key>
        			<array>
        				<string>public.item</string>
        			</array>
        		</dict>
        	</array>
        </dict>
        </plist>

        """;

    /// <summary>The command the Quick Action runs, with the selected items as
    /// its arguments.</summary>
    internal static string MacCommand(string executable) =>
        $"[ -n \"$1\" ] && exec {ShellQuote(executable)} --restore-prompt \"$1\"";

    /// <summary>An Automator Quick Action with one "Run Shell Script" step
    /// that receives files and folders in Finder, input passed as
    /// arguments.</summary>
    internal static string MacWorkflowDocument(string executable) => $"""
        <?xml version="1.0" encoding="UTF-8"?>
        <!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
        <plist version="1.0">
        <dict>
        	<key>AMApplicationBuild</key>
        	<string>523</string>
        	<key>AMApplicationVersion</key>
        	<string>2.10</string>
        	<key>AMDocumentVersion</key>
        	<string>2</string>
        	<key>actions</key>
        	<array>
        		<dict>
        			<key>action</key>
        			<dict>
        				<key>AMAccepts</key>
        				<dict>
        					<key>Container</key>
        					<string>List</string>
        					<key>Optional</key>
        					<true/>
        					<key>Types</key>
        					<array>
        						<string>com.apple.cocoa.string</string>
        					</array>
        				</dict>
        				<key>AMActionVersion</key>
        				<string>2.0.3</string>
        				<key>AMApplication</key>
        				<array>
        					<string>Automator</string>
        				</array>
        				<key>AMParameterProperties</key>
        				<dict>
        					<key>COMMAND_STRING</key>
        					<dict/>
        					<key>CheckedForUserDefaultShell</key>
        					<dict/>
        					<key>inputMethod</key>
        					<dict/>
        					<key>shell</key>
        					<dict/>
        					<key>source</key>
        					<dict/>
        				</dict>
        				<key>AMProvides</key>
        				<dict>
        					<key>Container</key>
        					<string>List</string>
        					<key>Types</key>
        					<array>
        						<string>com.apple.cocoa.string</string>
        					</array>
        				</dict>
        				<key>ActionBundlePath</key>
        				<string>/System/Library/Automator/Run Shell Script.action</string>
        				<key>ActionName</key>
        				<string>Run Shell Script</string>
        				<key>ActionParameters</key>
        				<dict>
        					<key>COMMAND_STRING</key>
        					<string>{SecurityElement.Escape(MacCommand(executable))}</string>
        					<key>CheckedForUserDefaultShell</key>
        					<true/>
        					<key>inputMethod</key>
        					<integer>1</integer>
        					<key>shell</key>
        					<string>/bin/sh</string>
        					<key>source</key>
        					<string></string>
        				</dict>
        				<key>BundleIdentifier</key>
        				<string>com.apple.RunShellScript</string>
        				<key>CFBundleVersion</key>
        				<string>2.0.3</string>
        				<key>CanShowSelectedItemsWhenRun</key>
        				<false/>
        				<key>CanShowWhenRun</key>
        				<true/>
        				<key>Category</key>
        				<array>
        					<string>AMCategoryUtilities</string>
        				</array>
        				<key>Class Name</key>
        				<string>RunShellScriptAction</string>
        				<key>InputUUID</key>
        				<string>6D3A1A4E-2B1F-4E0A-9C1B-0B7F4C2E8A11</string>
        				<key>Keywords</key>
        				<array>
        					<string>Shell</string>
        					<string>Script</string>
        				</array>
        				<key>OutputUUID</key>
        				<string>9E8F2C3D-5A4B-4C6D-8E7F-1A2B3C4D5E6F</string>
        				<key>UUID</key>
        				<string>3C2B1A0F-4E5D-4F6A-8B7C-9D0E1F2A3B4C</string>
        				<key>UnlocalizedApplications</key>
        				<array>
        					<string>Automator</string>
        				</array>
        				<key>arguments</key>
        				<dict/>
        				<key>isViewVisible</key>
        				<integer>1</integer>
        				<key>location</key>
        				<string>309.000000:253.000000</string>
        			</dict>
        			<key>isViewVisible</key>
        			<integer>1</integer>
        		</dict>
        	</array>
        	<key>connectors</key>
        	<dict/>
        	<key>workflowMetaData</key>
        	<dict>
        		<key>applicationBundleID</key>
        		<string>com.apple.finder</string>
        		<key>applicationBundleIDsByPath</key>
        		<dict>
        			<key>/System/Library/CoreServices/Finder.app</key>
        			<string>com.apple.finder</string>
        		</dict>
        		<key>applicationPath</key>
        		<string>/System/Library/CoreServices/Finder.app</string>
        		<key>applicationPaths</key>
        		<array>
        			<string>/System/Library/CoreServices/Finder.app</string>
        		</array>
        		<key>inputTypeIdentifier</key>
        		<string>com.apple.Automator.fileSystemObject</string>
        		<key>outputTypeIdentifier</key>
        		<string>com.apple.Automator.nothing</string>
        		<key>presentationMode</key>
        		<integer>15</integer>
        		<key>processesInput</key>
        		<false/>
        		<key>serviceApplicationBundleID</key>
        		<string>com.apple.finder</string>
        		<key>serviceApplicationPath</key>
        		<string>/System/Library/CoreServices/Finder.app</string>
        		<key>serviceInputTypeIdentifier</key>
        		<string>com.apple.Automator.fileSystemObject</string>
        		<key>serviceOutputTypeIdentifier</key>
        		<string>com.apple.Automator.nothing</string>
        		<key>serviceProcessesInput</key>
        		<false/>
        		<key>systemImageName</key>
        		<string>NSActionTemplate</string>
        		<key>useAutomaticInputType</key>
        		<false/>
        		<key>workflowTypeIdentifier</key>
        		<string>com.apple.Automator.servicesMenu</string>
        	</dict>
        </dict>
        </plist>

        """;
}
