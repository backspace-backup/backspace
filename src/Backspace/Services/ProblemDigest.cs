using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using Backspace.Models;

namespace Backspace.Services;

/// <summary>
/// The files and folders a backup couldn't save, grouped by reason and folder
/// (U419, owner 18 December 2026: an email with details should hold "enough
/// details so he doesn't need to open backspace to check if the error can be
/// ignored", yet "the email can't be huge if there are 1000000 files
/// affected"). Collected as restic reports each file, in bounded memory; kept
/// in the run's record as at most <see cref="ProblemGroup.MaxGroups"/> groups.
/// </summary>
internal sealed class ProblemDigest
{
    /// <summary>Folders deeper than this are counted in their ancestor.</summary>
    private const int CollectDepth = 8;
    /// <summary>Reasons told apart; further ones are counted together.</summary>
    internal const int MaxReasons = 10;
    /// <summary>Folders told apart per reason while collecting.</summary>
    private const int MaxFoldersCollected = 2000;
    internal const string OtherReasons = "other reasons";

    private readonly object _gate = new();
    private readonly Dictionary<string, Dictionary<string, ProblemGroup>> _byReason = new(StringComparer.Ordinal);

    internal int Total { get { lock (_gate) return _byReason.Values.Sum(f => f.Values.Sum(g => g.Count)); } }

    /// <summary>One file or folder that couldn't be saved.</summary>
    internal void Add(string item, string reason)
    {
        if (string.IsNullOrWhiteSpace(item)) return;
        Add(reason, Folder(item, CollectDepth), 1, [item]);
    }

    /// <summary>A group already counted (another destination's, a record's).</summary>
    internal void Add(ProblemGroup group) => Add(group.Reason, group.Folder, group.Count, group.Examples);

    private void Add(string reason, string folder, int count, IEnumerable<string> examples)
    {
        if (count <= 0) return;
        reason = string.IsNullOrWhiteSpace(reason) ? "no reason given" : reason.Trim();
        lock (_gate)
        {
            if (!_byReason.TryGetValue(reason, out var folders))
            {
                // The first reasons are told apart, the rest counted together.
                if (_byReason.Keys.Count(k => k != OtherReasons) >= MaxReasons - 1) reason = OtherReasons;
                if (!_byReason.TryGetValue(reason, out folders)) _byReason[reason] = folders = new(StringComparer.OrdinalIgnoreCase);
            }
            // Too many folders: this one is counted at its drive or top folder.
            if (!folders.ContainsKey(folder) && folders.Count >= MaxFoldersCollected) folder = Ancestor(folder, 2);
            if (!folders.TryGetValue(folder, out var group)) folders[folder] = group = new ProblemGroup { Reason = reason, Folder = folder };
            group.Count += count;
            foreach (var example in examples)
            {
                if (group.Examples.Count >= ProblemGroup.MaxExamples) break;
                if (!group.Examples.Contains(example, StringComparer.OrdinalIgnoreCase)) group.Examples.Add(example);
            }
        }
    }

    /// <summary>At most <paramref name="maxGroups"/> groups, largest first:
    /// each reason's folders merged into their parents, deepest first, until
    /// they fit. Null when nothing was added.</summary>
    internal List<ProblemGroup>? ToGroups(int maxGroups = ProblemGroup.MaxGroups)
    {
        lock (_gate)
        {
            if (_byReason.Count == 0) return null;
            // A few folders per reason say where; more would hide the reasons.
            var perReason = Math.Clamp(maxGroups / _byReason.Count, 1, MaxFoldersPerReason);
            var groups = new List<ProblemGroup>();
            foreach (var folders in _byReason.Values)
                groups.AddRange(Shared(Collapse(folders.Values.Select(Copy).ToList(), perReason)));
            return groups.OrderByDescending(g => g.Count).ThenBy(g => g.Folder, StringComparer.OrdinalIgnoreCase).ToList();
        }
    }

    /// <summary>The groups of several records or destinations as one.</summary>
    internal static List<ProblemGroup>? Merge(IEnumerable<IEnumerable<ProblemGroup>?> sets, int maxGroups = ProblemGroup.MaxGroups)
    {
        var digest = new ProblemDigest();
        foreach (var set in sets)
            foreach (var group in set ?? [])
                digest.Add(group);
        return digest.ToGroups(maxGroups);
    }

    /// <summary>Folders kept per reason.</summary>
    internal const int MaxFoldersPerReason = 4;

    /// <summary>Folders of one reason deep inside the same folder are that
    /// folder: "26,977 in C:\ProgramData\…\Containers\Layers" rather than its
    /// three layers. Folders that only share a drive or a home stay apart.</summary>
    internal static List<ProblemGroup> Shared(List<ProblemGroup> groups)
    {
        if (groups.Count < 2) return groups;
        var common = groups[0].Folder;
        foreach (var g in groups.Skip(1))
            while (!Within(g.Folder, common) && Depth(common) > 1) common = Ancestor(common, Depth(common) - 1);
        if (Depth(common) < 4) return groups;
        var into = new ProblemGroup { Reason = groups[0].Reason, Folder = common };
        foreach (var g in groups.OrderByDescending(g => g.Count))
        {
            into.Count += g.Count;
            foreach (var e in g.Examples.Where(e => into.Examples.Count < ProblemGroup.MaxExamples)) into.Examples.Add(e);
        }
        return [into];
    }

    private static bool Within(string folder, string ancestor)
        => string.Equals(folder, ancestor, StringComparison.OrdinalIgnoreCase)
            || Depth(folder) > Depth(ancestor) && string.Equals(Ancestor(folder, Depth(ancestor)), ancestor, StringComparison.OrdinalIgnoreCase);

