using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

namespace Backspace.Services;

/// <summary>
/// Backspace opened from the Downloads folder (U301, 4 December 2026, owner:
/// "common if people download it and run it right away"). Backspace keeps
/// its settings, history and saved sign-ins beside the program, and the
/// Downloads folder is the one people empty (Windows' Storage Sense can be
/// set to empty it by itself). On a first run from there, Backspace offers
/// to move itself to a folder of its own, or to a folder the person
/// chooses, or to stay; the answer is asked once.
/// <para>The recommended folder is Documents/Backspace, also when Documents
/// is kept in OneDrive, Dropbox, iCloud Drive or another synced folder.
/// Owner, 4 December 2026: a synced copy of Backspace's settings is a good
/// thing; after a stolen laptop, the person finds Backspace there again once
/// the sync is reinstalled.</para>
/// <para>Any language (owner, 4 December 2026): the folders come from the
/// system, never from their names. Windows gives Downloads and Documents
/// by their known-folder IDs (a French "Téléchargements" or a Downloads moved
/// to D: included); Linux names them in ~/.config/user-dirs.dirs
/// (XDG_DOWNLOAD_DIR, XDG_DOCUMENTS_DIR), which is where a French desktop
/// says ~/Téléchargements; macOS keeps ~/Downloads and ~/Documents and only
/// shows them translated.</para>
/// <para>The move: the program (Backspace.exe, Backspace, or Backspace.app
/// on macOS) is copied to the new folder and that copy started with
/// <see cref="Argument"/>; it waits for this window to close, moves
/// Backspace.config over (logs are held open until then), deletes the
/// program that ran from Downloads, and opens. Nothing else in Downloads is
/// touched. On macOS, an app opened straight from a download runs from a
/// read-only copy (App Translocation) where it cannot open at all, so the
/// question comes before Backspace starts (<see cref="OfferFromTranslocation"/>).</para>
/// </summary>
internal static class DownloadsRelocation
{
    internal const string Argument = "--relocate-from";
    /// <summary>Tests only: a folder standing in for the account's profile, its
    /// Downloads and Documents inside. The person's own folders are never used
    /// by a test.</summary>
    internal const string ProfileVariable = "BACKSPACE_TEST_PROFILE";

    private static string Home => Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

    /// <summary>Paths compare as the system does: Linux tells upper and lower
    /// case apart, Windows and macOS (by default) do not.</summary>
    internal static StringComparison PathComparison => OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
    internal static StringComparer PathComparer { get; } = StringComparer.FromComparison(PathComparison);

    /// <summary>The account's Downloads folder, or null when the system names none.</summary>
    internal static string? Downloads()
    {
        if (Environment.GetEnvironmentVariable(ProfileVariable) is { Length: > 0 } stand) return Path.Combine(stand, "Downloads");
        if (OperatingSystem.IsWindows())
        {
            try
            {
                var id = new Guid("374DE290-123F-4565-9164-39C4925E467B"); // FOLDERID_Downloads
                if (SHGetKnownFolderPath(id, 0, IntPtr.Zero, out var path) == 0 && path != IntPtr.Zero)
                {
                    try { return Marshal.PtrToStringUni(path); }
                    finally { Marshal.FreeCoTaskMem(path); }
                }
            }
            catch (Exception) { }
        }
        else if (OperatingSystem.IsLinux()) return UserDir("XDG_DOWNLOAD_DIR", "Downloads");
        return string.IsNullOrEmpty(Home) ? null : Path.Combine(Home, "Downloads");
    }

    /// <summary>The account's Documents folder.</summary>
    internal static string? Documents()
    {
        if (Environment.GetEnvironmentVariable(ProfileVariable) is { Length: > 0 } stand) return Path.Combine(stand, "Documents");
        var documents = OperatingSystem.IsLinux() ? UserDir("XDG_DOCUMENTS_DIR", "Documents")
            : OperatingSystem.IsMacOS() ? Path.Combine(Home, "Documents")
            : Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
        return string.IsNullOrEmpty(documents) ? null : documents;
    }

