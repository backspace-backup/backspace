using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Backspace.Services.Platform.Unix;

/// <summary>Moves and deletes restored items on macOS and Linux without ever
/// going through a link (U455, GitHub issue #4), as HandleRename and
/// SafeTreeDelete do on Windows. A path was checked for links and then used by
/// name: another account able to change a folder on the way could swap it for a
/// link in between. Here every folder of the path is opened from the one above
/// it, refusing links, and the item is moved or deleted by its name in the open
/// folder: what the path leads to meanwhile no longer matters.</summary>
internal static class UnixLinkSafe
{
    private sealed class Folder : SafeHandleMinusOneIsInvalid
    {
        public Folder() : base(ownsHandle: true) { }
        protected override bool ReleaseHandle() => close(handle.ToInt32()) == 0;
    }

    [DllImport("libc")] private static extern int close(int fd);
    [DllImport("libc", SetLastError = true)] private static extern Folder open([MarshalAs(UnmanagedType.LPUTF8Str)] string path, int flags);
    [DllImport("libc", SetLastError = true)] private static extern Folder openat(Folder folder, [MarshalAs(UnmanagedType.LPUTF8Str)] string name, int flags);
    [DllImport("libc", SetLastError = true)] private static extern int renameat(Folder from, [MarshalAs(UnmanagedType.LPUTF8Str)] string name,
        Folder to, [MarshalAs(UnmanagedType.LPUTF8Str)] string newName);
    /// <summary>Linux: renames unless the new name is taken.</summary>
    [DllImport("libc", SetLastError = true)] private static extern int renameat2(Folder from, [MarshalAs(UnmanagedType.LPUTF8Str)] string name,
        Folder to, [MarshalAs(UnmanagedType.LPUTF8Str)] string newName, uint flags);
    /// <summary>macOS: the same.</summary>
    [DllImport("libc", SetLastError = true)] private static extern int renameatx_np(Folder from, [MarshalAs(UnmanagedType.LPUTF8Str)] string name,
        Folder to, [MarshalAs(UnmanagedType.LPUTF8Str)] string newName, uint flags);
    [DllImport("libc", SetLastError = true)] private static extern int unlinkat(Folder folder, [MarshalAs(UnmanagedType.LPUTF8Str)] string name, int flags);
    [DllImport("libc", SetLastError = true)] private static extern int faccessat(Folder folder, [MarshalAs(UnmanagedType.LPUTF8Str)] string name, int mode, int flags);

    private const int NotPermitted = 1, NotFound = 2, Denied = 13, Exists = 17, OtherDisk = 18, NotAFolder = 20, Invalid = 22;
    private static readonly bool Mac = OperatingSystem.IsMacOS();
    private static int TooManyLinks => Mac ? 62 : 40;

    /// <summary>A folder, never a link, opened only to go through it: that needs
    /// no right to list it. The numbers differ by system, and on Linux by
    /// processor.</summary>
    private static readonly int FolderOnly = Mac
        ? 0x40100000 /* O_SEARCH */ | 0x100 /* O_NOFOLLOW */ | 0x1000000 /* O_CLOEXEC */
        : 0x200000 /* O_PATH */ | 0x80000 /* O_CLOEXEC */ | (RuntimeInformation.ProcessArchitecture is Architecture.Arm64 or Architecture.Arm
            ? 0x4000 | 0x8000 : 0x10000 | 0x20000) /* O_DIRECTORY | O_NOFOLLOW */;

    /// <summary>Moves <paramref name="source"/> to <paramref name="destination"/>,
    /// never over something there. False when they are on different disks:
    /// nothing was moved.</summary>
    internal static bool Move(string source, string destination)
    {
        using var from = Open(Path.GetDirectoryName(source)!);
        using var to = Open(Path.GetDirectoryName(destination)!);
        string name = Path.GetFileName(source), newName = Path.GetFileName(destination);
        if (RenameToFree(from, name, to, newName) == 0) return true;
        var error = Marshal.GetLastPInvokeError();
        // A disk that can't refuse a taken name by itself (exFAT, some network
        // shares): looked at first.
        if (error is Invalid || error == (Mac ? 45 : 38) /* not supported */)
        {
            if (faccessat(to, newName, 0, Mac ? 0x20 : 0x100 /* the link itself */) == 0) error = Exists;
            else if (renameat(from, name, to, newName) == 0) return true;
            else error = Marshal.GetLastPInvokeError();
        }
        if (error == OtherDisk) return false;
        throw error switch
        {
            Exists => new IOException("An item appeared in the restore destination: " + destination),
            NotFound => new FileNotFoundException("The restored item is missing.", source),
            _ => Failure(error, "Could not move the restored item to " + destination),
        };
    }

