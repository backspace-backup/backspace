using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Backspace.Services;

/// <summary>
/// Whether the account Backspace runs as may restore to a place, asked of the
/// system without writing anything (U217). Only what a restore uses is asked
/// for: adding files and folders, and moving away the file it replaces. Asking
/// for the right to delete any file in the folder refused every folder that
/// gives "Modify", as new folders on a second drive or under C:\ do
/// (U442, GitHub issue #2, 24 December 2026).
/// </summary>
internal static class RestoreAccess
{
    /// <summary>Folders looked at before a restore; what is wrong in a later
    /// one the restore itself says.</summary>
    private const int LookedAt = 100;

    /// <summary>The first folder a restore to <paramref name="target"/> can't
    /// write to, or null.</summary>
    /// <param name="items">What is restored, relative to the target; null, or
    /// one that is "", for everything, which lands in the target itself.</param>
    /// <param name="folder">Whether the items are folders, where that is known.</param>
    /// <param name="replaces">Whether files that are there are replaced.</param>
    internal static string? Closed(string target, IReadOnlyCollection<string>? items = null, bool? folder = null, bool replaces = true)
    {
        var top = Path.GetFullPath(target);
        if (Everything(items))
        {
            if (Directory.Exists(top)) return MayAdd(top, files: folder != true) ? null : top;
            return NearestFolder(top) is not { } parent || MayAdd(parent, files: false) ? null : parent;
        }
        var working = NearestFolder(WorkingFolder(top, items));
        if (working is not null && !MayAdd(working, files: false)) return working;
        var seen = new HashSet<string>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        foreach (var item in items!.Take(LookedAt))
        {
            var path = PathOf(top, item);
            // A folder that is there is filled; nothing is added beside it.
            if (Directory.Exists(path))
            {
                if (seen.Add(path) && !MayAdd(path, files: true)) return path;
                continue;
            }
            if (NearestFolder(Path.GetDirectoryName(path)) is not { } parent) continue;
            var there = File.Exists(path);
            if (there && !replaces) continue;
            if (there && !MayMoveAway(path)) return parent;
            var file = there || (folder == false && SamePath(parent, Path.GetDirectoryName(path)!));
            if (seen.Add(parent + (file ? "|file" : "|folder")) && !MayAdd(parent, file)) return parent;
        }
        return null;
    }

    /// <summary>The folder a restore works in, with its temporary copies: the
    /// target; or, where no file may be added to it (C:\ for an ordinary
    /// account), the deepest folder that is there and holds everything restored.
    /// The files then get that folder's permissions, not those of C:\.</summary>
    internal static string WorkingFolder(string target, IReadOnlyCollection<string>? items)
    {
        if (Everything(items) || !Directory.Exists(target) || MayAdd(target, files: true)) return target;
        string[]? shared = null;
        foreach (var item in items!)
        {
            var names = Names(item);
            if (shared is null) { shared = names; continue; }
            var same = 0;
            while (same < shared.Length && same < names.Length && shared[same] == names[same]) same++;
            if (same < shared.Length) shared = shared[..same];
            if (same == 0) return target;
        }
        var folder = target;
        foreach (var name in shared!)
        {
            // A link, or a name Windows writes differently, is left to the
            // restore, which knows how to treat it.
            if (ResticEngine.WindowsRewritesName(name)) break;
            var next = Path.Combine(folder, name);
            if (!Directory.Exists(next) || (new DirectoryInfo(next).Attributes & FileAttributes.ReparsePoint) != 0) break;
            folder = next;
        }
        return folder;
    }

    private static bool Everything(IReadOnlyCollection<string>? items) => items is null || items.Count == 0 || items.Any(i => Names(i).Length == 0);

    private static string[] Names(string item) => item.Split('/', StringSplitOptions.RemoveEmptyEntries);

    private static string PathOf(string top, string item) => ResticEngine.JoinLiteral(top, string.Join('/', Names(item)));

    private static bool SamePath(string a, string b) => string.Equals(Path.TrimEndingDirectorySeparator(a), Path.TrimEndingDirectorySeparator(b),
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    private static string? NearestFolder(string? path)
    {
        for (; !string.IsNullOrEmpty(path); path = Path.GetDirectoryName(path))
            if (Directory.Exists(path)) return path;
        return null;
    }

    /// <summary>Whether folders, and with <paramref name="files"/> files too,
    /// may be added to a folder that is there.</summary>
    internal static bool MayAdd(string folder, bool files)
        => OperatingSystem.IsWindows()
            ? Allows(folder, 0x4 /* FILE_ADD_SUBDIRECTORY */ | (files ? 0x2u /* FILE_ADD_FILE */ : 0))
            : WindowsUpdateRuntime.Writable(folder) != false;

    /// <summary>The rights the restore opens a file with to move it aside. The
    /// right to delete that file is enough, as "Modify" gives it; so is the
    /// folder's right to delete what is in it. Elsewhere than on Windows the
    /// folder alone decides.</summary>
    internal static bool MayMoveAway(string file)
        => !OperatingSystem.IsWindows() || Allows(file, 0x00010000 /* DELETE */ | 0x0080 | 0x0100 /* FILE_READ_ and FILE_WRITE_ATTRIBUTES */, link: true);

    /// <summary>Opening asks Windows; it creates and changes nothing. Only a
    /// refusal counts: a file another program holds is waited for later.</summary>
    internal static bool Allows(string path, uint access, bool link = false)
    {
        using var handle = CreateFileW(ResticEngine.ToLiteral(path), access, 0x7, IntPtr.Zero, 3 /* OPEN_EXISTING */,
            0x02000000 /* FILE_FLAG_BACKUP_SEMANTICS */ | (link ? 0x00200000u /* FILE_FLAG_OPEN_REPARSE_POINT */ : 0), IntPtr.Zero);
        return !handle.IsInvalid || Marshal.GetLastPInvokeError() is not (5 /* ERROR_ACCESS_DENIED */ or 19 /* ERROR_WRITE_PROTECT */);
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string name, uint access, uint share, IntPtr security, uint disposition, uint flags, IntPtr template);
}