    /// <summary>Linux: a folder as the desktop names it in user-dirs.dirs,
    /// in the person's language; ~/<paramref name="fallback"/> when the file
    /// does not say; null when the desktop turned that folder off (set to
    /// the home folder).</summary>
    private static string? UserDir(string key, string fallback)
    {
        var home = Home;
        try
        {
            var config = Environment.GetEnvironmentVariable("XDG_CONFIG_HOME") is { Length: > 0 } c && Path.IsPathRooted(c) ? c : Path.Combine(home, ".config");
            var file = Path.Combine(config, "user-dirs.dirs");
            if (File.Exists(file) && ParseUserDirs(File.ReadAllText(file), key, home) is { } named)
                return named.Length == 0 ? null : named;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        return string.IsNullOrEmpty(home) ? null : Path.Combine(home, fallback);
    }

    /// <summary>One entry of user-dirs.dirs (lines such as
    /// XDG_DOWNLOAD_DIR="$HOME/Téléchargements"): its folder, "" when it is
    /// the home folder itself (turned off), null when not listed.</summary>
    internal static string? ParseUserDirs(string content, string key, string home)
    {
        foreach (var raw in content.Split('\n'))
        {
            var line = raw.Trim();
            if (line.StartsWith('#') || !line.StartsWith(key + "=", StringComparison.Ordinal)) continue;
            var value = line[(key.Length + 1)..].Trim();
            if (value.Length >= 2 && value[0] == '"' && value[^1] == '"') value = value[1..^1];
            value = value.Replace("\\\"", "\"");
            if (value == "$HOME" || value.StartsWith("$HOME/", StringComparison.Ordinal)) value = home + value[5..];
            if (!value.StartsWith('/')) return null;
            value = value.TrimEnd('/');
            return value == home.TrimEnd('/') ? "" : value;
        }
        return null;
    }

    private static string Normal(string path) => Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

    /// <summary>Whether <paramref name="folder"/> is the Downloads folder or inside it.</summary>
    internal static bool InDownloads(string folder, string? downloads)
    {
        if (string.IsNullOrEmpty(downloads)) return false;
        var f = Normal(folder);
        var d = Normal(downloads);
        return string.Equals(f, d, PathComparison) || f.StartsWith(d + Path.DirectorySeparatorChar, PathComparison);
    }

    /// <summary>The program that moves: Backspace.exe, the Backspace
    /// program on Linux, or the Backspace.app holding it on macOS.</summary>
    internal static string? ProgramItem(string? processPath = null)
    {
        processPath ??= Environment.ProcessPath;
        if (string.IsNullOrEmpty(processPath)) return null;
        var directory = Path.GetDirectoryName(processPath)!;
        var outside = AppPaths.OutsideAppBundle(directory);
        if (!string.Equals(outside, directory, StringComparison.Ordinal))
            return Path.GetDirectoryName(Path.GetDirectoryName(directory.TrimEnd('/')));
        return processPath;
    }

    /// <summary>Whether <paramref name="item"/> is a Backspace program (not
    /// the .NET host of a development build).</summary>
    internal static bool IsProgram(string item)
    {
        var name = Path.GetFileName(item.TrimEnd('/'));
        if (OperatingSystem.IsWindows()) return string.Equals(name, "Backspace.exe", StringComparison.OrdinalIgnoreCase);
        if (OperatingSystem.IsMacOS() && name.EndsWith(".app", StringComparison.OrdinalIgnoreCase))
            return File.Exists(Path.Combine(item, "Contents", "MacOS", "Backspace"));
        return name == "Backspace";
    }

    /// <summary>Whether to ask (once): this copy runs from Downloads, has no
    /// backups or background service yet, and the question was never
    /// answered.</summary>
    internal static bool ShouldOffer(string installation, bool answered)
        => !answered && InDownloads(installation, Downloads()) && !HasSettings(installation) && !HasService(installation);

    private static bool HasService(string installation)
    {
#if WINDOWS
        return Platform.Windows.SystemService.ForCopy(installation) is not null;
#else
        return false;
#endif
    }

    /// <summary>This folder has backups of its own (not just the files this
    /// window created as it opened). Unreadable settings count as backups.</summary>
    internal static bool HasSettings(string installation)
    {
        var config = Path.Combine(installation, AppPaths.AppFolderName, "config.json");
        if (!File.Exists(config)) return false;
        try
        {
            using var json = JsonDocument.Parse(File.ReadAllText(config).TrimStart('﻿'));
            return json.RootElement.TryGetProperty("backups", out var backups) && backups.ValueKind == JsonValueKind.Array && backups.GetArrayLength() > 0;
        }
        catch (Exception) { return true; }
    }

    /// <summary>The folder Backspace recommends: Documents/Backspace (see
    /// the class remarks), or a Backspace folder in the home folder when
    /// the system names no Documents folder.</summary>
    internal static string Recommended() => Path.Combine(Documents() ?? Home, "Backspace");

    /// <summary>"Documents › Backspace" for a folder in Documents; the
    /// folder's own name otherwise.</summary>
    internal static string Friendly(string folder)
    {
        var full = Normal(folder);
        if (Documents() is { Length: > 0 } documents)
        {
            var d = Normal(documents);
            if (full.StartsWith(d + Path.DirectorySeparatorChar, PathComparison))
                return "Documents › " + full[(d.Length + 1)..].Replace(Path.DirectorySeparatorChar.ToString(), " › ");
        }
        var name = Path.GetFileName(full);
        return string.IsNullOrEmpty(name) ? full : name;
    }

    /// <summary>The folder a person chose, used as it is: no Backspace folder
    /// is made inside it (owner, 8 December 2026, U346: "if user picks folder
    /// we should not create a Backspace subfolder"). Null when it is in
    /// Downloads too.</summary>
    internal static string? TargetFor(string chosen)
    {
        var full = Normal(chosen);
        return InDownloads(full, Downloads()) ? null : full;
    }

    /// <summary>The program's own file or folder: Backspace.exe on Windows,
    /// Backspace.app on a Mac, Backspace on Linux.</summary>
    internal static string ProgramName => OperatingSystem.IsWindows() ? "Backspace.exe" : OperatingSystem.IsMacOS() ? "Backspace.app" : "Backspace";

    /// <summary>Why a folder can't take Backspace (it already has a Backspace
    /// or its settings), or null.</summary>
    internal static string? Taken(string target, string? name = null)
    {
        name ??= ProgramName;
        var copy = Path.Combine(target, name);
        if (File.Exists(copy) || Directory.Exists(copy)) return "That folder already has a " + name + ". Choose another one.";
        if (Directory.Exists(Path.Combine(target, AppPaths.AppFolderName))) return "That folder already has Backspace settings. Choose another one.";
        return null;
    }

    /// <summary>Refuses a folder that already has a Backspace or its settings.</summary>
    private static void CheckTarget(string target, string name)
    {
        if (InDownloads(target, Downloads())) throw new IOException("Choose a folder outside Downloads.");
        if (Taken(target, name) is { } why) throw new IOException(target + ": " + why);
    }

    /// <summary>Copies the program to <paramref name="target"/> and starts
    /// that copy, which finishes the move once this process has exited.</summary>
    internal static void Start(string target)
    {
        var item = ProgramItem() ?? throw new IOException("Backspace could not find its own file.");
        var name = Path.GetFileName(item.TrimEnd('/'));
        CheckTarget(target, name);
        Directory.CreateDirectory(target);
        var copy = Path.Combine(target, name);
        // As Finder does when an app is moved: the copy opens in place on macOS.
        CopyProgram(item, copy, dropQuarantine: OperatingSystem.IsMacOS());
        string[] args = [Argument, item, Environment.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture)];
        if (OperatingSystem.IsMacOS()) { WindowsUpdateRuntime.Launch(copy, args); return; }
        var start = new ProcessStartInfo(copy) { UseShellExecute = false, WorkingDirectory = target };
        foreach (var arg in args) start.ArgumentList.Add(arg);
        using var _ = Process.Start(start) ?? throw new IOException("The system did not start Backspace from " + target + ".");
    }

