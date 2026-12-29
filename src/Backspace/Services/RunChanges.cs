using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Backspace.Models;

namespace Backspace.Services;

/// <summary>A file a backup added or changed, with its size in the snapshot.</summary>
internal readonly record struct ChangedFile(string Path, long Size, bool IsNew);

/// <summary>
/// What one backup added or changed (U143, 5 November 2026): the files of its
/// snapshot compared with those of the snapshot before it, by size and date,
/// as restic decides what to read. Restic keeps every snapshot's file list, so
/// this works for any backup whose snapshot and the one before are still
/// kept; Verbose is not needed. Only the file lists are read (cached on this
/// computer), never file contents.
/// </summary>
internal static class RunChanges
{
    /// <summary>The snapshot a backup made, from the recap at the end of its
    /// log ("· snapshot a4042f53"), or null. Saved lines start with the time
    /// they were written since U176 (<see cref="LogLineStamp"/>).</summary>
    internal static string? SnapshotOf(string? logText)
    {
        if (string.IsNullOrEmpty(logText)) return null;
        string? found = null;
        foreach (var line in logText.Split('\n'))
            if (Recap.Match(LogLineStamp.Strip(line.TrimEnd('\r'))) is { Success: true } match) found = match.Groups[1].Value;
        return found;
    }

