using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;

namespace Backspace.Services;

/// <summary>Retains replaced originals until the whole restore is accepted.
/// Cancellation reverses only this operation's output. Conflicting edits are
/// preserved with the original copies and reported for manual recovery.</summary>
internal sealed class RestoreOutputTransaction
{
    private sealed record Entry(string Destination, string? Original, string Returned, string Fingerprint, bool DirectoryLink)
    {
        public bool Published { get; set; }
        /// <summary>The restore folder this item belongs to.</summary>
        public string Root { get; init; } = "";
    }
    /// <summary>Where each restore folder really was when publishing began.</summary>
    private readonly Dictionary<string, string> _locations = new(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
    private readonly List<Entry> _entries = new();
    private readonly List<string> _createdDirectories = new();
    private readonly Dictionary<string, string> _roots = new(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
    /// <summary>The folder the last item went into: files come folder by folder,
    /// and one check of all those above it is enough for them (U438).</summary>
    private string? _folder;
    private bool _finished;

    internal void CreateDirectory(string path)
    {
        ResticEngine.ValidateRestoreTarget(path);
        if (Directory.Exists(path)) return;
        var missing = new Stack<string>();
        for (var p = Path.GetFullPath(path); !Directory.Exists(p); p = Path.GetDirectoryName(p)!)
        {
            // The drive or share went away (unplugged, disconnected): its root
            // has no parent, and this looped until memory ran out, so the
            // originals already moved aside were never put back (review,
            // 30 November 2026).
            if (p is null || Path.GetPathRoot(p) == p)
                throw new IOException("The restore destination is no longer available: " + path);
            if (File.Exists(p)) throw new IOException("A file occupies a restore folder: " + p);
            missing.Push(p);
        }
        foreach (var p in missing) { Directory.CreateDirectory(p); _createdDirectories.Add(p); }
    }

    internal void Publish(string staged, string destination, string targetRoot, bool overwrite, CancellationToken ct)
    {
        if (_finished) throw new InvalidOperationException("Restore output has already been finalized.");
        ct.ThrowIfCancellationRequested();
        var folder = Path.GetDirectoryName(destination)!;
        if (folder != _folder || !Directory.Exists(folder)) { CreateDirectory(folder); _folder = folder; }
#if WINDOWS
        if (!_locations.ContainsKey(targetRoot)) _locations[targetRoot] = Platform.Windows.HandleRename.FolderLocation(targetRoot);
#endif
        if (!_roots.TryGetValue(targetRoot, out var recovery))
        {
            recovery = Path.Combine(targetRoot, ".backspace-undo-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(recovery); _roots.Add(targetRoot, recovery);
        }
        var directoryLink = (File.GetAttributes(staged) & FileAttributes.Directory) != 0;
        string fingerprint = "";
        FileAccessRetry.Run(() => fingerprint = Fingerprint(staged), staged, FileWaitReason.Restore, ct);
        string? original = null;
        // A link to a folder is replaced like a file: it is one item, and what
        // it leads to is not touched (restoring one over itself was refused as
        // "a folder occupies" its place; review, 28 December 2026, U463).
        var replacesLink = false;
        if (Exists(destination))
        {
            if (!overwrite) throw new IOException("An item appeared in the restore destination: " + destination);
            replacesLink = Directory.Exists(destination) && new DirectoryInfo(destination).LinkTarget is not null;
            if (Directory.Exists(destination) && !replacesLink) throw new IOException("A folder occupies a restored file's destination: " + destination);
            original = Path.Combine(recovery, Guid.NewGuid().ToString("N") + ".original");
        }
        var entry = new Entry(destination, original, Path.Combine(recovery, Guid.NewGuid().ToString("N") + ".returned"), fingerprint, directoryLink) { Root = targetRoot };
        if (original is not null)
        {
            // A forced process exit must not leave anonymous original copies. This
            // append-only map is flushed before an original is moved out of place.
            // Only then: a file that replaces nothing needs no map, and waiting
            // for the disk at each one held a restore of many files (U438).
            var journalPath = Path.Combine(recovery, "recovery.jsonl");
            FileStream? journal = null;
            FileAccessRetry.Run(() => journal = new FileStream(journalPath, FileMode.Append, FileAccess.Write, FileShare.Read),
                journalPath, FileWaitReason.Restore, ct);
            using (journal)
            {
#if WINDOWS
                // Nothing is written until the open file is the journal itself, not
                // something a planted link leads to (U152).
                Platform.Windows.HandleRename.RequireAt(journal!.SafeFileHandle, journalPath, targetRoot, _locations[targetRoot]);
#endif
                JsonSerializer.Serialize(journal!, entry); journal!.WriteByte((byte)'\n'); journal.Flush(flushToDisk: true);
            }
            PublishWhenFree(destination, original, folder, targetRoot, replacesLink, ct);
        }
        _entries.Add(entry);
        PublishWhenFree(staged, destination, folder, targetRoot, directoryLink, ct);
        entry.Published = true;
    }

    internal void Commit()
    {
        if (_finished) return;
        if (_entries.Any(e => !e.Published && e.Original is not null && Exists(e.Original)))
        {
            throw new IOException("An original file needs recovery. Its copy and path map are preserved in " + string.Join(", ", _roots.Values));
        }
        // Completed files remain at their requested locations. Originals were
        // replaced only under the user's existing overwrite choice.
        CleanupRoots(); _finished = true;
    }

    internal void Rollback()
    {
        if (_finished) return;
        var errors = Undo(0, 0);
        if (errors.Count > 0)
            throw new IOException("Restore was cancelled, but some files need attention. Recovery copies are kept in "
                + string.Join(", ", _roots.Values) + ". " + string.Join(" ", errors));
        _finished = true;
    }

    /// <summary>How much was put in place so far, for <see cref="RollbackTo"/>.</summary>
    internal (int Items, int Folders) Mark() => (_entries.Count, _createdDirectories.Count);

    /// <summary>Takes back only what was put in place since <paramref name="mark"/>
    /// (U459). Returns what could not be taken back: it stays, and is tried
    /// again if the whole restore is.</summary>
    internal IReadOnlyList<string> RollbackTo((int Items, int Folders) mark) => _finished ? [] : Undo(mark.Items, mark.Folders);

    private List<string> Undo(int items, int folders)
    {
        var errors = new List<string>();
        var taken = new List<int>();
        for (var index = _entries.Count - 1; index >= items; index--)
        {
            var entry = _entries[index];
            try
            {
                ResticEngine.ValidateRestoreTarget(Path.GetDirectoryName(entry.Destination)!);
                if (entry.Published && Exists(entry.Destination))
                {
                    // Move first, then identify the item we actually obtained.
                    // If another program replaced/edited it, preserve that edit;
                    // never delete it merely because the pathname matches.
                    MoveForRecovery(entry.Destination, entry.Returned, entry.Root, entry.DirectoryLink);
                    if (Fingerprint(entry.Returned) != entry.Fingerprint)
                    {
                        if (!Exists(entry.Destination))
                            MoveForRecovery(entry.Returned, entry.Destination, entry.Root, entry.DirectoryLink);
                        throw new IOException("Another program changed " + entry.Destination + "; both versions were preserved.");
                    }
                }
                if (entry.Original is not null)
                {
                    if (Exists(entry.Destination)) throw new IOException("Another item now occupies " + entry.Destination + "; the original was preserved.");
                    MoveForRecovery(entry.Original, entry.Destination, entry.Root, directory: Directory.Exists(entry.Original));
                }
                taken.Add(index);
            }
            catch (Exception ex) { errors.Add(ex.Message); }
        }
        // Highest first: the numbers of those left stay right.
        if (items > 0 || folders > 0) foreach (var index in taken) _entries.RemoveAt(index);
        if (errors.Count > 0) return errors;
        // The folder with the originals is gone before the folders made for the
        // restore: it can be in one of them.
        if (items == 0 && folders == 0) CleanupRoots();
        for (var index = _createdDirectories.Count - 1; index >= folders; index--)
        {
            var dir = _createdDirectories[index];
            try { if (Directory.Exists(dir) && !Directory.EnumerateFileSystemEntries(dir).Any()) OwnFolder.Delete(dir, recursive: false); } catch { }
            _createdDirectories.RemoveAt(index);
        }
        return errors;
    }

    private void CleanupRoots()
    {
        foreach (var root in _roots.Values)
            if (Directory.Exists(root))
            {
                ResticEngine.ValidateRestoreTarget(root);
                ResticEngine.DeleteRestoreStaging(root);
            }
    }
    // A security scanner or indexer often opens a file right after it is
    // renamed into the recovery folder. A failed rename leaves both names
    // intact, so retry briefly; a lock that outlasts the 1.55-second bounded
    // backoff keeps the saved copy and is reported for manual recovery.
    private void MoveForRecovery(string source, string destination, string root, bool directory)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                MoveItem(source, destination, root, directory);
                return;
            }
            catch (Exception ex) when (attempt < 5 && FileReplacementErrors.CanRetry(ex))
            {
                Thread.Sleep(50 << attempt);
            }
        }
    }
    /// <summary>Waits as long as another program holds the item. Windows gives
    /// the same error (access denied) when this account simply has no right to
    /// it, and that was waited for without end: said instead (U442).</summary>
    private void PublishWhenFree(string source, string destination, string folder, string root, bool directory, CancellationToken ct)
    {
        System.Diagnostics.Stopwatch? denied = null;
        FileAccessRetry.Run(() =>
        {
            try { PublishItem(source, destination, folder, root, directory); }
            catch (IOException ex) when (OperatingSystem.IsWindows() && (ex.HResult & 0xffff) == 5)
            {
                if (!RestoreAccess.MayAdd(folder, files: !directory))
                    throw new IOException($"Windows doesn't let your account add files to {folder}. Restore to another folder.");
                // A file on its way out says the same for a moment.
                denied ??= System.Diagnostics.Stopwatch.StartNew();
                if (denied.Elapsed > RefusedAfter && !RestoreAccess.MayMoveAway(source))
                    throw new IOException($"Windows doesn't let your account move or replace {source}. Restore to another folder.");
                throw;
            }
        }, source, FileWaitReason.Restore, ct);
    }
    internal static TimeSpan RefusedAfter = TimeSpan.FromSeconds(5);

