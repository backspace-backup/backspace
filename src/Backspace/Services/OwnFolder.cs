using System;
using System.IO;

namespace Backspace.Services;

/// <summary>Deletes folders Backspace made for itself. Sync programs mark every
/// folder they look after "read-only", which for a folder means nothing except
/// that Windows refuses to delete it: on such a computer each update left its
/// emptied folders behind, and a sorted history folder stayed (U434, the log of
/// 23 December 2026: "Access to the path ... is denied" at every start). The
/// mark is cleared on what is about to be deleted; no permission is changed.
/// macOS and Linux have no such mark: there .NET shows the owner's permission to
/// write as "read-only", which stays as it is.</summary>
internal static class OwnFolder
{
    /// <summary>As Directory.Delete, and also when Windows refuses because of
    /// the read-only mark, or .NET because of a junction inside. Links inside
    /// are removed, never followed.</summary>
    internal static void Delete(string folder, bool recursive = true)
    {
        try { Directory.Delete(folder, recursive); }
        catch (Exception ex) when (OperatingSystem.IsWindows() && (IsDenied(ex) || IsAboutALink(ex)) && MakeDeletable(folder, recursive))
        { Directory.Delete(folder, recursive); }
    }

    /// <summary>.NET takes a junction for a drive mounted in a folder and asks
    /// Windows to unmount it: some Windows versions answer "the parameter is
    /// incorrect" and .NET gives up on the whole folder (GitHub's Windows
    /// machine, 23 December 2026; a restored user folder holds My Music, a
    /// junction). Others answer that there is no reparse point there.</summary>
    private static bool IsAboutALink(Exception ex) => ex is IOException && (ex.HResult & 0xffff) is 87 or 4390;

    /// <summary>For a file .NET says "unauthorized"; for a folder it is an
    /// IOException that says "denied" and carries no Windows error at all, only
    /// .NET's own code for any IOException. One that is open, or not empty,
    /// carries its Windows error and isn't this.</summary>
    private static bool IsDenied(Exception ex) => ex is UnauthorizedAccessException
        || ex is IOException && (ex.HResult == unchecked((int)0x80131620) || (ex.HResult & 0xffff) == 5);

    /// <summary>Clears the marks and removes the links inside. True when there
    /// was one or the other: only then is another try any use.</summary>
    private static bool MakeDeletable(string folder, bool recursive)
    {
        var found = false;
        void Clear(FileSystemInfo item)
        {
            // Setting attributes by name acts on a link itself, but nothing below it is Backspace's.
            if (!item.Attributes.HasFlag(FileAttributes.ReadOnly)) return;
            item.Attributes &= ~FileAttributes.ReadOnly;
            found = true;
        }
        void Walk(DirectoryInfo directory)
        {
            Clear(directory);
            // A folder kept by a cloud program is marked as a reparse point too, and is an
            // ordinary folder: only a link or a junction names something outside.
            if (!recursive || directory.LinkTarget is not null) return;
            foreach (var item in directory.EnumerateFileSystemInfos("*", new EnumerationOptions { AttributesToSkip = 0, IgnoreInaccessible = false }))
            {
                if (item is not DirectoryInfo inner) { Clear(item); continue; }
                Walk(inner);
                if (inner.LinkTarget is null) continue;
                inner.Delete(); // the link alone, not as a mounted drive
                found = true;
            }
        }
        var root = new DirectoryInfo(folder);
        if (!root.Exists) return false;
        try { Walk(root); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return found; }
        return found;
    }
}
