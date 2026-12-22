using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using Backspace.Services;
using Xunit;

namespace Backspace.Tests.Services;

/// <summary>
/// U438: exclusion rules are matched by <see cref="ResticGlob"/> instead of a
/// regular expression each, which held 190 MB in an idle Backspace. A rule
/// decides which files a backup leaves out, so it must decide as restic does,
/// everywhere. On 22 December 2026 it did on 400,000 random cases that restic's
/// own code answered, and as the regular expressions had on every recommended rule.
/// </summary>
public sealed class ResticGlobTests
{
    private static bool Matches(string rule, string path, bool ignoreCase = false)
        => FilterTranslator.Decide(FilterTranslator.CompileRules(rule.Replace("$", "$$"), ignoreCase), path) == 0;

    /// <summary>restic's own answers: its filter code (0.19.1 with Backspace's
    /// patches) on random rules and paths, half of which match. The program
    /// beside the file made it; run it again when restic changes, and with
    /// more cases by naming its file in BACKSPACE_FILTER_CASES.</summary>
    [Fact]
    public void Random_rules_decide_as_restic_does()
    {
        var file = Environment.GetEnvironmentVariable("BACKSPACE_FILTER_CASES") is { Length: > 0 } named ? named
            : System.IO.Path.Combine(AppContext.BaseDirectory, "Services", "Fixtures", "restic-filter", "cases.txt");
        var wrong = new List<string>();
        var checks = 0;
        foreach (var line in System.IO.File.ReadLines(file))
        {
            if (line.Split('|') is not [var matched, var ignoreCase, var rule, var path]) continue;
            checks++;
            if (Matches(rule, path, ignoreCase == "1") != (matched == "1")) wrong.Add(line);
        }
        Assert.True(checks >= 4000, $"{checks} cases");
        Assert.True(wrong.Count == 0, $"{wrong.Count} of {checks} decided otherwise than restic: " + string.Join("  ", wrong.Take(20)));
    }

    /// <summary>Where Go's own syntax decides: what restic refuses is said
    /// invalid (it then refuses the whole file), what it accepts is not.</summary>
    [Theory]
    [InlineData("[abc", false)]
    [InlineData("[]", false)]
    [InlineData("[]a]", false)]
    [InlineData("[^]", false)]
    [InlineData("[a-]", false)]
    [InlineData("[-a]", false)]
    [InlineData("[a/b]", false)]
    [InlineData("a[b", false)]
    [InlineData("[ab]", true)]
    [InlineData("[^a-c]x", true)]
    [InlineData("[z-a]", true)] // accepted, and matches nothing
    [InlineData("a]b", true)]
    [InlineData("[[]a", true)]
    [InlineData("(a|b)+{2}^$$.", true)]
    public void A_rule_is_refused_when_restic_refuses_it(string rule, bool accepted)
        => Assert.Equal(accepted, FilterTranslator.InvalidRules(rule).Count == 0);

    [Theory]
    [InlineData("[[]a", "[a", true)]
    [InlineData("[z-a]", "m", false)]
    [InlineData("a]b", "a]b", true)]
    [InlineData("a/../b", "b", true)]        // cleaned as restic cleans it
    [InlineData("a/../b", "a/b/c", true)]
    [InlineData("a/../b", "a/c", false)]
    [InlineData("C:/../b", "C:/b", true)]    // not above the drive
    [InlineData("../b", "b", false)]
    [InlineData("a//b/./c/", "x/a/b/c/d", true)]
    [InlineData("?", "\U0001F600", true)]     // one character, two places in memory
    [InlineData("[\U0001F600-\U0001F64F]x", "\U0001F610x", true)]
    [InlineData("*x", "\U0001F600x", true)]
    [InlineData("line*end", "line\nend", true)]
    [InlineData(".", "a", false)]
    [InlineData("/", "/home", true)]
    [InlineData("/", "C:/a", false)]
    public void Edge_cases_follow_restic(string rule, string path, bool matched)
        => Assert.Equal(matched, Matches(rule, path));

    /// <summary>A rule made to be slow (U152) stays quick, on the longest names.</summary>
    [Fact]
    public void A_pathological_rule_cannot_slow_a_backup_down()
    {
        var rules = FilterTranslator.CompileRules(string.Concat(Enumerable.Repeat("*a", 100)) + "b\n**/**/**/**/**/**/**/**/zz", ignoreCase: true);
        var path = "C:/" + string.Join("/", Enumerable.Repeat(new string('a', 250), 100));
        var clock = Stopwatch.StartNew();
        Assert.Equal(-1, FilterTranslator.Decide(rules, path));
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(2), $"Took {clock.Elapsed}");
    }

    /// <summary>Longer than the space set aside for a path: more names, more characters.</summary>
    [Fact]
    public void A_very_long_path_is_matched_whole()
    {
        var path = "C:/" + string.Join("/", Enumerable.Range(0, 400).Select(i => "Folder" + i)) + "/Last.tmp";
        Assert.True(Matches("*.TMP", path, ignoreCase: true));
        Assert.True(Matches("folder398/folder399/*", path, ignoreCase: true));
        Assert.False(Matches("folder398/folder400", path, ignoreCase: true));
    }
}