    private void PublishItem(string source, string destination, string folder, string root, bool directory)
    {
        // The move itself refuses a folder that is, or is below, a link.
        MoveItem(source, destination, root, directory);
    }

    /// <summary>Moves through open folders, never through one swapped for a
    /// link after the restore began (U152; macOS and Linux: U455).</summary>
    private void MoveItem(string source, string destination, string root, bool directory)
    {
#if WINDOWS
        Platform.Windows.HandleRename.Move(source, destination, root, _locations[root]);
#else
        if (!OperatingSystem.IsWindows() && Platform.Unix.UnixLinkSafe.Move(source, destination)) return;
        // Another disk mounted inside the restore folder: copied there, by
        // name, once its folder has been checked for links again.
        ResticEngine.ValidateRestoreTarget(Path.GetDirectoryName(destination)!);
        if (directory) Directory.Move(source, destination); else File.Move(source, destination);
#endif
    }

    private static bool Exists(string path) => File.Exists(path) || Directory.Exists(path) || new FileInfo(path).LinkTarget is not null;
    /// <summary>Tells an item another program changed since it was put in place:
    /// its size and the date of its last change, or where a link leads. Not its
    /// contents: every restored file was read again in full for it (U438).</summary>
    private static string Fingerprint(string path)
    {
        var file = new FileInfo(path);
        if ((int)file.Attributes == -1) throw new FileNotFoundException("The restored item is missing.", path);
        if ((file.Attributes & FileAttributes.ReparsePoint) != 0)
            return "link:" + ((file.Attributes & FileAttributes.Directory) != 0 ? new DirectoryInfo(path).LinkTarget : file.LinkTarget);
        return $"file:{file.Length}:{file.LastWriteTimeUtc.Ticks}";
    }
}
