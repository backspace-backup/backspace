using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;

namespace Backspace.Services;

/// <summary>"é" is written as one character (Windows, Linux, most programs) or
/// as "e" and its accent (Finder and many Mac programs, in the paths they ask
/// for). macOS takes the two for the same name; Backspace compared them letter
/// by letter, so a file listed in a mounted snapshot could not be opened
/// (review, 29 December 2026, U463). Only asked when the exact name isn't there.</summary>
internal static class AccentedNames
{
    private static readonly AsyncLocal<bool?> InTest = new();

    /// <summary>The system takes both ways for the same name. Set by a test for itself only.</summary>
    internal static bool Joined { get => InTest.Value ?? OperatingSystem.IsMacOS(); set => InTest.Value = value; }

    /// <summary>The name may be written another way.</summary>
    internal static bool MayDiffer(string name) => Joined && !Ascii.IsValid(name);

    internal static bool Same(string a, string b) => MayDiffer(b) && string.Equals(OneWay(a), OneWay(b), StringComparison.OrdinalIgnoreCase);

    internal static string OneWay(string name)
    {
        try { return name.Normalize(NormalizationForm.FormC); }
        catch (ArgumentException) { return name; } // Not valid text: only itself.
    }

    /// <summary>The path below <paramref name="folder"/>, which holds it, with
    /// the folder written as given: a source is saved as its own path was.</summary>
    internal static string Below(string folder, string path)
    {
        if (!MayDiffer(path) && !MayDiffer(folder)) return path;
        static string[] Names(string p) => p.Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries);
        return Path.Combine([folder, .. Names(path).Skip(Names(folder).Length)]);
    }

    /// <summary>The other ways an exclusion rule may be written: restic compares
    /// letter by letter, so a rule typed on the keyboard left out nothing of a
    /// folder Finder made (review, 29 December 2026, U463). None for a rule with
    /// an accent in <c>[…]</c>, which is any one of the letters in it.</summary>
    internal static IEnumerable<string> OtherWays(string rule)
    {
        if (!MayDiffer(rule)) yield break;
        var inside = false;
        foreach (var c in rule)
        {
            if (c == '[') inside = true;
            else if (c == ']') inside = false;
            else if (inside && !char.IsAscii(c)) yield break;
        }
        string joined, apart;
        try { (joined, apart) = (rule.Normalize(NormalizationForm.FormC), rule.Normalize(NormalizationForm.FormD)); }
        catch (ArgumentException) { yield break; }
        if (joined != rule) yield return joined;
        if (apart != rule) yield return apart;
    }

    /// <summary>The rules of an exclude file, each followed by its
    /// <see cref="OtherWays"/>: what comes last still decides.</summary>
    internal static string InRules(string rules)
    {
        if (!MayDiffer(rules)) return rules;
        return string.Join("\n", rules.Split('\n').SelectMany(line =>
            line.TrimStart('\uFEFF').Trim() is { Length: > 0 } rule && rule[0] != '#' ? OtherWays(rule).Prepend(line) : [line]));
    }

    /// <summary>A path as its folders list it, which is how the backup holds it.</summary>
    internal static string AsListed(string path)
    {
        if (!MayDiffer(path) || !Path.IsPathFullyQualified(path)) return path;
        try
        {
            var root = Path.GetPathRoot(path)!;
            var at = root;
            foreach (var name in path[root.Length..].Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries))
            {
                if (MayDiffer(name))
                {
                    var listed = new DirectoryInfo(at).EnumerateFileSystemInfos().Select(e => e.Name).Where(n => Same(n, name)).ToList();
                    at = Path.Combine(at, listed.Contains(name) ? name : listed.FirstOrDefault() ?? name);
                }
                else at = Path.Combine(at, name);
            }
            return at;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { return path; }
    }
}