    /// <summary>A program file, or Backspace.app with ditto (which keeps its
    /// signature and links whole).</summary>
    private static void CopyProgram(string from, string to, bool dropQuarantine)
    {
        if (Directory.Exists(from))
        {
            var ditto = new ProcessStartInfo("ditto") { UseShellExecute = false, RedirectStandardError = true };
            if (dropQuarantine) ditto.ArgumentList.Add("--noqtn");
            ditto.ArgumentList.Add(from); ditto.ArgumentList.Add(to);
            using var p = Process.Start(ditto) ?? throw new IOException("macOS did not copy Backspace.");
            var error = p.StandardError.ReadToEnd();
            p.WaitForExit();
            if (p.ExitCode != 0) throw new IOException("macOS could not copy Backspace: " + error.Trim());
            return;
        }
        // Once: nothing is there yet, so a refusal is the folder's own (Program
        // Files), not another program's. It was waited for without end (U463).
        File.Copy(from, to);
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(to, File.GetUnixFileMode(from) | UnixFileMode.UserExecute | UnixFileMode.UserRead);
    }

    /// <summary>In the new folder, once the copy in Downloads has closed:
    /// brings its Backspace.config over, deletes the old program, then opens
    /// Backspace.</summary>
    internal static int Finish(string oldItem, int parentId)
    {
        try
        {
            try { using var parent = Process.GetProcessById(parentId); parent.WaitForExit(120_000); }
            catch (ArgumentException) { }
            var here = AppPaths.ExeDirectory;
            Complete(oldItem, here);
            // The sign-in entry follows on its own: Backspace rewrites it when
            // the file it named is gone (SignInStart.Apply).
            WindowsUpdateRuntime.Launch(ProgramItem() ?? throw new IOException("Backspace could not find its own file."));
            return 0;
        }
        catch (Exception ex)
        {
            Alert("Backspace could not finish moving out of Downloads", ex.Message);
            return 4;
        }
    }