    private static ProblemGroup Copy(ProblemGroup g) => new() { Reason = g.Reason, Folder = g.Folder, Count = g.Count, Examples = g.Examples.ToList() };

    /// <summary>Folders merged into their parents, the deepest first, until
    /// at most <paramref name="max"/> remain (or all are at a drive's root).</summary>
    internal static List<ProblemGroup> Collapse(List<ProblemGroup> groups, int max)
    {
        while (groups.Count > max)
        {
            var deepest = groups.Max(g => Depth(g.Folder));
            if (deepest <= 1) break;
            var merged = new Dictionary<string, ProblemGroup>(StringComparer.OrdinalIgnoreCase);
            foreach (var g in groups)
            {
                var folder = Depth(g.Folder) == deepest ? Ancestor(g.Folder, deepest - 1) : g.Folder;
                if (!merged.TryGetValue(folder, out var into)) merged[folder] = into = new ProblemGroup { Reason = g.Reason, Folder = folder };
                into.Count += g.Count;
                foreach (var e in g.Examples.Where(e => into.Examples.Count < ProblemGroup.MaxExamples)) into.Examples.Add(e);
            }
            groups = merged.Values.ToList();
        }
        return groups;
    }

    /// <summary>The folder holding <paramref name="path"/>, at most
    /// <paramref name="depth"/> levels deep (the root is level 1).</summary>
    internal static string Folder(string path, int depth)
    {
        var separators = Separators(path);
        var trimmed = path.TrimEnd(separators);
        var cut = trimmed.LastIndexOfAny(separators);
        var parent = cut <= 0 ? Root(trimmed) : trimmed[..cut];
        if (parent.Length == 2 && parent[1] == ':') parent += "\\";
        return Ancestor(parent, depth);
    }

    /// <summary>"C:\" is 1, "C:\Users" 2; "/" is 1, "/home" 2.</summary>
    internal static int Depth(string folder) => Parts(folder).Count;

    internal static string Ancestor(string folder, int depth)
    {
        var parts = Parts(folder);
        if (parts.Count <= depth) return folder;
        var windows = !folder.StartsWith('/') && (folder.Contains('\\') || folder.Length >= 2 && folder[1] == ':');
        var sep = windows ? "\\" : "/";
        var head = parts[0];
        var rest = string.Join(sep, parts.Skip(1).Take(depth - 1));
        if (windows) return head.EndsWith('\\') ? head + rest : head + "\\" + rest;
        return head == "/" ? "/" + rest : head + "/" + rest;
    }

    /// <summary>A backslash is part of a name on macOS and Linux.</summary>
    private static char[] Separators(string path) => path.StartsWith('/') ? ['/'] : ['\\', '/'];

    private static string Root(string path) =>
        path.Length >= 2 && path[1] == ':' ? path[..2] + "\\" : path.StartsWith('/') ? "/" : path;

    /// <summary>The root first ("C:\", "\\server\share", "/"), then each folder.</summary>
    private static List<string> Parts(string folder)
    {
        var parts = new List<string>();
        string rest;
        if (folder.StartsWith(@"\\", StringComparison.Ordinal))
        {
            var bits = folder.TrimStart('\\').Split('\\', StringSplitOptions.RemoveEmptyEntries);
            parts.Add(@"\\" + string.Join('\\', bits.Take(2)));
            rest = string.Join('\\', bits.Skip(2));
        }
        else if (folder.Length >= 2 && folder[1] == ':') { parts.Add(folder[..2] + "\\"); rest = folder[2..]; }
        else if (folder.StartsWith('/')) { parts.Add("/"); rest = folder[1..]; }
        else { rest = folder; }
        parts.AddRange(rest.Split(Separators(folder), StringSplitOptions.RemoveEmptyEntries));
        return parts;
    }

    /// <summary>The details an email adds when you chose to include them
    /// (Settings → Email): the groups, largest first, each with its folder,
    /// reason and a few examples, within <paramref name="maxLines"/> lines.
    /// Null when there is nothing to tell.</summary>
    internal static string? EmailText(IReadOnlyList<ProblemGroup>? groups, int maxLines = 60)
    {
        if (groups is not { Count: > 0 }) return null;
        var total = groups.Sum(g => (long)g.Count);
        var sb = new StringBuilder();
        sb.AppendLine(total == 1 ? "1 file or folder isn't in this backup:" : $"{total:N0} files or folders aren't in this backup:");
        var lines = 1;
        // Fewer examples each when there are many groups, so every group is named.
        var examples = groups.Count <= 4 ? ProblemGroup.MaxExamples : groups.Count <= 10 ? 2 : 1;
        var shown = 0;
        foreach (var g in groups.OrderByDescending(g => g.Count))
        {
            if (lines + 1 > maxLines) break;
            sb.AppendLine($"- {g.Count:N0} in {g.Folder}: {g.Reason}");
            lines++;
            var named = 0;
            foreach (var e in g.Examples.Take(examples))
            {
                if (lines + 1 > maxLines) break;
                sb.AppendLine("    " + e);
                lines++; named++;
            }
            if (g.Count > named && named > 0 && lines + 1 <= maxLines) { sb.AppendLine($"    and {g.Count - named:N0} more"); lines++; }
            shown++;
        }
        if (shown < groups.Count)
        {
            var rest = groups.OrderByDescending(g => g.Count).Skip(shown).ToList();
            sb.AppendLine($"- and {rest.Sum(g => (long)g.Count):N0} more in {rest.Count:N0} other folders");
        }
        return sb.ToString().TrimEnd();
    }
}
