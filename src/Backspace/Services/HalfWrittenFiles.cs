using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;

namespace Backspace.Services;

/// <summary>What a stopped backup was writing in a storage folder: restic
/// writes a pack under a temporary name (<c>-tmp-</c> and a number after it)
/// and leaves it there when it ends in between, by Stop, a crash or a power
/// loss. restic's own prune passes over them, so each took up to some 20 MB
/// for good (U463, 30 December 2026).
///
/// <para>No age decides: those listed before a prune and still there once it
/// succeeded belong to nobody. A prune has the repository to itself, so
/// whoever was writing one, on any computer, had ended before it began.</para></summary>
internal static partial class HalfWrittenFiles
{
    [GeneratedRegex(@"^[0-9a-f]{64}-tmp-[0-9]+\z")]
    private static partial Regex Name();

    /// <summary>Those in <paramref name="repository"/>, a folder on this
    /// computer or a network share; none for any other place.</summary>
    internal static IReadOnlyList<string> In(string repository, CancellationToken ct = default)
    {
        try
        {
            if (!Path.IsPathFullyQualified(repository)) return [];
            var data = new DirectoryInfo(Path.Combine(repository, "data"));
            if (!data.Exists) return [];
            return data.EnumerateDirectories().Where(d => d.Name.Length == 2)
                .SelectMany(d => { ct.ThrowIfCancellationRequested(); return d.EnumerateFiles("*-tmp-*"); }).Where(f => Name().IsMatch(f.Name)).Select(f => f.FullName).ToList();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            AppLogger.For(nameof(HalfWrittenFiles)).Debug(ex, "Could not look for half-written files in {Repository}", repository);
            return [];
        }
    }

    /// <summary>Removes those a prune that succeeded left, and says how much they took.</summary>
    internal static void Remove(IReadOnlyList<string> files, Action<string> say)
    {
        var (count, bytes) = (0, 0L);
        foreach (var file in files)
            try
            {
                var info = new FileInfo(file);
                if (!info.Exists) continue;
                var size = info.Length;
                info.Delete();
                (count, bytes) = (count + 1, bytes + size);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // The next prune tries again.
                AppLogger.For(nameof(HalfWrittenFiles)).Debug(ex, "Could not remove {File}", file);
            }
        if (count > 0) say($"[backspace] Removed {count} half-written {(count == 1 ? "file" : "files")} of backups that were stopped ({HumanFormat.Size(bytes)})");
    }
}
