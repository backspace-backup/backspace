using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace Backspace.Services;

/// <summary>
/// The folders a person unticked inside a ticked folder of the folder list
/// (U302, 4 December 2026). Owner: "if I tick C, then untick some folders,
/// and in the future I create a new subfolder in C, it won't be backed up!"
/// A ticked folder is one source, everything in it included, folders made
/// later too; each folder unticked inside it is one exclusion rule. Only
/// folders ticked on their own, with nothing ticked above them, are separate
/// sources.
/// <para>The rules live in the backup's Filters text, the exclude file
/// restic reads as it is, in a marked block of their own that the folder
/// list rewrites. The block is kept last (<see cref="MoveToEnd"/>): restic
/// goes by the last rule that matches, so an exception (<c>!</c>) written
/// elsewhere can never bring an unticked folder back in. Each rule names the
/// folder from its drive letter (<c>C:/Windows/</c>), never <c>?:</c>, which
/// would also leave out a folder of the same name on another backed-up
/// drive.</para>
/// </summary>
public static class PickerExclusions
{
    public const string Header = "# === Folders unticked in the folder list — start ===";
    public const string Footer = "# === Folders unticked in the folder list — end ===";

    /// <summary>The rule that leaves out exactly the folder at
    /// <paramref name="fullPath"/> and everything in it, or null when no rule
    /// can (a drive root, a network path, a relative path). On macOS and
    /// Linux a folder is named from the top (<c>/home/me/Videos/</c>); until
    /// 1.1.100 no folder there could be unticked inside a ticked one (U331).</summary>
    public static string? Rule(string fullPath)
    {
        if (string.IsNullOrWhiteSpace(fullPath)) return null;
        var trimmed = fullPath.Trim();
        string rule, folder;
        if (!OperatingSystem.IsWindows() && trimmed.StartsWith('/') && !trimmed.StartsWith("//", StringComparison.Ordinal))
        {
            // A backslash is part of a name here, but restic reads it as an
            // escape, and Backspace's own matching as a separator.
            if (trimmed.Contains('\\')) return null;
            folder = trimmed.TrimEnd('/');
            if (folder.Length < 2) return null;
            rule = (FilterTranslator.EscapeNames(folder) + "/").Replace("$", "$$");
        }
        else
        {
            var path = trimmed.Replace('\\', '/').TrimEnd('/');
            if (path.Length < 4 || path[1] != ':' || path[2] != '/' || !char.IsAsciiLetter(path[0])) return null;
            folder = char.ToUpperInvariant(path[0]) + path[1..];
            rule = (folder[..2] + FilterTranslator.EscapeNames(folder[2..]) + "/").Replace("$", "$$");
        }
        // Restic's own matching decides: the folder and what is in it are
        // left out, a sibling whose name starts the same is not.
        var compiled = FilterTranslator.CompileRules(rule);
        bool Excluded(string p) => FilterTranslator.Evaluate(compiled, FilterTranslator.ResticPath(p)).Excluded;
        if (!Excluded(folder) || !Excluded(folder + "/inside") || Excluded(folder + "x")) return null;
        return rule;
    }

    /// <summary>The folder a rule written by <see cref="Rule"/> leaves out,
    /// or null for any other line.</summary>
    public static string? PathOf(string line)
    {
        var rule = line.Trim();
        if (rule.Length < 3 || !rule.EndsWith('/')) return null;
        var drive = rule.Length >= 5 && rule[1] == ':' && rule[2] == '/';
        if (!drive && rule[0] != '/') return null;
        var path = rule[..^1].Replace("$$", "$").Replace("[[]", "[").Replace("[*]", "*").Replace("[?]", "?");
        // A drive letter names a Windows folder, whatever system reads it.
        if (drive) path = path.Replace('/', '\\');
        // Only an exact round trip counts: anything else is a person's own
        // rule and stays as written.
        return Rule(path) == rule ? path : null;
    }

    /// <summary>The folders the block in <paramref name="filters"/> leaves out,
    /// in its order.</summary>
    public static List<string> Read(string? filters)
        => BlockLines(filters).Select(PathOf).OfType<string>().ToList();

    /// <summary><paramref name="filters"/> for a backup of <paramref name="source"/>:
    /// without the unticked folders that are that source or hold it, each line
    /// left empty so the others keep their place. D:\Photos unticked under
    /// D:\ and added as a source of its own is left out of D:\ only: the
    /// backup's rules apply to each of its sources, and it was backed up
    /// without a single file, as a success (review, 28 December 2026, U463).
    /// The person's own rules are never touched.</summary>
    public static string For(string? filters, string source)
    {
        var dropped = LinesAbove(filters, source);
        if (dropped.Count == 0) return filters ?? "";
        var lines = filters!.Split('\n');
        foreach (var i in dropped) lines[i] = lines[i].EndsWith('\r') ? "\r" : "";
        return string.Join('\n', lines);
    }

