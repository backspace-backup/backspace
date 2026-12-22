using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using Backspace.Models;

namespace Backspace.Services;

/// <summary>Called under LogStore's history transaction. A failed Windows
/// replacement must not delete the pending outcome or its retained predecessor.</summary>
internal static class RunHistoryFile
{
    internal static bool Exists(string path) => File.Exists(path) || RecoveryFiles(path).Any();

    internal static List<RunRecord> Read(string path, JsonSerializerOptions options) => ReadAny(path, options) ?? new();

    /// <summary>Called with each file about to be opened; tests hold a file there.</summary>
    internal static Action<string>? Opening;

    /// <summary>Null when there was no list to open, unlike a list with no runs.</summary>
    private static List<RunRecord>? ReadAny(string path, JsonSerializerOptions options)
    {
        var recovery = RecoveryFiles(path).ToArray();
        var files = File.Exists(path) ? new[] { path } : recovery.Where(p => IsKind(path, p, "previous"));
        // A pending file is a complete, flushed list, written before publication.
        // Later appends merge it before retention or another replacement occurs.
        files = files.Concat(recovery.Where(p => IsKind(path, p, "pending"))).ToArray();
        if (!files.Any()) return null;
        var records = new List<RunRecord>();
        foreach (var file in files)
        {
            // Waited out while another program holds it (U135): read as
            // unreadable, a lock made the history look empty.
            Opening?.Invoke(file);
            using var stream = FileAccessRetry.Get(() => new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete), file);
            records.AddRange(JsonSerializer.Deserialize<List<RunRecord>>(stream, options)
                ?? throw new JsonException("History contains no run list."));
        }
        return records.GroupBy(r => r.Id).Select(g => g.Last()).OrderByDescending(r => r.StartedUtc).ToList();
    }

    /// <summary>Reads the list without its writers' lock (U433, owner, 20
    /// December 2026: the cards said NEVER RUN for 65 s after a start on a busy
    /// computer: every read made a lock file, one at a time in the whole app).
    /// Each file is written whole under another name and then moved in place,
    /// so what is opened is always a complete list; one replaced meanwhile is
    /// looked up again. Finding none may be the instant between two moves: it
    /// is confirmed, at last under the lock.</summary>
    /// <param name="lockPath">The history whose lock the writers of <paramref name="path"/> hold.</param>
    internal static List<RunRecord> ReadShared(string path, string lockPath, JsonSerializerOptions options)
    {
        for (var attempt = 1; attempt <= 4; attempt++)
        {
            try
            {
                if (ReadAny(path, options) is { } records) return records;
            }
            // Replaced between the listing and the opening: look again.
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { }
            // No writer has ever been here: there is no list.
            if (!File.Exists(lockPath + ".lock")) { if (!Exists(path)) return new(); }
            Thread.Sleep(10 * attempt);
        }
        using var transaction = StateFileLock.Acquire(lockPath);
        return Read(path, options);
    }

    internal static void Write(string path, List<RunRecord> records, JsonSerializerOptions options,
        Action<string, string, string>? replace = null)
    {
        // Whatever happens, the window's copies of the history are reread (U296).
        try { WriteCore(path, records, options, replace); }
        finally { LogStore.HistoryChanged(); }
    }

    private static void WriteCore(string path, List<RunRecord> records, JsonSerializerOptions options,
        Action<string, string, string>? replace)
    {
        var recoveries = RecoveryFiles(path).ToArray();
        var latest = recoveries.Select(p => Sequence(path, p)).DefaultIfEmpty(0).Max();
        var sequence = Math.Max(DateTime.UtcNow.Ticks, checked(latest + 1));
        var identity = $"{sequence:D19}-{Guid.NewGuid():N}.json";
        var pending = path + ".pending-" + identity;
        var temporary = pending + ".tmp";
        var previous = path + ".previous-" + identity;
        var staged = false;
        try
        {
            using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(output, records, options);
                output.Flush(flushToDisk: true);
            }
            // An interrupted serialization must never look like recoverable history.
            File.Move(temporary, pending);
            staged = true;
            // The new flushed list already incorporates earlier pending lists.
            // Remove those BEFORE publication, and fail if any is still held.
            // Otherwise an undeletable stale pending file could override a newer
            // committed outcome on the next read. The new pending copy survives
            // a failure here, so no result depends on deleting the older copy.
            foreach (var old in recoveries.Where(p => IsKind(path, p, "pending")))
                FileAccessRetry.Run(() => File.Delete(old), old);
            // No limit (U135): a run's history waits until another program
            // (Dropbox, a virus scanner) lets go of the file. 1176/1177 are
            // never retried: Windows may already have renamed the old file.
            FileAccessRetry.Run(() =>
            {
                if (File.Exists(path)) (replace ?? File.Replace)(pending, path, previous);
                else File.Move(pending, path);
            }, path);
        }
        catch
        {
            if (!staged) { try { File.Delete(temporary); } catch { } }
            // Keep complete pending and previous lists on any publication failure.
            // Reads and the next append recover them under the same transaction.
            throw;
        }
        foreach (var file in recoveries.Append(previous))
        {
            try { File.Delete(file); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            { AppLogger.For("RunHistory").Debug(ex, "Could not remove a retained history copy at {Path}", file); }
        }
    }

    /// <summary>Copies a list that can't be read (the file itself and any
    /// pending or previous copy) beside it as ".broken." files before it is
    /// started afresh; throws if a copy fails, so nothing is replaced unkept.
    /// Returns the copies made.</summary>
    internal static List<string> PreserveBroken(string path)
    {
        var stamp = $"{DateTime.UtcNow:yyyyMMdd-HHmmss}-{Guid.NewGuid():N}";
        var copies = new List<string>();
        foreach (var file in RecoveryFiles(path).Prepend(path).Where(File.Exists))
        {
            var preserved = file + ".broken." + stamp;
            FileAccessRetry.Run(() => File.Copy(file, preserved, overwrite: false), file);
            copies.Add(preserved);
        }
        return copies;
    }

    private static bool IsKind(string path, string file, string kind) =>
        file.StartsWith(path + "." + kind + "-", StringComparison.OrdinalIgnoreCase);

    private static long Sequence(string path, string file)
    {
        var suffix = file[(path.Length + 1)..];
        var separator = suffix.IndexOf('-');
        if (separator < 0 || suffix[..separator] is not ("pending" or "previous")) return 0;
        var id = suffix[(separator + 1)..];
        return id.Length == 57 && id[19] == '-' && id.EndsWith(".json", StringComparison.Ordinal)
            && long.TryParse(id[..19], out var ticks) && ticks > 0 && ticks < DateTime.MaxValue.Ticks
            && Guid.TryParseExact(id.Substring(20, 32), "N", out _) ? ticks : 0;
    }

    private static IEnumerable<string> RecoveryFiles(string path)
    {
        var directory = Path.GetDirectoryName(path)!;
        if (!Directory.Exists(directory)) return Array.Empty<string>();
        return Directory.EnumerateFiles(directory, Path.GetFileName(path) + ".*.json")
            .Where(p => Sequence(path, p) > 0).OrderBy(p => Sequence(path, p)).ThenBy(p => p, StringComparer.Ordinal).ToArray();
    }
}
