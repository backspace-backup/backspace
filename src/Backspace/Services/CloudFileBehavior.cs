using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.Versioning;

namespace Backspace.Services;

/// <summary>
/// Windows online-only files (U168, 9 November 2026). Detection uses the
/// attributes of a directory listing and never opens a file's data, so it
/// downloads nothing. Backspace's Windows restic (patch 0003 in
/// engine/restic/patches) skips the same files with --exclude-cloud-files,
/// quietly; official restic checked RECALL_ON_DATA_ACCESS only, and reported
/// each Dropbox online-only file (0x1620) as an "irregular" file error.
/// </summary>
public static class CloudFileBehavior
{
    /// <summary>FILE_ATTRIBUTE_RECALL_ON_DATA_ACCESS (winnt.h): the data is
    /// downloaded when read. OneDrive placeholders seen as they are.</summary>
    public const FileAttributes RecallOnDataAccess = (FileAttributes)0x00400000;

    /// <summary>FILE_ATTRIBUTE_RECALL_ON_OPEN (winnt.h).</summary>
    public const FileAttributes RecallOnOpen = (FileAttributes)0x00040000;

    /// <summary>
    /// True for an online-only file: its data is not on this computer. The
    /// same rule as patch 0003's IsCloudPlaceholder: RECALL_ON_DATA_ACCESS
    /// for anything; for a file, not a folder, RECALL_ON_OPEN, or OFFLINE on a
    /// reparse point. Most processes see Cloud Files placeholders disguised: a
    /// Dropbox online-only file reads ARCHIVE | SPARSE_FILE | REPARSE_POINT |
    /// OFFLINE (0x1620). OFFLINE alone does not count (U279, owner 29 November
    /// 2026: "ensure it gets backed up if it is local and not really online
    /// only"): any program can set it on an ordinary file, whose data is here,
    /// and a placeholder is always a reparse point. A reparse tag alone does
    /// not count either: a downloaded placeholder keeps its tag and its data
    /// is local.
    /// </summary>
    public static bool IsCloudOnly(FileAttributes attributes)
    {
        if ((attributes & RecallOnDataAccess) != 0) return true;
        if ((attributes & FileAttributes.Directory) != 0) return false;
        if ((attributes & RecallOnOpen) != 0) return true;
        const FileAttributes offlinePlaceholder = FileAttributes.Offline | FileAttributes.ReparsePoint;
        return (attributes & offlinePlaceholder) == offlinePlaceholder;
    }

    /// <summary>True when the file at <paramref name="path"/> is online-only.
    /// False for ordinary local files, missing paths, and on other systems.</summary>
    public static bool IsCloudOnly(string path)
    {
        if (!OperatingSystem.IsWindows()) return false;
        if (string.IsNullOrEmpty(path)) return false;
        return HasCloudAttributes(path);
    }

    [SupportedOSPlatform("windows")]
    private static bool HasCloudAttributes(string path)
    {
        try
        {
            // GetFileAttributesEx: metadata only, the data is not opened.
            return IsCloudOnly(File.GetAttributes(path));
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            // File missing / access denied: not online-only, so callers
            // don't false-positive on transient I/O errors.
            return false;
        }
    }

    /// <summary>"8,335 online-only files skipped", or null for none.</summary>
    public static string? SkippedPhrase(long count) => count switch
    {
        <= 0 => null,
        1 => "1 online-only file skipped",
        _ => $"{count:N0} online-only files skipped",
    };

    /// <summary>Up to this many are named in the log as it reads normally.</summary>
    internal const int NamedInSummary = 5;

    /// <summary>The run log's lines for the online-only files a backup skipped
    /// (owner, 28 November 2026: "1 online-only file skipped, which one is it?
    /// The logs don't provide this info even in verbose"): the count, with the
    /// files named when there are few, then each one as a [file] line, which
    /// shows with Verbose.</summary>
    /// <summary>Why an online-only file is not in the backup, in an email
    /// with details (U419).</summary>
    internal const string SkippedReason = "online-only: kept only in the cloud, not downloaded and not in this backup";

    internal static IReadOnlyList<string> SkippedLines(long count, IReadOnlyList<string> paths)
    {
        if (SkippedPhrase(count) is not { } phrase) return [];
        const string why = "kept only in the cloud, not downloaded and not in this backup";
        var lines = new List<string>
        {
            count <= NamedInSummary && paths.Count == count
                ? $"[backspace] {phrase}, {why}: {string.Join("; ", paths)}"
                : $"[backspace] {phrase}, {why}. Verbose lists them.",
        };
        lines.AddRange(paths.Select(p => "[file] Online-only, skipped · " + p));
        if (count > paths.Count) lines.Add($"[file] … and {count - paths.Count:N0} more online-only files, not named");
        return lines;
    }

    /// <summary>Human-readable explanation for the GUI's tooltip /
    /// docs. Wraps the answer above in one sentence each side of the
    /// flag so users see what they're signing up for.</summary>
    public static string ExplainBackupBehavior(bool excludeCloudFiles) => excludeCloudFiles
        ? "Online-only files (Dropbox, OneDrive and other cloud folders) are skipped without being downloaded, and cannot be recovered from this backup. The run says how many were skipped."
        : "Online-only files may download during backup and use local disk space afterward. Some placeholders cannot be read and will not be backed up. Check the run for warnings; Backspace does not automatically remove downloaded copies.";
}
