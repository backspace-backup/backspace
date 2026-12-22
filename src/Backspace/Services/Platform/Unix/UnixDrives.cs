using System;
using System.IO;
using System.Linq;

namespace Backspace.Services.Platform.Unix;

/// <summary>
/// External drives on macOS and Linux (U341): there are no drive letters.
/// A drive appears as a folder named after it, where the system mounts it:
/// /Volumes on a Mac; /media/&lt;user&gt;, /run/media/&lt;user&gt;, /media or
/// /mnt on Linux. Backspace knows a drive by that name, and finds it
/// wherever it is mounted this time.
/// </summary>
internal static class UnixDrives
{
    /// <summary>Test-only: which folders count as mounted drives.</summary>
    internal static Func<string, bool> IsMounted = UnixSnapshotMountRegistry.IsMountPoint;
    internal static string User = Environment.UserName;
    /// <summary>Test-only: the folders drives are mounted in.</summary>
    internal static string[]? ParentsForTests;
    /// <summary>The file system holding a path: where it is mounted and its
    /// type. Replaced in tests.</summary>
    internal static Func<string, (string Folder, string Type)> MountOf = ReadMountOf;

    /// <summary>The folders a drive of that name can be mounted at, most
    /// usual first.</summary>
    internal static string[] Parents(bool mac) => ParentsForTests ?? (mac
        ? ["/Volumes/"]
        : [$"/media/{User}/", $"/run/media/{User}/", "/media/", "/mnt/"]);

    /// <summary>From the system's own list of mounts, never asking a mount
    /// itself; the links in the path are followed.</summary>
    private static (string Folder, string Type) ReadMountOf(string path)
    {
        var real = UnixFileSnapshots.RealPath(path);
        if (OperatingSystem.IsMacOS())
            return UnixSnapshotMountRegistry.MacMounts().Where(m => UnixFileSnapshots.Under(real, m.Folder))
                .OrderByDescending(m => m.Folder.Length).Append(("/", "")).First();
        return UnixFileSnapshots.LinuxMount.Containing(UnixFileSnapshots.LinuxMount.Read(), real) is { } mount
            ? (mount.MountPoint, mount.Type) : ("/", "");
    }

    /// <summary>True when no share is mounted where <paramref name="path"/>
    /// is: the folder is on this computer's own disk, or only the automatic
    /// mount's empty stand-in is there. A share that isn't mounted looks like
    /// an ordinary, empty folder on macOS and Linux: a backup would start
    /// afresh on the computer's own disk (U438).</summary>
    internal static bool ShareNotMounted(string path)
    {
        try
        {
            var (folder, type) = MountOf(path);
            if (folder == "/" || type == "autofs") return true;
            // A home folder on a disk of its own; one on a server may hold backups.
            return type is "ext2" or "ext3" or "ext4" or "btrfs" or "xfs" or "zfs" or "f2fs" or "apfs" or "hfs"
                && folder == MountOf(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)).Folder;
        }
        // The mounts can't be read: as before, the engine finds out.
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    /// <summary>Where the drive named <paramref name="name"/> is mounted now
    /// ("/Volumes/My Passport/"), or null when it isn't.</summary>
    internal static string? Root(string? name, bool? mac = null)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Contains('/')) return null;
        foreach (var parent in Parents(mac ?? OperatingSystem.IsMacOS()))
        {
            var root = parent + name.Trim();
            if (IsMounted(root)) return root + "/";
        }
        return null;
    }

    /// <summary>Where it would usually be, to show before it is plugged in.</summary>
    internal static string DefaultRoot(string? name, bool? mac = null)
        => string.IsNullOrWhiteSpace(name) ? "/" : Parents(mac ?? OperatingSystem.IsMacOS())[0] + name.Trim() + "/";

    /// <summary>A path on a drive: its root ("/media/bob/My Passport/"),
    /// the drive's name and the folder on it. Null root when the path isn't
    /// under any of the drive folders.</summary>
    internal static (string? Root, string? Name, string Folder) Split(string? path, bool? mac = null)
    {
        var p = (path ?? "").Trim();
        foreach (var parent in Parents(mac ?? OperatingSystem.IsMacOS()).OrderByDescending(x => x.Length))
        {
            if (!p.StartsWith(parent, StringComparison.Ordinal)) continue;
            var rest = p[parent.Length..];
            var slash = rest.IndexOf('/');
            var name = slash < 0 ? rest : rest[..slash];
            // /media/bob is the user's folder of drives, not a drive.
            if (name.Length == 0 || (parent == "/media/" && name == User)) continue;
            return (parent + name + "/", name, slash < 0 ? "" : rest[(slash + 1)..].Trim('/'));
        }
        return (null, null, p.Trim('/'));
    }
}
