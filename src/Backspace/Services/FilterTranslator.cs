using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace Backspace.Services;

/// <summary>
/// Reads a backup's Filters text the way restic reads an exclude file, so
/// Count, Simulate and the size estimates decide exactly as the backup does
/// (U151, 6 November 2026).
///
/// The Filters text IS the exclude file: the engine hands it to restic
/// unchanged with <c>--iexclude-file</c> on Windows (names ignore case) and
/// <c>--exclude-file</c> on Linux and macOS. That flag is the only thing
/// Backspace decides. Here, as in restic:
///
/// • Each line is trimmed; blank lines and lines starting with <c>#</c> are
///   skipped. <c>$NAME</c> and <c>${NAME}</c> are environment variables and
///   <c>$$</c> is a literal <c>$</c> (Go's <c>os.Expand</c>).
/// • A rule is matched against the full path, with forward slashes:
///   <c>C:/Users/me/x</c> on Windows, <c>/home/me/x</c> elsewhere. A rule
///   starting with <c>/</c> starts at the top of the file system (so it
///   matches nothing on Windows, where paths start with the drive); any other
///   rule may start at any folder. <c>?:/</c> is the top of any drive.
/// • <c>*</c> and <c>?</c> stay within one name, <c>**</c> is any number of
///   folders, and a rule also matches everything below what it matches. A
///   trailing <c>/</c> changes nothing: restic cleans it off.
/// • The last matching rule decides; a rule starting with <c>!</c> keeps what
///   an earlier rule excluded.
///
/// Each rule is matched by <see cref="ResticGlob"/>. Several <c>**</c> in one
/// rule are each any number of folders, as in Backspace's restic; official
/// restic tries the first one on too few folders (restic issue 22131;
/// docs/GOTCHAS.md; U151, 7 November 2026).
/// </summary>
public static class FilterTranslator
{
    /// <summary>True when restic gets the rules with <c>--iexclude-file</c>.</summary>
    internal static bool IgnoresCase => Platform.PlatformInfo.IsWindows;

    /// <summary>The restic flag that reads the Filters text.</summary>
    internal static string ExcludeFileFlag => IgnoresCase ? "--iexclude-file" : "--exclude-file";

    /// <param name="Glob">The rule as written in the Filters text, shown as
    /// the rule that decided.</param>
    /// <param name="Required">Text every path the rule matches contains, or
    /// null. Most paths lack it, and looking for it is far cheaper than the
    /// pattern: two thirds of the time to count C:\ with local_c's 270 rules
    /// went into the patterns (U123, 4 November 2026).</param>
    /// <param name="Others">The rule with its accents written otherwise, on
    /// macOS (<see cref="AccentedNames.OtherWays"/>).</param>
    /// <param name="Rooted">The rule starts with <c>/</c>: only a path that
    /// starts with <c>/</c> can match it.</param>
    internal readonly record struct CompiledRule(string Glob, ResticGlob Pattern, bool Negated, bool CaseInsensitive, string? Required = null, bool Rooted = false, ResticGlob[]? Others = null)
    {
        internal bool IsMatch(ReadOnlySpan<char> text, ReadOnlySpan<Range> places)
        {
            if (Pattern.IsMatch(text, places)) return true;
            foreach (var other in Others ?? []) if (other.IsMatch(text, places)) return true;
            return false;
        }
    }

