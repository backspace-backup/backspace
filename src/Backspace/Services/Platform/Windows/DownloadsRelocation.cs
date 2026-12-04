using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;

namespace Backspace.Services.Platform.Windows;

/// <summary>
/// Backspace opened from the Downloads folder (U301, 4 December 2026, owner:
/// "common if people download it and run it right away"). Backspace keeps
/// its settings, history and saved sign-ins beside Backspace.exe, and the
/// Downloads folder is the one people empty, and Windows' Storage Sense can
/// be set to empty by itself. On a first run from there, Backspace offers to
/// move itself to a folder of its own, or to a folder the person chooses, or
/// to stay; the answer is asked once.
/// <para>The recommended folder is Documents\Backspace, unless Documents is
/// kept in OneDrive, Dropbox or another synced folder: a synced folder can
/// hold Backspace.exe only in the cloud ("free up space") and locks files
/// while it uploads them, so the recommendation is then
/// %LOCALAPPDATA%\Programs\Backspace, where Windows keeps per-account apps.</para>
/// <para>The move: Backspace.exe is copied to the new folder and that copy
/// started with <see cref="Argument"/>; it waits for this window to close,
/// moves Backspace.config over (logs are held open until then), deletes the
/// Backspace.exe that ran from Downloads, and opens. Nothing else in
/// Downloads is touched.</para>
/// </summary>
internal static class DownloadsRelocation
{
    internal const string Argument = "--relocate-from";
    /// <summary>Tests only: a folder standing in for the account's profile, its
    /// Downloads and Documents inside. The person's own folders are never used
    /// by a test.</summary>
    internal const string ProfileVariable = "BACKSPACE_TEST_PROFILE";

    /// <summary>The account's Downloads folder, or null when Windows does not say.</summary>
    internal static string? Downloads()
    {
        if (Environment.GetEnvironmentVariable(ProfileVariable) is { Length: > 0 } stand) return Path.Combine(stand, "Downloads");
        try
        {
            var id = new Guid("374DE290-123F-4565-9164-39C4925E467B");
            if (SHGetKnownFolderPath(id, 0, IntPtr.Zero, out var path) == 0 && path != IntPtr.Zero)
            {
                try { return Marshal.PtrToStringUni(path); }
                finally { Marshal.FreeCoTaskMem(path); }
            }
        }
        catch (Exception) { }
        var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return string.IsNullOrEmpty(profile) ? null : Path.Combine(profile, "Downloads");
    }