    private static int RenameToFree(Folder from, string name, Folder to, string newName)
    {
        try { return Mac ? renameatx_np(from, name, to, newName, 4 /* RENAME_EXCL */) : renameat2(from, name, to, newName, 1 /* RENAME_NOREPLACE */); }
        // An older system library: renamed the ordinary way.
        catch (EntryPointNotFoundException) { Marshal.SetLastPInvokeError(Mac ? 45 : 38); return -1; }
    }

    /// <summary>Deletes a folder Backspace made, and all in it. A link inside is
    /// removed itself, never what it leads to.</summary>
    internal static void DeleteTree(string root)
    {
        root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        if (!Directory.Exists(root)) return;
        using var parent = Open(Path.GetDirectoryName(root)!);
        DeleteFolder(parent, Path.GetFileName(root), root);
    }

    private static void DeleteFolder(Folder parent, string name, string path)
    {
        using (var folder = openat(parent, name, FolderOnly))
        {
            if (folder.IsInvalid)
            {
                var error = Marshal.GetLastPInvokeError();
                if (error == NotFound) return;
                if (error != NotAFolder && error != TooManyLinks) throw Failure(error, "Could not open " + path);
                Remove(parent, name, path, folder: false); // a link, or a file by now
                return;
            }
            // Only the names come from the path. Were it to lead elsewhere by
            // now, they are looked for in the open folder and not found there.
            foreach (var entry in Entries(path))
                if ((entry.Attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) == FileAttributes.Directory)
                    DeleteFolder(folder, entry.Name, Path.Join(path, entry.Name));
                else Remove(folder, entry.Name, Path.Join(path, entry.Name), folder: false);
        }
        Remove(parent, name, path, folder: true);
    }

    /// <summary>None when another Backspace, starting now, has just removed
    /// the folder too (a finished restore check's, U463).</summary>
    private static List<FileSystemInfo> Entries(string path)
    {
        try
        {
            return new DirectoryInfo(path).EnumerateFileSystemInfos("*",
                new EnumerationOptions { AttributesToSkip = 0, IgnoreInaccessible = false }).ToList();
        }
        catch (DirectoryNotFoundException) { return []; }
    }

    private static void Remove(Folder parent, string name, string path, bool folder)
    {
        if (unlinkat(parent, name, folder ? Mac ? 0x80 : 0x200 /* AT_REMOVEDIR */ : 0) == 0) return;
        var error = Marshal.GetLastPInvokeError();
        if (error != NotFound) throw Failure(error, "Could not delete " + path);
    }

    /// <summary>The folder at <paramref name="path"/>, each part opened from the
    /// one above it; a link anywhere on the way is refused.</summary>
    private static Folder Open(string path)
    {
        path = Path.GetFullPath(path);
        // macOS's own links at the top of the disk are where they say (U235).
        if (Mac && path.Split('/', 3) is ["", var top, ..] && ResticEngine.IsSystemLink("/" + top)) path = "/private" + path;
        var folder = open("/", FolderOnly);
        if (folder.IsInvalid) throw Failure(Marshal.GetLastPInvokeError(), "Could not open /");
        foreach (var name in path.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            var next = openat(folder, name, FolderOnly);
            var error = next.IsInvalid ? Marshal.GetLastPInvokeError() : 0;
            folder.Dispose();
            folder = next;
            if (error == 0) continue;
            next.Dispose();
            throw error == NotFound ? new DirectoryNotFoundException("The folder is no longer there: " + path)
                : error == NotAFolder || error == TooManyLinks
                    ? new IOException($"Cannot restore through the linked folder {name} in {path}. Choose an ordinary folder as the destination.")
                    : Failure(error, "Could not open " + path);
        }
        return folder;
    }

    private static Exception Failure(int error, string what)
    {
        var message = $"{what}: {Marshal.GetPInvokeErrorMessage(error)}";
        return error is Denied or NotPermitted ? new UnauthorizedAccessException(message) : new IOException(message, error);
    }
}