    /// <summary>The rules restic reads from <paramref name="text"/>, in order:
    /// each with the line as written and the pattern after <c>$</c> expansion.</summary>
    internal static List<(string Line, string Pattern)> ReadRules(string? text, Func<string, string?>? getenv = null)
    {
        var rules = new List<(string, string)>();
        if (string.IsNullOrEmpty(text)) return rules;
        getenv ??= Environment.GetEnvironmentVariable;
        // Restic drops a byte-order mark at the start of the file.
        foreach (var raw in text.TrimStart('﻿').Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length == 0 || line[0] == '#') continue;
            var pattern = Expand(line, getenv);
            if (pattern.Length == 0) continue; // restic ignores empty patterns
            rules.Add((line, pattern));
        }
        return rules;
    }

    /// <summary>Go's <c>os.Expand</c> as restic calls it on each line of an
    /// exclude file: <c>$$</c> is <c>$</c>, <c>$NAME</c> and <c>${NAME}</c>
    /// are environment variables (empty when unset).</summary>
    internal static string Expand(string s, Func<string, string?> getenv)
    {
        StringBuilder? buf = null;
        var i = 0;
        for (var j = 0; j < s.Length; j++)
        {
            if (s[j] != '$' || j + 1 >= s.Length) continue;
            buf ??= new StringBuilder(s.Length * 2);
            buf.Append(s, i, j - i);
            var (name, w) = ShellName(s, j + 1);
            if (name.Length == 0 && w > 0) { /* invalid syntax: Go drops it */ }
            else if (name.Length == 0) buf.Append('$');
            else buf.Append(name == "$" ? "$" : getenv(name) ?? "");
            j += w;
            i = j + 1;
        }
        return buf is null ? s : buf.Append(s, i, s.Length - i).ToString();
    }

    private static bool IsShellSpecial(char c) => c is '*' or '#' or '$' or '@' or '!' or '?' or '-' or (>= '0' and <= '9');
    private static bool IsAlphaNum(char c) => c == '_' || c is >= '0' and <= '9' or >= 'a' and <= 'z' or >= 'A' and <= 'Z';

    private static (string Name, int Width) ShellName(string s, int start)
    {
        if (s[start] == '{')
        {
            if (s.Length - start > 2 && IsShellSpecial(s[start + 1]) && s[start + 2] == '}') return (s.Substring(start + 1, 1), 3);
            for (var i = start + 1; i < s.Length; i++)
            {
                if (s[i] != '}') continue;
                if (i == start + 1) return ("", 2);
                return (s[(start + 1)..i], i - start + 1);
            }
            return ("", 1);
        }
        if (IsShellSpecial(s[start])) return (s.Substring(start, 1), 1);
        var end = start;
        while (end < s.Length && IsAlphaNum(s[end])) end++;
        return (s[start..end], end - start);
    }

    /// <summary>A path as restic matches it: forward slashes, with its drive
    /// on Windows (<c>C:/Users/me</c>).</summary>
    internal static string ResticPath(string fullPath) => SnapshotPaths.FullWithSlashes(fullPath);

    /// <param name="Required">See <see cref="CompiledRule.Required"/>.</param>
    internal static string? RequiredText(string glob)
    {
        glob = glob.Replace('\\', '/');
        // A rule restic cleans first ("a//b", "a/./b", "a/..") has no fixed
        // text a real path must contain: no shortcut, the pattern decides.
        // Taken raw, Simulate said such a rule kept files restic left out
        // (review, 30 November 2026).
        if (glob.Contains("//") || glob.Contains("/./") || glob.EndsWith("/.", StringComparison.Ordinal)
            || glob.StartsWith("./", StringComparison.Ordinal) || glob.Contains("..")) return null;
        string best = "";
        var run = new StringBuilder();
        void End()
        {
            var text = run.ToString().Trim('/');
            if (text.Length > best.Length) best = text;
            run.Clear();
        }
        for (var i = 0; i < glob.Length; i++)
        {
            var c = glob[i];
            if (c is '*' or '?') { End(); continue; }
            if (c == '[')
            {
                End();
                var close = glob.IndexOf(']', i + 1);
                if (close < 0) return null;
                i = close;
                continue;
            }
            run.Append(c);
        }
        End();
        return best.Length >= 2 && best.All(char.IsAscii) ? best : null;
    }

    /// <summary>Folder names as literal text in a restic rule: <c>[</c>, <c>*</c>
    /// and <c>?</c> each become a one-character class.</summary>
    internal static string EscapeNames(string path)
    {
        var sb = new StringBuilder(path.Length);
        foreach (var c in path)
            sb.Append(c is '[' or '*' or '?' ? $"[{c}]" : c.ToString());
        return sb.ToString();
    }

    /// <summary>The rules of a Filters text, compiled, as restic gets them on
    /// this system.</summary>
    internal static List<CompiledRule> CompileRules(string? text) => CompileRules(text, IgnoresCase);

    internal static List<CompiledRule> CompileRules(string? text, bool ignoreCase)
    {
        var rules = new List<CompiledRule>();
        foreach (var (line, pattern) in ReadRules(text))
        {
            var negated = pattern[0] == '!';
            var glob = negated ? pattern[1..] : pattern;
            // Restic refuses the whole file for an invalid rule; the editor
            // says which (InvalidRules). Here it simply matches nothing.
            var required = RequiredText(glob);
            rules.Add(new(line, ResticGlob.Parse(glob, ignoreCase) ?? ResticGlob.Nothing, negated, ignoreCase,
                ignoreCase ? required?.ToLowerInvariant() : required, IsRooted(glob), OtherGlobs(line)));
        }
        return rules;

        ResticGlob[]? OtherGlobs(string line)
        {
            if (!AccentedNames.MayDiffer(line)) return null;
            var others = AccentedNames.OtherWays(line).Select(o => ResticGlob.Parse(Expand(o, Environment.GetEnvironmentVariable)[(o[0] == '!' ? 1 : 0)..], ignoreCase)).OfType<ResticGlob>().ToArray();
            return others.Length > 0 ? others : null;
        }
    }

    /// <summary>Rules restic accepts but that can never match here: on
    /// Windows a full path starts with its drive (<c>C:/…</c>), so a rule
    /// starting with <c>/</c> matches nothing (U151, 7 November 2026). Empty
    /// on Linux and macOS, where such a rule is a full path.</summary>
    internal static IReadOnlyList<string> RulesMatchingNothing(string? text)
    {
        if (!Platform.PlatformInfo.IsWindows) return Array.Empty<string>();
        var found = new List<string>();
        foreach (var (line, pattern) in ReadRules(text))
        {
            var glob = pattern[0] == '!' ? pattern[1..] : pattern;
            if (glob.Length > 0 && glob[0] is '/' or '\\') found.Add(line);
        }
        return found;
    }

    private static bool IsRooted(string glob) => glob.Length > 0 && (glob[0] == '/' || (glob[0] == '\\' && Platform.PlatformInfo.IsWindows));

    /// <summary>Lines restic refuses as patterns (an unclosed <c>[</c>, for
    /// example). Restic then refuses the whole file, so the backup fails.</summary>
    internal static IReadOnlyList<string> InvalidRules(string? text)
    {
        var invalid = new List<string>();
        foreach (var (line, pattern) in ReadRules(text))
        {
            var glob = pattern[0] == '!' ? pattern[1..] : pattern;
            if (ResticGlob.Parse(glob, ignoreCase: false) is null) invalid.Add(line);
        }
        return invalid;
    }

    /// <summary>
    /// Exceptions (<c>!</c> rules) that can never bring anything back, each with
    /// why (U127, 4 November 2026). Restic decides on a folder before going
    /// into it and never enters an excluded one, so <c>!?:/cache/keep/</c>
    /// under <c>?:/cache/</c> keeps nothing: <c>?:/cache/*</c> would. Each
    /// exception is tried on a sample path (a wildcard stands for any name)
    /// whose folders are checked with all the rules, exceptions included.
    /// </summary>
    internal static IReadOnlyList<string> DeadExceptions(string? filtersText)
    {
        var rules = CompileRules(filtersText);
        var found = new List<string>();
        foreach (var exception in rules.Where(r => r.Negated))
        {
            var glob = exception.Glob[1..];
            var parts = SamplePath(Expand(glob, _ => ""));
            var start = IsRooted(glob) ? "/" : "";
            for (var depth = 1; depth < parts.Count; depth++)
            {
                var folder = start + string.Join("/", parts.Take(depth));
                if (Evaluate(rules, folder + "/") is not { Excluded: true, Rule: { } by }) continue;
                found.Add($"{exception.Glob} can never apply: the backup never looks inside {folder}, which {by} excludes. To keep it, exclude what {folder} contains ({by.TrimEnd('/')}/*) rather than the folder itself.");
                break;
            }
        }
        return found;
    }

    // A path the glob matches, with "x" for any name and nothing for "**".
    private static List<string> SamplePath(string glob)
    {
        var parts = new List<string>();
        foreach (var segment in glob.Replace('\\', '/').Trim('/').Split('/'))
        {
            if (segment == "**") continue;
            var name = new StringBuilder();
            for (var i = 0; i < segment.Length; i++)
            {
                var c = segment[i];
                if (c is '*' or '?') { name.Append('x'); continue; }
                if (c == '[')
                {
                    var close = segment.IndexOf(']', i + 1);
                    var first = close > i + 1 ? segment[i + 1] : 'x';
                    name.Append(first is '^' or '!' ? 'x' : first);
                    i = close < 0 ? segment.Length : close;
                    continue;
                }
                name.Append(c);
            }
            if (name.Length > 0) parts.Add(name.ToString());
        }
        return parts;
    }

    /// <summary>Whether the rules exclude <paramref name="path"/>, a full path
    /// as restic sees it (<see cref="ResticPath"/>), and the rule that decided.
    /// A trailing <c>/</c> (a folder, for display) is ignored.</summary>
    internal static (bool Excluded, string? Rule) Evaluate(IReadOnlyList<CompiledRule> rules, string path)
    {
        var decided = Decide(rules, path);
        return decided >= 0 && !rules[decided].Negated ? (true, rules[decided].Glob) : (false, null);
    }

    /// <summary>The index of the last rule that matches <paramref name="path"/>
    /// (the one restic goes by: excluded unless it is a <c>!</c> exception), or
    /// -1 when none does. Each matching rule is marked in <paramref name="matched"/>.</summary>
    internal static int Decide(IReadOnlyList<CompiledRule> rules, string path, bool[]? matched = null)
    {
        // Restic splits "/home/me" into "/", "home", "me": a rule starting with
        // "/" must start at that top, and any other rule starts at a name.
        var body = path.AsSpan().TrimEnd('/');
        var absolute = body.StartsWith('/');
        if (absolute) body = body[1..];
        // The path in lowercase, for the rules that ignore case; made once.
        Span<char> room = body.Length <= 512 ? stackalloc char[body.Length] : new char[body.Length];
        scoped ReadOnlySpan<char> lower = default;
        var hasLower = false;
        // Lowercase text is as long as the text itself, so the names are at the same places.
        Span<Range> places = stackalloc Range[64];
        var count = 0;
        var decided = -1;
        for (var i = 0; i < rules.Count; i++)
        {
            var rule = rules[i];
            if (rule.Rooted && !absolute) continue;
            if (rule.CaseInsensitive && !hasLower) { body.ToLowerInvariant(room); lower = room; hasLower = true; }
            var text = rule.CaseInsensitive ? lower : body;
            if (rule.Required is { } required && text.IndexOf(required) < 0) continue;
            if (count == 0)
                while ((count = ResticGlob.SplitNames(body, places)) < 0) places = new Range[places.Length * 4];
            if (!rule.IsMatch(text, places[..count])) continue;
            decided = i;
            if (matched is not null) matched[i] = true;
        }
        return decided;
    }

    /// <summary>The line (from 0) of each rule <see cref="CompileRules(string?)"/>
    /// returns, in the same order, so a rule can be found in the text.</summary>
    internal static List<int> RuleLines(string? text, Func<string, string?>? getenv = null)
    {
        var lines = new List<int>();
        if (string.IsNullOrEmpty(text)) return lines;
        getenv ??= Environment.GetEnvironmentVariable;
        var all = text.TrimStart('\uFEFF').Split('\n');
        for (var i = 0; i < all.Length; i++)
        {
            var line = all[i].Trim();
            if (line.Length == 0 || line[0] == '#') continue;
            if (Expand(line, getenv).Length == 0) continue;
            lines.Add(i);
        }
        return lines;
    }
}
