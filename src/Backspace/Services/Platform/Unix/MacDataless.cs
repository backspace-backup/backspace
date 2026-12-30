using System;
using System.IO;
using System.Runtime.InteropServices;

namespace Backspace.Services.Platform.Unix;

/// <summary>
/// macOS online-only files (U334; owner, 7 December 2026: "Address ALL the
/// gaps"). iCloud Drive, Dropbox, OneDrive and Google Drive keep files only in
/// the cloud through Apple's File Provider: such a file is "dataless"
/// (SF_DATALESS in its stat flags) and reading it downloads it. Official
/// restic skips these with --exclude-cloud-files on macOS (since 0.18), as
/// Backspace's restic does Windows placeholders; this reads the same flag so
/// Backspace's own listing counts them, names them in the run log and leaves
/// them out of the size estimate, as on Windows. Only the flags are read
/// (lstat), never the data.
/// </summary>
internal static class MacDataless
{
    /// <summary>SF_DATALESS (sys/stat.h).</summary>
    internal const uint DatalessFlag = 0x40000000;

    // struct stat (64-bit inodes) is 144 bytes; st_flags is at offset 116 on
    // both arm64 and x86_64.
    private const int StatSize = 144;
    private const int FlagsOffset = 116;

    [DllImport("libc", EntryPoint = "lstat", SetLastError = true)]
    private static extern int lstat_arm64(string path, byte[] buffer);

    [DllImport("libc", EntryPoint = "lstat$INODE64", SetLastError = true)]
    private static extern int lstat_x64(string path, byte[] buffer);

    /// <summary>Tests: only Apple's own cloud programs can make such a file.</summary>
    internal static Func<string, uint?>? FlagsForTests;

    /// <summary>The file's stat flags, or null when it can't be read.</summary>
    internal static uint? Flags(string path)
    {
        if (FlagsForTests is { } pretend) return pretend(path);
        if (!OperatingSystem.IsMacOS()) return null;
        var buffer = new byte[StatSize];
        int result;
        try
        {
            result = RuntimeInformation.ProcessArchitecture == Architecture.X64 ? lstat_x64(path, buffer) : lstat_arm64(path, buffer);
        }
        catch (Exception ex) when (ex is EntryPointNotFoundException or DllNotFoundException) { return null; }
        return result == 0 ? BitConverter.ToUInt32(buffer, FlagsOffset) : null;
    }

    /// <summary>True for a file whose data is only in the cloud.</summary>
    internal static bool IsDataless(string path) => Flags(path) is { } flags && (flags & DatalessFlag) != 0;

    /// <summary>A listed file's attributes, marked as online-only the way
    /// Windows marks them (RECALL_ON_DATA_ACCESS) when it is dataless, so the
    /// listing's one rule (<see cref="CloudFileBehavior.IsCloudOnly(FileAttributes)"/>)
    /// applies on both.</summary>
    internal static FileAttributes Mark(string path, FileAttributes attributes)
        => IsDataless(path) ? attributes | CloudFileBehavior.RecallOnDataAccess : attributes;
}