    /// <summary>The move itself, once the copy in Downloads has closed: its
    /// Backspace.config into <paramref name="here"/>, then the old program
    /// (and its folder, when that is now empty and not Downloads itself).</summary>
    internal static void Complete(string oldItem, string here)
    {
        var from = Path.GetDirectoryName(oldItem.TrimEnd('/'))!;
        if (!IsProgram(oldItem) || !InDownloads(from, Downloads()))
            throw new IOException("Backspace only moves itself out of Downloads.");
        var oldConfig = Path.Combine(from, AppPaths.AppFolderName);
        var newConfig = Path.Combine(here, AppPaths.AppFolderName);
        if (Directory.Exists(oldConfig))
        {
            if (Directory.Exists(newConfig))
            {
                // Only what this helper itself made as it started.
                if (HasSettings(here)) throw new IOException(here + " already has Backspace settings. Nothing was moved.");
                OwnFolder.Delete(newConfig, recursive: true);
            }
            MoveDirectory(oldConfig, newConfig);
        }
        try
        {
            if (Directory.Exists(oldItem)) FileAccessRetry.Run(() => OwnFolder.Delete(oldItem, recursive: true), oldItem, directoryCleanup: true);
            else FileAccessRetry.Run(() => File.Delete(oldItem), oldItem);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        try
        {
            if (!string.Equals(Normal(from), Normal(Downloads() ?? ""), PathComparison) && !Directory.EnumerateFileSystemEntries(from).Any())
                OwnFolder.Delete(from, recursive: false);
        }
        catch (IOException) { }
    }

    /// <summary>Moves a settings folder. A file another program holds
    /// (Dropbox, a virus scanner) is waited out, as long as it takes, and the
    /// original is deleted only after every file was copied whole (U135).</summary>
    internal static void MoveDirectory(string from, string to)
    {
        try { FileAccessRetry.Run(() => Directory.Move(from, to), ""); return; }
        catch (IOException) when (!string.Equals(Path.GetPathRoot(from), Path.GetPathRoot(to), StringComparison.OrdinalIgnoreCase) || !OperatingSystem.IsWindows()) { }
        // Another drive (or, on Linux and macOS, another disk below the same
        // root): copy everything, then delete the original.
        foreach (var directory in Directory.EnumerateDirectories(from, "*", SearchOption.AllDirectories))
            Directory.CreateDirectory(Path.Combine(to, Path.GetRelativePath(from, directory)));
        Directory.CreateDirectory(to);
        foreach (var file in Directory.EnumerateFiles(from, "*", SearchOption.AllDirectories))
        {
            var copy = Path.Combine(to, Path.GetRelativePath(from, file));
            FileAccessRetry.Run(() => File.Copy(file, copy, overwrite: true), file);
            if (new FileInfo(copy).Length != new FileInfo(file).Length)
                throw new IOException("A settings file was not copied whole. The original folder was kept: " + file);
        }
        FileAccessRetry.Run(() => OwnFolder.Delete(from, recursive: true), from, directoryCleanup: true);
    }

    /// <summary>macOS, Backspace.app opened where it was downloaded: macOS
    /// runs it from a hidden read-only copy, so Backspace can't keep its
    /// settings beside it and can't open. Asked before anything starts:
    /// move it (to Documents/Backspace, or a folder chosen in place), or
    /// quit. The copy is made without the download mark, as Finder does when
    /// moving an app, and the original is deleted.</summary>
    internal static int OfferFromTranslocation()
    {
        var running = ProgramItem();
        if (running is null || !Directory.Exists(running)) return 3;
        var original = OriginalOfTranslocated(running);
        var fromDownloads = original is null || InDownloads(Path.GetDirectoryName(original)!, Downloads());
        var target = Recommended();
        while (true)
        {
            var answer = AppleScript(
                "display dialog " + Quote("macOS runs Backspace from a read-only copy until it is moved, so it can't keep its settings beside it.\n\nIt will move to " + Friendly(target) + ".")
                + " with title " + Quote(fromDownloads ? "Move Backspace out of Downloads?" : "Move Backspace to a folder of its own?")
                + " buttons {\"Quit\", \"Choose…\", \"Move Backspace\"} default button \"Move Backspace\" cancel button \"Quit\" with icon note");
            if (answer is null || !answer.Contains("Move Backspace", StringComparison.Ordinal) && !answer.Contains("Choose", StringComparison.Ordinal)) return 3;
            if (answer.Contains("Choose", StringComparison.Ordinal))
            {
                var chosen = AppleScript("POSIX path of (choose folder with prompt " + Quote("Choose where Backspace lives") + ")");
                if (string.IsNullOrWhiteSpace(chosen)) continue;
                if (TargetFor(chosen.Trim()) is not { } picked) Alert("That folder is in Downloads too", "Choose another one.");
                else if (Taken(picked) is { } why) Alert("Backspace can't move there", why);
                else target = picked;
                continue;
            }
            try
            {
                var name = Path.GetFileName((original ?? running).TrimEnd('/'));
                CheckTarget(target, name);
                Directory.CreateDirectory(target);
                var copy = Path.Combine(target, name);
                CopyProgram(running, copy, dropQuarantine: true);
                WindowsUpdateRuntime.Launch(copy);
                if (original is not null && IsProgram(original) && Directory.Exists(original))
                {
                    try { OwnFolder.Delete(original, recursive: true); }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
                }
                return 0;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Alert("Backspace could not move there", ex.Message);
            }
        }
    }

    private static string Quote(string text) => "\"" + text.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"";

    /// <summary>Runs AppleScript; its result, or null when cancelled.</summary>
    private static string? AppleScript(string script)
    {
        try
        {
            var start = new ProcessStartInfo("osascript") { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
            start.ArgumentList.Add("-e"); start.ArgumentList.Add(script);
            using var p = Process.Start(start);
            if (p is null) return null;
            var output = p.StandardOutput.ReadToEnd();
            p.WaitForExit();
            return p.ExitCode == 0 ? output.TrimEnd('\n') : null;
        }
        catch (Exception) { return null; }
    }

    /// <summary>A message before (or without) Backspace's own window.</summary>
    internal static void Alert(string title, string message)
    {
        Console.Error.WriteLine(title + ". " + message);
        try
        {
            if (OperatingSystem.IsWindows()) { _ = MessageBoxW(IntPtr.Zero, title + ". " + message, "Backspace", 0x30); return; }
            if (OperatingSystem.IsMacOS()) { AppleScript("display alert " + Quote(title) + " message " + Quote(message)); return; }
            foreach (var (tool, args) in new[] { ("zenity", new[] { "--error", "--title=Backspace", "--text=" + title + ". " + message }),
                                                 ("kdialog", new[] { "--title", "Backspace", "--error", title + ". " + message }) })
            {
                try
                {
                    var start = new ProcessStartInfo(tool) { UseShellExecute = false };
                    foreach (var a in args) start.ArgumentList.Add(a);
                    using var p = Process.Start(start);
                    if (p is null) continue;
                    p.WaitForExit();
                    return;
                }
                catch (System.ComponentModel.Win32Exception) { }
            }
        }
        catch (Exception) { }
    }

    /// <summary>macOS: where the person actually put a translocated app, from
    /// the system's own record; null when it does not say.</summary>
    private static string? OriginalOfTranslocated(string translocated)
    {
        if (!OperatingSystem.IsMacOS()) return null;
        IntPtr url = IntPtr.Zero, original = IntPtr.Zero;
        try
        {
            var bytes = Encoding.UTF8.GetBytes(translocated);
            url = CFURLCreateFromFileSystemRepresentation(IntPtr.Zero, bytes, bytes.Length, true);
            if (url == IntPtr.Zero) return null;
            original = SecTranslocateCreateOriginalPathForURL(url, IntPtr.Zero);
            if (original == IntPtr.Zero) return null;
            var buffer = new byte[4096];
            if (!CFURLGetFileSystemRepresentation(original, true, buffer, buffer.Length)) return null;
            var path = Encoding.UTF8.GetString(buffer, 0, Array.IndexOf(buffer, (byte)0) is var end and >= 0 ? end : buffer.Length).TrimEnd('/');
            return AppPaths.IsTranslocated(path) ? null : path;
        }
        catch (Exception) { return null; }
        finally
        {
            if (original != IntPtr.Zero) CFRelease(original);
            if (url != IntPtr.Zero) CFRelease(url);
        }
    }

    private const string CoreFoundation = "/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation";
    private const string Security = "/System/Library/Frameworks/Security.framework/Security";

    [DllImport(CoreFoundation)]
    private static extern IntPtr CFURLCreateFromFileSystemRepresentation(IntPtr allocator, byte[] buffer, nint length, [MarshalAs(UnmanagedType.U1)] bool isDirectory);

    [DllImport(CoreFoundation)]
    [return: MarshalAs(UnmanagedType.U1)]
    private static extern bool CFURLGetFileSystemRepresentation(IntPtr url, [MarshalAs(UnmanagedType.U1)] bool resolveAgainstBase, byte[] buffer, nint maxLength);

    [DllImport(CoreFoundation)]
    private static extern void CFRelease(IntPtr cf);

    [DllImport(Security)]
    private static extern IntPtr SecTranslocateCreateOriginalPathForURL(IntPtr translocatedPath, IntPtr error);

    [DllImport("shell32.dll")]
    private static extern int SHGetKnownFolderPath([MarshalAs(UnmanagedType.LPStruct)] Guid rfid, uint dwFlags, IntPtr hToken, out IntPtr ppszPath);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int MessageBoxW(IntPtr owner, string text, string caption, uint type);
}
