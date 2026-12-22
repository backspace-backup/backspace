using System;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;

namespace Backspace.Services;

/// <summary>
/// .NET unpacks the libraries inside a release's one file (Skia, HarfBuzz…)
/// into a folder per build, <c>…/.net/Backspace/&lt;id&gt;</c>, and never removes
/// one: every update left 18 MB behind (U438). A start marks its own as used
/// and removes those nothing has used for a month.
/// </summary>
internal static partial class NativeLibraryCopies
{
    internal static readonly TimeSpan Kept = TimeSpan.FromDays(30);

    [GeneratedRegex("^[A-Za-z0-9_-]{12}$")]
    private static partial Regex BuildId();

    /// <summary>Never throws: what can't be removed goes at a later start.</summary>
    public static void RemoveUnused()
    {
        try { if (Own(AppContext.GetData("NATIVE_DLL_SEARCH_DIRECTORIES") as string) is { } own) RemoveUnused(own, DateTime.UtcNow); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            AppLogger.For("NativeLibraryCopies").Debug(ex, "Left the earlier versions' unpacked libraries in place");
        }
    }

    /// <summary>This build's own folder among those .NET searches; null when
    /// nothing was unpacked (a development build, the Store's package).</summary>
    internal static string? Own(string? searched) => searched?
        .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
        .Select(Path.TrimEndingDirectorySeparator)
        .FirstOrDefault(d => BuildId().IsMatch(Path.GetFileName(d)) && Path.GetFileName(Path.GetDirectoryName(Path.GetDirectoryName(d))) == ".net");

    internal static void RemoveUnused(string own, DateTime now)
    {
        Directory.SetLastWriteTimeUtc(own, now);
        foreach (var folder in new DirectoryInfo(Path.GetDirectoryName(own)!).EnumerateDirectories())
        {
            if (folder.Name == Path.GetFileName(own) || !BuildId().IsMatch(folder.Name)
                || (folder.Attributes & FileAttributes.ReparsePoint) != 0 || now - folder.LastWriteTimeUtc < Kept) continue;
            try
            {
                // Only what .NET put there: libraries, and nothing else.
                var items = folder.GetFileSystemInfos();
                if (items.Any(i => i is not FileInfo || i.Extension is not (".dll" or ".so" or ".dylib"))) continue;
                foreach (var item in items) item.Delete();
                folder.Delete();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }
}
