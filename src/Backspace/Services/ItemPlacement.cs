using System;
using System.IO;

namespace Backspace.Services;

/// <summary>
/// Puts a version restored from the right-click entry where it belongs, under
/// its own name (U351): the restore comes out in a folder of its own next to
/// that place, then the item moves out of it, a rename on the same disk. A
/// file or folder already there is never replaced.
/// </summary>
internal static class ItemPlacement
{
    internal const string Prefix = ".backspace-version-";

    /// <summary>The folder the restore comes out in, beside <paramref name="finalPath"/>.</summary>
    internal static string StagingFor(string finalPath)
    {
        var parent = Path.GetDirectoryName(Path.GetFullPath(finalPath))
            ?? throw new IOException("Backspace can't restore to " + finalPath + ".");
        return Path.Combine(parent, Prefix + Guid.NewGuid().ToString("N"));
    }

    /// <summary>Moves the restored item (<paramref name="relative"/>,
    /// source-relative with forward slashes, "" for the whole source) from
    /// <paramref name="staging"/> to <paramref name="finalPath"/>. Returns
    /// <paramref name="finalPath"/>.</summary>
    internal static string Place(string staging, string relative, string finalPath)
    {
        if (File.Exists(finalPath) || Directory.Exists(finalPath))
            throw new IOException($"“{Path.GetFileName(finalPath)}” appeared in {Path.GetDirectoryName(finalPath)} during the restore. Nothing was replaced; restore again.");
        if (relative.Length == 0)
        {
            Directory.Move(staging, finalPath);
            return finalPath;
        }
        var restored = Path.Combine(staging, relative.Replace('/', Path.DirectorySeparatorChar));
        if (File.Exists(restored)) File.Move(restored, finalPath, overwrite: false);
        else if (Directory.Exists(restored)) Directory.Move(restored, finalPath);
        else throw new IOException("The restore finished without bringing back " + Path.GetFileName(restored) + ". Nothing was changed.");
        return finalPath;
    }

    /// <summary>Removes what is left of the restore's own folder.</summary>
    internal static void Remove(string staging)
    {
        if (!Path.GetFileName(staging).StartsWith(Prefix, StringComparison.Ordinal) || !Directory.Exists(staging)) return;
        try { Directory.Delete(staging, recursive: true); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            AppLogger.For(nameof(ItemPlacement)).Warning(ex, "Could not remove the restore folder {Staging}", staging);
        }
    }
}