    /// <summary>Whether <paramref name="folder"/> is the Downloads folder or inside it.</summary>
    internal static bool InDownloads(string folder, string? downloads)
    {
        if (string.IsNullOrEmpty(downloads)) return false;
        var f = Path.GetFullPath(folder).TrimEnd('\\');
        var d = Path.GetFullPath(downloads).TrimEnd('\\');
        return string.Equals(f, d, StringComparison.OrdinalIgnoreCase)
            || f.StartsWith(d + "\\", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Whether to ask (once): this copy runs from Downloads, has no
    /// backups or background service yet, and the question was never
    /// answered.</summary>
    internal static bool ShouldOffer(string installation, bool answered)
        => !answered && InDownloads(installation, Downloads())
           && !InstallationHandover.HasSettings(installation)
           && SystemService.ForCopy(installation) is null;

    /// <summary>The folder Backspace recommends (see the class remarks), and
    /// why, when it is not Documents.</summary>
    internal static (string Folder, string? Reason) Recommended(Func<string, bool>? synced = null)
    {
        var stand = Environment.GetEnvironmentVariable(ProfileVariable);
        var documents = stand is { Length: > 0 } ? Path.Combine(stand, "Documents") : Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
        synced ??= IsSynced;
        if (!string.IsNullOrEmpty(documents) && !synced(documents)) return (Path.Combine(documents, "Backspace"), null);
        var local = stand is { Length: > 0 } ? Path.Combine(stand, "AppData", "Local") : Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var programs = Path.Combine(local, "Programs", "Backspace");
        return (programs, "Your Documents folder is synced to the cloud, which can keep Backspace.exe online only and lock its files.");
    }

    private static bool IsSynced(string folder)
        => RecommendedFilters.DetectCloudSyncFolders().Any(c => InDownloads(folder, c.Path));

    /// <summary>The folder a person chose: used as it is when empty, otherwise a
    /// Backspace folder inside it. Null when it is in Downloads too.</summary>
    internal static string? TargetFor(string chosen)
    {
        var full = Path.GetFullPath(chosen).TrimEnd('\\');
        var target = Directory.Exists(full) && Directory.EnumerateFileSystemEntries(full).Any()
            && !string.Equals(Path.GetFileName(full), "Backspace", StringComparison.OrdinalIgnoreCase)
            ? Path.Combine(full, "Backspace") : full;
        return InDownloads(target, Downloads()) ? null : target;
    }

    /// <summary>Copies Backspace.exe to <paramref name="target"/> and starts
    /// that copy, which finishes the move once this process has exited.</summary>
    internal static void Start(string target)
    {
        var exe = Environment.ProcessPath ?? throw new IOException("Backspace could not find its own file.");
        if (InDownloads(target, Downloads())) throw new IOException("Choose a folder outside Downloads.");
        var copy = Path.Combine(target, "Backspace.exe");
        if (File.Exists(copy)) throw new IOException(target + " already has a Backspace.exe. Choose another folder.");
        if (Directory.Exists(ServicePortableLayout.Config(target))) throw new IOException(target + " already has Backspace settings. Choose another folder.");
        Directory.CreateDirectory(target);
        FileAccessRetry.Run(() => File.Copy(exe, copy), copy);
        var start = new ProcessStartInfo(copy) { UseShellExecute = false, WorkingDirectory = target };
        foreach (var arg in new[] { Argument, exe, Environment.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture) })
            start.ArgumentList.Add(arg);
        using var _ = Process.Start(start) ?? throw new IOException("Windows did not start Backspace from " + target + ".");
    }

    /// <summary>In the new folder, once the copy in Downloads has closed:
    /// brings its Backspace.config over, deletes the old Backspace.exe (and
    /// its folder, when that is now empty and not Downloads itself), then
    /// opens Backspace.</summary>
    internal static int Finish(string oldExe, int parentId)
    {
        var here = AppContext.BaseDirectory.TrimEnd('\\');
        try
        {
            try { using var parent = Process.GetProcessById(parentId); parent.WaitForExit(120_000); }
            catch (ArgumentException) { }
            var from = Path.GetDirectoryName(oldExe)!;
            if (!string.Equals(Path.GetFileName(oldExe), "Backspace.exe", StringComparison.OrdinalIgnoreCase) || !InDownloads(from, Downloads()))
                throw new IOException("Backspace only moves itself out of Downloads.");
            var oldConfig = ServicePortableLayout.Config(from);
            var newConfig = ServicePortableLayout.Config(here);
            if (Directory.Exists(oldConfig))
            {
                if (Directory.Exists(newConfig))
                {
                    // Only what this helper itself made as it started.
                    if (InstallationHandover.HasSettings(here)) throw new IOException(here + " already has Backspace settings. Nothing was moved.");
                    Directory.Delete(newConfig, recursive: true);
                }
                InstallationHandover.MoveDirectory(oldConfig, newConfig);
            }
            try { FileAccessRetry.Run(() => File.Delete(oldExe), oldExe); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            try
            {
                if (!string.Equals(Path.GetFullPath(from).TrimEnd('\\'), Path.GetFullPath(Downloads() ?? "").TrimEnd('\\'), StringComparison.OrdinalIgnoreCase)
                    && !Directory.EnumerateFileSystemEntries(from).Any())
                    Directory.Delete(from);
            }
            catch (IOException) { }
            // The sign-in entry follows on its own: Backspace rewrites it when
            // the file it named is gone (SignInStart.Apply).
            WindowsUpdateRuntime.Launch(Path.Combine(here, "Backspace.exe"));
            return 0;
        }
        catch (Exception ex)
        {
            _ = MessageBoxW(IntPtr.Zero, "Backspace could not finish moving out of Downloads. " + ex.Message, "Backspace", 0x30);
            return 4;
        }
    }

    [DllImport("shell32.dll")]
    private static extern int SHGetKnownFolderPath([MarshalAs(UnmanagedType.LPStruct)] Guid rfid, uint dwFlags, IntPtr hToken, out IntPtr ppszPath);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int MessageBoxW(IntPtr owner, string text, string caption, uint type);
}