    /// <summary>The lines <see cref="For"/> leaves empty.</summary>
    internal static HashSet<int> LinesAbove(string? filters, string source)
    {
        if (string.IsNullOrEmpty(filters) || !filters.Contains(Header, StringComparison.Ordinal)) return [];
        var lines = filters.Split('\n');
        var (start, end) = Find(lines);
        var above = new HashSet<int>();
        // On a Mac, however the accents of either are written (U463).
        static string Written(string path) => AccentedNames.Joined ? AccentedNames.OneWay(path) : path;
        source = Written(source);
        for (var i = start + 1; start >= 0 && i < end; i++)
            if (PathOf(lines[i]) is { } unticked && Written(unticked) is var folder && (IsStrictlyUnder(source, folder)
                || DownloadsRelocation.PathComparer.Equals(Path.TrimEndingDirectorySeparator(folder), Path.TrimEndingDirectorySeparator(source))))
                above.Add(i);
        return above;
    }

    /// <summary>The folders left out inside <paramref name="source"/>.</summary>
    public static List<string> Inside(string? filters, string source)
        => Read(filters).Where(p => IsStrictlyUnder(p, source)).ToList();

    /// <summary><paramref name="filters"/> with its block holding exactly
    /// <paramref name="excluded"/> (and any line of the person's own written
    /// in it), at the end; no block when there is nothing to leave out.
    /// Every line outside the block is kept as it is.</summary>
    public static string With(string? filters, IEnumerable<string> excluded)
    {
        var text = (filters ?? "").Replace("\r\n", "\n");
        var own = BlockLines(text).Where(l => PathOf(l) is null && l.Trim().Length > 0).ToList();
        var rules = new List<string>();
        foreach (var path in excluded)
            if (Rule(path) is { } rule && !rules.Contains(rule, DownloadsRelocation.PathComparer)) rules.Add(rule);
        var rest = WithoutBlock(text).TrimEnd('\n', ' ', '\t', '\r');
        if (rules.Count == 0 && own.Count == 0) return rest.Length == 0 ? "" : rest + "\n";
        var block = string.Join("\n", new[] { Header }.Concat(own).Concat(rules).Append(Footer));
        return (rest.Length == 0 ? "" : rest + "\n\n") + block + "\n";
    }

    /// <summary>Only the folders still inside one of <paramref name="sources"/>:
    /// a folder left out of a source that was then removed must not leave out
    /// that folder if it is added again another way.</summary>
    public static string Prune(string? filters, IEnumerable<string> sources)
    {
        var list = sources.ToList();
        var paths = Read(filters);
        var kept = paths.Where(p => list.Any(s => IsStrictlyUnder(p, s))).ToList();
        return kept.Count == paths.Count && IsLast(filters) ? filters ?? "" : With(filters, kept);
    }

    /// <summary>The block moved to the end of <paramref name="text"/>, where
    /// it wins over every other rule; unchanged when there is none.</summary>
    public static string MoveToEnd(string text)
        => HasBlock(text) ? With(text, Read(text)) : text;

    /// <summary><paramref name="text"/> without its block.</summary>
    public static string WithoutBlock(string text)
    {
        var lines = text.Replace("\r\n", "\n").Split('\n');
        var (start, end) = Find(lines);
        if (start < 0) return text;
        var kept = lines.Take(start).Concat(lines.Skip(end + 1)).ToList();
        // No run of blank lines where the block was.
        var joined = string.Join("\n", kept);
        while (joined.Contains("\n\n\n", StringComparison.Ordinal)) joined = joined.Replace("\n\n\n", "\n\n");
        return joined;
    }

    internal static bool IsStrictlyUnder(string path, string parent)
    {
        var p = parent.Replace('/', '\\').TrimEnd('\\') + "\\";
        var c = path.Replace('/', '\\').TrimEnd('\\');
        return c.Length > p.Length && c.StartsWith(p, DownloadsRelocation.PathComparison);
    }

    private static bool HasBlock(string? text) => Find((text ?? "").Replace("\r\n", "\n").Split('\n')).Start >= 0;

    private static bool IsLast(string? text)
    {
        var lines = (text ?? "").Replace("\r\n", "\n").TrimEnd('\n', ' ', '\t').Split('\n');
        var (start, end) = Find(lines);
        return start < 0 || end == lines.Length - 1;
    }

    private static List<string> BlockLines(string? text)
    {
        var lines = (text ?? "").Replace("\r\n", "\n").Split('\n');
        var (start, end) = Find(lines);
        return start < 0 ? new List<string>() : lines.Skip(start + 1).Take(end - start - 1).ToList();
    }

    private static (int Start, int End) Find(IReadOnlyList<string> lines)
    {
        var start = -1;
        for (var i = 0; i < lines.Count; i++)
        {
            var line = lines[i].Trim();
            if (line == Header) start = i;
            else if (line == Footer && start >= 0) return (start, i);
        }
        return (-1, -1);
    }
}
