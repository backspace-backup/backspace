using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.IO.Enumeration;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Backspace.Services;

/// <summary>
/// Directory listing shared by the size probe, the savings estimate and
/// the filter preview. Sizes and attributes come from the directory
/// listing itself, so a file costs no extra call to the file system:
/// stat-ing each file separately made a whole-drive estimate stall
/// long before the end of the drive.
/// </summary>
internal static class TreeWalk
{
    public readonly record struct Entry(string FullPath, bool IsDirectory, long Length, bool IsLink, FileAttributes Attributes = 0, DateTime LastWriteUtc = default);

    /// <summary>True for a file kept only in the cloud (Dropbox, OneDrive,
    /// Google Drive placeholders): its size is not on this computer, and a
    /// backup that skips such files never reads it (U123). The same rule as
    /// Backspace's restic (<see cref="CloudFileBehavior.IsCloudOnly(FileAttributes)"/>, U168).</summary>
    public static bool IsCloudOnly(FileAttributes attributes) => CloudFileBehavior.IsCloudOnly(attributes);

    /// <summary>On macOS each listed file's flags are read for SF_DATALESS (U334).</summary>
    private static readonly bool MarkDataless = OperatingSystem.IsMacOS();

    // Hidden and system files are part of a backup, so nothing is
    // skipped by attribute (the default would skip both).
    private static readonly EnumerationOptions Options = new()
    {
        AttributesToSkip = 0,
        // A folder that can't be opened is an error, which ListOrNull answers
        // with null. Ignored, it was an empty folder: neither the size nor
        // Left out said that it isn't backed up (review, 29 December 2026, U463).
        IgnoreInaccessible = false,
        RecurseSubdirectories = false,
        ReturnSpecialDirectories = false,
    };

