using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Backspace.Models;

namespace Backspace.Services;

/// <summary>
/// "Make this my computer" on a computer whose account has another name
/// (U306): a backup of C:\Users\old\Documents finds no such folder on a new
/// laptop set up as C:\Users\new. Backspace offers the same folder in this
/// account (C:\Users\new\Documents), when it exists, in one click; folders
/// with no counterpart are only listed. Folders that exist are never changed.
/// The same holds for /Users/name on macOS and /home/name on Linux.
/// </summary>
internal static class SourceRemap
{
    internal sealed record Move(string BackupId, string BackupName, string From, string? To);

    /// <summary>The account folder at the start of <paramref name="path"/>
    /// (C:\Users\name, /Users/name, /home/name), or null.</summary>
    internal static string? ProfileRootOf(string path)
    {
        var m = Regex.Match(path, @"^(?:[A-Za-z]:\\Users\\[^\\]+|/Users/[^/]+|/home/[^/]+)(?=[\\/]|$)");
        return m.Success ? m.Value : null;
    }

    private static StringComparison Comparison => DownloadsRelocation.PathComparison;

    /// <summary>Each source folder missing here, with the same folder in
    /// <paramref name="thisProfile"/> when that one exists.</summary>
    internal static IReadOnlyList<Move> Suggest(AppConfig config, string thisProfile, Func<string, bool>? exists = null)
    {
        exists ??= p => Directory.Exists(p) || File.Exists(p);
        var moves = new List<Move>();
        foreach (var backup in BackupOrder.Of(config))
            foreach (var source in backup.SourcePaths)
            {
                if (string.IsNullOrWhiteSpace(source) || exists(source)) continue;
                string? to = null;
                if (ProfileRootOf(source) is { } root && !string.Equals(root, thisProfile.TrimEnd('\\', '/'), Comparison))
                {
                    var candidate = thisProfile.TrimEnd('\\', '/') + source[root.Length..];
                    if (exists(candidate)) to = candidate;
                }
                moves.Add(new(backup.Id, backup.Name, source, to));
            }
        return moves;
    }

    /// <summary>Points the backups at the suggested folders; their rules
    /// that named the old account folder name the new one.</summary>
    internal static void Apply(AppConfig config, IEnumerable<Move> moves)
    {
        foreach (var move in moves.Where(m => m.To is not null))
        {
            var backup = config.Backups.FirstOrDefault(b => b.Id == move.BackupId);
            if (backup is null) continue;
            var i = backup.SourcePaths.FindIndex(p => string.Equals(p, move.From, Comparison));
            if (i < 0) continue;
            backup.SourcePaths[i] = move.To!;
            var oldRoot = ProfileRootOf(move.From)!;
            var to = move.To!;
            var newRoot = to[..(to.Length - (move.From.Length - oldRoot.Length))];
            if (backup.FiltersText.Contains(oldRoot, Comparison))
                backup.FiltersText = Regex.Replace(backup.FiltersText, Regex.Escape(oldRoot) + @"(?=[\\/]|$)", newRoot.Replace("$", "$$"),
                    Comparison == StringComparison.Ordinal ? RegexOptions.Multiline : RegexOptions.Multiline | RegexOptions.IgnoreCase);
        }
    }
}
