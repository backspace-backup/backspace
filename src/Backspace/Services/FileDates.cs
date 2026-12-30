using System;
using System.IO;
using Microsoft.Win32.SafeHandles;

namespace Backspace.Services;

/// <summary>The dates of the person's own files. Some have one .NET can't
/// hold (a nonsense date an old archiver or NAS left, in the year 30000), and
/// reading it throws <see cref="ArgumentOutOfRangeException"/>, no file error:
/// one such file made every backup of its folder fail after restic had saved
/// it (review, 30 December 2026, U463). Such a date is
/// <see cref="DateTime.MinValue"/> here.</summary>
internal static class FileDates
{
    internal static DateTime ModifiedUtc(this FileSystemInfo item) => Read(() => item.LastWriteTimeUtc);
    internal static DateTime CreatedUtc(this FileSystemInfo item) => Read(() => item.CreationTimeUtc);
    internal static DateTime CreatedUtc(SafeFileHandle item) => Read(() => File.GetCreationTimeUtc(item));

    private static DateTime Read(Func<DateTime> date)
    {
        try { return date(); }
        catch (ArgumentOutOfRangeException) { return DateTime.MinValue; }
    }
}