    /// <summary>The folder's full path without a trailing separator,
    /// except on a drive root: <c>C:\</c> must stay <c>C:\</c>, because
    /// <c>C:</c> means the current folder on drive C.</summary>
    public static string Root(string path) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));

    /// <summary>True when <paramref name="path"/> is a whole drive or share root.</summary>
    public static bool IsDriveRoot(string path)
    {
        var full = Root(path);
        return string.Equals(full, Path.GetPathRoot(full), StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>The entries directly inside <paramref name="dir"/>, or
    /// an empty list when the folder can't be read.</summary>
    public static IReadOnlyList<Entry> List(string dir) => ListOrNull(dir) ?? Array.Empty<Entry>();

    /// <summary>Like <see cref="List"/>, but null when the folder can't be read.</summary>
    public static IReadOnlyList<Entry>? ListOrNull(string dir)
    {
        try
        {
            // Listed in the \\?\ form on Windows, and each entry named as
            // listed: Windows' ordinary path handling reads a folder named
            // "..." as the one holding it (a walk then never ends) and drops a
            // final dot or space (U369). FullPath keeps the names as written,
            // without the prefix, so filters see the ordinary path.
            var bare = Path.TrimEndingDirectorySeparator(ResticEngine.WithoutLiteralPrefix(dir));
            var separator = bare.EndsWith(Path.DirectorySeparatorChar) ? "" : Path.DirectorySeparatorChar.ToString();
            return new FileSystemEnumerable<Entry>(ResticEngine.ToLiteral(dir),
                (ref FileSystemEntry e) =>
                {
                    var full = bare + separator + e.FileName.ToString();
                    // macOS: a File Provider file kept only in the cloud (U334).
                    var attributes = MarkDataless && !e.IsDirectory ? Platform.Unix.MacDataless.Mark(full, e.Attributes) : e.Attributes;
                    return new Entry(full, e.IsDirectory, e.IsDirectory ? 0 : e.Length,
                        (e.Attributes & FileAttributes.ReparsePoint) != 0, attributes, Modified(ref e));
                },
                Options).ToList();
        }
        catch (UnauthorizedAccessException) { return null; }
        catch (IOException) { return null; }
    }

    /// <summary>As <see cref="FileDates"/>.</summary>
    private static DateTime Modified(ref FileSystemEntry entry)
    {
        try { return entry.LastWriteTimeUtc.UtcDateTime; }
        catch (ArgumentOutOfRangeException) { return DateTime.MinValue; }
    }

    /// <summary>
    /// Visits every entry below <paramref name="root"/>, reading several
    /// folders at once: on a whole drive this is about four times faster
    /// than one folder at a time. Links are never followed or visited.
    /// </summary>
    /// <param name="visit">Called on several threads at once, with each
    /// entry and the mark of the folder holding it (the root's is false).
    /// For a folder it returns the mark its own entries get, or null to
    /// leave the folder out.</param>
    /// <param name="unreadable">Called with each folder that couldn't be read
    /// (another account's profile, for example), so it isn't silently missing.</param>
    /// <param name="link">Called with each link left out, with the mark of its folder.</param>
    /// <param name="caches">What restic leaves out as caches, whatever the
    /// rules (U468): never visited. Every walk that measures a backup passes it.</param>
    /// <returns>False when <paramref name="deadline"/> passed before the end.</returns>
    public static bool Walk(string root, Func<Entry, bool, bool?> visit, DateTime deadline, CancellationToken ct,
        Action<string>? unreadable = null, Action<Entry, bool>? link = null, MarkedCaches? caches = null)
    {
        return Walk(root, false, Each, deadline, ct, unreadable is null ? null : (dir, _) => unreadable(dir),
            caches is null ? null : (dir, entries, _) => caches.Of(dir, entries) is { } rule
                ? (entry, mark) => MarkedCaches.Keeps(rule, entry) ? Each(entry, mark) : (false, mark)
                : null);

        (bool Descend, bool Mark) Each(Entry entry, bool mark)
        {
            if (entry.IsLink) { link?.Invoke(entry, mark); return (false, mark); }
            var next = visit(entry, mark);
            return (next is not null, next ?? false);
        }
    }

    /// <summary>
    /// <see cref="Walk(string, Func{Entry, bool, bool?}, DateTime, CancellationToken, Action{string}?, Action{Entry, bool}?, MarkedCaches?)"/>
    /// with any mark: <paramref name="visit"/> sees every entry, links
    /// included, with its folder's mark, and returns whether to go into a
    /// folder and the mark its entries get. A link is never gone into.
    /// </summary>
    /// <param name="folder">Called with each folder as listed: what visits its
    /// entries instead of <paramref name="visit"/>, or null for that one.</param>
    public static bool Walk<TMark>(string root, TMark rootMark, Func<Entry, TMark, (bool Descend, TMark Mark)> visit,
        DateTime deadline, CancellationToken ct, Action<string, TMark>? unreadable = null,
        Func<string, IReadOnlyList<Entry>, TMark, Func<Entry, TMark, (bool Descend, TMark Mark)>?>? folder = null)
    {
        var queue = new ConcurrentStack<(string Dir, TMark Mark)>();
        queue.Push((root, rootMark));
        var pending = 1;
        var finished = true;
        var workers = Math.Clamp(Environment.ProcessorCount, 2, 8);
        var options = new ParallelOptions { MaxDegreeOfParallelism = workers, CancellationToken = ct };
        Parallel.For(0, workers, options, _ =>
        {
            while (Volatile.Read(ref pending) > 0 && Volatile.Read(ref finished))
            {
                ct.ThrowIfCancellationRequested();
                if (DateTime.UtcNow > deadline) { Volatile.Write(ref finished, false); break; }
                if (!queue.TryPop(out var item)) { Thread.Sleep(1); continue; }
                try
                {
                    var entries = ListOrNull(item.Dir);
                    if (entries is null) { unreadable?.Invoke(item.Dir, item.Mark); continue; }
                    var each = folder?.Invoke(item.Dir, entries, item.Mark) ?? visit;
                    foreach (var entry in entries)
                    {
                        var (descend, mark) = each(entry, item.Mark);
                        if (entry.IsDirectory && !entry.IsLink && descend)
                        {
                            Interlocked.Increment(ref pending);
                            queue.Push((entry.FullPath, mark));
                        }
                    }
                }
                finally { Interlocked.Decrement(ref pending); }
            }
        });
        return finished;
    }

    /// <summary>Path of <paramref name="full"/> below <paramref name="root"/>, with forward slashes.</summary>
    public static string Relative(string root, string full)
    {
        if (full.StartsWith(root, StringComparison.OrdinalIgnoreCase))
            full = full.Substring(root.Length).TrimStart(Path.DirectorySeparatorChar, '/');
        return SnapshotPaths.Slashes(full);
    }
}
