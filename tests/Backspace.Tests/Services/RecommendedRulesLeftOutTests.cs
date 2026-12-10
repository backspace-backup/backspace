using System;
using System.Collections.Generic;
using System.Linq;
using Backspace.Services;
using Xunit;

namespace Backspace.Tests.Services;

/// <summary>
/// U366 (owner, 10 December 2026): a ticked group writes only the rules that
/// can match in the backup's sources, and this must be "100% reliable (no edge
/// cases)". Leaving a rule out is safe only if, with these sources, the rule
/// could never have matched a file. These tests check that against Backspace's
/// copy of restic's own matching (FilterTranslator, held equal to restic by
/// E57), for every recommended rule, with sources taken from the rules' own
/// paths at every depth, their siblings, other drives, other letter cases,
/// trailing separators and backslashes, and files placed at every depth
/// below each source.
/// </summary>
public class RecommendedRulesLeftOutTests
{
    private static readonly bool Windows = OperatingSystem.IsWindows();

    private static IEnumerable<string> AllRules() => RecommendedFilters.EssentialPatterns
        .Concat(RecommendedFilters.WindowsSystemPatterns)
        .Concat(RecommendedFilters.CachesAndJunkPatterns)
        .Distinct(StringComparer.Ordinal);

    /// <summary>The rule's path made concrete: drive C:, each * and ? a name,
    /// ** none, one or two folders. Without the trailing slash.</summary>
    private static IEnumerable<string[]> Concrete(string rule)
    {
        var glob = rule.Trim().TrimStart('!').Replace("$$", "$").TrimEnd('/');
        var anchored = glob.StartsWith("?:/", StringComparison.Ordinal) || glob.StartsWith('/');
        if (glob.StartsWith("?:/", StringComparison.Ordinal)) glob = glob[3..];
        else if (glob.StartsWith('/')) glob = glob[1..];
        var names = glob.Split('/', StringSplitOptions.RemoveEmptyEntries);
        foreach (var fill in new[] { Array.Empty<string>(), new[] { "a" }, new[] { "a", "b" } })
        {
            var parts = new List<string>();
            foreach (var n in names)
            {
                if (n == "**") { parts.AddRange(fill); continue; }
                parts.Add(n.Replace("*", "me").Replace("?", "x"));
            }
            if (!anchored) parts.InsertRange(0, new[] { "Users", "me", "Dropbox" });
            yield return parts.ToArray();
        }
    }

    private static string Root => Windows ? "C:" : "";

    private static string Join(string root, IEnumerable<string> parts) => root + "/" + string.Join("/", parts);

    /// <summary>Sources a person could pick near the rule's path.</summary>
    private static IEnumerable<string> SourcesNear(string[] path)
    {
        var roots = Windows ? new[] { "C:", "D:", "c:" } : new[] { "" };
        foreach (var root in roots)
        {
            yield return root + (Windows ? "\\" : "/");
            for (var depth = 1; depth <= path.Length; depth++)
            {
                var prefix = path.Take(depth).ToArray();
                var plain = Join(root, prefix);
                yield return plain;
                yield return plain + "/";
                yield return plain.ToUpperInvariant();
                yield return plain.ToLowerInvariant();
                if (Windows) yield return plain.Replace('/', '\\');
                // A sibling: one more letter on the last name.
                yield return Join(root, prefix.Take(depth - 1).Append(prefix[^1] + "2"));
                // Somewhere deeper than the rule.
                yield return Join(root, path.Append("deeper"));
            }
        }
    }

    private static string Normal(string source)
    {
        var s = source.Replace('\\', '/').TrimEnd('/');
        return s;
    }

    private static bool Under(string path, string source)
    {
        var s = Normal(source);
        var comparison = Windows ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        return path.Equals(s, comparison) || path.StartsWith(s + "/", comparison) || (s.Length == 0 && path.StartsWith('/'));
    }

    /// <summary>What goes below a source: each rule path from every depth
    /// on (its last names, then the whole of it), as is and with a file in it.</summary>
    private static List<string> Tails(IReadOnlyList<string[]> rulePaths)
        => rulePaths.SelectMany(path => Enumerable.Range(0, path.Length).Select(k => string.Join("/", path.Skip(k))))
            .SelectMany(t => new[] { t, t + "/file.txt" }).Distinct(StringComparer.Ordinal).ToList();

    /// <summary>The rule paths themselves, on drive C: (and D:), with a file in them.</summary>
    private static List<string> Wholes(IReadOnlyList<string[]> rulePaths)
        => rulePaths.SelectMany(path => Windows
                ? new[] { Join(Root, path), Join(Root, path) + "/file.txt", Join("D:", path) + "/file.txt" }
                : new[] { Join(Root, path), Join(Root, path) + "/file.txt" })
            .Distinct(StringComparer.Ordinal).ToList();

    [Fact]
    public void A_rule_left_out_for_its_sources_could_never_have_matched_a_file_in_them()
    {
        var rules = AllRules().ToList();
        Assert.NotEmpty(rules);
        var rulePaths = rules.SelectMany(Concrete).ToList();
        var sources = rulePaths.SelectMany(SourcesNear).Distinct(StringComparer.Ordinal).ToList();
        var tails = Tails(rulePaths);
        var wholes = Wholes(rulePaths);
        var checkedPairs = 0;
        var leftOut = 0;
        var problems = new List<string>();
        foreach (var rule in rules)
        {
            var compiled = FilterTranslator.CompileRules(rule);
            foreach (var source in sources)
            {
                checkedPairs++;
                if (RecommendedFilters.CanMatch(rule, new[] { source })) continue;
                leftOut++;
                var under = Normal(source);
                foreach (var file in wholes.Concat(tails.Select(t => under + "/" + t)))
                {
                    if (!Under(file, source)) continue;
                    if (FilterTranslator.Evaluate(compiled, file).Excluded)
                        problems.Add($"{rule} is left out for {source}, but it leaves out {file}");
                }
            }
        }
        Assert.True(problems.Count == 0, string.Join("\n", problems.Take(20)));
        // The check really ran on rules that are left out.
        Assert.True(leftOut > 100, $"only {leftOut} of {checkedPairs} rule and source pairs were left out");
    }

    [Fact]
    public void A_rule_that_matches_at_any_depth_is_always_written()
    {
        foreach (var rule in AllRules().Where(r => !r.StartsWith("?:/", StringComparison.Ordinal) && !r.StartsWith('/')))
            Assert.True(RecommendedFilters.AppliesTo(rule, new[] { Windows ? @"C:\Users\me\Documents" : "/home/me/Documents" }), rule);
    }

    /// <summary>The other direction, so the check above is not empty praise: a
    /// rule written for a source does leave out its file there.</summary>
    [Fact]
    public void A_rule_written_for_a_folder_on_its_way_leaves_out_its_files()
    {
        foreach (var rule in AllRules().Where(r => r.StartsWith("?:/", StringComparison.Ordinal) || r.StartsWith('/')))
        {
            var path = Concrete(rule).First();
            if (path.Length < 2) continue;
            var source = Join(Root, path.Take(1));
            Assert.True(RecommendedFilters.AppliesTo(rule, new[] { source }), $"{rule} for {source}");
            Assert.True(FilterTranslator.Evaluate(FilterTranslator.CompileRules(rule), Join(Root, path) + "/file.txt").Excluded, rule);
        }
    }
}