    /// <summary>What each file named in a run's log added to the storage
    /// ("[file] New · C:a.mp4 · 12 MB uploaded", Verbose, U298), by path with "/".</summary>
    internal static Dictionary<string, string> UploadedByFile(string? logPath)
    {
        var uploaded = new Dictionary<string, string>(DownloadsRelocation.PathComparer);
        if (string.IsNullOrWhiteSpace(logPath) || !File.Exists(logPath)) return uploaded;
        try
        {
            using var stream = new FileStream(logPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream);
            while (reader.ReadLine() is { } raw)
            {
                var line = LogLineStamp.Strip(raw);
                if (!line.StartsWith("[file] ", StringComparison.Ordinal) || !line.EndsWith(" uploaded", StringComparison.Ordinal)) continue;
                var first = line.IndexOf(" · ", StringComparison.Ordinal);
                var last = line.LastIndexOf(" · ", StringComparison.Ordinal);
                if (first < 0 || last <= first) continue;
                uploaded[SnapshotPaths.FullWithSlashes(line[(first + 3)..last])] = line[(last + 3)..^" uploaded".Length];
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        return uploaded;
    }

    private static readonly Regex Recap = new(@"^\[recap\] Backup complete: .*· snapshot (\S+)\s*$", RegexOptions.CultureInvariant);

    /// <summary>The snapshot a run made of one source to one destination, from
    /// that cell's log (the app's own, or the background service's).</summary>
    internal static string? SnapshotOf(RunRecord run, CellOutcome cell)
    {
        // A background run's cells name the service's logs as they are on
        // this computer (ServiceHistoryFiles, U138).
        var path = cell.LogPath;
        if (!string.IsNullOrWhiteSpace(path) && File.Exists(path))
        {
            try
            {
                using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                // The recap is the last lines; a long log need not be read whole.
                if (stream.Length > 256 * 1024) stream.Seek(-256 * 1024, SeekOrigin.End);
                using var reader = new StreamReader(stream);
                if (SnapshotOf(reader.ReadToEnd()) is { } id) return id;
                // Many files listed after the recap (Verbose, or a long
                // cleanup) push it further up: then the whole log is read.
                if (stream.Length <= 256 * 1024) return null;
                reader.DiscardBufferedData();
                stream.Seek(0, SeekOrigin.Begin);
                string? found = null;
                while (reader.ReadLine() is { } line)
                    if (line.Contains("[recap]", StringComparison.Ordinal)) found = SnapshotOf(line) ?? found;
                return found;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
        return null;
    }

    /// <summary>Files in <paramref name="after"/> that are not in
    /// <paramref name="before"/> (new) or differ in size or date (changed).
    /// Paths compare as restic stores them: exactly.</summary>
    /// <param name="older">The backup before <paramref name="before"/>: a
    /// file <paramref name="before"/> missed (it could not read every file)
    /// is compared with it instead of counting as new (owner, 2 December 2026,
    /// U297: a video backed up for weeks was listed as added).</param>
    internal static List<ChangedFile> Compare(IReadOnlyList<RevisionFile>? before, IReadOnlyList<RevisionFile> after, IReadOnlyList<RevisionFile>? older = null)
    {
        var earlier = new Dictionary<string, (long Size, DateTime Written)>(StringComparer.Ordinal);
        if (older is not null)
            foreach (var f in older) earlier[f.Path] = (f.SizeBytes, f.ModifiedUtc);
        if (before is not null)
            foreach (var f in before) earlier[f.Path] = (f.SizeBytes, f.ModifiedUtc);
        var changes = new List<ChangedFile>();
        foreach (var f in after)
        {
            if (!earlier.TryGetValue(f.Path, out var was)) changes.Add(new(f.Path, f.SizeBytes, IsNew: true));
            else if (was.Size != f.SizeBytes || was.Written != f.ModifiedUtc) changes.Add(new(f.Path, f.SizeBytes, IsNew: false));
        }
        return changes;
    }

    /// <summary>Whether a file ("Documents/a.docx") is none of
    /// <paramref name="items"/> ("/Documents", a file or a folder; "/" is the
    /// whole source), nor inside one.</summary>
    private static Predicate<string> NotAmong(IReadOnlyList<string> items)
    {
        var named = items.Select(i => i.Trim('/')).ToHashSet(DownloadsRelocation.PathComparer);
        return file =>
        {
            for (var path = file.Trim('/'); ; path = path[..Math.Max(0, path.LastIndexOf('/'))])
            {
                if (named.Contains(path)) return false;
                if (path.Length == 0) return true;
            }
        };
    }

    internal sealed record Result(string SnapshotId, DateTime CreatedUtc, string? PreviousId, DateTime? PreviousUtc, List<ChangedFile> Files);

    /// <summary>Reads the two snapshots' file lists and compares them. Null
    /// when the snapshot is no longer kept.</summary>
    /// <param name="incomplete">Snapshots (their id or its first characters)
    /// made by backups that could not read every file. A file such a backup
    /// missed is compared with the backups before it, back to a complete one:
    /// new means never backed up, changed means different from its last
    /// backed-up version (owner, 2 December 2026, U297).</param>
    internal static async Task<Result?> LoadAsync(IBackupEngine engine, Backup backup, string sourcePath, Destination destination,
        string storageName, string snapshotPrefix, IProgress<string>? progress, CancellationToken ct,
        IReadOnlyCollection<string>? incomplete = null)
    {
        progress?.Report("Finding this backup's snapshot…");
        var snapshots = await engine.ListSnapshotsAsync(backup, sourcePath, destination, storageName, ct).ConfigureAwait(false);
        var index = -1;
        for (var i = 0; i < snapshots.Count; i++)
            if (snapshots[i].SnapshotId is { } id && id.StartsWith(snapshotPrefix, StringComparison.OrdinalIgnoreCase)) { index = i; break; }
        if (index < 0) return null;
        var current = snapshots[index];
        // Newest first: the one after it in the list is the backup before.
        RevisionSummary? previous = index + 1 < snapshots.Count ? snapshots[index + 1] : null;
        progress?.Report(previous is null ? "Reading this backup's file list…" : "Reading this backup's file list (1 of 2)…");
        var after = await engine.ListSnapshotFilesAsync(backup, sourcePath, destination, storageName, current.Number, ct, current.SnapshotId).ConfigureAwait(false);
        IReadOnlyList<RevisionFile>? before = null;
        if (previous is { } p)
        {
            progress?.Report("Reading the previous backup's file list (2 of 2)…");
            before = await engine.ListSnapshotFilesAsync(backup, sourcePath, destination, storageName, p.Number, ct, p.SnapshotId).ConfigureAwait(false);
        }
        // The backup before could not read every file: the ones before it,
        // back to a complete one, hold what it missed.
        bool Incomplete(RevisionSummary s) => incomplete is not null && s.SnapshotId is { } id
            && incomplete.Any(p => string.Equals(id, p, StringComparison.OrdinalIgnoreCase)
                || p.Length >= 8 && id.StartsWith(p, StringComparison.OrdinalIgnoreCase));
        // Looked for only while a file is missing, and only the files missed
        // are kept: a backup that never can read one folder had the file list
        // of every backup read and held in memory (review, 29 December 2026, U463).
        var older = new List<RevisionFile>();
        HashSet<string>? sought = null;
        for (var i = index + 1; i + 1 < snapshots.Count && Incomplete(snapshots[i]); i++)
        {
            if (sought is null)
            {
                var had = before!.Select(f => f.Path).ToHashSet(StringComparer.Ordinal);
                sought = after.Select(f => f.Path).Where(p => !had.Contains(p)).ToHashSet(StringComparer.Ordinal);
            }
            // What that backup lacks for another reason was not there: new.
            if (sought.Count > 0 && snapshots[i].NamesNotRead)
            {
                var missed = snapshots[i].NotRead == 0 ? [] : await snapshots[i].NotReadItemsAsync(ct).ConfigureAwait(false);
                // Counted but not named: the list couldn't be read, so any may be.
                if (missed.Count > 0 || snapshots[i].NotRead == 0) sought.RemoveWhere(NotAmong(missed));
            }
            if (sought.Count == 0) break;
            progress?.Report("The backup before could not read every file: reading an earlier backup's file list…");
            var earlier = await engine.ListSnapshotFilesAsync(backup, sourcePath, destination, storageName, snapshots[i + 1].Number, ct, snapshots[i + 1].SnapshotId).ConfigureAwait(false);
            // The newest version of each is the one compared with.
            older.AddRange(earlier.Where(f => sought.Remove(f.Path)));
        }
        progress?.Report("Comparing…");
        var files = await Task.Run(() => Compare(before, after, older.Count > 0 ? older : null), ct).ConfigureAwait(false);
        return new(current.SnapshotId!, current.CreatedUtc, previous?.SnapshotId, previous?.CreatedUtc, files);
    }
}

/// <summary>A folder of changed files, sized by their bytes, for the treemap.</summary>
public sealed class ChangeNode
{
    public string Name { get; }
    public string Path { get; }
    public ChangeNode? Parent { get; }
    public long Bytes { get; private set; }
    public int Files { get; private set; }
    public bool IsFile { get; }
    public bool IsNew { get; }
    private Dictionary<string, ChangeNode>? _children;
    public IEnumerable<ChangeNode> Children => _children?.Values ?? Enumerable.Empty<ChangeNode>();
    public bool HasChildren => _children is { Count: > 0 };

    private ChangeNode(string name, string path, ChangeNode? parent, bool isFile = false, bool isNew = false)
        => (Name, Path, Parent, IsFile, IsNew) = (name, path, parent, isFile, isNew);

    /// <summary>The folder tree of <paramref name="files"/> (paths with "/").</summary>
    internal static ChangeNode Build(string rootName, IEnumerable<ChangedFile> files)
    {
        var root = new ChangeNode(rootName, "", null);
        foreach (var f in files)
        {
            var parts = f.Path.Split('/', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length == 0) continue;
            var node = root;
            for (var i = 0; i < parts.Length; i++)
            {
                node.Bytes += f.Size;
                node.Files++;
                node._children ??= new(StringComparer.Ordinal);
                var last = i == parts.Length - 1;
                if (!node._children.TryGetValue(parts[i], out var child))
                {
                    child = new ChangeNode(parts[i], string.Join('/', parts, 0, i + 1), node, last, last && f.IsNew);
                    node._children[parts[i]] = child;
                }
                node = child;
            }
            node.Bytes += f.Size;
            node.Files++;
        }
        return root;
    }

    /// <summary>Follows single-folder chains ("C/Users/me") so the map opens
    /// where the changes branch out.</summary>
    internal ChangeNode Collapsed()
    {
        var node = this;
        while (node._children is { Count: 1 } && node._children.Values.First() is { IsFile: false } only) node = only;
        return node;
    }
}

/// <summary>Squarified treemap layout (Bruls, Huizing and van Wijk): boxes
/// close to square, so their sizes can be compared by eye.</summary>
internal static class Treemap
{
    internal readonly record struct Box(double X, double Y, double W, double H);

    internal static List<(T Item, Box Box)> Layout<T>(IReadOnlyList<(T Item, double Weight)> items, Box area)
    {
        var result = new List<(T, Box)>();
        var sorted = items.Where(i => i.Weight > 0).OrderByDescending(i => i.Weight).ToList();
        var total = sorted.Sum(i => i.Weight);
        if (total <= 0 || area.W <= 0 || area.H <= 0) return result;
        var scale = area.W * area.H / total;
        var queue = sorted.Select(i => (i.Item, Area: i.Weight * scale)).ToList();
        var rect = area;
        // From the largest to the smallest, so a row's largest is its first and
        // its smallest its last: a folder of 100,000 new files is laid out
        // without adding up a row again for each of them (U438).
        var row = new List<(T Item, double Area)>();
        var rowSum = 0.0;
        var at = 0;
        while (at < queue.Count)
        {
            var side = Math.Min(rect.W, rect.H);
            var next = queue[at];
            if (row.Count == 0 || Worst(rowSum + next.Area, row[0].Area, next.Area, side) <= Worst(rowSum, row[0].Area, row[^1].Area, side))
            {
                row.Add(next);
                rowSum += next.Area;
                at++;
                continue;
            }
            rect = Place(row, rect, result);
            row.Clear();
            rowSum = 0;
        }
        if (row.Count > 0) Place(row, rect, result);
        return result;
    }

    private static double Worst(double sum, double max, double min, double side)
    {
        if (sum <= 0 || side <= 0) return double.MaxValue;
        var s2 = side * side;
        return Math.Max(s2 * max / (sum * sum), sum * sum / (s2 * min));
    }

    private static Box Place<T>(List<(T Item, double Area)> row, Box rect, List<(T, Box)> result)
    {
        var sum = row.Sum(r => r.Area);
        if (rect.W >= rect.H)
        {
            // A column along the left side.
            var width = rect.H > 0 ? sum / rect.H : 0;
            var y = rect.Y;
            foreach (var (item, a) in row)
            {
                var h = width > 0 ? a / width : 0;
                result.Add((item, new Box(rect.X, y, width, h)));
                y += h;
            }
            return new Box(rect.X + width, rect.Y, Math.Max(0, rect.W - width), rect.H);
        }
        else
        {
            var height = rect.W > 0 ? sum / rect.W : 0;
            var x = rect.X;
            foreach (var (item, a) in row)
            {
                var w = height > 0 ? a / height : 0;
                result.Add((item, new Box(x, rect.Y, w, height)));
                x += w;
            }
            return new Box(rect.X, rect.Y + height, rect.W, Math.Max(0, rect.H - height));
        }
    }
}
