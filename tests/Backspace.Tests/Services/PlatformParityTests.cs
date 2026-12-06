using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Xunit;

namespace Backspace.Tests.Services;

/// <summary>
/// U330 (owner, 6 December 2026): "It is a systemic failure that you did not
/// ensure feature parity across platforms, please fix this so it never happens
/// again." Every source file that branches on the system is in
/// docs/PLATFORM-PARITY.md with its number of branches and what macOS and
/// Linux do. A new branch, or a new file with one, fails here until the
/// register says what the other systems do, so Windows-only code can't be added
/// without anyone deciding about macOS and Linux.
/// </summary>
public sealed class PlatformParityTests
{
    private static readonly Regex Branch = new(
        @"#if WINDOWS|OperatingSystem\.Is(Windows|MacOS|Linux)\(\)|PlatformInfo\.Is(Windows|MacOS|Linux)\b", RegexOptions.Compiled);

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !Directory.Exists(Path.Combine(dir.FullName, "src", "Backspace")))
            dir = dir.Parent;
        return dir!.FullName;
    }

    /// <summary>Branches per file, as the register counts them.</summary>
    internal static Dictionary<string, int> Count(string source)
    {
        var found = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var file in Directory.EnumerateFiles(source, "*.*", SearchOption.AllDirectories))
        {
            if (!file.EndsWith(".cs", StringComparison.Ordinal) && !file.EndsWith(".axaml", StringComparison.Ordinal)) continue;
            var relative = Path.GetRelativePath(source, file).Replace('\\', '/');
            if (relative.StartsWith("obj/", StringComparison.Ordinal) || relative.StartsWith("bin/", StringComparison.Ordinal)
                || relative.StartsWith("Services/Platform/Windows/", StringComparison.Ordinal)) continue;
            var lines = File.ReadAllLines(file).Count(l => Branch.IsMatch(l));
            if (lines > 0) found[relative] = lines;
        }
        return found;
    }

    internal static Dictionary<string, int> Register(string markdown)
        => Regex.Matches(markdown, @"^\| `(?<file>[^`]+)` \| (?<n>\d+) \| (?<what>[^|]*\S[^|]*) \|\s*$", RegexOptions.Multiline)
            .ToDictionary(m => m.Groups["file"].Value, m => int.Parse(m.Groups["n"].Value), StringComparer.Ordinal);

    [Fact]
    public void Every_branch_on_the_system_says_what_macOS_and_Linux_do()
    {
        var root = RepoRoot();
        var found = Count(Path.Combine(root, "src", "Backspace"));
        var listed = Register(File.ReadAllText(Path.Combine(root, "docs", "PLATFORM-PARITY.md")));
        var problems = new List<string>();
        foreach (var (file, n) in found.OrderBy(f => f.Key, StringComparer.Ordinal))
        {
            if (!listed.TryGetValue(file, out var registered))
                problems.Add($"{file} branches on the system {n} times and is not in docs/PLATFORM-PARITY.md: write its macOS and Linux side, or add it with what they do (and a desk record for a gap).");
            else if (registered != n)
                problems.Add($"{file} now branches {n} times, the register says {registered}: check what macOS and Linux do with the change, then update its line.");
        }
        foreach (var file in listed.Keys.Where(f => !found.ContainsKey(f)))
            problems.Add($"{file} is in docs/PLATFORM-PARITY.md but no longer branches on the system: remove its line.");
        Assert.True(problems.Count == 0, string.Join(Environment.NewLine, problems));
    }

    /// <summary>The check itself: a new branch in a file the register doesn't
    /// know is caught, and so is one more in a listed file.</summary>
    [Fact]
    public void A_new_windows_only_branch_is_caught()
    {
        using var workspace = new Backspace.Tests.TestHelpers.TempWorkspace("parity");
        var source = workspace.Root;
        Directory.CreateDirectory(Path.Combine(source, "Services"));
        {
            File.WriteAllText(Path.Combine(source, "Services", "Known.cs"), "if (OperatingSystem.IsWindows()) A();\n#if WINDOWS\nB();\n#endif\n");
            File.WriteAllText(Path.Combine(source, "Services", "New.cs"), "if (PlatformInfo.IsWindows) C();\n");
            File.WriteAllText(Path.Combine(source, "Services", "Plain.cs"), "var windows = \"IsWindows\";\n");
            var found = Count(source);
            Assert.Equal(2, found["Services/Known.cs"]);
            Assert.Equal(1, found["Services/New.cs"]);
            Assert.False(found.ContainsKey("Services/Plain.cs"));
            var listed = Register("| `Services/Known.cs` | 1 | Does the same |\n| `Services/Empty.cs` | 1 |  |\n");
            Assert.Equal(1, listed["Services/Known.cs"]); // 2 found: caught
            Assert.False(listed.ContainsKey("Services/New.cs")); // not listed: caught
            Assert.False(listed.ContainsKey("Services/Empty.cs")); // no explanation: not a valid line
        }
    }
}
