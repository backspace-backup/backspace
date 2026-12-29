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
/// laptop set up as C:\Users\new. For each folder missing here, the person
/// chooses: back up the same folder in this account (C:\Users\new\Documents)
/// when it exists, keep it in the backup, or stop backing it up. Folders
/// that exist are never changed.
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

    /// <summary>What a backup does with one of its folders that isn't on
    /// this computer, as the person chose it (owner, 5 December 2026: "offer
    /// to decide what to do on a folder per folder basis").</summary>
    internal enum Choice
    {
        /// <summary>Back up the same folder in this account instead.</summary>
        UseFound,
        /// <summary>Leave it in the backup: backed up again if it comes back.</summary>
        Keep,
        /// <summary>Remove it from the backup; what was backed up stays restorable.</summary>
        Stop,
    }

    internal sealed record Decision(Move Move, Choice Choice);

    /// <summary>The suggested choice: the same folder in this account when
    /// there is one, otherwise keep it.</summary>
    internal static Choice Suggested(Move move) => move.To is null ? Choice.Keep : Choice.UseFound;

    /// <summary>Backups that would be left with no folder at all.</summary>
    internal static IReadOnlyList<string> Emptied(AppConfig config, IEnumerable<Decision> decisions)
    {
        var stopped = decisions.Where(d => d.Choice == Choice.Stop).Select(d => d.Move).ToList();
        return config.Backups
            .Where(b => stopped.Any(m => m.BackupId == b.Id)
                && b.SourcePaths.All(p => string.IsNullOrWhiteSpace(p) || stopped.Any(m => m.BackupId == b.Id && string.Equals(m.From, p, Comparison))))
            .Select(b => b.Name).ToList();
    }

    /// <summary>Applies the choices: a folder replaced by the same one in
    /// this account takes its rules with it (a rule under the old folder
    /// names the new one); a stopped folder leaves the backup. Returns the
    /// number of folders changed.</summary>
    internal static int Apply(AppConfig config, IEnumerable<Decision> decisions)
    {
        var changed = 0;
        foreach (var (move, choice) in decisions)
        {
            if (choice == Choice.Keep || (choice == Choice.UseFound && move.To is null)) continue;
            var backup = config.Backups.FirstOrDefault(b => b.Id == move.BackupId);
            if (backup is null) continue;
            var i = backup.SourcePaths.FindIndex(p => string.Equals(p, move.From, Comparison));
            if (i < 0) continue;
            changed++;
            if (choice == Choice.Stop) { backup.SourcePaths.RemoveAt(i); continue; }
            backup.SourcePaths[i] = move.To!;
            var from = move.From.TrimEnd('\\', '/');
            if (backup.FiltersText.Contains(from, Comparison))
                backup.FiltersText = Regex.Replace(backup.FiltersText, Regex.Escape(from) + @"(?=[\\/]|$)", move.To!.TrimEnd('\\', '/').Replace("$", "$$"),
                    Comparison == StringComparison.Ordinal ? RegexOptions.Multiline : RegexOptions.Multiline | RegexOptions.IgnoreCase);
            backup.FiltersText = MoveRules(backup.FiltersText, from, move.To!.TrimEnd('\\', '/'));
        }
        return changed;
    }

    /// <summary>The same in the way restic's rules name a folder, with forward
    /// slashes and its special characters escaped, from its drive letter or
    /// from the top of any drive (<c>C:/Users/old/…</c>, <c>?:/Users/old/…</c>):
    /// folders unticked in the folder list or left out with "Exclude this
    /// folder" were backed up again (review, 28 December 2026, U463).</summary>
    private static string MoveRules(string filters, string from, string to)
    {
        static bool OnDrive(string p) => p.Length > 2 && p[1] == ':' && char.IsAsciiLetter(p[0]);
        static string Spelled(string p) => FilterTranslator.EscapeNames(OnDrive(p) ? p[2..].Replace('\\', '/') : p).Replace("$", "$$");
        var drive = OnDrive(from);
        if (drive != OnDrive(to) || !drive && Spelled(from) == from) return filters;
        return Regex.Replace(filters, @"(?<![^\s!+\-])" + (drive ? $@"(?<drive>{from[0]}|\?):" : "") + Regex.Escape(Spelled(from)) + @"(?=[/\r]|$)",
            m => (!drive ? "" : m.Groups["drive"].Value == "?" ? "?:" : to[..2]) + Spelled(to),
            Comparison == StringComparison.Ordinal ? RegexOptions.Multiline : RegexOptions.Multiline | RegexOptions.IgnoreCase);
    }
}
